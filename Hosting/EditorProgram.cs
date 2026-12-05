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
/// http://127.0.0.1:{port}/p2plus/. It reads the settings file of the install (section HiveBDC:P2Plus and the licence),
/// takes the P2Plus connection from HIVEBDC_P2PLUS_CONNECTION when that is set, and runs until stopped.
/// </summary>
public static class EditorProgram
{
    public const string Flag = "--editor";

    public static bool Wants(string[] args) => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    public static async Task<int> RunAsync(string[] args, string version)
    {
        int port = EditorWebHost.DefaultPort;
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
        var p2plus = builder.Configuration.GetSection($"{SettingsFile.Section}:P2Plus").Get<P2PlusOptions>() ?? new P2PlusOptions();
        if (referenceFolder is not null) p2plus.ReferenceFolder = referenceFolder;
        ILicenseStore licenses = new FileLicenseStore();
        ILicenseTenant tenant = new SettingsLicenseTenant();
        bool Licensed() => licenses.Check(bdc, tenant.Scope(bdc), DateOnly.FromDateTime(DateTime.Today)).HasFeature(LicenseFeatures.P2Plus);

        builder.Services.AddHostedService(sp => new EditorWebHost(
            new EditorApi(new P2PlusReader(p2plus), new DraftStore(draftsPath), Licensed, p2plus),
            new ConsoleSite(consoleRoot),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Editor"),
            version, port));
        using var host = builder.Build();
        if (!Licensed())
            Console.Error.WriteLine("The licence does not include feature p2plus; the editor opens but refuses every invoice.");
        await host.RunAsync();
        return 0;
    }

    private static string? Value(string[] args, string name)
    {
        int at = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }
}
