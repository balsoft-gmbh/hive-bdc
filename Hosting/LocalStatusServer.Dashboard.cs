using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Extensions.Logging;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// What only the elevated dashboard reaches, over the loopback token (design 2026-12-17-dashboard-sets-everything-on-prem.md);
/// the console and the Azure host never route here:
///   GET  /dashboard/console                the web console's settings, its state at this start, what to register in Entra
///   GET  /dashboard/console/certificates   certificates of this machine the console can serve HTTPS with
///   POST /dashboard/console/check          checks a draft of those settings;  PUT /dashboard/console saves it (takes effect at the next start)
///   POST /dashboard/sign-in/start, /complete   the Entra sign-in of the dashboard's Users and roles page (PKCE, loopback redirect)
///   GET  /dashboard/users, /dashboard/users/search;  POST and DELETE /dashboard/users/roles;  PUT /dashboard/users/companies
///   GET  /dashboard/invoices-source;  PUT saves which SQL Server connection the invoices read (used at once) and the folder of
///        printed PDFs (read at start, so the answer asks for a restart when it changed)
///   /invoices/companies and /invoices/layout*   forwarded to the invoices as an Administrator (licence feature p2plus)
/// </summary>
public sealed partial class LocalStatusServer
{
    /// <summary>The web console's state at this start; null where the host has no console.</summary>
    public ConsoleState? WebConsole { get; init; }

    /// <summary>The invoices (licence feature p2plus) the console uses; null when they could not be opened.</summary>
    public Func<EditorApi?> Invoices { get; init; } = () => null;

    internal Func<IReadOnlyList<CertificateInfo>> Certificates { get; set; } = ConsoleCertificates.FromMachine;
    internal Func<string, CancellationToken, Task<TenantCheck>> TenantLookup { get; set; } = Hosting.TenantLookup.CheckAsync;
    internal Func<int, bool> PortInUse { get; set; } = PortOwner.InUse;
    internal Func<int, string?> PortOwnerName { get; set; } = PortOwner.Name;
    internal Func<SignInOptions, EditorSignIn> SignInFactory { get; set; } =
        options => new EditorSignIn(options, new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
    internal Func<string, string, IRoleDirectory> DirectoryFor { get; set; } =
        (token, clientId) => new GraphRoleDirectory(GraphHttp, token, clientId);

    private static readonly HttpClient GraphHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private UsersAndRoles? _users;
    private (string Tenant, string Client, EditorSignIn SignIn)? _dashboardSignIn;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _directoryRefused = new();

    private UsersAndRoles UsersApi => _users ??= new UsersAndRoles(this, Invoices, _log);

    private static readonly string[] ForwardedInvoicePaths = ["/invoices/companies", "/invoices/layout", "/invoices/layout/image", "/invoices/layout/texts", "/invoices/layout/file"];

    private sealed class ConsoleDto
    {
        public bool Enabled { get; set; }
        public int Port { get; set; }
        public string? Host { get; set; }
        public string? CertificateThumbprint { get; set; }
        public string? TenantId { get; set; }
        public string? ClientId { get; set; }
    }

    private sealed class InvoicesSourceDto
    {
        public string? Connection { get; set; }
        public string? ReferenceFolder { get; set; }
    }

    private sealed class SignInStartDto
    {
        public string? RedirectUri { get; set; }
    }

    private sealed class SignInCompleteDto
    {
        public string? State { get; set; }
        public string? Code { get; set; }
        public string? Error { get; set; }
        public string? ErrorDescription { get; set; }
        public string? RedirectUri { get; set; }
    }

    /// <summary>Answers a dashboard-only route; false for every other path, which <see cref="Route"/> then answers.</summary>
    private async Task<bool> RouteDashboard(ApiCall call)
    {
        if (ForwardedInvoicePaths.Contains(call.Path, StringComparer.Ordinal))
        {
            await ForwardInvoices(call);
            return true;
        }
        if (!call.Path.StartsWith("/dashboard/", StringComparison.Ordinal)) return false;
        try
        {
            switch (call.Method, call.Path)
            {
                case ("GET", "/dashboard/console"): Respond(call, 200, ConsoleView()); break;
                case ("GET", "/dashboard/console/certificates"):
                    Respond(call, 200, Certificates().Select(c => new { thumbprint = c.Thumbprint, subject = c.Subject, dnsNames = c.DnsNames, expires = c.Expires }));
                    break;
                case ("POST", "/dashboard/console/check"): await CheckConsole(call, save: false); break;
                case ("PUT", "/dashboard/console"): await CheckConsole(call, save: true); break;
                case ("GET", "/dashboard/invoices-source"): Respond(call, 200, InvoicesSource()); break;
                case ("PUT", "/dashboard/invoices-source"): SaveInvoicesSource(call); break;
                case ("POST", "/dashboard/sign-in/start"): StartSignIn(call); break;
                case ("POST", "/dashboard/sign-in/complete"): await CompleteSignIn(call); break;
                case ("PUT", "/dashboard/users/companies"):
                    Answer(call, UsersApi.SaveCompanies(call.Body, SignInSettings() is { } s ? s.Tenant : null, call.User ?? "dashboard"));
                    break;
                case ("GET", "/dashboard/users"):
                case ("GET", "/dashboard/users/search"):
                case ("POST", "/dashboard/users/roles"):
                case ("DELETE", "/dashboard/users/roles"):
                    await Users(call);
                    break;
                default: Respond(call, 404, new { error = "not found" }); break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.LogError(ex, "Dashboard {Method} {Path} failed.", call.Method, ForLog(call.Path));
            Respond(call, 500, new { ok = false, code = "settingsWrite", message = $"The settings could not be written ({_settings.Where}): {ex.Message}" });
        }
        return true;
    }

    private void Answer(ApiCall call, (int Status, object Body) answer) => Respond(call, answer.Status, answer.Body);

    /// <summary>The Entra sign-in as stored; null when it is not set.</summary>
    private (string Tenant, string Client)? SignInSettings()
    {
        var (tenant, client) = ReadSignIn();
        return tenant.Trim().Length > 0 && client.Trim().Length > 0 ? (tenant.Trim(), client.Trim()) : null;
    }

    // ── the web console ────────────────────────────────────────────────────

    private object ConsoleView()
    {
        JsonObject? section;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { section = null; }
        var console = section?["Console"] as JsonObject;
        string address = (string?)console?["Address"] ?? "";
        string host = Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Host : "";
        var (tenantId, clientId) = ReadSignIn();
        var state = WebConsole?.Now;
        return new
        {
            enabled = console?["Enabled"] is JsonValue on && on.TryGetValue(out bool enabled) && enabled,
            port = console?["Port"] is JsonValue p && p.TryGetValue(out int port) ? port : ConsoleWebHost.DefaultPort,
            host, address, certificateThumbprint = (string?)console?["CertificateThumbprint"] ?? "", tenantId, clientId,
            state = state is null ? null : new { state = state.State, url = state.Url, problem = state.Problem },
            redirectUris = RedirectUris(address),
            roles = AppRoles.ForIt.Select(r => new { value = r.Value, displayName = r.DisplayName, description = r.Description }),
        };
    }

    /// <summary>What the app registration lists under "Mobile and desktop applications": the console's address and this machine for the dashboard.</summary>
    internal static string[] RedirectUris(string address)
        => address.Length > 0 ? [address.TrimEnd('/') + "/signin", "http://localhost/signin", "http://127.0.0.1/signin"] : ["http://localhost/signin", "http://127.0.0.1/signin"];

    /// <summary>The checks of a console draft, in the order the page shows them; saves when all pass and <paramref name="save"/> is set.</summary>
    private async Task CheckConsole(ApiCall call, bool save)
    {
        if (!TryRead(call, out ConsoleDto dto)) return;
        void Refuse(string code, string field, string message) => Respond(call, save ? 400 : 200, new { ok = false, code, field, message });
        string host = (dto.Host ?? "").Trim();
        string tenant = (dto.TenantId ?? "").Trim(), client = (dto.ClientId ?? "").Trim();
        string thumbprint = (dto.CertificateThumbprint ?? "").Replace(" ", "").Trim();
        if (dto.Port is < 1 or > 65535)
        {
            Refuse("consolePortRange", "port", "The port is a number from 1 to 65535.");
            return;
        }
        var state = WebConsole?.Now;
        bool ownPort = state is { State: "listening" } && Uri.TryCreate(state.Url, UriKind.Absolute, out var listening) && listening.Port == dto.Port;
        if (dto.Enabled && !ownPort && PortInUse(dto.Port))
        {
            string? owner = PortOwnerName(dto.Port);
            Refuse("consolePortTaken", "port", owner is null ? $"Port {dto.Port} is used by another program." : $"Port {dto.Port} is used by {owner}.");
            return;
        }
        bool signIn = tenant.Length > 0 || client.Length > 0;
        if (signIn && !Guid.TryParse(tenant, out _))
        {
            Refuse("signInTenantFormat", "tenantId", "The tenant ID is a GUID (Entra admin center, Overview).");
            return;
        }
        if (signIn && !Guid.TryParse(client, out _))
        {
            Refuse("signInClientFormat", "clientId", "The client ID is a GUID (the app registration's Application (client) ID).");
            return;
        }
        string address = "";
        if (host.Length > 0)
        {
            if (!signIn)
            {
                Refuse("consoleNeedsSignIn", "host", "The console on the network needs Entra sign-in: without it every caller would act with the service's rights.");
                return;
            }
            var network = ConsoleCertificates.Check($"https://{host}:{dto.Port}", thumbprint, Certificates(), DateTimeOffset.UtcNow);
            if (!network.Ok)
            {
                Refuse(network.Code, network.Code is "consoleHttps" or "consolePort" ? "host" : "certificateThumbprint", NetworkMessage(network.Code, host));
                return;
            }
            address = network.Address;
        }
        if (signIn)
        {
            var found = await TenantLookup(tenant, CancellationToken.None);
            if (!found.Ok)
            {
                Refuse(found.Code, "tenantId", "Entra does not know this tenant.");
                return;
            }
        }
        if (!save)
        {
            Respond(call, 200, new { ok = true, code = "consoleOk", address });
            return;
        }
        _settings.Update(section =>
        {
            var console = section["Console"] as JsonObject ?? new JsonObject();
            section["Console"] = console;
            console["Enabled"] = dto.Enabled;
            console["Port"] = dto.Port;
            console["Address"] = address;
            console["CertificateThumbprint"] = address.Length > 0 ? thumbprint : "";
            var p2plus = section["P2Plus"] as JsonObject ?? new JsonObject();
            section["P2Plus"] = p2plus;
            var signInNode = p2plus["SignIn"] as JsonObject ?? new JsonObject();
            p2plus["SignIn"] = signInNode;
            signInNode["TenantId"] = tenant;
            signInNode["ClientId"] = client;
            return true;
        });
        _log.LogInformation("Dashboard: {User} saved the web console ({State}, port {Port}, address {Address}, sign-in {SignIn}); it takes effect at the next start.",
            ForLog(call.User ?? "dashboard"), dto.Enabled ? "on" : "off", dto.Port, address.Length > 0 ? address : "127.0.0.1 only",
            signIn ? $"tenant {tenant}, app {client}" : "none");
        Respond(call, 200, new { ok = true, code = "consoleSaved", address, restart = true });
    }

    private static string NetworkMessage(string code, string host) => code switch
    {
        "consoleCertificate" => "Pick a certificate of this machine with a private key.",
        "consoleExpired" => "The certificate has expired.",
        "consoleName" => $"The certificate is not issued for {host}.",
        _ => $"\"{host}\" is not a name the console can be reached under.",
    };

    // ── where the invoices come from ────────────────────────────────────────

    private (JsonObject? Section, List<JsonObject> Databases) StoredDatabases()
    {
        JsonObject? section;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { section = null; }
        var databases = (section?["Connections"] as JsonArray)?.OfType<JsonObject>()
            .Where(c => string.Equals((string?)c["Kind"], ConnectionKinds.SqlServer, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        return (section, databases);
    }

    private object InvoicesSource()
    {
        var (section, databases) = StoredDatabases();
        var p2plus = section?["P2Plus"];
        return new
        {
            connection = (string?)p2plus?["Connection"] ?? "",
            referenceFolder = (string?)p2plus?["ReferenceFolder"] ?? "",
            connections = databases.Select(c => new
            {
                id = (string?)c["Id"] ?? "",
                server = (string?)c["Settings"]?["Server"] ?? "",
                database = (string?)c["Settings"]?["Database"] ?? "",
            }),
        };
    }

    private void SaveInvoicesSource(ApiCall call)
    {
        if (!TryRead(call, out InvoicesSourceDto dto)) return;
        string connection = (dto.Connection ?? "").Trim(), folder = (dto.ReferenceFolder ?? "").Trim();
        if (connection.Length > 0 && !StoredDatabases().Databases.Any(c => string.Equals((string?)c["Id"], connection, StringComparison.OrdinalIgnoreCase)))
        {
            Respond(call, 400, new { ok = false, code = "sourceConnection", field = "connection", message = "Pick one of the SQL Server connections under Connections." });
            return;
        }
        if (folder.Length > 0 && !Path.IsPathFullyQualified(folder))
        {
            Respond(call, 400, new { ok = false, code = "folderPath", field = "referenceFolder", message = "The folder is a full path, for example D:\\Invoices\\Printed." });
            return;
        }
        string before = (string?)StoredDatabases().Section?["P2Plus"]?["ReferenceFolder"] ?? "";
        _settings.Update(section =>
        {
            var p2plus = section["P2Plus"] as JsonObject ?? new JsonObject();
            section["P2Plus"] = p2plus;
            p2plus["Connection"] = connection;
            p2plus["ReferenceFolder"] = folder;
            return true;
        });
        _log.LogInformation("Dashboard: {User} set the invoice source to connection {Connection} and the printed PDFs to {Folder}.",
            ForLog(call.User ?? "dashboard"), ForLog(connection.Length > 0 ? connection : "none"), ForLog(folder.Length > 0 ? folder : "none"));
        Respond(call, 200, new { ok = true, restart = !string.Equals(before, folder, StringComparison.OrdinalIgnoreCase) });
    }

    // ── the dashboard's Entra sign-in and Users and roles ─────────────────

    private EditorSignIn? DashboardSignIn()
    {
        if (SignInSettings() is not { } s) return null;
        if (_dashboardSignIn is { } kept && kept.Tenant == s.Tenant && kept.Client == s.Client) return kept.SignIn;
        var made = SignInFactory(new SignInOptions { TenantId = s.Tenant, ClientId = s.Client });
        _dashboardSignIn = (s.Tenant, s.Client, made);
        return made;
    }

    /// <summary>Only this machine may receive the answer: http on localhost or 127.0.0.1, path /signin.</summary>
    internal static bool LoopbackRedirect(string? redirect)
        => Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && uri.AbsolutePath == "/signin" && uri.Query.Length == 0
            && (uri.Host == "localhost" || uri.Host == "127.0.0.1");

    private void StartSignIn(ApiCall call)
    {
        if (!TryRead(call, out SignInStartDto dto)) return;
        if (DashboardSignIn() is not { } signIn)
        {
            Respond(call, 409, new { ok = false, code = "signInMissing", message = "Set up Entra sign-in on the Web console page first." });
            return;
        }
        if (!LoopbackRedirect(dto.RedirectUri))
        {
            Respond(call, 400, new { ok = false, code = "signInRedirect", message = "The sign-in answer must come back to this machine." });
            return;
        }
        string url = signIn.Start(dto.RedirectUri!, "/", EditorSignIn.GraphScopes, out string state);
        Respond(call, 200, new { ok = true, url, state });
    }

    private async Task CompleteSignIn(ApiCall call)
    {
        if (!TryRead(call, out SignInCompleteDto dto)) return;
        if (DashboardSignIn() is not { } signIn || !LoopbackRedirect(dto.RedirectUri))
        {
            Respond(call, 400, new { ok = false, code = "signInMissing", message = "Sign in again." });
            return;
        }
        var (session, problem, _) = await signIn.Complete(dto.State, dto.Code, dto.Error, dto.ErrorDescription, dto.RedirectUri!, CancellationToken.None);
        if (session is null)
        {
            Respond(call, 200, new { ok = false, code = "signInFailed", message = problem ?? "The sign-in failed." });
            return;
        }
        _log.LogInformation("Dashboard: {User} signed in to Entra as {Entra} for Users and roles.", ForLog(call.User ?? "dashboard"), ForLog(session.User));
        Respond(call, 200, new { ok = true, session = session.Id, name = session.Name, user = session.User });
    }

    private async Task Users(ApiCall call)
    {
        if (SignInSettings() is not { } s)
        {
            switch (call.Method, call.Path)
            {
                case ("GET", "/dashboard/users"): Respond(call, 200, UsersApi.LocalList(canEdit: true, dashboardOnly: false)); return;
                case ("POST", "/dashboard/users/roles"):
                case ("DELETE", "/dashboard/users/roles"):
                    Answer(call, UsersApi.LocalRole(call.Method, call.Body, call.Query("account"), call.Query("role")));
                    return;
                default: Respond(call, 404, new { error = "not found" }); return;
            }
        }
        var signIn = DashboardSignIn()!;
        string sessionId = call.Query("session") ?? "";
        string? token = signIn.GraphToken(sessionId);
        if (token is null)
        {
            Respond(call, call.Method == "GET" && call.Path == "/dashboard/users" ? 200 : 401,
                new { mode = "entra", needsSignIn = true, roles = UsersAndRoles.Roles, companies = UsersApi.AssignableCompanies() });
            return;
        }
        var directory = DirectoryFor(token, s.Client);
        string by = signIn.Find(sessionId)?.User ?? call.User ?? "dashboard";
        try
        {
            switch (call.Method, call.Path)
            {
                case ("GET", "/dashboard/users"):
                    Respond(call, 200, await UsersApi.EntraList(directory, s.Tenant, canEdit: true, _directoryRefused.ContainsKey(sessionId), CancellationToken.None));
                    return;
                case ("GET", "/dashboard/users/search"):
                    Respond(call, 200, await UsersAndRoles.EntraSearch(directory, call.Query("q") ?? "", CancellationToken.None));
                    return;
                case ("POST", "/dashboard/users/roles"):
                    Answer(call, await UsersApi.EntraAdd(directory, call.Body, by, CancellationToken.None));
                    return;
                default:
                    Answer(call, await UsersApi.EntraRemove(directory, call.Query("assignment") ?? "", by, CancellationToken.None));
                    return;
            }
        }
        catch (DirectoryRefusedException ex)
        {
            _directoryRefused[sessionId] = true;
            Respond(call, 403, new { ok = false, code = "directoryRefused", message = ex.Message });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            Respond(call, 502, new { ok = false, code = "directoryUnavailable", message = ex.Message });
        }
    }

    // ── Companies and Layout ───────────────────────────────────────────────

    /// <summary>The dashboard edits companies and letterheads as an Administrator; nothing else of the invoices is reachable here.</summary>
    private async Task ForwardInvoices(ApiCall call)
    {
        if (Invoices() is not { Licensed: true } api)
        {
            Respond(call, 404, new { error = "not found", code = "invoicesOff" });
            return;
        }
        call.User ??= "dashboard";
        call.Roles = [AppRoles.Administrator];
        call.Scope = CompanyScope.Everything;
        if (!await api.TryRoute(call, CancellationToken.None)) Respond(call, 404, new { error = "not found" });
    }
}