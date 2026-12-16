using System.Net;
using System.Text;
using System.Text.Json;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.BDC.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The one console of the Windows service (design 2026-12-06-one-console-with-invoices.md): the instance pages and the
/// invoices behind one host, the instance API read only without sign-in, the editor runner without instance pages.
/// </summary>
public sealed class ConsoleWebHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-console-" + Guid.NewGuid());

    public ConsoleWebHostTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "console", "invoices"));
        File.WriteAllText(Path.Combine(_dir, "console", "index.html"), "<!DOCTYPE html><title>Overview</title>");
        File.WriteAllText(Path.Combine(_dir, "console", "invoices", "index.html"), "<!DOCTYPE html><title>Invoices</title>");
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"), """{ "HiveBDC": { "PollSeconds": 30 } }""");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }

    internal static LocalStatusServer Instance(string dir) => new(new Monitor(new BDCOptions { PollSeconds = 30 }),
        new TableStateStore(new MemoryTableRows(), NullLogger.Instance), NullLogger<LocalStatusServer>.Instance, null, "9.9.9",
        Path.Combine(dir, "appsettings.json"), dir);

    private EditorApi Invoices(bool licensed = true)
        => new(new EditorSignInTests.NoSource(), new DraftStore(Path.Combine(_dir, "d.db")), () => licensed, new P2PlusOptions());

    private ConsoleWebHost Host(bool instance = true, bool invoices = true, bool licensed = true)
        => new(invoices ? Invoices(licensed) : null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0,
            null, instance ? Instance(_dir) : null, new SqliteUserSettingsStore(Path.Combine(_dir, "user-settings.db")));

    private static async Task<(int Status, string Body, string? Location)> Serve(ConsoleWebHost host, string path, string method = "GET",
        string body = "", string hostHeader = "127.0.0.1:5090", string? origin = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Host = HostString.FromUriComponent(hostHeader);
        if (origin is not null) http.Request.Headers.Origin = origin;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.LocalPort = 5090;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, new StreamReader(http.Response.Body).ReadToEnd(), http.Response.Headers.Location);
    }

    [Fact]
    public async Task TheServiceServesTheInstancePagesAndTheInvoicesBehindOneHost()
    {
        var host = Host();
        var status = await Serve(host, "/api/status");
        Assert.Equal(200, status.Status);
        Assert.Contains("\"version\"", status.Body);
        Assert.Equal(200, (await Serve(host, "/api/p2plus/status")).Status);
        var root = await Serve(host, "/");
        Assert.Equal(200, root.Status);
        Assert.Contains("Overview", root.Body);
        using var me = JsonDocument.Parse((await Serve(host, "/api/me")).Body);
        Assert.Equal("service", me.RootElement.GetProperty("mode").GetString());
        Assert.True(me.RootElement.GetProperty("features").GetProperty("instance").GetBoolean());
        Assert.True(me.RootElement.GetProperty("features").GetProperty("invoices").GetBoolean());
        Assert.False(me.RootElement.GetProperty("canChange").GetBoolean());
    }

    [Theory] // failure case 1
    [InlineData("POST", "/api/config")]
    [InlineData("POST", "/api/history/retry")]
    [InlineData("POST", "/api/license")]
    [InlineData("POST", "/api/setup/start")]
    public async Task WithoutSignInTheInstanceIsReadOnly(string method, string path)
    {
        string before = File.ReadAllText(Path.Combine(_dir, "appsettings.json"));
        var answer = await Serve(Host(), path, method, "{\"PollSeconds\":5}");
        Assert.Equal(403, answer.Status);
        Assert.Contains("instanceSignIn", answer.Body);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_dir, "appsettings.json")));
    }

    [Fact] // failure case 3
    public async Task WithoutTheLicenceFeatureTheInvoicesAreOff()
    {
        using var me = JsonDocument.Parse((await Serve(Host(licensed: false), "/api/me")).Body);
        Assert.False(me.RootElement.GetProperty("features").GetProperty("invoices").GetBoolean());
        using var none = JsonDocument.Parse((await Serve(Host(invoices: false), "/api/me")).Body);
        Assert.False(none.RootElement.GetProperty("features").GetProperty("invoices").GetBoolean());
        Assert.Equal(404, (await Serve(Host(invoices: false), "/api/invoices")).Status);
    }

    [Fact] // failure case 4
    public async Task TheEditorRunnerHasNoInstancePages()
    {
        var host = Host(instance: false);
        var status = await Serve(host, "/api/status");
        Assert.Equal(404, status.Status);
        Assert.Contains("/api/invoices/", status.Body);
        var root = await Serve(host, "/");
        Assert.Equal(302, root.Status);
        Assert.Equal("/invoices/", root.Location);
        using var me = JsonDocument.Parse((await Serve(host, "/api/me")).Body);
        Assert.Equal("editor", me.RootElement.GetProperty("mode").GetString());
        Assert.False(me.RootElement.GetProperty("features").GetProperty("instance").GetBoolean());
    }

    [Fact] // failure case 7
    public async Task TheHostAndOriginGuardCoverTheInstanceApi()
    {
        var host = Host();
        Assert.Equal(403, (await Serve(host, "/api/status", hostHeader: "evil.example:5090")).Status);
        var foreign = await Serve(host, "/api/config", "POST", "{}", origin: "http://evil.example");
        Assert.Equal(403, foreign.Status);
        Assert.Contains("foreign origin", foreign.Body);
    }

    [Fact] // user settings, case 3: without sign-in nothing is stored on the server
    public async Task WithoutSignInTheSettingsStayInTheBrowser()
    {
        var host = Host();
        using var me = JsonDocument.Parse((await Serve(host, "/api/me")).Body);
        Assert.False(me.RootElement.GetProperty("settingsStored").GetBoolean());
        Assert.Equal(JsonValueKind.Null, me.RootElement.GetProperty("settings").ValueKind);
        var put = await Serve(host, "/api/me/settings", "PUT", """{"language":"de"}""");
        Assert.Equal(403, put.Status);
        Assert.Contains("settingsSignIn", put.Body);
        Assert.Null(new SqliteUserSettingsStore(Path.Combine(_dir, "user-settings.db")).Get("entra:" + Environment.UserName.ToLowerInvariant()));
    }

    [Fact] // design 2026-12-16 p2plus-print-total-attachments, failure case 5
    public async Task OnlyTheAttachmentRouteTakesALargeBody()
    {
        using var host = new ConsoleWebHost(Invoices(), new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0);
        await host.StartAsync(CancellationToken.None);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{await host.Started}/") };
        async Task<(HttpStatusCode Status, string Body)> Post(string path, int size)
        {
            var bytes = new byte[size];
            "%PDF-1.7"u8.CopyTo(bytes);
            using var answer = await client.PostAsync(path, new ByteArrayContent(bytes));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }
        const string upload = "api/invoices/attachments?no=M-1&name=a.pdf";
        Assert.Equal(HttpStatusCode.OK, (await Post(upload, AttachmentStore.MaxBytes)).Status);
        var over = await Post(upload, AttachmentStore.MaxBytes + 1);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.Status);
        Assert.Contains("attachmentsTooLarge", over.Body);
        client.DefaultRequestHeaders.ExpectContinue = true; // the server refuses these before the body is sent
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("api/invoices/own/recalculate", 6 * 1024 * 1024)).Status);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(upload, 3 * AttachmentStore.MaxBytes)).Status);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact] // failure case 6
    public async Task APortInUseStopsOnlyTheConsole()
    {
        using var taken = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        int port = ((IPEndPoint)taken.LocalEndpoint).Port;
        using var host = new ConsoleWebHost(null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", port, null, Instance(_dir));
        await host.StartAsync(CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => host.Started);
        Assert.True(host.ExecuteTask is null || host.ExecuteTask.IsCompleted || !host.ExecuteTask.IsFaulted);
        await host.StopAsync(CancellationToken.None);
    }
}
