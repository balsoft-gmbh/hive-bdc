using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Licensing;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// <c>HiveBDC --editor [--port 5090] [--console &lt;dir&gt;] [--drafts &lt;file.db&gt;] [--reference &lt;dir&gt;] [--settings &lt;file.json&gt;]</c>: the P2Plus invoice editor on
/// http://127.0.0.1:{port}/invoices/. It reads the settings file of the install (section HiveBDC:P2Plus and the licence),
/// takes the P2Plus connection from HIVEBDC_P2PLUS_CONNECTION when that is set, and runs until stopped.
/// </summary>
public static class EditorProgram
{
    public const string Flag = "--editor";

    public static bool Wants(string[] args) => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    public static async Task<int> RunAsync(string[] args, string version)
    {
        int port = ConsoleWebHost.PortWithoutSetting;
        if (Value(args, "--port") is { } p && (!int.TryParse(p, out port) || port is < 1 or > 65535))
        {
            Console.Error.WriteLine("--port needs a number between 1 and 65535.");
            return 2;
        }
        string consoleRoot = Value(args, "--console") ?? ConsoleSite.DefaultRoot;
        string draftsPath = Value(args, "--drafts") ?? DraftStore.DefaultPath;
        string? referenceFolder = Value(args, "--reference");
        string? settingsFile = Value(args, "--settings");
        if (settingsFile is not null && !File.Exists(settingsFile))
        {
            Console.Error.WriteLine($"--settings: {settingsFile} does not exist.");
            return 2;
        }

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory,
        });
        if (settingsFile is not null) builder.Configuration.AddJsonFile(Path.GetFullPath(settingsFile), optional: false, reloadOnChange: false);
        var bdc = builder.Configuration.GetSection(SettingsFile.Section).Get<BDCOptions>() ?? new BDCOptions();
        ILicenseStore licenses = new FileLicenseStore();
        ILicenseTenant tenant = new SettingsLicenseTenant();
        bool Licensed() => licenses.Check(bdc, tenant.Scope(bdc), DateOnly.FromDateTime(DateTime.Today)).HasFeature(LicenseFeatures.P2Plus);
        var invoices = Invoices(builder.Configuration, settingsFile, draftsPath, referenceFolder, Licensed, Console.Error.WriteLine);
        if (invoices is null) return 2;

        builder.Services.AddHostedService(sp =>
        {
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Editor");
            var settings = new SqliteUserSettingsStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(draftsPath))!, "user-settings.db"),
                problem => log.LogWarning("{Problem}", problem));
            return new ConsoleWebHost(invoices.Value.Api, new ConsoleSite(consoleRoot), log, version, port, invoices.Value.SignIn, null, settings);
        });
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }

    /// <summary>
    /// The invoice API and the Entra sign-in from the settings (section HiveBDC:P2Plus), for the editor and for the console
    /// of the Windows service. Null when the companies are not usable; <paramref name="problem"/> says why.
    /// </summary>
    public static (EditorApi Api, EditorSignIn? SignIn)? Invoices(IConfiguration configuration, string? settingsFile, string draftsPath,
        string? referenceFolder, Func<bool> licensed, Action<string> problem)
    {
        var p2plus = configuration.GetSection($"{SettingsFile.Section}:P2Plus").Get<P2PlusOptions>() ?? new P2PlusOptions();
        if (referenceFolder is not null) p2plus.ReferenceFolder = referenceFolder;
        p2plus.UseConnectionSource(() => SavedDatabase(configuration));
        if (P2PlusCompanies.Validate(P2PlusCompanies.Effective(p2plus)) is { Count: > 0 } companyProblems)
        {
            problem("The companies in the settings are not usable: " + string.Join(" ", companyProblems.Select(c => c.Text)));
            return null;
        }
        EditorSignIn? signIn = p2plus.SignIn.Enabled ? new EditorSignIn(p2plus.SignIn, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }) : null;
        if (signIn is not null && p2plus.Roles.Count > 0)
            problem("Entra sign-in is set: the Roles lists in the settings are ignored; the app roles of the token decide.");
        if (!licensed())
            problem("The licence does not include feature p2plus; the invoice pages open but refuse every invoice.");
        try
        {
            var api = new EditorApi(new P2PlusReader(p2plus), new DraftStore(draftsPath), licensed, p2plus,
                settingsFile is null ? null : new CompanyStore(settingsFile));
            return (api, signIn);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            problem($"The invoice database {draftsPath} could not be opened or updated, so the invoice pages are off; the file is unchanged: {ex.Message}");
            return null;
        }
    }

    /// <summary>The database saved in the wizard, read from the current settings at each use.</summary>
    internal static string? SavedDatabase(IConfiguration configuration)
    {
        string? id = configuration[$"{SettingsFile.Section}:P2Plus:Connection"];
        if (string.IsNullOrWhiteSpace(id)) return null;
        var connections = configuration.GetSection($"{SettingsFile.Section}:Connections").Get<List<ConnectionOptions>>() ?? [];
        foreach (var c in connections) c.Normalize();
        return DatabaseConnection.Find(connections, id);
    }

    private static string? Value(string[] args, string name)
    {
        int at = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }
}
