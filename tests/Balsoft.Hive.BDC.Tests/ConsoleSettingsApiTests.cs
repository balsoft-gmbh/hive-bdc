using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The routes only the elevated dashboard reaches (design 2026-12-17-dashboard-sets-everything-on-prem.md): the web console's
/// settings, Users and roles, and Companies and Layout forwarded to the invoices as an Administrator.
/// </summary>
public sealed class ConsoleSettingsApiTests : IAsyncLifetime
{
    private const string Tenant = "7f3c2a10-1b2c-4d5e-8f90-a1b2c3d4e5f6";
    private const string Client = "0d1e2f30-4a5b-4c6d-9e8f-102132435465";
    private const string Thumbprint = "A1B2C3D4E5F60718293A4B5C6D7E8F9012345678";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-dashboard-" + Guid.NewGuid());
    private readonly List<LocalStatusServer> _servers = [];

    private string Settings => Path.Combine(_dir, "appsettings.json");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Settings, """
            { "HiveBDC": { "PollSeconds": 30,
              "Console": { "Enabled": true, "Port": 5090 },
              "P2Plus": { "Companies": [ { "Code": "MB", "Name": "Company GmbH" } ],
                          "CompanyAccess": { "entra:t:p": { "Name": "Eva", "Companies": [ "MB" ] } } } } }
            """);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.StopAsync(CancellationToken.None);
            server.Dispose();
        }
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }

    private sealed class Dashboard(LocalStatusServer server, string token)
    {
        public LocalStatusServer Server => server;

        public async Task<(int Status, JsonNode? Body, ApiCall Call)> Call(string method, string path, object? body = null, byte[]? raw = null)
        {
            int q = path.IndexOf('?');
            var query = q < 0 ? new Dictionary<string, string>()
                : path[(q + 1)..].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
            var call = new ApiCall(method, q < 0 ? path : path[..q], query, body is null ? "" : JsonSerializer.Serialize(body)) { RawBody = raw ?? [] };
            await server.Handle(call, IPAddress.Loopback, "Bearer " + token);
            JsonNode? node = null;
            if (call.ContentType is null && call.Answer.Length > 0) node = JsonNode.Parse(call.Answer);
            return (call.Status, node, call);
        }
    }

    private async Task<Dashboard> Start(ConsoleState? console = null, Func<EditorApi?>? invoices = null, Action<LocalStatusServer>? setup = null)
    {
        string endpoint = Path.Combine(_dir, "endpoint-" + _servers.Count);
        var server = new LocalStatusServer(new Monitor(new BDCOptions { PollSeconds = 30 }),
            new TableStateStore(new MemoryTableRows(), NullLogger.Instance), NullLogger<LocalStatusServer>.Instance, null, "9.9.9", Settings, endpoint)
        {
            WebConsole = console ?? new ConsoleState(), Invoices = invoices ?? (() => null),
        };
        server.PortInUse = _ => false;
        server.PortOwnerName = _ => null;
        server.TenantLookup = (tenant, _) => Task.FromResult(new TenantCheck(true, "signInTenantOk", tenant));
        server.Certificates = () => [new CertificateInfo(Thumbprint, "CN=bdc.example.test", ["bdc.example.test"], DateTimeOffset.UtcNow.AddYears(1))];
        setup?.Invoke(server);
        _servers.Add(server);
        await server.StartAsync(CancellationToken.None);
        string file = Path.Combine(endpoint, "app-endpoint.json");
        for (int i = 0; i < 600 && !File.Exists(file); i++) await Task.Delay(50);
        return new Dashboard(server, (string)JsonNode.Parse(File.ReadAllText(file))!["token"]!);
    }

    private JsonObject Section() => (JsonObject)JsonNode.Parse(File.ReadAllText(Settings))!["HiveBDC"]!;

    private EditorApi Invoices(bool licensed = true) => new(new EditorSignInTests.NoSource(), new DraftStore(Path.Combine(_dir, "drafts.db")), () => licensed,
        new P2PlusOptions(), new CompanyStore(Settings));

    // ── the web console's settings ───────────────────────────────────────────

    [Fact]
    public async Task TheConsolePageShowsTheSettingsTheStateAndWhatToRegister()
    {
        var state = new ConsoleState();
        state.Listening("http://127.0.0.1:5090/");
        var dashboard = await Start(state);

        var (status, body, _) = await dashboard.Call("GET", "/dashboard/console");

        Assert.Equal(200, status);
        Assert.True((bool)body!["enabled"]!);
        Assert.Equal(5090, (int)body["port"]!);
        Assert.Equal("listening", (string?)body["state"]!["state"]);
        Assert.Equal(4, body["roles"]!.AsArray().Count);
        var (_, current, _) = await dashboard.Call("GET", "/status");
        Assert.Equal("http://127.0.0.1:5090/", (string?)current!["console"]!["url"]);
    }

    [Theory]
    [InlineData("""{ "HiveBDC": { } }""", 443)]
    [InlineData("""{ "HiveBDC": { "Console": { "Enabled": false, "Port": 5090 } } }""", 5090)]
    [InlineData("""{ "HiveBDC": { "Console": { "Enabled": true } } }""", 5090)]
    [InlineData("""{ "HiveBDC": { "Console": { "Enabled": true, "Address": "https://bdc.example.test:5091" } } }""", 5091)]
    public async Task TheConsolePageProposes443OnlyWhereNothingWasSetUp(string settings, int expected)
    {
        File.WriteAllText(Settings, settings);
        var dashboard = await Start();
        var (_, body, _) = await dashboard.Call("GET", "/dashboard/console");
        Assert.Equal(expected, (int)body!["port"]!);
    }

    [Fact]
    public async Task AnotherPortIsSavedWithTheSignInAndEveryOtherSettingStays()
    {
        var dashboard = await Start();

        var (status, body, _) = await dashboard.Call("PUT", "/dashboard/console",
            new { enabled = true, port = 5091, host = "bdc.example.test", certificateThumbprint = Thumbprint.ToLowerInvariant(), tenantId = Tenant, clientId = Client });

        Assert.Equal(200, status);
        Assert.True((bool)body!["restart"]!);
        var section = Section();
        Assert.Equal(5091, (int)section["Console"]!["Port"]!);
        Assert.Equal("https://bdc.example.test:5091", (string?)section["Console"]!["Address"]);
        Assert.Equal(Thumbprint.ToLowerInvariant(), (string?)section["Console"]!["CertificateThumbprint"]);
        Assert.Equal(Tenant, (string?)section["P2Plus"]!["SignIn"]!["TenantId"]);
        Assert.Equal("MB", (string?)section["P2Plus"]!["Companies"]![0]!["Code"]);
        Assert.Equal("MB", (string?)section["P2Plus"]!["CompanyAccess"]!["entra:t:p"]!["Companies"]![0]);
        Assert.Equal(30, (int)section["PollSeconds"]!);
    }

    [Fact]
    public async Task APortHeldByAnotherProgramIsRefusedWithItsNameAndNothingIsWritten()
    {
        string before = File.ReadAllText(Settings);
        var dashboard = await Start(setup: s =>
        {
            s.PortInUse = port => port == 8080;
            s.PortOwnerName = _ => "other (process 42)";
        });

        var (status, body, _) = await dashboard.Call("PUT", "/dashboard/console", new { enabled = true, port = 8080 });

        Assert.Equal(400, status);
        Assert.Equal("consolePortTaken", (string?)body!["code"]);
        Assert.Contains("other (process 42)", (string?)body["message"]);
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Fact]
    public async Task ThePortTheConsoleItselfHoldsIsNotTakenAndAConsoleSwitchedOffNeedsNoFreePort()
    {
        var state = new ConsoleState();
        state.Listening("http://127.0.0.1:5090/");
        var dashboard = await Start(state, setup: s => s.PortInUse = _ => true);

        Assert.Equal(200, (await dashboard.Call("PUT", "/dashboard/console", new { enabled = true, port = 5090 })).Status);
        Assert.Equal(200, (await dashboard.Call("PUT", "/dashboard/console", new { enabled = false, port = 6000 })).Status);
        Assert.False((bool)Section()["Console"]!["Enabled"]!);
    }

    [Theory]
    [InlineData("bdc.example.test", "", Tenant, Client, "consoleCertificate")]
    [InlineData("bdc.example.test", "FFFF", Tenant, Client, "consoleCertificate")]
    [InlineData("other.example.test", Thumbprint, Tenant, Client, "consoleName")]
    [InlineData("bdc.example.test", Thumbprint, "", "", "consoleNeedsSignIn")]
    [InlineData("bdc example", Thumbprint, Tenant, Client, "consoleHttps")]
    [InlineData("", "", "not-a-guid", Client, "signInTenantFormat")]
    [InlineData("", "", Tenant, "", "signInClientFormat")]
    public async Task ANetworkOrSignInDraftThatCannotWorkIsRefusedBeforeSaving(string host, string thumbprint, string tenant, string client, string code)
    {
        string before = File.ReadAllText(Settings);
        var dashboard = await Start();
        var draft = new { enabled = true, port = 5090, host, certificateThumbprint = thumbprint, tenantId = tenant, clientId = client };

        var check = await dashboard.Call("POST", "/dashboard/console/check", draft);
        var save = await dashboard.Call("PUT", "/dashboard/console", draft);

        Assert.Equal((200, code), (check.Status, (string?)check.Body!["code"]));
        Assert.Equal((400, code), (save.Status, (string?)save.Body!["code"]));
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Fact]
    public async Task AnExpiredCertificateAndAnUnknownTenantAreRefused()
    {
        var dashboard = await Start(setup: s =>
        {
            s.Certificates = () => [new CertificateInfo(Thumbprint, "CN=bdc.example.test", ["bdc.example.test"], DateTimeOffset.UtcNow.AddDays(-1))];
            s.TenantLookup = (tenant, _) => Task.FromResult(new TenantCheck(false, "signInTenantUnknown", tenant));
        });

        var expired = await dashboard.Call("PUT", "/dashboard/console",
            new { enabled = true, port = 5090, host = "bdc.example.test", certificateThumbprint = Thumbprint, tenantId = Tenant, clientId = Client });
        var unknown = await dashboard.Call("PUT", "/dashboard/console", new { enabled = true, port = 5090, tenantId = Tenant, clientId = Client });

        Assert.Equal("consoleExpired", (string?)expired.Body!["code"]);
        Assert.Equal("signInTenantUnknown", (string?)unknown.Body!["code"]);
    }

    [Fact]
    public async Task TheConsoleAndAzureNeverReachTheDashboardRoutes()
    {
        var dashboard = await Start();
        var call = new ApiCall("PUT", "/dashboard/console", new Dictionary<string, string>(), JsonSerializer.Serialize(new { enabled = true, port = 6000 }));

        await dashboard.Server.Route(call);

        Assert.Equal(404, call.Status);
        Assert.Equal(5090, (int)Section()["Console"]!["Port"]!);
    }

    // ── Users and roles ──────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutSignInTheDashboardSetsTheRolesOfWindowsAccounts()
    {
        var dashboard = await Start();

        var add = await dashboard.Call("POST", "/dashboard/users/roles", new { account = @"CONTOSO\eva", role = AppRoles.FinanceUser });
        var list = await dashboard.Call("GET", "/dashboard/users");
        var remove = await dashboard.Call("DELETE", @"/dashboard/users/roles?account=CONTOSO%5Ceva&role=" + AppRoles.FinanceUser);

        Assert.Equal(200, add.Status);
        Assert.Equal("local", (string?)list.Body!["mode"]);
        Assert.True((bool)list.Body["canEdit"]!);
        Assert.Equal(@"CONTOSO\eva", (string?)list.Body["people"]![0]!["id"]);
        Assert.Equal(200, remove.Status);
        Assert.Empty(Section()["P2Plus"]!["Roles"]![AppRoles.FinanceUser]!.AsArray());
        Assert.Equal(400, (await dashboard.Call("POST", "/dashboard/users/roles", new { account = "eva", role = "Invoices.Issue" })).Status);
    }

    [Fact]
    public async Task WithSignInTheDashboardSignsInOverThisMachineOnlyAndChangesNoRole()
    {
        var section = Section();
        section["P2Plus"]!["SignIn"] = new JsonObject { ["TenantId"] = Tenant, ["ClientId"] = Client };
        File.WriteAllText(Settings, new JsonObject { ["HiveBDC"] = section.DeepClone() }.ToJsonString());
        var dashboard = await Start();

        var users = await dashboard.Call("GET", "/dashboard/users");
        var start = await dashboard.Call("POST", "/dashboard/sign-in/start", new { redirectUri = "http://localhost:49152/signin" });
        var elsewhere = await dashboard.Call("POST", "/dashboard/sign-in/start", new { redirectUri = "https://attacker.example/signin" });

        Assert.True((bool)users.Body!["needsSignIn"]!);
        Assert.Equal(200, start.Status);
        string url = Uri.UnescapeDataString((string)start.Body!["url"]!);
        Assert.StartsWith($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize?client_id={Client}", url);
        Assert.Contains("redirect_uri=http://localhost:49152/signin", url);
        Assert.Contains("Application.Read.All", url);
        Assert.DoesNotContain("ReadWrite", url);
        Assert.Equal(400, elsewhere.Status);
        var add = await dashboard.Call("POST", "/dashboard/users/roles", new { account = @"CONTOSO\eva", role = AppRoles.Administrator });
        var remove = await dashboard.Call("DELETE", "/dashboard/users/roles?assignment=a1");
        foreach (var refused in new[] { add, remove })
            Assert.Equal((403, "rolesInEntra"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Null(Section()["P2Plus"]!["Roles"]);
    }

    [Theory]
    [InlineData("http://localhost:5000/signin", true)]
    [InlineData("http://127.0.0.1/signin", true)]
    [InlineData("https://localhost/signin", false)]
    [InlineData("http://localhost/signin?next=x", false)]
    [InlineData("http://localhost.example/signin", false)]
    [InlineData("http://localhost/other", false)]
    public void OnlyARedirectToThisMachineIsAccepted(string redirect, bool accepted)
        => Assert.Equal(accepted, LocalStatusServer.LoopbackRedirect(redirect));

    // ── Companies and Layout ─────────────────────────────────────────────────

    [Fact]
    public async Task TheDashboardSavesCompaniesAsAnAdministrator()
    {
        var api = Invoices();
        var dashboard = await Start(invoices: () => api);

        var list = await dashboard.Call("GET", "/invoices/companies");
        var save = await dashboard.Call("PUT", "/invoices/companies",
            new[] { new { code = "MB", name = "Company GmbH" }, new { code = "XY", name = "Other GmbH" } });

        Assert.Equal(200, list.Status);
        Assert.True((bool)list.Body!["editable"]!);
        Assert.Equal(200, save.Status);
        Assert.Equal(["MB", "XY"], Section()["P2Plus"]!["Companies"]!.AsArray().Select(c => (string?)c!["Code"]));
    }

    [Fact]
    public async Task WithoutTheInvoicesLicenceCompaniesAndLayoutAreNotThere()
    {
        var api = Invoices(licensed: false);
        var dashboard = await Start(invoices: () => api);

        Assert.Equal(404, (await dashboard.Call("GET", "/invoices/companies")).Status);
        Assert.Equal(404, (await dashboard.Call("GET", "/invoices/layout?company=MB")).Status);
    }

    [Theory]
    [InlineData("POST", "/invoices/own/issue?id=1")]
    [InlineData("GET", "/invoices")]
    [InlineData("GET", "/invoices/own?id=1")]
    [InlineData("GET", "/p2plus/invoice?no=1")]
    public async Task NothingElseOfTheInvoicesIsReachableOverTheDashboardToken(string method, string path)
    {
        var api = Invoices();
        var dashboard = await Start(invoices: () => api);

        Assert.Equal(404, (await dashboard.Call(method, path)).Status);
    }

    [Fact]
    public async Task ALetterheadUploadReachesTheInvoicesAsBytes()
    {
        var api = Invoices();
        var dashboard = await Start(invoices: () => api);
        await dashboard.Call("PUT", "/invoices/companies", new[] { new { code = "MB", name = "Company GmbH", layout = "mb.docx" } });
        using var template = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(template);
        byte[] docx = template.ToArray();

        var upload = await dashboard.Call("PUT", "/invoices/layout/file?company=MB", raw: docx);
        var download = await dashboard.Call("GET", "/invoices/layout/file?company=MB");

        Assert.Equal(200, upload.Status);
        Assert.Equal(docx, File.ReadAllBytes(Path.Combine(_dir, "mb.docx")));
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", download.Call.ContentType);
        Assert.Equal(docx, download.Call.Answer);
    }

    // ── where the invoices come from ─────────────────────────────────────────

    [Fact]
    public async Task TheInvoiceSourceIsAStoredDatabaseAndAFullFolderAndOnlyANewFolderAsksForARestart()
    {
        var section = Section();
        section["Connections"] = JsonNode.Parse("""
            [ { "Id": "erp", "Kind": "sqlserver", "Settings": { "Server": "sql01", "Database": "Erp" } },
              { "Id": "docs", "Kind": "docuware", "Settings": {} } ]
            """);
        File.WriteAllText(Settings, new JsonObject { ["HiveBDC"] = section.DeepClone() }.ToJsonString());
        var dashboard = await Start();
        string folder = Path.Combine(_dir, "printed");

        var shown = await dashboard.Call("GET", "/dashboard/invoices-source");
        var first = await dashboard.Call("PUT", "/dashboard/invoices-source", new { connection = "erp", referenceFolder = folder });
        var again = await dashboard.Call("PUT", "/dashboard/invoices-source", new { connection = "", referenceFolder = folder });

        Assert.Equal("erp", (string?)Assert.Single(shown.Body!["connections"]!.AsArray())!["id"]);
        Assert.Equal((200, true), (first.Status, (bool)first.Body!["restart"]!));
        Assert.Equal((200, false), (again.Status, (bool)again.Body!["restart"]!));
        var p2plus = Section()["P2Plus"]!;
        Assert.Equal(("", folder), ((string?)p2plus["Connection"], (string?)p2plus["ReferenceFolder"]));
        Assert.Equal("MB", (string?)p2plus["Companies"]![0]!["Code"]);
    }

    [Theory]
    [InlineData("docs", "", "sourceConnection")]
    [InlineData("missing", "", "sourceConnection")]
    [InlineData("", "printed", "folderPath")]
    public async Task AnInvoiceSourceThatCannotWorkIsRefusedAndNothingIsWritten(string connection, string folder, string code)
    {
        string before = File.ReadAllText(Settings);
        var dashboard = await Start();

        var (status, body, _) = await dashboard.Call("PUT", "/dashboard/invoices-source", new { connection, referenceFolder = folder });

        Assert.Equal((400, code), (status, (string?)body!["code"]));
        Assert.Equal(before, File.ReadAllText(Settings));
    }
}