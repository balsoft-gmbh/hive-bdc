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
/// The P2Plus invoice editor on this machine (<c>HiveBDC --editor</c>): the web console's files and the editor API under
/// /api/, on 127.0.0.1 only. A request from any other address is refused, as the local status API does; there is no
/// sign-in because only the person at this machine can reach it.
/// </summary>
public sealed class EditorWebHost : BackgroundService
{
    public const int DefaultPort = 5090;

    private readonly EditorApi _api;
    private readonly ConsoleSite _console;
    private readonly ILogger _log;
    private readonly string _version;
    private readonly int _port;
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EditorWebHost(EditorApi api, ConsoleSite console, ILogger log, string version, int port = DefaultPort)
    {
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
            _log.LogInformation("P2Plus editor on http://127.0.0.1:{Port}/p2plus/ (console files: {State}).", port,
                _console.Available ? "present" : "missing, API only");
        }
        catch (Exception ex)
        {
            _started.TrySetException(ex);
            _log.LogCritical(ex, "The P2Plus editor could not start on 127.0.0.1:{Port}.", _port);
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
        if (!raw.Equals("/api", StringComparison.Ordinal) && !raw.StartsWith("/api/", StringComparison.Ordinal))
        {
            await ServeConsole(http, raw);
            return;
        }

        string apiPath = raw.Length <= 4 ? "/" : raw[4..];
        string body;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8))
            body = await reader.ReadToEndAsync(http.RequestAborted);
        var query = http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(http.Request.Method, apiPath, query, body) { User = Environment.UserName };
        if ((call.Method, call.Path) == ("GET", "/me"))
        {
            await Write(http, 200, new { name = Environment.UserName, roles = Array.Empty<string>(), canRetry = false, canChange = false, version = _version, mode = "editor" });
            return;
        }
        try
        {
            if (!await _api.TryRoute(call, ct))
            {
                await Write(http, 404, new { error = "The editor answers only under /api/p2plus/." });
                return;
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Editor {Method} {Path} failed.", call.Method, LocalStatusServer.ForLog(call.Path));
            await Write(http, 500, new { error = "internal error" });
            return;
        }
        if (call.Method != "GET")
            _log.LogInformation("Editor {Method} {Path} answered {Status}.", call.Method, LocalStatusServer.ForLog(call.Path), call.Status);
        http.Response.StatusCode = call.Status;
        if (call.ContentType is { } type)
        {
            http.Response.ContentType = type;
            string name = call.FileName ?? "document";
            http.Response.Headers["Content-Disposition"] =
                $"{(call.Inline ? "inline" : "attachment")}; filename=\"{name}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
            // The editor shows a PDF in a frame of its own page; nothing else may frame it. No sandbox: Chrome then
            // refuses to show the PDF at all.
            http.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'self'";
        }
        else http.Response.ContentType = "application/json";
        http.Response.ContentLength = call.Answer.Length;
        await http.Response.Body.WriteAsync(call.Answer, http.RequestAborted);
    }

    private async Task ServeConsole(HttpContext http, string raw)
    {
        bool head = HttpMethods.IsHead(http.Request.Method);
        if (!HttpMethods.IsGet(http.Request.Method) && !head)
        {
            await Write(http, 404, new { error = "Not found. The API answers under /api/." });
            return;
        }
        if (raw is "" or "/")
        {
            http.Response.StatusCode = 302;
            http.Response.Headers.Location = "/p2plus/";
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
