using System.Net;
using System.Text;
using System.Text.Json;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The web console on this machine, on 127.0.0.1 only: its files, the invoice API (/api/invoices/, /api/p2plus/) when the
/// invoices are there, and every other /api/ call to the instance API (<see cref="LocalStatusServer.Route"/>) when the
/// Windows service runs it. <c>HiveBDC --editor</c> runs it with the invoices only. A request from any other address is
/// refused. With HiveBDC:P2Plus:SignIn set, every page and call needs an Entra sign-in (<see cref="EditorSignIn"/>) and the
/// token's app roles decide; without it the invoices use the local Roles lists and the instance pages are read only (on a
/// terminal server every user shares 127.0.0.1).
/// </summary>
public sealed class ConsoleWebHost : BackgroundService
{
    public const int DefaultPort = 5090;

    private readonly EditorApi? _api;
    private readonly LocalStatusServer? _instance;
    private readonly IUserSettingsStore? _settings;
    private readonly ConsoleSite _console;
    private readonly ILogger _log;
    private readonly string _version;
    private readonly int _port;
    private readonly EditorSignIn? _signIn;
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConsoleWebHost(EditorApi? api, ConsoleSite console, ILogger log, string version, int port = DefaultPort, EditorSignIn? signIn = null,
        LocalStatusServer? instance = null, IUserSettingsStore? settings = null)
    {
        _instance = instance;
        _settings = settings;
        _signIn = signIn is { Enabled: true } ? signIn : null;
        _api = api;
        _console = console;
        _log = log;
        _version = version;
        _port = port;
    }

    /// <summary>The bound port once listening (tests ask for port 0).</summary>
    public Task<int> Started => _started.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WebApplication app;
        try
        {
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, _port);
                k.Limits.MaxRequestBodySize = 5 * 1024 * 1024;
            });
            app = builder.Build();
            app.Run(http => Serve(http, stoppingToken));
            await app.StartAsync(stoppingToken);
            int port = new Uri(app.Urls.First()).Port;
            _started.TrySetResult(port);
            _log.LogInformation("Web console on http://127.0.0.1:{Port}/ (instance pages: {Instance}, invoices: {Invoices}, console files: {State}).", port,
                _instance is null ? "no" : "yes", _api is null ? "no" : "yes", _console.Available ? "present" : "missing, API only");
        }
        catch (Exception ex)
        {
            _started.TrySetException(ex);
            _log.LogCritical(ex, "The web console could not start on 127.0.0.1:{Port}; the service goes on without it.", _port);
            return;
        }
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { /* shutting down */ }
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
    }

    internal async Task Serve(HttpContext http, CancellationToken ct)
    {
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "same-origin";
        http.Response.Headers["Cache-Control"] = "no-store";
        if (http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
        {
            await Write(http, 403, new { error = "loopback only" });
            return;
        }
        // Loopback alone lets a page that rebinds its own name to 127.0.0.1 in: the Host must name this machine and port,
        // and a write must not carry another site's Origin.
        if (!KnownHost(http.Request.Host, http.Connection.LocalPort))
        {
            await Write(http, 403, new { error = "unknown host" });
            return;
        }
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
            && http.Request.Headers.Origin is { Count: > 0 } origin
            && !string.Equals(origin.ToString(), "http://" + http.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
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
        if (!isApi)
        {
            await ServeConsole(http, raw);
            return;
        }

        string apiPath = raw.Length <= 4 ? "/" : raw[4..];
        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            bytes = buffer.ToArray();
        }
        string body = Encoding.UTF8.GetString(bytes);
        var query = http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(http.Request.Method, apiPath, query, body)
        {
            User = session?.User ?? Environment.UserName, Roles = session?.Roles, RawBody = bytes,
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
                    _log.LogWarning("Console: {User} has no role for {Method} {Path} (needs {Role}).", LocalStatusServer.ForLog(call.User ?? ""), call.Method,
                        LocalStatusServer.ForLog(call.Path), needed);
                    await Write(http, 403, session is null
                        ? new { error = "Changes here need an Entra sign-in or the Hive BDC dashboard.", code = "instanceSignIn", args = new Dictionary<string, string>() }
                        : new { error = $"This needs the role {needed}.", code = "instanceRole", args = new Dictionary<string, string> { ["role"] = needed } });
                    return;
                }
                await _instance.Route(call);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Console {Method} {Path} failed.", call.Method, LocalStatusServer.ForLog(call.Path));
            await Write(http, 500, new { error = "internal error" });
            return;
        }
        if (call.Method != "GET")
            _log.LogInformation("Console {Method} {Path} answered {Status}.", call.Method, LocalStatusServer.ForLog(call.Path), call.Status);
        http.Response.StatusCode = call.Status;
        foreach (var (name, value) in call.ResponseHeaders) http.Response.Headers[name] = value;
        if (call.ContentType is { } type)
        {
            http.Response.ContentType = type;
            string name = call.FileName ?? "document";
            http.Response.Headers["Content-Disposition"] =
                $"{(call.Inline ? "inline" : "attachment")}; filename=\"{name}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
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

    /// <summary>/signin: starts the Entra sign-in, or takes Entra's answer, sets the session cookie and goes back.</summary>
    private static async Task SignIn(HttpContext http, EditorSignIn signIn, CancellationToken ct)
    {
        string redirect = $"http://{http.Request.Host.Value}/signin";
        var q = http.Request.Query;
        var stateCookie = new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/signin", MaxAge = TimeSpan.FromMinutes(10), IsEssential = true };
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
            HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = EditorSignIn.Lifetime, IsEssential = true,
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

    internal static bool KnownHost(HostString host, int localPort)
    {
        if (!host.HasValue || host.Port != localPort) return false;
        string name = host.Host;
        return name.Equals("127.0.0.1", StringComparison.Ordinal)
            || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("[::1]", StringComparison.Ordinal);
    }

    private static async Task Write(HttpContext http, int status, object body)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }
}
