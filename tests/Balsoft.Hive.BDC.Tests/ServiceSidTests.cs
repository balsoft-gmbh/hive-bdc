using Balsoft.Hive.BDC.Hosting;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>What Setup grants the service's own SID, so any logon account, also one switched later, can write its data.</summary>
public sealed class ServiceSidTests
{
    private const string Data = @"C:\ProgramData\HiveBDC";
    private const string Settings = @"C:\Program Files\Balsoft\Hive BDC\appsettings.json";

    private static string[] Render(IEnumerable<(string Exe, IReadOnlyList<string> Args)> commands)
        => commands.Select(c => c.Exe + " " + string.Join(" | ", c.Args)).ToArray();

    [Fact]
    public void SetupGivesTheServiceSidItsDataFolderAndSettingsFile()
        => Assert.Equal(
            [
                @"sc.exe sidtype | HiveBDC | unrestricted",
                @"icacls C:\ProgramData\HiveBDC | /grant | NT SERVICE\HiveBDC:(OI)(CI)F",
                @"icacls C:\Program Files\Balsoft\Hive BDC\appsettings.json | /grant | NT SERVICE\HiveBDC:(M)",
            ],
            Render(ServiceSid.Grant("HiveBDC", Data, Settings)));

    [Fact]
    public void AnotherServiceNameHasItsOwnSid()
    {
        var lines = Render(ServiceSid.Grant("HiveBDC-Test", Data, Settings));
        Assert.Equal(@"sc.exe sidtype | HiveBDC-Test | unrestricted", lines[0]);
        Assert.All(lines.Skip(1), l => Assert.Contains(@"NT SERVICE\HiveBDC-Test:", l));
    }

    [Fact]
    public void UninstallTakesTheDataFolderGrantBack()
        => Assert.Equal([@"icacls C:\ProgramData\HiveBDC | /remove:g | NT SERVICE\HiveBDC"], Render(ServiceSid.Revoke("HiveBDC", Data)));

    [Fact]
    public void TheDataFolderIsTheOneOfTheLogsAndTheDatabase()
        => Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HiveBDC"), ServiceSid.DataFolder);
}