namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The service's own SID, NT SERVICE\{name}. With SID type unrestricted Windows puts it into the service's token whatever its
/// logon account, so what Setup grants it here keeps working when the account changes later, in Setup or in services.msc
/// (the per-service SID of SQL Server Setup). The install folder stays closed to it: no DLL can be put next to the dashboard.
/// </summary>
public static class ServiceSid
{
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HiveBDC");

    public static string Name(string serviceName) => @"NT SERVICE\" + serviceName;

    /// <summary>SID type unrestricted, full control of the data folder (database, logs, endpoint file), Modify on the settings.</summary>
    public static IReadOnlyList<(string Exe, IReadOnlyList<string> Args)> Grant(string serviceName, string dataFolder, string settingsPath) =>
    [
        ("sc.exe", ["sidtype", serviceName, "unrestricted"]),
        ("icacls", [dataFolder, "/grant", Name(serviceName) + ":(OI)(CI)F"]),
        ("icacls", [settingsPath, "/grant", Name(serviceName) + ":(M)"]),
    ];

    /// <summary>The data folder outlives the service; its grant goes before the service, while the SID still has a name.</summary>
    public static IReadOnlyList<(string Exe, IReadOnlyList<string> Args)> Revoke(string serviceName, string dataFolder) =>
    [
        ("icacls", [dataFolder, "/remove:g", Name(serviceName)]),
    ];
}