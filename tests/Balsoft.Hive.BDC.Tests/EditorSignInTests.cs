using System.Net;
using System.Text;
using System.Text.Json;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Entra sign-in of the invoice editor (design 2026-12-06 p2plus-new-invoices, roles from Entra ID): the code flow
/// against a fake token endpoint, the id_token checks E1, sessions E3 and E6, and the way back (no open redirect).
/// </summary>
public sealed class EditorSignInTests : IDisposable
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string Client = "66666666-7777-8888-9999-000000000000";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-signin-" + Guid.NewGuid());
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
    private readonly FakeEntra _entra = new();
    private readonly SignInOptions _options = new() { TenantId = Tenant, ClientId = Client };

    public EditorSignInTests() => Directory.CreateDirectory(Path.Combine(_dir, "console", "invoices"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private Dictionary<string, object> Claims(string nonce) => new()
    {
        ["iss"] = $"https://login.microsoftonline.com/{Tenant}/v2.0",
        ["aud"] = Client,
        ["tid"] = Tenant,
        ["nonce"] = nonce,
        ["exp"] = _clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),
        ["preferred_username"] = "eva@example.test",
        ["name"] = "Eva Muster",
        ["roles"] = new[] { EditorRoles.Read, EditorRoles.Issue },
    };

    private static string Jwt(Dictionary<string, object> claims)
    {
        static string Part(object o) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(o)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Part(new { alg = "RS256", typ = "JWT" })}.{Part(claims)}.c2ln";
    }

    private EditorSignIn SignIn() => new(_options, new HttpClient(_entra), _clock);

    [Theory]
    [InlineData("iss", "https://login.microsoftonline.com/other/v2.0", "issuer")]
    [InlineData("aud", "someone-else", "another app")]
    [InlineData("tid", "other", "another tenant")]
    [InlineData("nonce", "replayed", "does not belong")]
    public void AnIdTokenForAnotherAppTenantOrSignInIsRefused(string claim, string value, string reason) // E1
    {
        var claims = Claims("n1");
        claims[claim] = value;
        var (session, problem) = SignIn().Check(Jwt(claims), "n1");
        Assert.Null(session);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void AnExpiredIdTokenIsRefusedAndAGoodOneGivesTheRoles() // E1
    {
        var claims = Claims("n1");
        claims["exp"] = _clock.GetUtcNow().AddMinutes(-10).ToUnixTimeSeconds();
        Assert.Contains("expired", SignIn().Check(Jwt(claims), "n1").Problem);
        var (session, _) = SignIn().Check(Jwt(Claims("n1")), "n1");
        Assert.Equal("eva@example.test", session!.User);
        Assert.Equal("Eva Muster", session.Name);
        Assert.Equal([EditorRoles.Read, EditorRoles.Issue], session.Roles);
    }

    [Theory]
    [InlineData("/invoices/own/?id=NEW-1", "/invoices/own/?id=NEW-1")]
    [InlineData("//evil.example/x", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData("/\n/evil.example", "/")]
    [InlineData("/%09/x", "/%09/x")]
    public void TheWayBackStaysOnTheEditor(string asked, string used) => Assert.Equal(used, EditorSignIn.SafeReturn(asked));

    private ConsoleWebHost Host(EditorSignIn signIn, bool instance = false)
    {
        var settings = new SqliteUserSettingsStore(Path.Combine(_dir, "user-settings.db"));
        File.WriteAllText(Path.Combine(_dir, "console", "invoices", "index.html"), "<!DOCTYPE html><title>Invoices</title>");
        var api = new EditorApi(new NoSource(), new DraftStore(Path.Combine(_dir, "d.db")), () => true, new P2PlusOptions());
        return new ConsoleWebHost(api, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, signIn,
            instance ? ConsoleWebHostTests.Instance(_dir) : null, settings);
    }

    private static async Task<(int Status, string Body, string? Location, string? SetCookie)> Serve(ConsoleWebHost host, string pathAndQuery, string? cookie = null,
        string method = "GET", string body = "", string? stateCookie = null)
    {
        var http = new DefaultHttpContext();
        int q = pathAndQuery.IndexOf('?');
        http.Request.Method = method;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Request.Path = q < 0 ? pathAndQuery : pathAndQuery[..q];
        if (q >= 0) http.Request.QueryString = new QueryString(pathAndQuery[q..]);
        http.Request.Host = HostString.FromUriComponent("127.0.0.1:5090");
        var cookies = new List<string>();
        if (cookie is not null) cookies.Add($"{EditorSignIn.Cookie}={cookie}");
        if (stateCookie is not null) cookies.Add($"{EditorSignIn.StateCookie}={stateCookie}");
        if (cookies.Count > 0) http.Request.Headers.Cookie = string.Join("; ", cookies);
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.LocalPort = 5090;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, new StreamReader(http.Response.Body).ReadToEnd(), http.Response.Headers.Location, http.Response.Headers.SetCookie.ToString());
    }

    private static string SessionOf(string setCookie)
        => setCookie.Split(',').Select(c => c.Trim()).First(c => c.StartsWith(EditorSignIn.Cookie + "=", StringComparison.Ordinal)).Split(';')[0].Split('=', 2)[1];

    private static string Param(string url, string name)
        => Uri.UnescapeDataString(new Uri(url).Query.TrimStart('?').Split('&').First(p => p.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..]);

    [Fact]
    public async Task WithoutASessionPagesGoToSignInAndTheApiAnswers401() // E3, E6
    {
        var host = Host(SignIn());
        var page = await Serve(host, "/invoices/?q=x");
        Assert.Equal(302, page.Status);
        Assert.Equal("/signin?return=%2Finvoices%2F%3Fq%3Dx", page.Location);
        var api = await Serve(host, "/api/invoices?q=");
        Assert.Equal(401, api.Status);
        Assert.Contains("signIn", api.Body);
        Assert.Equal(401, (await Serve(host, "/api/invoices", cookie: "forged")).Status);
    }

    [Fact]
    public async Task TheCodeFlowSignsInKeepsTheRolesAndEndsAfterEightHours() // E3
    {
        var signIn = SignIn();
        var host = Host(signIn);
        var start = await Serve(host, "/signin?return=%2Finvoices%2F");
        Assert.Equal(302, start.Status);
        Assert.StartsWith($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize?client_id={Client}", start.Location);
        Assert.Equal("S256", Param(start.Location!, "code_challenge_method"));
        Assert.Equal("http://127.0.0.1:5090/signin", Param(start.Location!, "redirect_uri"));
        _entra.IdToken = Jwt(Claims(Param(start.Location!, "nonce")));

        var back = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&code=abc", stateCookie: Param(start.Location!, "state"));
        Assert.Equal(302, back.Status);
        Assert.Equal("/invoices/", back.Location);
        Assert.Contains("httponly", back.SetCookie!.ToLowerInvariant());
        Assert.Contains("samesite=lax", back.SetCookie!.ToLowerInvariant());
        Assert.Contains("code_verifier=", _entra.Sent);
        string session = SessionOf(back.SetCookie!);

        var me = await Serve(host, "/api/invoices/me", session);
        Assert.Equal(200, me.Status);
        using (var doc = JsonDocument.Parse(me.Body))
        {
            Assert.Equal("eva@example.test", doc.RootElement.GetProperty("user").GetString());
            Assert.True(doc.RootElement.GetProperty("signedIn").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("issue").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("write").GetBoolean());
        }
        var page = await Serve(host, "/invoices/", session);
        Assert.NotEqual(302, page.Status);
        Assert.NotEqual(401, page.Status);

        var replay = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&code=abc", stateCookie: Param(start.Location!, "state"));
        Assert.Equal(401, replay.Status);

        _clock.Now = _clock.Now.AddHours(9);
        Assert.Equal(401, (await Serve(host, "/api/invoices/me", session)).Status);
    }

    [Fact] // design 2026-12-08 review fixes, case 4
    public async Task ASignInAnswerCountsOnlyInTheBrowserThatStartedIt()
    {
        var host = Host(SignIn());
        var start = await Serve(host, "/signin?return=%2Finvoices%2F");
        string state = Param(start.Location!, "state");
        string set = start.SetCookie!.ToLowerInvariant();
        Assert.Contains($"{EditorSignIn.StateCookie}={state}".ToLowerInvariant(), set);
        Assert.Contains("httponly", set);
        Assert.Contains("path=/signin", set);
        _entra.IdToken = Jwt(Claims(Param(start.Location!, "nonce")));
        Assert.Equal(401, (await Serve(host, $"/signin?state={state}&code=abc")).Status);
        Assert.Equal(401, (await Serve(host, $"/signin?state={state}&code=abc", stateCookie: "other")).Status);
    }

    [Fact]
    public async Task ACancelledSignInOrAnUnreachableEntraSaysWhy() // E2
    {
        var host = Host(SignIn());
        var start = await Serve(host, "/signin");
        var cancelled = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&error=access_denied&error_description=cancelled", stateCookie: Param(start.Location!, "state"));
        Assert.Equal(401, cancelled.Status);
        Assert.Contains("access_denied", cancelled.Body);

        _entra.Fail = true;
        var start2 = await Serve(host, "/signin");
        var down = await Serve(host, $"/signin?state={Param(start2.Location!, "state")}&code=abc", stateCookie: Param(start2.Location!, "state"));
        Assert.Equal(401, down.Status);
        Assert.Contains("not reachable", down.Body);
    }

    // design 2026-12-06-one-console-with-invoices.md, failure case 2: the instance pages follow the app roles of the token.
    [Theory]
    [InlineData("Viewer", 200, 403, 403)]
    [InlineData("Operator", 200, 200, 403)]
    [InlineData("Administrator", 200, 200, 200)]
    [InlineData(EditorRoles.Read, 403, 403, 403)]
    public async Task SignedInTheInstancePagesFollowTheAppRoles(string role, int read, int retry, int change)
    {
        var host = Host(SignIn(), instance: true);
        var start = await Serve(host, "/signin");
        var claims = Claims(Param(start.Location!, "nonce"));
        claims["roles"] = new[] { role };
        _entra.IdToken = Jwt(claims);
        var back = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&code=abc", stateCookie: Param(start.Location!, "state"));
        string session = SessionOf(back.SetCookie!);

        Assert.Equal(read, (await Serve(host, "/api/status", session)).Status);
        int retried = (await Serve(host, "/api/history/retry", session, "POST", "{}")).Status;
        Assert.Equal(retry == 403, retried == 403);
        int changed = (await Serve(host, "/api/setup/pause", session, "POST", "{}")).Status;
        Assert.Equal(change == 403, changed == 403);
        using var me = JsonDocument.Parse((await Serve(host, "/api/me", session)).Body);
        Assert.Equal(change == 200, me.RootElement.GetProperty("canChange").GetBoolean());
        Assert.Equal(retry == 200, me.RootElement.GetProperty("canRetry").GetBoolean());
    }

    private async Task<string> SignedIn(ConsoleWebHost host, string oid, params string[] roles)
    {
        var start = await Serve(host, "/signin");
        var claims = Claims(Param(start.Location!, "nonce"));
        claims["roles"] = roles;
        claims["oid"] = oid;
        _entra.IdToken = Jwt(claims);
        var back = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&code=abc", stateCookie: Param(start.Location!, "state"));
        return SessionOf(back.SetCookie!);
    }

    // Entra puts the roles of a person and of the groups they are in into one claim; nothing here asks where a role comes from.
    [Fact]
    public async Task RolesFromSeveralGroupsAddUpAndWithoutAnyThePersonSeesNothing()
    {
        var host = Host(SignIn(), instance: true);
        string both = await SignedIn(host, "oid-both", AppRoles.Viewer, AppRoles.Administrator);
        string none = await SignedIn(host, "oid-none");
        Assert.NotEqual(403, (await Serve(host, "/api/setup/pause", both, "POST", "{}")).Status);
        Assert.Equal(403, (await Serve(host, "/api/status", none)).Status);
    }

    // design 2026-12-06-user-settings.md, cases 1 and 2: every signed-in user saves their own settings, a Viewer too.
    [Fact]
    public async Task ASignedInUserSavesTheirOwnSettingsAndNobodyElseSeesThem()
    {
        var host = Host(SignIn(), instance: true);
        string anna = await SignedIn(host, "oid-anna", "Viewer");
        var saved = await Serve(host, "/api/me/settings", anna, "PUT", """{"language":"de","timeZone":"America/New_York","format":"iso","theme":"dark","startPage":"/invoices/"}""");
        Assert.Equal(200, saved.Status);
        var bad = await Serve(host, "/api/me/settings", anna, "PUT", """{"timeZone":"Mars/Olympus"}""");
        Assert.Equal(400, bad.Status);
        Assert.Contains("settingsTimeZone", bad.Body);
        using (var me = JsonDocument.Parse((await Serve(host, "/api/me", anna)).Body))
        {
            Assert.True(me.RootElement.GetProperty("settingsStored").GetBoolean());
            Assert.Equal("America/New_York", me.RootElement.GetProperty("settings").GetProperty("timeZone").GetString());
        }
        string ben = await SignedIn(host, "oid-ben", "Viewer");
        using (var me = JsonDocument.Parse((await Serve(host, "/api/me", ben)).Body))
            Assert.Equal(JsonValueKind.Null, me.RootElement.GetProperty("settings").ValueKind);
        string annaAgain = await SignedIn(host, "oid-anna", "Viewer");
        using (var me = JsonDocument.Parse((await Serve(host, "/api/me", annaAgain)).Body))
            Assert.Equal("iso", me.RootElement.GetProperty("settings").GetProperty("format").GetString());
    }

    [Fact]
    public async Task SignOutEndsTheSession()
    {
        var signIn = SignIn();
        var host = Host(signIn);
        var start = await Serve(host, "/signin");
        _entra.IdToken = Jwt(Claims(Param(start.Location!, "nonce")));
        var back = await Serve(host, $"/signin?state={Param(start.Location!, "state")}&code=abc", stateCookie: Param(start.Location!, "state"));
        string session = SessionOf(back.SetCookie!);
        var page = await Serve(host, "/signout", session);
        Assert.Equal(200, page.Status);
        Assert.Contains("method=\"post\"", page.Body);
        Assert.Equal(200, (await Serve(host, "/api/invoices/me", session)).Status);
        Assert.Equal(200, (await Serve(host, "/signout", session, method: "POST")).Status);
        Assert.Equal(401, (await Serve(host, "/api/invoices/me", session)).Status);
    }

    [Fact]
    public async Task ConsentForTheDirectoryAsksForTheGraphScopesAndKeepsTheTokenOnlyWithThatSession()
    {
        var signIn = SignIn();
        string url = signIn.Start("http://127.0.0.1:5090/signin", "/users/", EditorSignIn.GraphScopes, out string state);
        Assert.Contains("Application.Read.All", Param(url, "scope"));
        _entra.IdToken = Jwt(Claims(Param(url, "nonce")));
        _entra.AccessToken = "graph-token";
        var (session, problem, _) = await signIn.Complete(state, "code", null, null, "http://127.0.0.1:5090/signin", CancellationToken.None);
        Assert.Null(problem);
        Assert.Contains("Application.Read.All", Uri.UnescapeDataString(_entra.Sent));
        Assert.Equal("graph-token", signIn.GraphToken(session!.Id));
        _clock.Now = _clock.Now.AddMinutes(59.5);
        Assert.Null(signIn.GraphToken(session.Id));

        string plain = signIn.Start("http://127.0.0.1:5090/signin", "/", out string state2);
        Assert.Equal("openid profile", Param(plain, "scope"));
        _entra.IdToken = Jwt(Claims(Param(plain, "nonce")));
        var (other, _, _) = await signIn.Complete(state2, "code", null, null, "http://127.0.0.1:5090/signin", CancellationToken.None);
        Assert.Null(signIn.GraphToken(other!.Id));
    }

    private sealed class FakeEntra : HttpMessageHandler
    {
        public string IdToken { get; set; } = "";
        public string? AccessToken { get; set; }
        public bool Fail { get; set; }
        public string Sent { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Fail) throw new HttpRequestException("connection refused");
            Sent = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(AccessToken is null
                    ? JsonSerializer.Serialize(new { id_token = IdToken, token_type = "Bearer" })
                    : JsonSerializer.Serialize(new { id_token = IdToken, token_type = "Bearer", access_token = AccessToken, expires_in = 3600 }), Encoding.UTF8, "application/json"),
            };
        }
    }

    internal sealed class NoSource : IP2PlusSource
    {
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct) => Task.FromResult<IReadOnlyList<InvoiceSummary>>([]);
        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => Task.FromResult<P2PlusInvoiceRecord?>(null);
        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}