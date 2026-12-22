using System.Net;
using System.Text;
using System.Text.Json;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The web console on this machine, on 127.0.0.1 unless <see cref="ConsoleNetwork"/> opens it to the network over HTTPS: its files, the invoice API (/api/invoices/, /api/p2plus/) when the
/// invoices are there, and every other /api/ call to the instance API (<see cref="LocalStatusServer.Route"/>) when the
/// Windows service runs it. <c>HiveBDC --editor</c> runs it with the invoices only. Without the network mode a request
/// from any other address is refused. With HiveBDC:P2Plus:SignIn set, every page and call needs an Entra sign-in (<see cref="EditorSignIn"/>) and the
/// token's app roles decide; without it the invoices use the local Roles lists and the instance pages are read only (on a
/// terminal server every user shares 127.0.0.1).
/// </summary>
public sealed class ConsoleWebHost : BackgroundService
{
    /// <summary>What the dashboard proposes for a console that was never set up.</summary>
    public const int DefaultPort = 443;

    /// <summary>The port of a console that runs without a saved port or address, the default up to 1.18.1, and of the local editor.</summary>
    public const int PortWithoutSetting = 5090;

    /// <summary>The port the console listens on: the saved one, else the one of its address, so an update never moves a running console.</summary>
    public static int PortFor(int? port, string? address)
        => port ?? (Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.Port : PortWithoutSetting);

    private readonly EditorApi? _api;
    private readonly LocalStatusServer? _instance;
    private readonly IUserSettingsStore? _settings;
    private readonly ConsoleSite _console;
    private readonly ILogger _log;
    private readonly string _version;
    private readonly int _port;
    private volatile EditorSignIn? _signIn;
    private readonly ConsoleNetwork? _network;
    private readonly UsersAndRoles? _users;
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConsoleWebHost(EditorApi? api, ConsoleSite console, ILogger log, string version, int port = PortWithoutSetting, EditorSignIn? signIn = null,
        LocalStatusServer? instance = null, IUserSettingsStore? settings = null, ConsoleNetwork? network = null)
    {
        _network = signIn is { Enabled: true } ? network : null;
        _instance = instance;
        _users = instance is null ? null : new UsersAndRoles(instance, () => api, log);
        _settings = settings;
        _signIn = signIn is { Enabled: true } ? signIn : null;
        _api = api;
        _console = console;
        _log = log;
        _version = version;
        _port = port;
    }

    /// <summary>The settings limit people to companies, but the companies could not be used: then only an Administrator sees documents.</summary>
    public bool LimitsUnreadable { get; init; }

    /// <summary>
    /// On Windows the elevated dashboard sets the machine settings (design 2026-12-17-dashboard-sets-everything-on-prem.md): the
    /// sign-in, the console's address and certificate, and without sign-in the roles and companies of Windows accounts. The
    /// console shows them and refuses every change with code dashboardOnly.
    /// </summary>
    public bool MachineSettingsInDashboard { get; init; }

    /// <summary>Where the console's state at this start is reported (GET /status of the dashboard).</summary>
    public ConsoleState? State { get; init; }

    /// <summary>The network setting that was asked for but could not be used, so the console stayed on 127.0.0.1.</summary>
    public string? NetworkProblem { get; init; }

    /// <summary>Asks Entra whether a tenant exists (tests give an answer of their own).</summary>
    internal Func<string, CancellationToken, Task<TenantCheck>> TenantLookup { get; set; } = Hosting.TenantLookup.CheckAsync;

    /// <summary>Makes the sign-in for settings saved in the wizard.</summary>
    internal Func<SignInOptions, EditorSignIn> SignInFactory { get; set; } =
        options => new EditorSignIn(options, new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

    /// <summary>The bound port once listening (tests ask for port 0).</summary>
    public Task<int> Started => _started.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WebApplication app;
        State?.Starting();
        try
        {
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
            {
                if (_network is { } net) k.ListenAnyIP(_port, o => o.UseHttps(net.Certificate));
                else k.Listen(IPAddress.Loopback, _port);
                k.Limits.MaxRequestBodySize = 5 * 1024 * 1024;
            });
            app = builder.Build();
            app.Run(http => Serve(http, stoppingToken));
            await app.StartAsync(stoppingToken);
            int port = new Uri(app.Urls.First()).Port;
            State?.Listening(_network is { } listening ? $"{ConsoleNetwork.Origin(listening.Host, port)}/" : $"http://127.0.0.1:{port}/", NetworkProblem ?? "");
            _started.TrySetResult(port);
            _log.LogInformation("Web console on {Address} (instance pages: {Instance}, invoices: {Invoices}, console files: {State}).",
                _network is { } n ? $"{ConsoleNetwork.Origin(n.Host, port)}/ and {ConsoleNetwork.Origin("127.0.0.1", port)}/" : $"http://127.0.0.1:{port}/",
                _instance is null ? "no" : "yes", _api is null ? "no" : "yes", _console.Available ? "present" : _console.Problem.Length > 0 ? _console.Problem : "missing, API only");
        }
        catch (Exception ex)
        {
            State?.Failed(PortTaken(ex) ? $"Port {_port} is used by another program." : ex.Message);
            _started.TrySetException(ex);
            _log.LogCritical(ex, "The web console could not start on port {Port}; the service goes on without it.", _port);
            return;
        }
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { /* shutting down */ }
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
    }

    internal static bool PortTaken(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is Microsoft.AspNetCore.Connections.AddressInUseException
                or System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }) return true;
        return false;
    }

    internal async Task Serve(HttpContext http, CancellationToken ct)
    {
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "same-origin";
        http.Response.Headers["Cache-Control"] = "no-store";
        if (http.Connection.RemoteIpAddress is not { } remote || (_network is null && !IPAddress.IsLoopback(remote)))
        {
            await Write(http, 403, new { error = "loopback only" });
            return;
        }
        // Loopback alone lets a page that rebinds its own name to 127.0.0.1 in: the Host must name this machine and port,
        // and a write must not carry another site's Origin.
        if (!KnownHost(http.Request.Host, http.Request.IsHttps, http.Connection.LocalPort, _network?.Host))
        {
            // On the network a page asked under the IP or the short name goes to the one address sign-in knows; nothing is served.
            if (_network is { } net && (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)))
            {
                http.Response.StatusCode = 302;
                http.Response.Headers.Location = $"{ConsoleNetwork.Origin(net.Host, http.Connection.LocalPort)}{http.Request.Path}{http.Request.QueryString}";
                return;
            }
            await Write(http, 403, new { error = "unknown host" });
            return;
        }
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
            && http.Request.Headers.Origin is { Count: > 0 } origin
            && !string.Equals(origin.ToString(), RequestOrigin(http), StringComparison.OrdinalIgnoreCase))
        {
            await Write(http, 403, new { error = "foreign origin" });
            return;
        }
        string raw = http.Request.Path.Value ?? "";
        bool isApi = raw.Equals("/api", StringComparison.Ordinal) || raw.StartsWith("/api/", StringComparison.Ordinal);
        EditorSession? session = null;
        if (_signIn is { } signIn)
        {
            string? cookie = http.Request.Cookies[EditorSignIn.Cookie];
            if (raw == "/signin")
            {
                await SignIn(http, signIn, ct);
                return;
            }
            if (raw == "/signout")
            {
                // Only a POST ends the session: a GET (a link or a picture on another page) shows the button.
                if (!HttpMethods.IsPost(http.Request.Method))
                {
                    await SignOutPage(http);
                    return;
                }
                signIn.End(cookie);
                http.Response.Cookies.Delete(EditorSignIn.Cookie, new CookieOptions { Path = "/" });
                await Html(http, 200, "Signed out", "You are signed out of Hive BDC.", "/signin?return=%2Finvoices%2F", "Sign in again");
                return;
            }
            session = signIn.Find(cookie);
            if (session is null)
            {
                if (isApi) await Write(http, 401, new { error = "Sign in to Hive BDC first.", code = "signIn" });
                else if (Asset(raw)) await ServeConsole(http, raw);
                else
                {
                    http.Response.StatusCode = 302;
                    http.Response.Headers.Location = "/signin?return=" + Uri.EscapeDataString(raw + http.Request.QueryString.Value);
                }
                return;
            }
        }
        if (raw == "/signin/graph" && _signIn is { } graphSignIn && session is not null)
        {
            if (!ApiRoles.Allows(session.Roles, ApiRoles.Administrator))
            {
                await Html(http, 403, "Users and roles", "Only an Administrator sees users and roles.", "/", "Back");
                return;
            }
            string location = graphSignIn.Start(SignInAddress(http), http.Request.Query["return"].ToString(), EditorSignIn.GraphScopes, out string started);
            http.Response.Cookies.Append(EditorSignIn.StateCookie, started, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/signin", MaxAge = TimeSpan.FromMinutes(10), IsEssential = true, Secure = http.Request.IsHttps,
            });
            http.Response.StatusCode = 302;
            http.Response.Headers.Location = location;
            return;
        }
        if (!isApi)
        {
            await ServeConsole(http, raw);
            return;
        }

        string apiPath = raw.Length <= 4 ? "/" : raw[4..];
        bool upload = _api is not null && HttpMethods.IsPost(http.Request.Method) && apiPath.TrimEnd('/').Equals(EditorApi.AttachmentsPath, StringComparison.OrdinalIgnoreCase);
        // Read beyond the allowed size: a refusal before the body is read cuts the connection and the browser never sees the reason.
        if (upload && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 2L * AttachmentStore.MaxBytes;
        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            bytes = buffer.ToArray();
        }
        string body = upload ? "" : Encoding.UTF8.GetString(bytes);
        var query = http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(http.Request.Method, apiPath, query, body)
        {
            User = session?.User ?? Environment.UserName, Roles = session?.Roles, RawBody = bytes,
            Person = session is null ? CompanyAccess.ForWindowsAccount(Environment.UserName) : session.Key,
        };
        IReadOnlyCollection<string> roles = session?.Roles ?? [];
        if ((call.Method, call.Path) == ("GET", "/me"))
        {
            await Write(http, 200, new
            {
                name = session?.Name ?? Environment.UserName, user = call.User, roles,
                canRetry = _instance is not null && session is not null && ApiRoles.Allows(roles, ApiRoles.Operator),
                canChange = _instance is not null && session is not null && ApiRoles.Allows(roles, ApiRoles.Administrator),
                version = _version, mode = _instance is null ? "editor" : "service", signIn = session is not null ? "entra" : "local",
                features = new { instance = _instance is not null, invoices = _api is not null && _api.Licensed },
                // Without sign-in the console cannot tell who sits at the browser: the settings stay in the browser (case 3).
                settings = session is not null ? _settings?.Get(SettingsKey(session)) : null,
                settingsStored = session is not null && _settings is not null,
            });
            return;
        }
        if (call.Path == "/me/settings")
        {
            await SaveSettings(http, call, session);
            return;
        }
        if (_instance is not null && (call.Path is "/setup/sign-in" or "/setup/sign-in/check" or "/setup/certificates" or "/setup/console/check"))
        {
            await SignInSetup(http, call, session, ct);
            return;
        }
        if (_instance is not null && (call.Path == "/users" || call.Path.StartsWith("/users/", StringComparison.Ordinal)))
        {
            await Users(http, call, session, ct);
            return;
        }
        try
        {
            if (_api is not null && await _api.TryRoute(call, ct))
            {
                // answered by the invoice API
            }
            else if (_instance is null)
            {
                await Write(http, 404, new { error = "This console answers only under /api/invoices/ and /api/p2plus/." });
                return;
            }
            else
            {
                // Reading needs Viewer, a retry Operator, every other change Administrator; without sign-in only reading.
                string needed = ApiRoles.Needed(call);
                if (session is null ? needed != ApiRoles.Viewer : !ApiRoles.Allows(roles, needed))
                {
                    _log.LogWarning("Console: {User} has no role for {Method} {Path} (needs {Role}).", LocalStatusServer.ForLog(call.User ?? ""),
                        LocalStatusServer.ForLog(call.Method), LocalStatusServer.ForLog(call.Path), needed);
                    await Write(http, 403, session is null
                        ? new { error = "Changes here need an Entra sign-in or the Hive BDC dashboard.", code = "instanceSignIn", args = new Dictionary<string, string>() }
                        : new { error = $"This needs the role {needed}.", code = "instanceRole", args = new Dictionary<string, string> { ["role"] = needed } });
                    return;
                }
                call.Scope = _api is { } invoices ? invoices.DocumentsOf(call)
                    : LimitsUnreadable && !ApiRoles.Allows(roles, ApiRoles.Administrator) ? CompanyScope.Nothing : null;
                await _instance.Route(call);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Console {Method} {Path} failed.", LocalStatusServer.ForLog(call.Method), LocalStatusServer.ForLog(call.Path));
            await Write(http, 500, new { error = "internal error" });
            return;
        }
        if (call.Method != "GET")
            _log.LogInformation("Console {Method} {Path} answered {Status}.", LocalStatusServer.ForLog(call.Method), LocalStatusServer.ForLog(call.Path), call.Status);
        http.Response.StatusCode = call.Status;
        foreach (var (name, value) in call.ResponseHeaders) http.Response.Headers[name] = value;
        if (call.ContentType is { } type)
        {
            http.Response.ContentType = type;
            http.Response.Headers.ContentDisposition = Disposition(call.FileName ?? "document", call.Inline);
            // The editor shows a PDF in a frame of its own page; nothing else may frame it. No sandbox on the PDF: Chrome
            // then refuses to show it at all. Pictures get no script at all.
            http.Response.Headers["Content-Security-Policy"] = type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? "default-src 'none'; sandbox; frame-ancestors 'self'" : "frame-ancestors 'self'";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        }
        else http.Response.ContentType = "application/json";
        http.Response.ContentLength = call.Answer.Length;
        await http.Response.Body.WriteAsync(call.Answer, http.RequestAborted);
    }

    /// <summary>Makes the role directory for a Graph token and the app's client ID (tests give a fake).</summary>
    internal Func<string, string, IRoleDirectory> DirectoryFor { get; set; } = (token, clientId) => new GraphRoleDirectory(GraphHttp, token, clientId);

    private static readonly HttpClient GraphHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    internal static string Disposition(string fileName, bool inline)
    {
        var header = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        header.SetHttpFileName(fileName);
        return header.ToString();
    }

    /// <summary>
    /// The Users and roles page (<see cref="UsersAndRoles"/>): with Entra sign-in the app role assignments through Microsoft
    /// Graph with the signed-in Administrator's own token; without sign-in the lists of HiveBDC:P2Plus:Roles, which on Windows
    /// only the dashboard changes.
    /// </summary>
    private async Task Users(HttpContext http, ApiCall call, EditorSession? session, CancellationToken ct)
    {
        var users = _users!;
        if (_signIn is null)
        {
            if ((call.Method, call.Path) == ("GET", "/users"))
            {
                await Write(http, 200, users.LocalList(!MachineSettingsInDashboard, MachineSettingsInDashboard));
                return;
            }
            if (MachineSettingsInDashboard)
            {
                await DashboardOnly(http);
                return;
            }
            if ((call.Method, call.Path) == ("PUT", "/users/companies"))
                await Answer(http, users.SaveCompanies(call.Body, null, call.User ?? ""));
            else if (call.Path == "/users/roles" && call.Method is "POST" or "DELETE")
                await Answer(http, users.LocalRole(call.Method, call.Body, call.Query("account"), call.Query("role")));
            else await Write(http, 404, new { error = "Not found." });
            return;
        }
        if (session is null || !ApiRoles.Allows(session.Roles, ApiRoles.Administrator))
        {
            await Write(http, 403, new { error = "Only an Administrator sees users and roles.", code = "instanceRole", args = new Dictionary<string, string> { ["role"] = ApiRoles.Administrator } });
            return;
        }
        if ((call.Method, call.Path) == ("PUT", "/users/companies"))
        {
            await Answer(http, users.SaveCompanies(call.Body, _signIn.TenantId, session.User));
            return;
        }
        if (call.Path == "/users/roles")
        {
            await Write(http, 403, UsersAndRoles.RolesInEntra());
            return;
        }
        string? token = _signIn.GraphToken(session.Id);
        if (token is null)
        {
            await Write(http, 200, new { mode = "entra", needsConsent = true, consentUrl = "/signin/graph?return=" + Uri.EscapeDataString("/users/"), roles = UsersAndRoles.Roles });
            return;
        }
        var directory = DirectoryFor(token, _signIn.ClientId);
        try
        {
            switch (call.Method, call.Path)
            {
                case ("GET", "/users"):
                    await Write(http, 200, await users.EntraList(directory, _signIn.TenantId, ct));
                    return;
                case ("GET", "/users/search"):
                    await Write(http, 200, await UsersAndRoles.EntraSearch(directory, call.Query("q") ?? "", ct));
                    return;
                default:
                    await Write(http, 404, new { error = "Not found." });
                    return;
            }
        }
        catch (DirectoryRefusedException ex)
        {
            await Write(http, 403, new { ok = false, code = "directoryRefused", error = ex.Message });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            await Write(http, 502, new { ok = false, code = "directoryUnavailable", error = ex.Message });
        }
    }

    private static Task Answer(HttpContext http, (int Status, object Body) answer) => Write(http, answer.Status, answer.Body);

    private sealed class SignInDto
    {
        public string? TenantId { get; set; }
        public string? ClientId { get; set; }
        public string? Address { get; set; }
        public string? CertificateThumbprint { get; set; }
    }

    /// <summary>The certificates of this machine the console can serve HTTPS with (tests give their own).</summary>
    internal Func<IReadOnlyList<CertificateInfo>> Certificates { get; set; } = ConsoleCertificates.FromMachine;

    /// <summary>
    /// The wizard's sign-in step (design 2026-12-08-onboarding-wizard.md): without sign-in the first one may be saved
    /// from this machine, as the editor's local mode already allows its writes; once on, only a signed-in Administrator
    /// changes it. A saved sign-in takes effect at once.
    /// </summary>
    private async Task SignInSetup(HttpContext http, ApiCall call, EditorSession? session, CancellationToken ct)
    {
        bool canEdit = !MachineSettingsInDashboard && (_signIn is null || (session is not null && ApiRoles.Allows(session.Roles, ApiRoles.Administrator)));
        if (call.Method == "GET" && call.Path == "/setup/sign-in")
        {
            var (tenantId, clientId) = _instance!.ReadSignIn();
            var (address, thumbprint) = _instance.ReadConsoleNetwork();
            await Write(http, 200, new
            {
                tenantId, clientId, active = _signIn is not null, canEdit, dashboardOnly = MachineSettingsInDashboard, address, certificateThumbprint = thumbprint,
                redirectUris = address.Length > 0 ? new[] { (Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : address) + "/signin" } : new[] { "http://127.0.0.1/signin", "http://localhost/signin" },
                roles = AppRoles.ForIt.Select(r => new { value = r.Value, displayName = r.DisplayName, description = r.Description }),
            });
            return;
        }
        if (MachineSettingsInDashboard)
        {
            await DashboardOnly(http);
            return;
        }
        if (!canEdit)
        {
            await Write(http, 403, new { ok = false, error = "Only an Administrator changes the sign-in.", code = "instanceRole", args = new Dictionary<string, string> { ["role"] = ApiRoles.Administrator } });
            return;
        }
        if (call.Method == "GET" && call.Path == "/setup/certificates")
        {
            await Write(http, 200, Certificates().Select(c => new { thumbprint = c.Thumbprint, subject = c.Subject, dnsNames = c.DnsNames, expires = c.Expires }));
            return;
        }
        SignInDto dto;
        try { dto = JsonSerializer.Deserialize<SignInDto>(call.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
        catch (JsonException) { dto = new(); }
        string tenant = dto.TenantId?.Trim() ?? "";
        string client = dto.ClientId?.Trim() ?? "";
        bool networked = !string.IsNullOrWhiteSpace(dto.Address);
        var network = ConsoleCertificates.Check(dto.Address, dto.CertificateThumbprint, networked ? Certificates() : [], DateTimeOffset.UtcNow);
        if (call.Method == "POST" && call.Path == "/setup/console/check")
        {
            await Write(http, 200, new { ok = network.Ok, code = network.Code });
            return;
        }
        if (!Guid.TryParse(tenant, out _))
        {
            await Write(http, 400, new { ok = false, code = "signInTenantFormat" });
            return;
        }
        if (call.Method == "POST" && call.Path == "/setup/sign-in/check")
        {
            var check = await TenantLookup(tenant, ct);
            await Write(http, 200, new { ok = check.Ok, code = check.Code });
            return;
        }
        if (call.Method != "PUT" || call.Path != "/setup/sign-in")
        {
            await Write(http, 405, new { ok = false, code = "method" });
            return;
        }
        if (!Guid.TryParse(client, out _))
        {
            await Write(http, 400, new { ok = false, code = "signInClientFormat" });
            return;
        }
        var found = await TenantLookup(tenant, ct);
        if (!found.Ok)
        {
            await Write(http, 400, new { ok = false, code = found.Code });
            return;
        }
        if (networked && !network.Ok)
        {
            await Write(http, 400, new { ok = false, code = network.Code });
            return;
        }
        _instance!.SaveSignIn(tenant, client, session?.User ?? call.User ?? "");
        if (networked) _instance.SaveConsoleNetwork(network.Address, dto.CertificateThumbprint!.Trim(), session?.User ?? call.User ?? "");
        _signIn = SignInFactory(new SignInOptions { TenantId = tenant, ClientId = client });
        await Write(http, 200, new { ok = true, code = "signInSaved", active = true });
    }

    private static string SettingsKey(EditorSession session) => session.Key.Length > 0 ? session.Key : "entra:" + session.User.ToLowerInvariant();

    /// <summary>PUT /api/me/settings: the signed-in user's own settings, whatever their role (cases 1 to 3).</summary>
    private async Task SaveSettings(HttpContext http, ApiCall call, EditorSession? session)
    {
        if (call.Method != "PUT")
        {
            await Write(http, 405, new { error = "Settings are saved with PUT." });
            return;
        }
        if (session is null || _settings is null)
        {
            await Write(http, 403, new { error = "Without a sign-in the settings stay in this browser.", code = "settingsSignIn", args = new Dictionary<string, string>() });
            return;
        }
        var (settings, code, args) = UserSettings.Parse(call.Body);
        if (settings is null)
        {
            await Write(http, 400, new { error = $"This setting is not allowed: {string.Join(", ", args!.Values)}.", code, args });
            return;
        }
        _settings.Put(SettingsKey(session), settings);
        _log.LogInformation("Console: {User} saved their settings.", LocalStatusServer.ForLog(session.User));
        await Write(http, 200, settings);
    }

    private async Task ServeConsole(HttpContext http, string raw)
    {
        bool head = HttpMethods.IsHead(http.Request.Method);
        if (!HttpMethods.IsGet(http.Request.Method) && !head)
        {
            await Write(http, 404, new { error = "Not found. The API answers under /api/." });
            return;
        }
        if (raw is "" or "/" && _instance is null)
        {
            http.Response.StatusCode = 302;
            http.Response.Headers.Location = "/invoices/";
            return;
        }
        if (!_console.Available)
        {
            await Write(http, 404, new { error = "This build carries no web console; start it with --console <web/out>." });
            return;
        }
        int status = 200;
        if (!_console.TryResolve(raw, out var name))
        {
            status = 404;
            if (!_console.TryResolve("/404.html", out name))
            {
                await Write(http, 404, new { error = "Not found." });
                return;
            }
        }
        byte[] content = _console.Content(name);
        http.Response.StatusCode = status;
        http.Response.ContentType = ConsoleSite.ContentType(name);
        http.Response.Headers["Content-Security-Policy"] = _console.PolicyFor(name);
        http.Response.Headers["Cache-Control"] = ConsoleSite.CacheControlFor(name);
        http.Response.ContentLength = content.Length;
        if (!head) await http.Response.Body.WriteAsync(content, http.RequestAborted);
    }

    /// <summary>Files the sign-in page itself needs; they hold no data.</summary>
    private static bool Asset(string path)
        => path.StartsWith("/_next/", StringComparison.Ordinal) || path is "/favicon.ico" || path.EndsWith(".svg", StringComparison.Ordinal)
            || path.EndsWith(".woff2", StringComparison.Ordinal);

    /// <summary>The address Entra sends the browser back to: this console's own scheme and host.</summary>
    private static string SignInAddress(HttpContext http) => RequestOrigin(http) + "/signin";

    /// <summary>Scheme, name and port of a request whose host is known, without the scheme's default port, as browsers send Origin.</summary>
    private static string RequestOrigin(HttpContext http)
        => new Uri($"{(http.Request.IsHttps ? "https" : "http")}://{http.Request.Host.Value}").GetLeftPart(UriPartial.Authority);

    /// <summary>/signin: starts the Entra sign-in, or takes Entra's answer, sets the session cookie and goes back.</summary>
    private static async Task SignIn(HttpContext http, EditorSignIn signIn, CancellationToken ct)
    {
        string redirect = SignInAddress(http);
        var q = http.Request.Query;
        var stateCookie = new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/signin", MaxAge = TimeSpan.FromMinutes(10), IsEssential = true, Secure = http.Request.IsHttps,
        };
        if (!q.ContainsKey("state"))
        {
            string location = signIn.Start(redirect, q["return"].ToString(), out string started);
            http.Response.Cookies.Append(EditorSignIn.StateCookie, started, stateCookie);
            http.Response.StatusCode = 302;
            http.Response.Headers.Location = location;
            return;
        }
        string answered = q["state"].ToString();
        if (http.Request.Cookies[EditorSignIn.StateCookie] is not { Length: > 0 } kept || !string.Equals(kept, answered, StringComparison.Ordinal))
        {
            await Html(http, 401, "Sign-in failed", "The sign-in answer does not belong to a sign-in this browser started. Sign in again.", "/signin?return=%2Finvoices%2F", "Try again");
            return;
        }
        http.Response.Cookies.Delete(EditorSignIn.StateCookie, new CookieOptions { Path = "/signin" });
        var (session, problem, returnTo) = await signIn.Complete(answered, Opt(q["code"]), Opt(q["error"]), Opt(q["error_description"]), redirect, ct);
        if (session is null)
        {
            await Html(http, 401, "Sign-in failed", problem ?? "", "/signin?return=" + Uri.EscapeDataString(returnTo), "Try again");
            return;
        }
        // Lax, not Strict: the browser comes back from Entra, another site, and Strict would drop the cookie on the way
        // back. Writes stay guarded by the Origin check above.
        http.Response.Cookies.Append(EditorSignIn.Cookie, session.Id, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = EditorSignIn.Lifetime, IsEssential = true, Secure = http.Request.IsHttps,
        });
        http.Response.StatusCode = 302;
        http.Response.Headers.Location = returnTo;

        static string? Opt(Microsoft.Extensions.Primitives.StringValues v) => v.Count == 0 ? null : v.ToString();
    }

    private static async Task SignOutPage(HttpContext http)
    {
        const string page = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Sign out</title></head>"
            + "<body style=\"font-family:sans-serif;margin:3rem\"><h1>Sign out of Hive BDC?</h1>"
            + "<form method=\"post\" action=\"/signout\"><button type=\"submit\">Sign out</button></form>"
            + "<p><a href=\"/invoices/\">Back to Hive BDC</a></p></body></html>";
        byte[] bytes = Encoding.UTF8.GetBytes(page);
        http.Response.StatusCode = 200;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }

    private static async Task Html(HttpContext http, int status, string title, string text, string link, string linkText)
    {
        string page = $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{WebUtility.HtmlEncode(title)}</title></head>"
            + $"<body style=\"font-family:sans-serif;margin:3rem\"><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p>"
            + $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(linkText)}</a></p></body></html>";
        byte[] bytes = Encoding.UTF8.GetBytes(page);
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }

    internal static bool KnownHost(HostString host, bool https, int localPort, string? networkHost = null)
    {
        if (!host.HasValue || (host.Port ?? (https ? 443 : 80)) != localPort) return false;
        string name = host.Host;
        return (networkHost is not null && name.Equals(networkHost, StringComparison.OrdinalIgnoreCase))
            || name.Equals("127.0.0.1", StringComparison.Ordinal)
            || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("[::1]", StringComparison.Ordinal);
    }

    private static Task DashboardOnly(HttpContext http)
        => Write(http, 403, new { ok = false, code = "dashboardOnly", error = "Change this in the Hive BDC dashboard on the server.", args = new Dictionary<string, string>() });

    private static async Task Write(HttpContext http, int status, object body)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }
}