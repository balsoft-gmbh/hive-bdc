using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// On Windows the console shows the machine settings and refuses every change to them with code dashboardOnly (design
/// 2026-12-17-dashboard-sets-everything-on-prem.md, cases 3 and 4); the work settings stay changeable for an Administrator.
/// </summary>
public sealed class ConsoleDashboardOnlyTests : IDisposable
{
    private const string Tenant = "7f3c2a10-1b2c-4d5e-8f90-a1b2c3d4e5f6";
    private const string Client = "0d1e2f30-4a5b-4c6d-9e8f-102132435465";
    private const string Eva = "5a6b7c8d-0000-4000-8000-00000000000a";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-dashboardonly-" + Guid.NewGuid());

    private string Settings => Path.Combine(_dir, "appsettings.json");

    public ConsoleDashboardOnlyTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "console"));
        File.WriteAllText(Path.Combine(_dir, "console", "index.html"), "<!DOCTYPE html><title>Overview</title>");
        File.WriteAllText(Settings, """
            { "HiveBDC": { "PollSeconds": 30,
              "Console": { "Enabled": true, "Port": 5090 },
              "P2Plus": { "Companies": [ { "Code": "MB", "Name": "Company GmbH" } ] } } }
            """);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }

    private LocalStatusServer Instance() => new(new Monitor(new BDCOptions { PollSeconds = 30 }),
        new TableStateStore(new MemoryTableRows(), NullLogger.Instance), NullLogger<LocalStatusServer>.Instance, null, "9.9.9", Settings, _dir);

    private EditorApi Invoices() => new(new EditorSignInTests.NoSource(), new DraftStore(Path.Combine(_dir, "drafts.db")), () => true,
        new P2PlusOptions(), new CompanyStore(Settings));

    private ConsoleWebHost Host(EditorSignIn? signIn = null, EditorApi? invoices = null)
        => new(invoices, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, signIn, Instance())
        {
            MachineSettingsInDashboard = true,
            TenantLookup = (tenant, _) => Task.FromResult(new TenantCheck(true, "signInTenantOk", tenant)),
        };

    private static string Session(EditorSignIn signIn, string role)
    {
        var session = new EditorSession(Guid.NewGuid().ToString("N"), "eva@example.test", "Eva", [role], DateTimeOffset.UtcNow.AddHours(1));
        signIn.Remember(session, "graph");
        return $"{EditorSignIn.Cookie}={session.Id}";
    }

    private static async Task<(int Status, JsonNode? Body)> Serve(ConsoleWebHost host, string path, string method = "GET", object? body = null, string? cookie = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        int q = path.IndexOf('?');
        http.Request.Path = q < 0 ? path : path[..q];
        if (q >= 0) http.Request.QueryString = new QueryString(path[q..]);
        http.Request.Host = HostString.FromUriComponent("127.0.0.1:5090");
        if (cookie is not null) http.Request.Headers.Cookie = cookie;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body is null ? "" : JsonSerializer.Serialize(body)));
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.LocalPort = 5090;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        http.Response.Body.Position = 0;
        string text = new StreamReader(http.Response.Body).ReadToEnd();
        return (http.Response.StatusCode, text.StartsWith('{') || text.StartsWith('[') ? JsonNode.Parse(text) : null);
    }

    [Fact]
    public async Task WithoutSignInTheConsoleShowsTheSignInAndTheUsersButChangesNeither()
    {
        string before = File.ReadAllText(Settings);
        var host = Host();

        var signIn = await Serve(host, "/api/setup/sign-in");
        var save = await Serve(host, "/api/setup/sign-in", "PUT", new { tenantId = Tenant, clientId = Client });
        var certificates = await Serve(host, "/api/setup/certificates");
        var users = await Serve(host, "/api/users");
        var role = await Serve(host, "/api/users/roles", "POST", new { account = @"CONTOSO\eva", role = AppRoles.Administrator });
        var removal = await Serve(host, "/api/users/roles?account=eva&role=Viewer", "DELETE");
        var companies = await Serve(host, "/api/users/companies", "PUT", new { account = "eva", all = true });

        Assert.Equal(200, signIn.Status);
        Assert.False((bool)signIn.Body!["canEdit"]!);
        Assert.True((bool)signIn.Body["dashboardOnly"]!);
        Assert.Equal(200, users.Status);
        Assert.False((bool)users.Body!["canEdit"]!);
        Assert.True((bool)users.Body["dashboardOnly"]!);
        foreach (var refused in new[] { save, certificates, role, removal, companies })
            Assert.Equal((403, "dashboardOnly"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Fact]
    public async Task WithSignInAnAdministratorStillCannotChangeTheSignInButSetsCompaniesAndCompanyAccess()
    {
        var signIn = new EditorSignIn(new SignInOptions { TenantId = Tenant, ClientId = Client }, new HttpClient());
        var host = Host(signIn, Invoices());
        string admin = Session(signIn, AppRoles.Administrator);

        var save = await Serve(host, "/api/setup/sign-in", "PUT", new { tenantId = Client, clientId = Tenant }, admin);
        var companies = await Serve(host, "/api/invoices/companies", "PUT",
            new[] { new { code = "MB", name = "Company GmbH" }, new { code = "XY", name = "Other GmbH" } }, admin);
        var access = await Serve(host, "/api/users/companies", "PUT", new { principalId = Eva, name = "Eva", companies = new[] { "XY" } }, admin);
        var dashboardRoute = await Serve(host, "/api/dashboard/console", "PUT", new { enabled = true, port = 6000 }, admin);

        Assert.Equal((403, "dashboardOnly"), (save.Status, (string?)save.Body!["code"]));
        Assert.Equal(200, companies.Status);
        Assert.Equal(200, access.Status);
        Assert.Equal(404, dashboardRoute.Status);
        var section = (JsonObject)JsonNode.Parse(File.ReadAllText(Settings))!["HiveBDC"]!;
        Assert.Null(section["P2Plus"]!["SignIn"]);
        Assert.Equal(5090, (int)section["Console"]!["Port"]!);
        Assert.Equal("XY", (string?)section["P2Plus"]!["CompanyAccess"]![CompanyAccess.EntraKey(Tenant, Eva)]!["Companies"]![0]);
    }

    [Fact]
    public async Task OffWindowsTheConsoleKeepsItsOwnSetUp()
    {
        var host = new ConsoleWebHost(null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, null, Instance())
        {
            TenantLookup = (tenant, _) => Task.FromResult(new TenantCheck(true, "signInTenantOk", tenant)),
        };

        var save = await Serve(host, "/api/setup/sign-in", "PUT", new { tenantId = Tenant, clientId = Client });

        Assert.Equal(200, save.Status);
    }

    [Fact]
    public async Task TheConsoleReportsWhereItListensOrWhyItDidNot()
    {
        var state = new ConsoleState();
        var host = new ConsoleWebHost(null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, null, Instance()) { State = state };
        await host.StartAsync(CancellationToken.None);
        int port = await host.Started;
        Assert.Equal(("listening", $"http://127.0.0.1:{port}/"), (state.Now.State, state.Now.Url));

        var blocked = new ConsoleState();
        var second = new ConsoleWebHost(null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", port, null, Instance()) { State = blocked };
        await second.StartAsync(CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => second.Started);
        await host.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        Assert.Equal("failed", blocked.Now.State);
        Assert.Equal($"Port {port} is used by another program.", blocked.Now.Problem);
    }
}