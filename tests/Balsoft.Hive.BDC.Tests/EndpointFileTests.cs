using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

public sealed class EndpointFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hivebdc-endpoint-" + Guid.NewGuid());

    public EndpointFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string EndpointPath => Path.Combine(_root, "app-endpoint.json");

    [Fact]
    public void WrittenFileIsReadableByAdministratorsAndTheServiceOnly()
    {
        EndpointFile.Write(EndpointPath, Encoding.UTF8.GetBytes("{\"token\":\"t1\"}"));

        Assert.Equal("{\"token\":\"t1\"}", File.ReadAllText(EndpointPath));
        AssertAdministratorsOnly(EndpointPath);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task AReaderOfTheOldFileDelaysTheWriteInsteadOfFailingIt()
    {
        File.WriteAllText(EndpointPath, "old");
        var reader = new FileStream(EndpointPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Delay(300).ContinueWith(_ => reader.Dispose());

        EndpointFile.Write(EndpointPath, Encoding.UTF8.GetBytes("{\"token\":\"t2\"}"));
        await release;

        Assert.Equal("{\"token\":\"t2\"}", File.ReadAllText(EndpointPath));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void AFilePlantedByAnotherUserIsReplacedNotWrittenThrough()
    {
        File.WriteAllText(EndpointPath, "planted");
        if (OperatingSystem.IsWindows()) GrantEveryone(EndpointPath);
        else File.SetUnixFileMode(EndpointPath, (UnixFileMode)0b110_110_110);

        EndpointFile.Write(EndpointPath, Encoding.UTF8.GetBytes("{\"token\":\"t2\"}"));

        Assert.Equal("{\"token\":\"t2\"}", File.ReadAllText(EndpointPath));
        AssertAdministratorsOnly(EndpointPath);
    }

    [Fact]
    public void ARunWhoseFileCannotBeReplacedLeavesTheOldFileAndThrows()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        File.WriteAllText(EndpointPath, "planted");
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.ThrowsAny<Exception>(() => EndpointFile.Write(EndpointPath, Encoding.UTF8.GetBytes("{\"token\":\"t3\"}")));

        Assert.Equal("planted", File.ReadAllText(EndpointPath));
    }

    [Fact]
    public async Task TheLoopbackApiStopsWhenItCannotPublishItsToken()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        string settings = Path.Combine(_root, "appsettings.json");
        File.WriteAllText(settings, "{\"HiveBDC\":{}}");
        var ledger = ExportLedger.CreateIfMissing(NullLogger.Instance, Path.Combine(_root, "hive.db"));
        string endpointDir = Path.Combine(_root, "endpoint");
        Directory.CreateDirectory(endpointDir);
        File.WriteAllText(Path.Combine(endpointDir, "app-endpoint.json"), "planted");
        File.SetUnixFileMode(endpointDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var server = new LocalStatusServer(new Monitor(new BDCOptions()), ledger, NullLogger<LocalStatusServer>.Instance, null, "9.9.9",
            settings, endpointDir);

        await server.StartAsync(CancellationToken.None);
        var finished = await Task.WhenAny(server.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(30)));

        File.SetUnixFileMode(endpointDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Same(server.ExecuteTask, finished);
        Assert.Equal("planted", File.ReadAllText(Path.Combine(endpointDir, "app-endpoint.json")));
        await server.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheLoopbackApiPublishesItsTokenInAnAdministratorsOnlyFile()
    {
        string settings = Path.Combine(_root, "appsettings.json");
        File.WriteAllText(settings, "{\"HiveBDC\":{}}");
        var ledger = ExportLedger.CreateIfMissing(NullLogger.Instance, Path.Combine(_root, "hive.db"));
        File.WriteAllText(EndpointPath, "planted");
        using var server = new LocalStatusServer(new Monitor(new BDCOptions()), ledger, NullLogger<LocalStatusServer>.Instance, null, "9.9.9",
            settings, _root);

        await server.StartAsync(CancellationToken.None);
        for (int i = 0; i < 600 && File.ReadAllText(EndpointPath) == "planted"; i++) await Task.Delay(50);

        Assert.Contains("\"token\":", File.ReadAllText(EndpointPath));
        AssertAdministratorsOnly(EndpointPath);
        await server.StopAsync(CancellationToken.None);
    }

    private static void AssertAdministratorsOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            AssertWindowsAcl(path);
            return;
        }
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsAcl(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        using var self = WindowsIdentity.GetCurrent();
        var allowed = new HashSet<SecurityIdentifier> { system, administrators, self.User! };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, r => Assert.Contains((SecurityIdentifier)r.IdentityReference, allowed));
        Assert.All(rules, r => Assert.False(r.IsInherited));
        var admin = rules.Single(r => r.IdentityReference.Equals(administrators));
        Assert.Equal(0, (int)(admin.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership | FileSystemRights.Delete)));
    }

    [SupportedOSPlatform("windows")]
    private static void GrantEveryone(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }
}