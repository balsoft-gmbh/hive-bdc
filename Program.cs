using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;

// ── CLI ─────────────────────────────────────────────────────────────────────
//   Service (default):  HiveBDC [--input <dir>] [--output <dir>] [--poll <sec>]
//   Console one-shot:    HiveBDC --once   [same overrides]
//   Utilities:           HiveBDC --make-sample      (write one sample per built-in document type)
//                        HiveBDC --dump-embedded <zugferd.pdf>
//                        HiveBDC --test-sharepoint   (verify SharePoint AUTH and the first configured company target)
//                        HiveBDC --test-mail         (verify the mail app registration and sender mailbox; sends nothing)
//                        HiveBDC --test-license      (verify the license file: signature, tenant binding, expiry)
//                        HiveBDC --install-license <file.lic>  (check a license and store it: the file locally, the blob in Azure)
//                        HiveBDC --word-read <file.docx>            (print the JSON and problems Hive BDC reads from a Word invoice)
//                        HiveBDC --word-pdf <file.docx> [out.pdf]   (render a Word invoice to PDF with the built-in renderer)
//                        HiveBDC --word-template <out.docx>         (write the generic Hive BDC Word invoice template)
//   Invoice editor:      HiveBDC --editor [--port 5090] [--console <dir>] [--drafts <file.db>] [--reference <dir>] [--settings <file.json>]   (http://127.0.0.1:5090/invoices/)
//   Service setup:       HiveBDC install   [--dry-run]   (elevated, interactive)
//                        HiveBDC uninstall                (elevated, interactive)
//   Unattended setup:    HiveBDC install --quiet [--input <dir>] [--output <dir>]
//                          [--poll <sec>] [--logdir <dir>] [--account <DOMAIN\user>]
//                          [--password <pw>] [--service-name <n>] [--display-name <n>]
//                          [--start|--no-start]              (must already be elevated)
//                        HiveBDC uninstall --quiet [--service-name <n>]
//
// Config precedence (low->high): appsettings.json -> env (HiveBDC__*) -> CLI overrides.
// A "HiveDocFlow" section (appsettings.json copied over from Hive DocFlow) is honored with a
// warning and migrated on the first dashboard save.

// An Azure instance whose new package does not start properly goes back to the previous one by itself (design part 15b,
// failure case 86); this runs before anything else can fail. App Service starts the web process without arguments; a
// command run over SSH has arguments and must not count as a start.
if (args.Length == 0 && UpdatePlaces.ForAzure() is { } startPlaces
    && SelfUpdate.Guard(startPlaces, System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0", TimeProvider.System) == StartGuard.Exit)
    return 1;

// Numbers, dates and comparisons behave as in the invariant globalization mode the product used up to 1.15.1: the mode
// itself is off because Microsoft.Data.SqlClient (P2Plus editor) refuses it.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

bool makeSample = Has("--make-sample");
bool once = Has("--once");
bool testSharePoint = Has("--test-sharepoint");
bool testMail = Has("--test-mail");
bool testLicense = Has("--test-license");

// ── Service install / uninstall (no host needed; handled up front) ──────────
// Setup mode: if this exe is named like an installer (e.g. HiveBDC-Setup.exe)
// and launched with no command (double-click), default to the interactive install —
// but NEVER when started by the Service Control Manager (it must run as the service).
string procName = System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
bool looksLikeSetup = procName.Contains("setup", StringComparison.OrdinalIgnoreCase)
                   || procName.Contains("install", StringComparison.OrdinalIgnoreCase);
bool anyCommand = Has("install") || Has("--install") || Has("uninstall") || Has("--uninstall")
               || once || makeSample || Has("--dump-embedded") || testSharePoint || testLicense || Has("--install-license");
if (looksLikeSetup && !anyCommand && !WindowsServiceHelpers.IsWindowsService())
    return Installer.RunInstall(args);

if (WordTools.TryRun(args) is { } wordExit) return wordExit;

if (EditorProgram.Wants(args))
    return await EditorProgram.RunAsync(args, System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

if (Has("install") || Has("--install")) return Installer.RunInstall(args);
if (Has("uninstall") || Has("--uninstall")) return Installer.RunUninstall(args);

string? dumpTarget = null;
var dumpIdx = Array.FindIndex(args, a => a.Equals("--dump-embedded", StringComparison.OrdinalIgnoreCase));
if (dumpIdx >= 0 && dumpIdx + 1 < args.Length)
    dumpTarget = args[dumpIdx + 1];

string? installLicenseFile = null;
var licenseIdx = Array.FindIndex(args, a => a.Equals("--install-license", StringComparison.OrdinalIgnoreCase));
if (licenseIdx >= 0 && licenseIdx + 1 < args.Length)
    installLicenseFile = args[licenseIdx + 1];

// Flags / non-config args are stripped before handing the rest to the command-line
// config provider (which only understands the --input/--output/--poll value options).
var flagSet = new[] { "--once", "--make-sample", "--watch", "-w", "--test-sharepoint", "--test-mail", "--test-license" };
var configArgs = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    var a = args[i];
    if (flagSet.Contains(a, StringComparer.OrdinalIgnoreCase)) continue;
    if (a.Equals("--dump-embedded", StringComparison.OrdinalIgnoreCase)) { i++; continue; } // skip its value
    if (a.Equals("--install-license", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
    if (a.Equals("--settings", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
    configArgs.Add(a);
}

var settings = new HostApplicationBuilderSettings
{
    Args = Array.Empty<string>(),                  // we add our own (filtered) command line below
    ContentRootPath = AppContext.BaseDirectory,    // so appsettings.json resolves when run as a service
};
var builder = Host.CreateApplicationBuilder(settings);

// Config section: "HiveBDC", falling back to a "HiveDocFlow" section so an appsettings.json
// copied over from Hive DocFlow keeps its configured paths.
string sectionName = builder.Configuration.GetSection(SettingsFile.Section).Exists() ? SettingsFile.Section
    : builder.Configuration.GetSection(SettingsFile.LegacySection).Exists() ? SettingsFile.LegacySection
    : SettingsFile.Section;
bool legacySection = sectionName == SettingsFile.LegacySection;

var switchMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["--input"] = $"{sectionName}:Input",
    ["-i"] = $"{sectionName}:Input",
    ["--output"] = $"{sectionName}:Output",
    ["-o"] = $"{sectionName}:Output",
    ["--poll"] = $"{sectionName}:PollSeconds",
    ["-p"] = $"{sectionName}:PollSeconds",
};
// --settings <file.json>: more settings on top of appsettings.json (a dev instance; the companies of the invoices are
// written back into it).
string? extraSettings = null;
var settingsIdx = Array.FindIndex(args, a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
if (settingsIdx >= 0)
{
    if (settingsIdx + 1 >= args.Length || !File.Exists(args[settingsIdx + 1]))
    {
        Console.Error.WriteLine("--settings needs an existing JSON file.");
        return 2;
    }
    extraSettings = Path.GetFullPath(args[settingsIdx + 1]);
    builder.Configuration.AddJsonFile(extraSettings, optional: false, reloadOnChange: true);
}
builder.Configuration.AddCommandLine(configArgs.ToArray(), switchMappings);

// appsettings.json is loaded by Host.CreateApplicationBuilder with reloadOnChange:true
// by default (from ContentRootPath), so IOptionsMonitor<BDCOptions> reflects
// on-disk edits — including atomic writes from the loopback POST /config endpoint —
// without a service restart. The section binding below participates in that reload.
builder.Services.Configure<BDCOptions>(builder.Configuration.GetSection(sectionName));
builder.Services.AddWindowsService(o => o.ServiceName = "HiveBDC");

// Run mode: "local" (default; SQLite ledger, DPAPI, loopback API for the Windows app) or "azure" (Table Storage,
// Key Vault references, no loopback API). The Azure settings come from the deployment (HiveBDC__RunMode,
// HiveBDC__Azure__*), never from the dashboard.
string runMode = RunModes.Clean(builder.Configuration[$"{sectionName}:RunMode"]);
SettingsPaths.Azure = runMode == RunModes.Azure;
var azureRun = builder.Configuration.GetSection($"{sectionName}:Azure").Get<AzureRunOptions>() ?? new AzureRunOptions();
string settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
ISettingsDocument settingsDocument = new FileSettingsDocument(settingsPath);
BlobSettingsProvider? settingsBlob = null;
ILicenseTenant licenseTenant = new SettingsLicenseTenant();
ILicenseStore licenseStore = new FileLicenseStore();
InstanceTenant? azureTenant = null;
if (runMode == RunModes.Azure)
{
    // The licence is bound to the tenant of the instance's own identity, never to a tenant typed into the settings.
    var instanceTenant = InstanceTenant.FromHostIdentity();
    licenseTenant = instanceTenant;
    azureTenant = instanceTenant;
    if (azureRun.TableEndpoint.Trim().Length == 0 && azureRun.StorageConnection.Trim().Length == 0)
    {
        Console.Error.WriteLine("Run mode azure needs HiveBDC:Azure:TableEndpoint (or StorageConnection) for its state in Table Storage.");
        return 3;
    }
    if (azureRun.KeyVaultUrl.Trim().Length > 0)
        SecretProtector.UseVault(KeyVaultSecretVault.For(azureRun.KeyVaultUrl.Trim()));

    // The settings blob takes the place of the package's appsettings.json (read-only in Azure, and its built-in
    // document types would merge index by index into the blob's list). Environment and command line still win.
    if (azureRun.SettingsBlobUrl.Trim().Length > 0)
    {
        var blob = AzureETagBlob.For(azureRun.SettingsBlobUrl.Trim(), azureRun.StorageConnection.Trim());
        // The licence the user uploads lives next to the settings (Ertugrul 2026-11-17): the app folder is read-only.
        licenseStore = new BlobLicenseStore(AzureETagBlob.For(
            AzureETagBlob.SiblingUrl(azureRun.SettingsBlobUrl.Trim(), "license.lic"), azureRun.StorageConnection.Trim()));
        settingsBlob = new BlobSettingsProvider(blob, TimeSpan.FromSeconds(Math.Max(5, azureRun.SettingsPollSeconds)));
        var document = new BlobSettingsDocument(blob);
        document.Changed += settingsBlob.Refresh;
        settingsDocument = document;
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        int at = sources.ToList().FindIndex(s => s is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource);
        foreach (var json in sources.OfType<Microsoft.Extensions.Configuration.Json.JsonConfigurationSource>().ToList())
            sources.Remove(json);
        sources.Insert(Math.Max(0, at), settingsBlob);
    }

    builder.Services.AddSingleton(sp => new TableStateStore(
        AzureTableRows.For(azureRun.StorageConnection.Trim(), azureRun.TableEndpoint.Trim()),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("TableStateStore"), azureRun.TablePrefix.Trim()));
    builder.Services.AddSingleton<IStateStore>(sp => sp.GetRequiredService<TableStateStore>());
    builder.Services.AddSingleton<IProcessingGate>(sp => new AzureProcessingGate(
        sp.GetRequiredService<TableStateStore>(), SecretProtector.Current, () => settingsBlob?.Problem, instanceTenant));
}
else if (runMode == RunModes.Local)
{
    builder.Services.AddSingleton(sp =>
        ExportLedger.CreateIfMissing(sp.GetRequiredService<ILoggerFactory>().CreateLogger("ExportLedger")));
    builder.Services.AddSingleton<IStateStore>(sp => sp.GetRequiredService<ExportLedger>());
    builder.Services.AddSingleton<IProcessingGate, LocalProcessingGate>();
}
else
{
    Console.Error.WriteLine($"Unknown run mode '{runMode}'; use local or azure.");
    return 3;
}
builder.Services.AddSingleton(licenseTenant);
builder.Services.AddSingleton(licenseStore);
builder.Services.AddSingleton(sp =>
    new DocumentTypeRegistry(settingsDocument, sp.GetRequiredService<ILoggerFactory>().CreateLogger("DocumentTypes")));
var testRuns = new TestRuns();
builder.Services.AddSingleton(testRuns);
builder.Services.AddHostedService<Worker>();

// ── Logging: route everything through Serilog (console + rolling daily file) ─
string? resolvedLogDir = LogSetup.ResolveLogDir(builder.Configuration[$"{sectionName}:LogDir"]);
var serilogLogger = LogSetup.Build(
    resolvedLogDir,
    LogSetup.ParseLevel(builder.Configuration["Logging:LogLevel:Default"]));
builder.Logging.ClearProviders();              // drop the default console/eventsource/eventlog
builder.Logging.AddSerilog(serilogLogger, dispose: true);
if (OperatingSystem.IsWindows())
{
#pragma warning disable CA1416 // runtime-guarded above; EventLog is Windows-only by design
    builder.Logging.AddEventLog(o => o.SourceName = "HiveBDC");  // keep Event Log when run as a service
#pragma warning restore CA1416
}

// Loopback config + status API for the companion desktop app. Reads are observational;
// POST /config writes appsettings.json atomically (the file-watcher then hot-reloads it).
var appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
if (runMode == RunModes.Local)
{
    // The invoices (licence feature p2plus) behind the console and the dashboard's Companies and Layout pages: one instance,
    // made at the first use, so both see the same companies and roles.
    var consoleState = new ConsoleState();
    builder.Services.AddSingleton(sp => new Lazy<(Balsoft.Hive.BDC.P2Plus.EditorApi Api, EditorSignIn? SignIn)?>(() =>
    {
        var invoicesLog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Console");
        var monitor = sp.GetRequiredService<IOptionsMonitor<BDCOptions>>();
        bool Licensed()
        {
            var current = monitor.CurrentValue;
            return licenseStore.Check(current, licenseTenant.Scope(current), DateOnly.FromDateTime(DateTime.Today)).HasFeature(LicenseFeatures.P2Plus);
        }
        return EditorProgram.Invoices(builder.Configuration, extraSettings ?? settingsPath, Balsoft.Hive.BDC.P2Plus.DraftStore.DefaultPath, null, Licensed,
            problem => invoicesLog.LogWarning("{Problem}", problem));
    }));
    builder.Services.AddSingleton(sp => new LocalStatusServer(
        sp.GetRequiredService<IOptionsMonitor<BDCOptions>>(),
        sp.GetRequiredService<IStateStore>(),
        sp.GetRequiredService<ILogger<LocalStatusServer>>(),
        resolvedLogDir, appVersion, settingsPath)
    {
        TestRuns = testRuns, WebConsole = consoleState,
        Invoices = () => sp.GetRequiredService<Lazy<(Balsoft.Hive.BDC.P2Plus.EditorApi Api, EditorSignIn? SignIn)?>>().Value?.Api,
    });
    builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<LocalStatusServer>());

    // The web console of this machine with the instance pages and, with the licence feature p2plus, the invoices
    // (design 2026-12-06-one-console-with-invoices.md). Off unless HiveBDC:Console:Enabled; a port in use stops only the console.
    var consoleSection = builder.Configuration.GetSection($"{sectionName}:Console");
    if (consoleSection.GetValue<bool>("Enabled"))
    {
        int consolePort = ConsoleWebHost.PortFor(consoleSection.GetValue<int?>("Port"), consoleSection["Address"]);
        string consoleRoot = consoleSection["Root"] is { Length: > 0 } root ? root : ConsoleSite.DefaultRoot;
        builder.Services.AddSingleton<IHostedService>(sp =>
        {
            var consoleLog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Console");
            var invoices = sp.GetRequiredService<Lazy<(Balsoft.Hive.BDC.P2Plus.EditorApi Api, EditorSignIn? SignIn)?>>().Value;
            // On the network only over HTTPS and with Entra sign-in (design 2026-12-08-console-on-the-network.md).
            var network = ConsoleNetwork.From(consoleSection["Address"], consoleSection["CertificateThumbprint"], consolePort,
                invoices?.SignIn is { Enabled: true }, ConsoleNetwork.FromMachineStore, out string? networkProblem);
            if (networkProblem is not null) consoleLog.LogError("{Problem}", networkProblem);
            return new ConsoleWebHost(invoices?.Api, new ConsoleSite(consoleRoot), consoleLog, appVersion, consolePort, invoices?.SignIn,
                sp.GetRequiredService<LocalStatusServer>(),
                new SqliteUserSettingsStore(SqliteUserSettingsStore.DefaultPath, problem => consoleLog.LogWarning("{Problem}", problem)), network)
            {
                LimitsUnreadable = invoices is null && builder.Configuration.GetSection($"{sectionName}:P2Plus:CompanyAccess").GetChildren().Any(),
                MachineSettingsInDashboard = OperatingSystem.IsWindows(), State = consoleState, NetworkProblem = networkProblem,
            };
        });
    }
}
else
{
    // Azure: the same API handlers, with the instance's settings blob, licence blob and tenant, served by the web host
    // behind App Service authentication instead of the loopback listener.
    builder.Services.AddSingleton(sp => new LocalStatusServer(
        sp.GetRequiredService<IOptionsMonitor<BDCOptions>>(),
        sp.GetRequiredService<IStateStore>(),
        sp.GetRequiredService<ILogger<LocalStatusServer>>(),
        resolvedLogDir, appVersion, settingsPath, settings: settingsDocument, licenseStore: licenseStore, licenseTenant: licenseTenant)
        { TestRuns = testRuns, Updates = sp.GetService<SelfUpdate>() });
    if (UpdatePlaces.ForAzure() is { } updatePlaces)
    {
        string feedUrl = string.IsNullOrWhiteSpace(azureRun.UpdateFeed) ? HttpUpdateFeed.DefaultBaseUrl : azureRun.UpdateFeed.Trim();
        builder.Services.AddSingleton(sp => new SelfUpdate(updatePlaces,
            new HttpUpdateFeed(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, feedUrl), appVersion, UpdateKey.Load(),
            () => settingsDocument.ReadSection()?.ToJsonString(), UpdateHealth.EndProcess, TimeProvider.System,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Update")));
        builder.Services.AddSingleton<IHostedService>(sp => new UpdateRunner(sp.GetRequiredService<SelfUpdate>(),
            _ => Task.FromResult(UpdateHealth.Lines(sp.GetRequiredService<IOptionsMonitor<BDCOptions>>().CurrentValue,
                settingsDocument, licenseStore, licenseTenant, sp.GetRequiredService<IStateStore>())),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Update")));
    }
    builder.Services.AddSingleton<IHostedService>(sp => new AzureWebHost(
        sp.GetRequiredService<LocalStatusServer>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("AzureWebHost"), appVersion, azureTenant,
        options: () =>
        {
            var current = sp.GetRequiredService<IOptionsMonitor<BDCOptions>>().CurrentValue;
            current.Normalize();
            return current;
        },
        settings: new TableUserSettingsStore(AzureTableRows.For(azureRun.StorageConnection.Trim(), azureRun.TableEndpoint.Trim()),
            azureRun.TablePrefix.Trim(), problem => sp.GetRequiredService<ILoggerFactory>().CreateLogger("UserSettings").LogWarning("{Problem}", problem))));
}

using var host = builder.Build();

var opts = host.Services.GetRequiredService<IOptions<BDCOptions>>().Value;
opts.MigrateLegacy();   // fold an old single-config appsettings into SharePointAuth + Companies
opts.Normalize();
var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HiveBDC");

// Startup banner: shows the effective config (incl. where the log file lives).
log.LogInformation(
    "Hive BDC, by Balsoft v{Version} — runMode={RunMode} companies={Companies} [{Areas}] documentTypes={Types} folders={Folders} poll={Poll}s logDir={LogDir}",
    appVersion, runMode, opts.CompanyIds().Count, string.Join(", ", opts.CompanyIds()),
    opts.DocumentTypes.Count, opts.ScanFolders().Count, opts.PollSeconds, resolvedLogDir ?? "(console only)");
if (runMode == RunModes.Azure)
{
    log.LogInformation("Azure run mode: state in Table Storage ({Tables}, prefix {Prefix}), secrets {Secrets}.",
        azureRun.TableEndpoint.Trim().Length > 0 ? azureRun.TableEndpoint.Trim() : "connection string", azureRun.TablePrefix.Trim(),
        SecretProtector.Current.UsesVault ? "from Key Vault " + azureRun.KeyVaultUrl.Trim() : "not in Key Vault (no vault configured)");
    if (settingsBlob is null)
        log.LogWarning("Azure run mode without a settings blob: the settings come from the package's appsettings.json, which is read-only; a document type the service registers itself is kept for this run only.");
    else
        log.LogInformation("Settings from {Blob}{Problem}.", settingsDocument.Where,
            settingsBlob.Problem is { } p ? ", which cannot be read now (" + p + ")" : "");
    log.LogInformation("Licence tenant {Tenant} and instance {Instance}, from the identity of this instance.", licenseTenant.For(opts), licenseTenant.Scope(opts).InstanceId);
    foreach (var problem in AzureSettingsCheck.Problems(opts))
        log.LogWarning("Not usable in Azure: {Problem}", problem);
}
if (legacySection)
    log.LogWarning(
        "Settings were read from the Hive DocFlow section \"HiveDocFlow\". Rename it to \"HiveBDC\" " +
        "in appsettings.json, or save the settings once from the dashboard, which migrates it.");

// ── License (grace-and-warn; bound to the customer's M365 tenant) ───────────
// The service Worker re-checks this each cycle; here we log the startup status
// and handle --test-license / --once. A valid license is always required — a
// missing/invalid/expired-past-grace license stops processing.
if (installLicenseFile is not null)
{
    string content;
    try { content = File.ReadAllText(installLicenseFile); }
    catch (Exception ex)
    {
        log.LogCritical("The license file {File} could not be read: {Error}", installLicenseFile, ex.Message);
        return 1;
    }
    var (checkedLicense, stored) = licenseStore.Install(opts, content, licenseTenant.Scope(opts), DateOnly.FromDateTime(DateTime.Today));
    if (!stored)
    {
        log.LogCritical("License not installed, {State}: {Message}", checkedLicense.State, checkedLicense.Message);
        return 1;
    }
    log.LogInformation("License installed in {Where}, {State}: {Message}", licenseStore.Where(opts), checkedLicense.State, checkedLicense.Message);
    return 0;
}

var license = licenseStore.Check(opts, licenseTenant.Scope(opts), DateOnly.FromDateTime(DateTime.Today));
LicenseLogging.Report(log, license);
if (testLicense)
    return license.Blocked ? 1 : 0;

// ── Console utilities / one-shot (run and exit, no service) ─────────────────
if (makeSample)
{
    // Samples go to the sales invoice's first company folder, else the first folder of any
    // type (a shared drop folder is the usual single-company layout).
    string sampleInput = DocumentTypeRegistry.Find(opts, DocumentTypeCatalog.DefaultId)?.Companies.FirstOrDefault()?.Input
                         ?? opts.AllRoutes().FirstOrDefault()?.Input
                         ?? @"C:\Temp\HiveBDC";
    SampleData.Write(sampleInput);
    log.LogInformation("Sample documents written to {Input}", sampleInput);
    return 0;
}

if (dumpTarget is not null)
{
    Console.Write(EInvoiceGenerator.ExtractEmbeddedXml(dumpTarget));
    return 0;
}

if (testSharePoint)
{
    // Test the shared auth, resolving the first SharePoint-enabled company entry (of an enabled type) if there is one.
    var testTarget = opts.ActiveRoutes()
        .Where(r => r.SharePoint.Enabled)
        .Select(r => r.SharePoint.ResolveTarget(out _))
        .FirstOrDefault(t => t is not null);
    return await SharePointUploader.TestAsync(opts.SharePointAuth, testTarget, log) ? 0 : 1;
}

if (testMail)
{
    var (mailOk, mailMessage) = await MailSender.TestAsync(opts.Mail, opts.SharePointAuth, log);
    log.LogInformation("{Message}", mailMessage);
    return mailOk ? 0 : 1;
}

if (once)
{
    if (host.Services.GetRequiredService<IProcessingGate>().Hold(opts) is { } hold)
    {
        log.LogCritical("One-shot scan skipped: {Reason}", hold);
        return 2;
    }
    if (license.Blocked)
    {
        log.LogCritical("One-shot scan skipped — no valid license.");
        return 2;
    }
    log.LogInformation("One-shot scan. folders={Folders} documentTypes={Types}", opts.ScanFolders().Count, opts.DocumentTypes.Count);
    var ledger = host.Services.GetRequiredService<IStateStore>();
    var registry = host.Services.GetRequiredService<DocumentTypeRegistry>();
    var uploader = opts.AnySharePointEnabled() ? SharePointUploader.Create(opts.SharePointAuth, log) : null;
    var mailer = MailSender.Create(opts.Mail, opts.SharePointAuth, log);
    var processor = new DocumentProcessor(log, registry, ledger);
    var total = processor.ScanOnce(opts, license, uploader, mailer);
    log.LogInformation("Done. processed={Processed} errors={Errors} held={Held}", total.Processed, total.Errors, total.Held);
    return total.Errors > 0 ? 1 : 0;
}

// ── Service / watch host (runs until Ctrl+C or SCM stop) ────────────────────
if (!WindowsServiceHelpers.IsWindowsService())
    log.LogInformation("Running as console (press Ctrl+C to stop). Poll every {Poll}s.", opts.PollSeconds);

try
{
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    // Make a startup/host crash visible in the log file + console instead of vanishing.
    log.LogCritical(ex, "Host terminated unexpectedly.");
    return 1;
}