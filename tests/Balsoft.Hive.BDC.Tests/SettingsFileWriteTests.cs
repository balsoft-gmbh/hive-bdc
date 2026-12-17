using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// How appsettings.json is written while others read it, and by an account that may change the file but not its folder
/// (design 2026-12-17-service-account-and-settings-race.md).
/// </summary>
public sealed class SettingsFileWriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-settings-" + Guid.NewGuid());
    private readonly string _file;
    private readonly string _backups;

    public SettingsFileWriteTests()
    {
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "appsettings.json");
        _backups = Path.Combine(_dir, "backups");
        File.WriteAllText(_file, """{ "HiveBDC": { "Value": "before" } }""");
    }

    public void Dispose()
    {
        try { File.SetAttributes(_file, FileAttributes.Normal); } catch (IOException) { }
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static JsonObject Root(string value) => new() { ["HiveBDC"] = new JsonObject { ["Value"] = value } };

    private string Value() => (string)JsonNode.Parse(File.ReadAllText(_file))!["HiveBDC"]!["Value"]!;

    private IEnumerable<string> Leftovers() => Directory.GetFiles(_dir, "*.tmp");

    [Fact]
    public void ReadersAndWritersAtOnceNeverFailAndNoChangeIsLost()
    {
        Parallel.For(0, 200, i =>
        {
            if (i % 2 == 0) Assert.NotNull(SettingsFile.ReadRoot(_file));
            else SettingsFile.Update(_file, section =>
            {
                section["Count"] = ((int?)section["Count"] ?? 0) + 1;
                return true;
            });
        });
        Assert.Equal(100, (int)SettingsFile.ReadRoot(_file)!["HiveBDC"]!["Count"]!);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task ASaveWaitsForAReaderOfAnotherProgram()
    {
        var reader = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Delay(300).ContinueWith(_ => reader.Dispose());
        SettingsFile.AtomicWrite(_file, Root("after"));
        await release;
        Assert.Equal("after", Value());
        Assert.Empty(Leftovers());
    }

    [WindowsFact]
    public void AReaderThatStaysOpenFailsTheSaveWithoutAChange()
    {
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => SettingsFile.AtomicWrite(_file, Root("after"), new SettingsFile.WriteSeams(ReplaceFor: TimeSpan.FromMilliseconds(200))));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().Name);
        }
        Assert.Equal("before", Value());
        Assert.Empty(Leftovers());
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ASaveKeepsTheFilesOwnAccessRules()
    {
        var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var info = new FileInfo(_file);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(localService, FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(security);

        SettingsFile.AtomicWrite(_file, Root("after"));

        var rules = new FileInfo(_file).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        Assert.Contains(rules.OfType<FileSystemAccessRule>(), r => r.IdentityReference == localService && r.FileSystemRights.HasFlag(FileSystemRights.Modify));
        Assert.Equal("after", Value());
    }

    [Fact]
    public void AReaderOfAnotherProgramNeverFindsTheFileMissing()
    {
        int missing = 0;
        using var done = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                try
                {
                    using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    stream.ReadByte();
                }
                catch (FileNotFoundException) { Interlocked.Increment(ref missing); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });

        for (int i = 0; i < 100; i++) SettingsFile.AtomicWrite(_file, Root("v" + i));
        done.Cancel();
        reader.Wait();

        Assert.Equal(0, missing);
        Assert.Equal("v99", Value());
    }

    [Fact]
    public void WithoutTheRightToCreateAFileTheSaveRewritesTheFileAfterABackup()
    {
        string longer = $$"""{ "HiveBDC": { "Value": "before", "Note": "{{new string('x', 400)}}" } }""";
        File.WriteAllText(_file, longer);
        var seams = new SettingsFile.WriteSeams(CreateTemp: _ => throw new UnauthorizedAccessException("no new files here"), BackupFolder: _backups);

        SettingsFile.AtomicWrite(_file, Root("after"), seams);

        Assert.Equal(Root("after").ToJsonString(new JsonSerializerOptions { WriteIndented = true }), File.ReadAllText(_file));
        Assert.Equal(longer, File.ReadAllText(Path.Combine(_backups, "appsettings.json")));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void WithoutTheRightToChangeTheFileNothingIsWrittenAndTheErrorNamesIt()
    {
        var seams = new SettingsFile.WriteSeams(CreateTemp: _ => throw new UnauthorizedAccessException("no new files here"), BackupFolder: _backups);
        File.SetAttributes(_file, FileAttributes.ReadOnly);

        var error = Assert.Throws<UnauthorizedAccessException>(() => SettingsFile.AtomicWrite(_file, Root("after"), seams));

        Assert.Contains(_file, error.Message);
        File.SetAttributes(_file, FileAttributes.Normal);
        Assert.Equal("before", Value());
    }

    [Fact]
    public void WithoutAProfileFolderForTheBackupNothingIsWritten()
    {
        var seams = new SettingsFile.WriteSeams(CreateTemp: _ => throw new UnauthorizedAccessException("no new files here"), BackupFolder: "");

        var error = Assert.Throws<IOException>(() => SettingsFile.AtomicWrite(_file, Root("after"), seams));

        Assert.Contains(_file, error.Message);
        Assert.Equal("before", Value());
    }

    [Fact]
    public void TheBackupGoesIntoTheAccountsOwnProfileNeverIntoAFolderEveryUserMayWrite()
    {
        string profile = Path.Combine(_dir, "profile", "AppData", "Local");

        Assert.Equal(Path.Combine(profile, "HiveBDC", "settings-backup"), SettingsFile.BackupFolderFor(profile));
        Assert.Null(SettingsFile.BackupFolderFor(""));
        Assert.Null(SettingsFile.BackupFolderFor("AppData"));
    }
}

/// <summary>A test that needs Windows file semantics (rename over an open file, ACLs); skipped elsewhere.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows file semantics.";
    }
}