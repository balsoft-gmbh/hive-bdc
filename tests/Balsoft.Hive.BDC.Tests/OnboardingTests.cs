using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Connectors;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.BDC.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The onboarding wizard (design 2026-12-08-onboarding-wizard.md): Entra sign-in typed in, the invoice database as a
/// connection, a folder as a source, and settings saves that keep what the dashboard does not own.
/// </summary>
public sealed class OnboardingTests : IDisposable
{
    private const string Tenant = "7f3c2a10-1b2c-4d5e-8f90-a1b2c3d4e5f6";
    private const string Client = "0d1e2f30-4a5b-4c6d-9e8f-102132435465";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-onboarding-" + Guid.NewGuid());
    private string Settings => Path.Combine(_dir, "appsettings.json");

    public OnboardingTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "console"));
        File.WriteAllText(Path.Combine(_dir, "console", "index.html"), "<!DOCTYPE html><title>Overview</title>");
        File.WriteAllText(Settings, """
            { "HiveBDC": { "PollSeconds": 30,
              "Console": { "Enabled": true, "Port": 5090 },
              "P2Plus": { "Companies": [ { "Code": "MB", "Name": "Company GmbH", "Connectors": [ "p2plus" ], "Match": [ "*" ] } ] } } }
            """);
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

    private LocalStatusServer Instance(BDCOptions? options = null) => new(new Monitor(options ?? new BDCOptions { PollSeconds = 30 }),
        new TableStateStore(new MemoryTableRows(), NullLogger.Instance), NullLogger<LocalStatusServer>.Instance, null, "9.9.9", Settings, _dir)
    {
        ProtectSecret = (plain, _) => "enc:test-" + plain,
    };

    private JsonObject Section() => (JsonObject)JsonNode.Parse(File.ReadAllText(Settings))!["HiveBDC"]!;

    private static async Task<(int Status, JsonObject Body)> Call(LocalStatusServer api, string method, string path, object? body = null)
    {
        var call = new ApiCall(method, path, new Dictionary<string, string>(), body is null ? "" : JsonSerializer.Serialize(body));
        await api.Route(call);
        return (call.Status, JsonNode.Parse(call.Answer) as JsonObject ?? new JsonObject());
    }

    private static async Task<(int Status, string Body, string? Location)> Serve(ConsoleWebHost host, string path, string method = "GET",
        string body = "", string? cookie = null, bool https = false)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.IsHttps = https;
        int q = path.IndexOf('?');
        http.Request.Path = q < 0 ? path : path[..q];
        if (q >= 0) http.Request.QueryString = new QueryString(path[q..]);
        http.Request.Host = HostString.FromUriComponent("127.0.0.1:5090");
        if (cookie is not null) http.Request.Headers.Cookie = cookie;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.LocalPort = 5090;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, new StreamReader(http.Response.Body).ReadToEnd(), http.Response.Headers.Location);
    }

    private ConsoleWebHost Host(LocalStatusServer instance, Func<string, CancellationToken, Task<TenantCheck>>? tenants = null)
        => new(null, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, null, instance)
        {
            TenantLookup = tenants ?? ((tenant, _) => Task.FromResult(new TenantCheck(true, "signInTenantOk", tenant))),
        };

    // ── settings saves keep what the dashboard does not own ────────────────────

    [Fact]
    public async Task ASettingsSaveKeepsTheInvoiceCompaniesTheSignInAndTheConsole()
    {
        new CompanyStore(Settings).SetAccess("entra:t:p", new CompanyAccess { Name = "Eva", Companies = ["MB"] });
        var api = Instance();
        Assert.Equal(200, (await Call(api, "POST", "/setup/pause")).Status);
        var (_, config) = await Call(api, "GET", "/config");
        Assert.DoesNotContain("entra:t:p", config.ToJsonString());
        config["baseVersion"] = config["version"]!.GetValue<string>();
        var call = new ApiCall("POST", "/config", new Dictionary<string, string>(), config.ToJsonString());
        await api.Route(call);
        Assert.Equal(200, call.Status);
        var section = Section();
        Assert.Equal("MB", (string?)section["P2Plus"]!["Companies"]![0]!["Code"]);
        Assert.Equal("MB", (string?)section["P2Plus"]!["CompanyAccess"]!["entra:t:p"]!["Companies"]![0]);
        Assert.True(section["Console"]!["Enabled"]!.GetValue<bool>());
    }

    // ── the invoice database ───────────────────────────────────────────────

    [Fact]
    public void ADatabaseConnectionNeedsServerDatabaseUserAndPassword()
    {
        var empty = new ConnectionOptions { Id = "db", Kind = ConnectionKinds.SqlServer };
        empty.Normalize();
        Assert.Equal(4, empty.Problems().Count);
        var full = Database("pw");
        Assert.Empty(full.Problems());
    }

    private static ConnectionOptions Database(string secret, bool trust = false)
    {
        var c = new ConnectionOptions
        {
            Id = DatabaseConnection.Id, Kind = ConnectionKinds.SqlServer, Secret = secret,
            Settings = { ["Server"] = "sql01", ["Database"] = "Invoices", ["UserName"] = "reader", ["TrustServerCertificate"] = trust ? "true" : "false" },
        };
        c.Normalize();
        return c;
    }

    [Fact]
    public void TheConnectionStringIsEncryptedReadOnlyAndTrustsTheCertificateOnlyWhenAsked()
    {
        var plain = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(DatabaseConnection.ConnectionString(Database("enc:x"), s => s == "enc:x" ? "secret" : s));
        Assert.Equal("sql01", plain.DataSource);
        Assert.Equal("Invoices", plain.InitialCatalog);
        Assert.Equal("reader", plain.UserID);
        Assert.Equal("secret", plain.Password);
        Assert.Equal(Microsoft.Data.SqlClient.ApplicationIntent.ReadOnly, plain.ApplicationIntent);
        Assert.Equal(Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory, plain.Encrypt);
        Assert.False(plain.TrustServerCertificate);
        Assert.True(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(DatabaseConnection.ConnectionString(Database("x", trust: true), s => s)).TrustServerCertificate);
    }

    [Fact]
    public async Task SavingTheDatabaseStoresTheConnectionProtectedNamesItForTheInvoicesAndNeverSendsThePasswordBack()
    {
        var api = Instance();
        var (status, body) = await Call(api, "POST", "/setup/database",
            new { server = "sql01", database = "Invoices", userName = "reader", password = "s3cret!", trustServerCertificate = true });
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        var section = Section();
        var stored = section["Connections"]!.AsArray().Single()!;
        Assert.Equal(DatabaseConnection.Id, (string?)stored["Id"]);
        Assert.Equal(ConnectionKinds.SqlServer, (string?)stored["Kind"]);
        Assert.Equal("enc:test-s3cret!", (string?)stored["Secret"]);
        Assert.Equal("true", (string?)stored["Settings"]!["TrustServerCertificate"]);
        Assert.Equal(DatabaseConnection.Id, (string?)section["P2Plus"]!["Connection"]);
        Assert.Equal("MB", (string?)section["P2Plus"]!["Companies"]![0]!["Code"]);

        var (_, again) = await Call(api, "POST", "/setup/database",
            new { server = "sql02", database = "Invoices", userName = "reader", password = "", trustServerCertificate = false });
        Assert.True(again["ok"]!.GetValue<bool>());
        var kept = Section()["Connections"]!.AsArray().Single()!;
        Assert.Equal("sql02", (string?)kept["Settings"]!["Server"]);
        Assert.Equal("enc:test-s3cret!", (string?)kept["Secret"]);

        var (_, config) = await Call(api, "GET", "/config");
        Assert.DoesNotContain("s3cret", config.ToJsonString());
        Assert.Equal(DatabaseConnection.Id, (string?)config["p2plus"]!["connection"]);
    }

    [Fact]
    public async Task ADatabaseWithoutAPasswordIsRefusedBeforeAnythingIsWritten()
    {
        var api = Instance();
        string before = File.ReadAllText(Settings);
        var (status, body) = await Call(api, "POST", "/setup/database", new { server = "sql01", database = "Invoices", userName = "reader", password = "" });
        Assert.Equal(400, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Fact]
    public async Task TheDatabaseCheckUsesTheStoredPasswordWhenNoneIsTypedAndNamesTheCertificateProblem()
    {
        var options = new BDCOptions();
        options.Connections.Add(Database("stored-pw"));
        var api = Instance(options);
        string? used = null;
        api.DatabaseProbe = (connection, _) =>
        {
            used = connection;
            return Task.FromResult(new DatabaseCheck(false, "dbCertificate", 0, false, true));
        };
        var (status, body) = await Call(api, "POST", "/setup/check-database", new { server = "sql01", database = "Invoices", userName = "reader", password = "" });
        Assert.Equal(200, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.True(body["certificate"]!.GetValue<bool>());
        Assert.Equal("dbCertificate", (string?)body["code"]);
        Assert.Equal("stored-pw", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(used).Password);
        Assert.DoesNotContain("stored-pw", body.ToJsonString());
    }

    [Fact]
    public async Task TheDatabaseCheckReportsTheInvoiceCountAndAWritableLogin()
    {
        var api = Instance();
        api.DatabaseProbe = (_, _) => Task.FromResult(new DatabaseCheck(true, "dbOk", 29083, true, false));
        var (_, body) = await Call(api, "POST", "/setup/check-database", new { server = "sql01", database = "Invoices", userName = "reader", password = "pw" });
        Assert.True(body["ok"]!.GetValue<bool>());
        Assert.Equal(29083, body["invoices"]!.GetValue<int>());
        Assert.True(body["canWrite"]!.GetValue<bool>());
    }

    [Fact]
    public void TheEnvironmentVariableWinsOverTheSettingWhichWinsOverTheSavedDatabase()
    {
        var options = new P2PlusOptions();
        options.UseConnectionSource(() => "Server=saved");
        string? before = Environment.GetEnvironmentVariable(P2PlusOptions.ConnectionVariable);
        try
        {
            Environment.SetEnvironmentVariable(P2PlusOptions.ConnectionVariable, null);
            Assert.Equal("Server=saved", options.EffectiveConnection());
            options.ConnectionString = "Server=setting";
            Assert.Equal("Server=setting", options.EffectiveConnection());
            Environment.SetEnvironmentVariable(P2PlusOptions.ConnectionVariable, "Server=env");
            Assert.Equal("Server=env", options.EffectiveConnection());
        }
        finally { Environment.SetEnvironmentVariable(P2PlusOptions.ConnectionVariable, before); }
    }

    [Fact]
    public void TheSavedDatabaseIsFoundByTheNameTheInvoicesUse()
    {
        var connections = new List<ConnectionOptions> { Database("pw") };
        Assert.Contains("Initial Catalog=Invoices", DatabaseConnection.Find(connections, DatabaseConnection.Id, s => s));
        Assert.Null(DatabaseConnection.Find(connections, "other", s => s));
        Assert.Null(DatabaseConnection.Find(connections, "", s => s));
    }

    // ── a folder as the source ─────────────────────────────────────────────

    [Fact]
    public async Task AFolderCheckProvesReadAndWriteAndListsTheNewestFiles()
    {
        string folder = Path.Combine(_dir, "exports");
        Directory.CreateDirectory(folder);
        for (int i = 1; i <= 7; i++)
        {
            string f = Path.Combine(folder, $"RE-{i}.xml");
            File.WriteAllText(f, "<x/>");
            File.SetLastWriteTimeUtc(f, new DateTime(2026, 12, i, 8, 0, 0, DateTimeKind.Utc));
        }
        var api = Instance();
        var (status, body) = await Call(api, "POST", "/setup/check-folder", new { path = folder });
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        var names = body["files"]!.AsArray().Select(f => (string?)f!["name"]).ToList();
        Assert.Equal(["RE-7.xml", "RE-6.xml", "RE-5.xml", "RE-4.xml", "RE-3.xml"], names);
        Assert.False(string.IsNullOrEmpty((string?)body["account"]));
        Assert.Equal(7, Directory.GetFiles(folder).Length);
    }

    [Theory]
    [InlineData("relative/folder", "folderPath")]
    [InlineData("", "folderPath")]
    public async Task AFolderThatIsNotAFullPathIsRefused(string path, string code)
    {
        var (status, body) = await Call(Instance(), "POST", "/setup/check-folder", new { path });
        Assert.Equal(200, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal(code, (string?)body["code"]);
    }

    [Fact]
    public async Task AMissingFolderIsNamed()
    {
        var (_, body) = await Call(Instance(), "POST", "/setup/check-folder", new { path = Path.Combine(_dir, "nowhere") });
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal("folderMissing", (string?)body["code"]);
    }

    // ── Entra sign-in typed into the wizard ───────────────────────────────

    [Fact]
    public async Task WithoutSignInTheWizardOffersTheSignInStepWithTheValuesItNeeds()
    {
        var host = Host(Instance());
        var (status, body, _) = await Serve(host, "/api/setup/sign-in");
        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("active").GetBoolean());
        Assert.True(root.GetProperty("canEdit").GetBoolean());
        Assert.Equal(["http://127.0.0.1/signin", "http://localhost/signin"], root.GetProperty("redirectUris").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(["Administrator", "FinanceManager", "FinanceUser", "Viewer"],
            root.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("value").GetString()).ToArray());
    }

    [Fact]
    public async Task SavingTheSignInWritesTheSettingsAndTurnsItOnAtOnce()
    {
        var host = Host(Instance());
        var save = await Serve(host, "/api/setup/sign-in", "PUT", JsonSerializer.Serialize(new { tenantId = Tenant, clientId = Client }));
        Assert.Equal(200, save.Status);
        var signIn = Section()["P2Plus"]!["SignIn"]!;
        Assert.Equal(Tenant, (string?)signIn["TenantId"]);
        Assert.Equal(Client, (string?)signIn["ClientId"]);
        Assert.Equal("MB", (string?)Section()["P2Plus"]!["Companies"]![0]!["Code"]);
        Assert.Equal(401, (await Serve(host, "/api/status")).Status);
        var page = await Serve(host, "/");
        Assert.Equal(302, page.Status);
        Assert.StartsWith("/signin", page.Location);
    }

    [Fact]
    public async Task OnceSignInIsOnOnlyASignedInAdministratorChangesIt()
    {
        var host = Host(Instance());
        await Serve(host, "/api/setup/sign-in", "PUT", JsonSerializer.Serialize(new { tenantId = Tenant, clientId = Client }));
        string before = File.ReadAllText(Settings);
        var again = await Serve(host, "/api/setup/sign-in", "PUT", JsonSerializer.Serialize(new { tenantId = Client, clientId = Tenant }));
        Assert.Equal(401, again.Status);
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Theory]
    [InlineData("contoso.example", Client, "signInTenantFormat")]
    [InlineData(Tenant, "not-a-guid", "signInClientFormat")]
    public async Task IdsThatAreNotGuidsAreRefusedAndNothingIsSaved(string tenant, string client, string code)
    {
        var host = Host(Instance());
        string before = File.ReadAllText(Settings);
        var save = await Serve(host, "/api/setup/sign-in", "PUT", JsonSerializer.Serialize(new { tenantId = tenant, clientId = client }));
        Assert.Equal(400, save.Status);
        Assert.Contains(code, save.Body);
        Assert.Equal(before, File.ReadAllText(Settings));
        Assert.Equal(200, (await Serve(host, "/api/status")).Status);
    }

    [Fact]
    public async Task ATenantEntraDoesNotKnowIsRefusedAtCheckAndAtSave()
    {
        var host = Host(Instance(), (_, _) => Task.FromResult(new TenantCheck(false, "signInTenantUnknown", "")));
        var check = await Serve(host, "/api/setup/sign-in/check", "POST", JsonSerializer.Serialize(new { tenantId = Tenant }));
        Assert.Equal(200, check.Status);
        Assert.Contains("signInTenantUnknown", check.Body);
        Assert.Contains("\"ok\":false", check.Body);
        var save = await Serve(host, "/api/setup/sign-in", "PUT", JsonSerializer.Serialize(new { tenantId = Tenant, clientId = Client }));
        Assert.Equal(400, save.Status);
        Assert.Null(Section()["P2Plus"]!["SignIn"]);
    }

    [Fact]
    public void TheTenantLookupReadsTheTenantFromTheIssuer()
    {
        Assert.Equal(Tenant, TenantLookup.TenantOf($$"""{ "issuer": "https://login.microsoftonline.com/{{Tenant}}/v2.0" }"""));
        Assert.Null(TenantLookup.TenantOf("""{ "issuer": "https://elsewhere.example/" }"""));
        Assert.Null(TenantLookup.TenantOf("not json"));
    }

    // ── the database on the Connections page ──────────────────────────────

    [Fact]
    public async Task TheConnectionsPageKnowsTheDatabaseAndTestsItWithTheStoredPassword()
    {
        var kinds = ConnectionCatalog.Describe(ConnectorRegistry.BuiltIn());
        var database = kinds.Single(k => k.Kind == ConnectionKinds.SqlServer);
        Assert.Equal(["Server", "Database", "UserName", "TrustServerCertificate"], database.Settings.Select(s => s.Key).ToArray());
        Assert.Equal("Password", database.SecretLabel);

        string? used = null;
        var kind = new SqlServerConnectionKind((connection, _) =>
        {
            used = connection;
            return Task.FromResult(new DatabaseCheck(true, "dbOk", 12, true, false));
        });
        string said = await kind.TestAsync(Database("typed"));
        Assert.Equal("typed", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(used).Password);
        Assert.Contains("12 invoices", said);
        Assert.Contains("read-only login is safer", said);
        var refused = new SqlServerConnectionKind((_, _) => Task.FromResult(new DatabaseCheck(false, "dbLogin", 0, false, false)));
        var ex = await Assert.ThrowsAsync<Balsoft.Hive.BDC.Connectors.ConnectorException>(() => refused.TestAsync(Database("x")));
        Assert.Contains("refused the login", ex.Message);
    }

    // ── users and roles ────────────────────────────────────────────────────

    private sealed class FakeDirectory : IRoleDirectory
    {
        public List<RolePerson> People { get; } = [new("u1", "Eva Muster", "", [new HeldRole(AppRoles.FinanceUser, [])])];
        public Task<IReadOnlyList<RolePerson>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RolePerson>>(People);
        public Task<IReadOnlyList<DirectoryPerson>> SearchAsync(string text, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DirectoryPerson>>([new("u2", "Max " + text, "max@example.test")]);
    }

    private EditorApi Invoices() => new(new EditorSignInTests.NoSource(), new DraftStore(Path.Combine(_dir, "drafts.db")), () => true,
        new P2PlusOptions(), new CompanyStore(Settings));

    private (ConsoleWebHost Host, EditorSignIn SignIn, FakeDirectory Directory) EntraHost(EditorApi? invoices = null)
    {
        var signIn = new EditorSignIn(new SignInOptions { TenantId = Tenant, ClientId = Client }, new HttpClient());
        var directory = new FakeDirectory();
        var host = new ConsoleWebHost(invoices, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, signIn, Instance())
        {
            DirectoryFor = (_, _) => directory,
        };
        return (host, signIn, directory);
    }

    private static string Session(EditorSignIn signIn, string role, string? graph = null, string key = "")
    {
        var session = new EditorSession(Guid.NewGuid().ToString("N"), "eva@example.test", "Eva", [role], DateTimeOffset.UtcNow.AddHours(1), key);
        signIn.Remember(session, graph);
        return $"{EditorSignIn.Cookie}={session.Id}";
    }

    [Fact]
    public async Task OnlyAnAdministratorOpensUsersAndRoles()
    {
        var (host, signIn, _) = EntraHost();
        Assert.Equal(403, (await Serve(host, "/api/users", cookie: Session(signIn, AppRoles.FinanceManager, "t"))).Status);
        Assert.Equal(401, (await Serve(host, "/api/users")).Status);
    }

    [Fact]
    public async Task AnAdministratorWithoutConsentIsSentToConsentOnce()
    {
        var (host, signIn, _) = EntraHost();
        string admin = Session(signIn, AppRoles.Administrator);
        var (status, body, _) = await Serve(host, "/api/users", cookie: admin);
        Assert.Equal(200, status);
        Assert.Contains("\"needsConsent\":true", body);
        var consent = await Serve(host, "/signin/graph?return=%2Fusers%2F", cookie: admin);
        Assert.Equal(302, consent.Status);
        Assert.Contains("Application.Read.All", Uri.UnescapeDataString(consent.Location!));
        Assert.DoesNotContain("ReadWrite", consent.Location!);
        Assert.Contains("redirect_uri=http://127.0.0.1:5090/signin", Uri.UnescapeDataString(consent.Location!));
        var overHttps = await Serve(host, "/signin/graph?return=%2Fusers%2F", cookie: admin, https: true);
        Assert.Contains("redirect_uri=https://127.0.0.1:5090/signin", Uri.UnescapeDataString(overHttps.Location!));
    }

    [Fact]
    public async Task TheConsoleShowsTheRolesOfEntraAndChangesNoneAlsoForAnAdministrator()
    {
        var (host, signIn, _) = EntraHost();
        string admin = Session(signIn, AppRoles.Administrator, "graph");
        var list = await Serve(host, "/api/users", cookie: admin);
        Assert.Contains("Eva Muster", list.Body);
        Assert.Contains("\"mode\":\"entra\"", list.Body);
        Assert.Contains("\"canEdit\":false", list.Body);
        Assert.Contains("Max ab", (await Serve(host, "/api/users/search?q=ab", cookie: admin)).Body);
        foreach (string cookie in new[] { admin, Session(signIn, AppRoles.Administrator) })
        {
            var add = await Serve(host, "/api/users/roles", "POST", JsonSerializer.Serialize(new { principalId = "u2", role = AppRoles.FinanceManager }), cookie: cookie);
            var remove = await Serve(host, "/api/users/roles?assignment=a1", "DELETE", cookie: cookie);
            Assert.Equal((403, 403), (add.Status, remove.Status));
            Assert.Contains("rolesInEntra", add.Body);
        }
    }

    private sealed class Graph : HttpMessageHandler
    {
        public bool HidesMembers { get; init; }
        public string NextPage { get; init; } = "https://graph.microsoft.com/v1.0/page2";
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.Host}");
            string path = request.RequestUri.AbsolutePath;
            if (HidesMembers && path.Contains("/groups/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") });
            string answer = path switch
            {
                _ when path.EndsWith("/appRoleAssignedTo") => """
                  { "value": [ { "appRoleId": "r1", "principalId": "p1", "principalType": "User", "principalDisplayName": "Eva Muster" },
                               { "appRoleId": "r1", "principalId": "g1", "principalType": "Group", "principalDisplayName": "Accounting" },
                               { "appRoleId": "r2", "principalId": "g1", "principalType": "Group", "principalDisplayName": "Accounting" },
                               { "appRoleId": "r2", "principalId": "g2", "principalType": "Group", "principalDisplayName": "Managers" } ] }
                  """,
                _ when path.EndsWith("/groups/g1/members") => """
                  { "@odata.nextLink": "NEXT", "value": [
                    { "@odata.type": "#microsoft.graph.user", "id": "p1", "displayName": "Eva Muster", "mail": "eva@example.test" },
                    { "@odata.type": "#microsoft.graph.group", "id": "g3", "displayName": "Inside" } ] }
                  """.Replace("NEXT", NextPage),
                _ when path.EndsWith("/page2") || path.EndsWith("/groups/g2/members") => """
                  { "value": [ { "@odata.type": "#microsoft.graph.user", "id": "p2", "displayName": "Max Muster", "mail": null, "userPrincipalName": "max@example.test" } ] }
                  """,
                _ => """{ "id": "sp", "appRoles": [ { "id": "r1", "value": "Viewer" }, { "id": "r2", "value": "FinanceManager" } ] }""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
        }
    }

    private static string Shown(RolePerson p) => $"{p.Name} <{p.Mail}>{(p.Group ? " group" : "")}{(p.MembersUnread ? " unread" : "")}: "
        + string.Join(", ", p.Roles.Select(r => r.Role + (r.Groups.Count > 0 ? " through " + string.Join(" and ", r.Groups) : "")));

    [Fact]
    public async Task TheDirectMembersOfAGroupAreListedWithTheRolesTheyHaveThroughIt()
    {
        var graph = new Graph();
        var people = await new GraphRoleDirectory(new HttpClient(graph), "token", Client).ListAsync(CancellationToken.None);
        Assert.Equal(
        [
            "Accounting <> group: Viewer, FinanceManager",
            "Eva Muster <eva@example.test>: Viewer, FinanceManager through Accounting",
            "Managers <> group: FinanceManager",
            "Max Muster <max@example.test>: Viewer through Accounting, FinanceManager through Accounting and Managers",
        ], people.Select(Shown));
        Assert.All(graph.Asked, a => Assert.Equal("GET graph.microsoft.com", a));
    }

    [Fact]
    public async Task AGroupWhoseMembersEntraHidesIsListedWithoutThem()
    {
        var people = await new GraphRoleDirectory(new HttpClient(new Graph { HidesMembers = true }), "token", Client).ListAsync(CancellationToken.None);
        Assert.Equal(["Accounting <> group unread: Viewer, FinanceManager", "Eva Muster <>: Viewer", "Managers <> group unread: FinanceManager"], people.Select(Shown));
    }

    [Fact]
    public async Task TheTokenNeverFollowsANextPageOutsideMicrosoftGraph()
    {
        var graph = new Graph { NextPage = "https://elsewhere.example/v1.0/page2" };
        var people = await new GraphRoleDirectory(new HttpClient(graph), "token", Client).ListAsync(CancellationToken.None);
        Assert.True(people.Single(p => p.Name == "Accounting").MembersUnread);
        Assert.All(graph.Asked, a => Assert.Equal("GET graph.microsoft.com", a));
    }

    private const string Eva = "5a6b7c8d-0000-4000-8000-00000000000a";
    private const string Max = "5a6b7c8d-0000-4000-8000-00000000000b";

    private static string Json(object body) => JsonSerializer.Serialize(body);

    [Fact]
    public async Task AnAdministratorAssignsCompaniesAndThePersonSeesThemFromTheNextCall()
    {
        new CompanyStore(Settings).Save([new P2PlusCompany { Code = "MB", Name = "Company GmbH" }, new P2PlusCompany { Code = "XY", Name = "Other GmbH" }]);
        var (host, signIn, directory) = EntraHost(Invoices());
        directory.People[0] = directory.People[0] with { Id = Eva };
        string admin = Session(signIn, AppRoles.Administrator, "graph");
        string eva = Session(signIn, AppRoles.FinanceUser, key: CompanyAccess.EntraKey(Tenant, Eva));
        string max = Session(signIn, AppRoles.FinanceUser, key: CompanyAccess.EntraKey(Tenant, Max));
        async Task<string> Seen(string cookie) => string.Join(",", JsonNode.Parse((await Serve(host, "/api/invoices/companies", cookie: cookie)).Body)!["companies"]!
            .AsArray().Select(c => (string?)c!["code"]));
        async Task<int> Put(object body, string cookie) => (await Serve(host, "/api/users/companies", "PUT", Json(body), cookie)).Status;

        Assert.Equal("MB,XY", await Seen(eva));
        Assert.Equal(200, await Put(new { principalId = Eva.ToUpperInvariant(), name = "Eva Muster", companies = new[] { "xy" } }, admin));
        Assert.Equal("XY", await Seen(eva));
        Assert.Equal("MB,XY", await Seen(max));
        Assert.Equal("MB,XY", await Seen(Session(signIn, AppRoles.Administrator, key: CompanyAccess.EntraKey(Tenant, Eva))));

        Assert.Equal(200, await Put(new { principalId = Max, name = "Max Muster", companies = Array.Empty<string>() }, admin));
        Assert.Equal("", await Seen(max));
        var page = JsonNode.Parse((await Serve(host, "/api/users", cookie: admin)).Body)!;
        Assert.Equal(["MB", "XY"], page["companies"]!.AsArray().Select(c => (string?)c!["code"]));
        var people = page["people"]!.AsArray();
        Assert.Equal("XY", (string?)people[0]!["companies"]![0]);
        Assert.Equal((Max, "Max Muster"), ((string?)people[1]!["id"], (string?)people[1]!["name"])); // a role through a group only
        Assert.Empty(people[1]!["companies"]!.AsArray());
        Assert.Empty(people[1]!["roles"]!.AsArray());

        Assert.Equal(200, await Put(new { principalId = Eva, all = true }, admin));
        Assert.Equal("MB,XY", await Seen(eva));
        Assert.Equal("MB", (string?)Section()["P2Plus"]!["Companies"]![0]!["Code"]);
        Assert.Equal(5090, Section()["Console"]!["Port"]!.GetValue<int>());
    }

    [Fact]
    public async Task ASignedInPersonSeesTheHistoryOfTheirCompaniesOnly()
    {
        var companies = new CompanyStore(Settings);
        companies.Save([new P2PlusCompany { Code = "MB", Name = "Company GmbH" }, new P2PlusCompany { Code = "XY", Name = "Other GmbH" }]);
        companies.SetAccess(CompanyAccess.EntraKey(Tenant, Eva), new CompanyAccess { Name = "Eva", Companies = ["XY"] });
        var store = new TableStateStore(new MemoryTableRows(), NullLogger.Instance);
        // Documents name their company by code or by name.
        foreach (string company in new[] { "MB", "XY", "Other GmbH" })
        {
            store.Record("EX-" + company, "SalesInvoice", "ZUGFeRD", "a.pdf", null, 1, company);
            store.RecordEvent(new DocumentEvent("RE-" + company, "a.json", EventSteps.Failed, EventStates.Failed, "failed", "RE-" + company, "SalesInvoice", company));
        }
        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "hive-bdc-20261216.log"), "RE-MB was exported\n");
        var signIn = new EditorSignIn(new SignInOptions { TenantId = Tenant, ClientId = Client }, new HttpClient());
        ConsoleWebHost Host(EditorApi? invoices, bool unreadable = false) => new(invoices, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, signIn,
            new LocalStatusServer(new Monitor(new BDCOptions()), store, NullLogger<LocalStatusServer>.Instance, logs, "9.9.9", Settings, _dir)) { LimitsUnreadable = unreadable };
        string eva = Session(signIn, ApiRoles.Viewer, key: CompanyAccess.EntraKey(Tenant, Eva)), max = Session(signIn, ApiRoles.Viewer, key: CompanyAccess.EntraKey(Tenant, Max));
        string admin = Session(signIn, AppRoles.Administrator, key: CompanyAccess.EntraKey(Tenant, Eva));
        async Task<string> Seen(ConsoleWebHost host, string path, string list, string cookie)
        {
            var answer = await Serve(host, "/api/history" + path, cookie: cookie);
            Assert.Equal(200, answer.Status);
            return string.Join(",", JsonNode.Parse(answer.Body)![list]!.AsArray().Select(n => (string?)n!["documentId"]).Order());
        }

        foreach (var (path, list) in new[] { ("/documents", "documents"), ("", "events"), ("/attention", "events") })
        {
            Assert.Equal("RE-Other GmbH,RE-XY", await Seen(Host(Invoices()), path, list, eva));
            Assert.Equal("RE-MB,RE-Other GmbH,RE-XY", await Seen(Host(Invoices()), path, list, max));
            Assert.Equal("RE-MB,RE-Other GmbH,RE-XY", await Seen(Host(Invoices()), path, list, admin));
            // The companies could not be read: nobody but an Administrator, for the limited person is not known any more.
            Assert.Equal("", await Seen(Host(null, unreadable: true), path, list, eva));
            Assert.Equal("RE-MB,RE-Other GmbH,RE-XY", await Seen(Host(null, unreadable: true), path, list, admin));
            Assert.Equal("RE-MB,RE-Other GmbH,RE-XY", await Seen(Host(null), path, list, max));
        }

        // The last exports and the technical log name documents too.
        async Task<string> Exported(ConsoleWebHost host, string cookie) => string.Join(",", JsonNode.Parse((await Serve(host, "/api/metrics", cookie: cookie)).Body)!["recent"]!
            .AsArray().Select(n => (string?)n!["documentId"]).Order());
        async Task<string> Log(ConsoleWebHost host, string cookie) => (await Serve(host, "/api/logs", cookie: cookie)).Body;
        Assert.Equal("EX-Other GmbH,EX-XY", await Exported(Host(Invoices()), eva));
        Assert.Equal("EX-MB,EX-Other GmbH,EX-XY", await Exported(Host(Invoices()), max));
        Assert.Equal("", await Exported(Host(null, unreadable: true), eva));
        Assert.DoesNotContain("RE-MB", await Log(Host(Invoices()), eva));
        Assert.Contains("\"lines\":[]", await Log(Host(Invoices()), eva));
        Assert.DoesNotContain("RE-MB", await Log(Host(null, unreadable: true), eva));
        Assert.Contains("RE-MB", await Log(Host(Invoices()), max));
        Assert.Contains("RE-MB", await Log(Host(Invoices()), admin));
    }

    /// <summary>The web server refuses a header that is not ASCII, so the name must not stand in it as it is.</summary>
    [Theory]
    [InlineData("Übersicht für Müller.xlsx", "UTF-8''%C3%9Cbersicht%20f%C3%BCr%20M%C3%BCller.xlsx")]
    [InlineData("a\"b\r\nX-Test: 1.xlsx", "UTF-8''a%22b%0D%0AX-Test%3A%201.xlsx")]
    [InlineData("Plain 1.xlsx", "UTF-8''Plain%201.xlsx")]
    public void ADownloadNamesItsFileWithinAscii(string name, string expected)
    {
        string header = ConsoleWebHost.Disposition(name, inline: false);
        Assert.StartsWith("attachment; filename=", header);
        Assert.EndsWith("filename*=" + expected, header);
        Assert.DoesNotContain(header, c => c is < ' ' or > '~');
        Assert.StartsWith("inline; ", ConsoleWebHost.Disposition(name, inline: true));
    }

    [Fact]
    public async Task CompaniesAreAssignedByAnAdministratorOnlyAndNeverByAnUnclearRequest()
    {
        var (host, signIn, _) = EntraHost(Invoices());
        string admin = Session(signIn, AppRoles.Administrator), manager = Session(signIn, AppRoles.FinanceManager, "graph");
        string before = File.ReadAllText(Settings);
        async Task<int> Put(string body, string? cookie) => (await Serve(host, "/api/users/companies", "PUT", body, cookie)).Status;
        Assert.Equal(401, await Put(Json(new { principalId = Eva, companies = new[] { "MB" } }), null));
        Assert.Equal(403, await Put(Json(new { principalId = Eva, companies = new[] { "MB" } }), manager));
        Assert.Equal(400, await Put(Json(new { principalId = Eva }), admin));
        Assert.Equal(400, await Put(Json(new { principalId = Eva, all = true, companies = new[] { "MB" } }), admin));
        Assert.Equal(400, await Put(Json(new { principalId = "eva", companies = new[] { "MB" } }), admin));
        Assert.Equal(400, await Put(Json(new { principalId = Eva, companies = new[] { "MB", "GONE" } }), admin));
        Assert.Equal(400, await Put("{ broken", admin));
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Fact]
    public async Task LocalRolesAndCompaniesOfAPersonKeepEachOther()
    {
        var host = new ConsoleWebHost(Invoices(), new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", 0, null, Instance());
        Assert.Equal(200, (await Serve(host, "/api/users/companies", "PUT", Json(new { account = "DOMAIN\\eva", companies = new[] { "MB" } }))).Status);
        Assert.Equal(200, (await Serve(host, "/api/users/roles", "POST", Json(new { account = "DOMAIN\\eva", role = AppRoles.FinanceUser }))).Status);
        Assert.Equal("MB", (string?)Section()["P2Plus"]!["CompanyAccess"]!["windows:eva"]!["Companies"]![0]);
        var person = Assert.Single(JsonNode.Parse((await Serve(host, "/api/users")).Body)!["people"]!.AsArray())!;
        Assert.Equal(("DOMAIN\\eva", "MB", "FinanceUser"), ((string?)person["id"], (string?)person["companies"]![0], (string?)person["roles"]![0]!["role"]));
    }

    [Fact]
    public async Task WithoutInvoicesThePageOffersNoCompanies()
    {
        var (host, signIn, _) = EntraHost();
        string admin = Session(signIn, AppRoles.Administrator, "graph");
        Assert.Null(JsonNode.Parse((await Serve(host, "/api/users", cookie: admin)).Body)!["companies"]);
        Assert.Equal(400, (await Serve(host, "/api/users/companies", "PUT", Json(new { principalId = Eva, companies = new[] { "MB" } }), admin)).Status);
    }

    [Fact]
    public async Task InLocalModeTheRolesAreTheSettingsListsAndEveryOtherSettingStays()
    {
        var host = Host(Instance());
        var add = await Serve(host, "/api/users/roles", "POST", JsonSerializer.Serialize(new { account = "DOMAIN\\eva", role = AppRoles.FinanceUser }));
        Assert.Equal(200, add.Status);
        Assert.Equal("DOMAIN\\eva", (string?)Section()["P2Plus"]!["Roles"]![AppRoles.FinanceUser]![0]);
        Assert.Equal("MB", (string?)Section()["P2Plus"]!["Companies"]![0]!["Code"]);
        var list = await Serve(host, "/api/users");
        Assert.Contains("\"mode\":\"local\"", list.Body);
        Assert.Contains("DOMAIN\\\\eva", list.Body);
        Assert.Equal(200, (await Serve(host, "/api/users/roles?account=DOMAIN%5Ceva&role=FinanceUser", "DELETE")).Status);
        Assert.Empty(Section()["P2Plus"]!["Roles"]![AppRoles.FinanceUser]!.AsArray());
    }

    // ── console address and certificate ───────────────────────────────────

    private static readonly CertificateInfo Good = new("AB12", "CN=bdc.example.test", ["bdc.example.test"], DateTimeOffset.UtcNow.AddYears(1));
    private static readonly CertificateInfo Old = new("CD34", "CN=old.example.test", ["old.example.test"], DateTimeOffset.UtcNow.AddDays(-1));

    private ConsoleWebHost NetworkHost()
    {
        var host = Host(Instance());
        host.Certificates = () => [Good, Old];
        return host;
    }

    [Fact]
    public async Task TheCertificatesOfThisMachineAreListedWithSubjectAndExpiry()
    {
        var (status, body, _) = await Serve(NetworkHost(), "/api/setup/certificates");
        Assert.Equal(200, status);
        Assert.Contains("CN=bdc.example.test", body);
        Assert.Contains("AB12", body);
    }

    [Theory]
    [InlineData("https://bdc.example.test:5443", "AB12", true, "consoleOk")]
    [InlineData("http://bdc.example.test:5443", "AB12", false, "consoleHttps")]
    [InlineData("https://bdc.example.test", "AB12", false, "consolePort")]
    [InlineData("https://other.example.test:5443", "AB12", false, "consoleName")]
    [InlineData("https://old.example.test:5443", "CD34", false, "consoleExpired")]
    [InlineData("https://bdc.example.test:5443", "FFFF", false, "consoleCertificate")]
    public async Task TheAddressCheckNeedsHttpsAPortAndAValidCertificateForTheName(string address, string thumbprint, bool ok, string code)
    {
        var (_, body, _) = await Serve(NetworkHost(), "/api/setup/console/check", "POST", JsonSerializer.Serialize(new { address, certificateThumbprint = thumbprint }));
        Assert.Contains($"\"ok\":{(ok ? "true" : "false")}", body);
        Assert.Contains(code, body);
    }

    [Fact]
    public async Task SavingTheSignInWithAnAddressStoresItAndTheRedirectFollowsIt()
    {
        var host = NetworkHost();
        var save = await Serve(host, "/api/setup/sign-in", "PUT",
            JsonSerializer.Serialize(new { tenantId = Tenant, clientId = Client, address = "https://bdc.example.test:5443/", certificateThumbprint = "AB12" }));
        Assert.Equal(200, save.Status);
        Assert.Equal("https://bdc.example.test:5443", (string?)Section()["Console"]!["Address"]);
        Assert.Equal("AB12", (string?)Section()["Console"]!["CertificateThumbprint"]);
        Assert.True(Section()["Console"]!["Enabled"]!.GetValue<bool>());
        Assert.Equal(Tenant, (string?)Section()["P2Plus"]!["SignIn"]!["TenantId"]);
    }

    [Fact]
    public async Task ABadAddressStopsTheSaveBeforeAnythingIsWritten()
    {
        var host = NetworkHost();
        string before = File.ReadAllText(Settings);
        var save = await Serve(host, "/api/setup/sign-in", "PUT",
            JsonSerializer.Serialize(new { tenantId = Tenant, clientId = Client, address = "https://other.example.test:5443", certificateThumbprint = "AB12" }));
        Assert.Equal(400, save.Status);
        Assert.Contains("consoleName", save.Body);
        Assert.Equal(before, File.ReadAllText(Settings));
    }

    [Theory]
    [InlineData("https://bdc.example.test:5443", "https://bdc.example.test:5443/signin")]
    [InlineData("https://bdc.example.test:443", "https://bdc.example.test/signin")]
    [InlineData("bdc.example.test", "bdc.example.test/signin")]
    public async Task TheRedirectUriForItIsTheSavedAddress(string address, string redirectUri)
    {
        File.WriteAllText(Settings, $$"""{ "HiveBDC": { "Console": { "Enabled": true, "Address": "{{address}}", "CertificateThumbprint": "AB12" } } }""");
        var (_, body, _) = await Serve(NetworkHost(), "/api/setup/sign-in");
        using var doc = JsonDocument.Parse(body);
        Assert.Equal([redirectUri], doc.RootElement.GetProperty("redirectUris").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal("AB12", doc.RootElement.GetProperty("certificateThumbprint").GetString());
    }

    [Fact]
    public void ACertificateCoversItsNamesAndOneWildcardLevel()
    {
        var wild = new CertificateInfo("EF", "CN=*.example.test", ["*.example.test"], DateTimeOffset.UtcNow.AddYears(1));
        Assert.True(ConsoleCertificates.Covers(wild, "bdc.example.test"));
        Assert.False(ConsoleCertificates.Covers(wild, "a.bdc.example.test"));
        Assert.True(ConsoleCertificates.Covers(Good, "BDC.example.test"));
    }
}