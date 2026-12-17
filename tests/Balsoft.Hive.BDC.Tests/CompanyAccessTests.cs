using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Companies assigned to a person: whoever has a list sees only those companies, on every route. Two companies, MB
/// (plant 17) and XY (plant 18); the limited person has MB. Data is fictitious.
/// </summary>
public sealed class CompanyAccessTests : IDisposable
{
    private const string Limited = "entra:t1:limited";
    private const string Free = "entra:t1:free";
    private static readonly string[] Manager = [AppRoles.FinanceManager, EditorRoles.ManageCompanies];
    private static readonly string[] Administrator = [AppRoles.Administrator];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-access-" + Guid.NewGuid());
    private readonly CompanyStore _store;
    private readonly EditorApi _api;

    public CompanyAccessTests()
    {
        Directory.CreateDirectory(_dir);
        string db = Path.Combine(_dir, "drafts.db");
        _store = new CompanyStore(Path.Combine(_dir, "settings.json"));
        _store.Save([Company("XY", "plant:18"), Company("MB", "plant:17")]);
        _api = new EditorApi(new TwoPlants(), new DraftStore(db), () => true, new P2PlusOptions(), _store, null, new OwnInvoiceStore(db));
        Assign(Limited, "MB");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static P2PlusCompany Company(string code, string match)
    {
        var company = P2PlusOwnInvoiceTests.Company(code, code + "-{yyyy}-{nnnn}");
        company.Match = [match];
        return company;
    }

    private void Assign(string person, params string[] codes) => _store.SetAccess(person, new CompanyAccess { Name = "Test", Companies = [.. codes] });

    private Task<ApiCall> As(string? person, string method, string path, string query = "", object? body = null, IReadOnlyCollection<string>? roles = null)
        => P2PlusOwnInvoiceTests.Call(_api, method, path, query, body, "clerk", roles ?? Manager, person);

    private Task<ApiCall> AsAdministrator(string method, string path, string query = "", object? body = null)
        => As(Free, method, path, query, body, Administrator);

    private static string Code(ApiCall call)
        => call.ContentType is null && JsonNode.Parse(call.Answer) is JsonObject o && o["code"] is JsonValue code ? code.GetValue<string>() : "";

    private static List<string> Companies(ApiCall list)
        => JsonNode.Parse(list.Answer)!.AsArray().Select(r => r!["company"]!.GetValue<string>()).Distinct().Order().ToList();

    private static List<string> Codes(ApiCall companies)
        => JsonNode.Parse(companies.Answer)!["companies"]!.AsArray().Select(c => c!["code"]!.GetValue<string>()).ToList();

    private async Task<JsonObject> Draft(string company)
    {
        var invoice = await P2PlusOwnInvoiceTests.Ready(_api, company: company, roles: Administrator);
        var saved = await AsAdministrator("PUT", "/invoices/own", "id=" + P2PlusOwnInvoiceTests.Id(invoice), invoice.ToJsonString());
        Assert.Equal(200, saved.Status);
        return P2PlusOwnInvoiceTests.Json(saved)["invoice"]!.AsObject();
    }

    private async Task<JsonObject> Issued(string company)
    {
        var draft = await Draft(company);
        var issued = await AsAdministrator("POST", "/invoices/own/issue", "id=" + P2PlusOwnInvoiceTests.Id(draft), draft.ToJsonString());
        Assert.Equal(200, issued.Status);
        return P2PlusOwnInvoiceTests.Json(issued)["invoice"]!.AsObject();
    }

    // ── every route with an invoice, a company or a file ──────────────────────────────────────────

    private sealed record Attempt(string Query, object? Body, string Refusal);

    /// <summary>For each route a call that works on company XY, and the code a person without XY gets: the one for "does not exist".</summary>
    private static readonly Dictionary<(string Method, string Path), Func<CompanyAccessTests, Task<Attempt>>> Guarded = new()
    {
        [("GET", "/invoices/preview")] = async t =>
        {
            var draft = await t.Draft("XY");
            var kept = await t.AsAdministrator("POST", "/invoices/own/preview", $"id={P2PlusOwnInvoiceTests.Id(draft)}&keep=1", draft.ToJsonString());
            return new("id=" + P2PlusOwnInvoiceTests.Json(kept)["id"], null, "previewGone");
        },
        [("GET", "/invoices/layout")] = _ => Layout(null),
        [("GET", "/invoices/layout/image")] = _ => Layout(null),
        [("PUT", "/invoices/layout/image")] = _ => Layout("x"),
        [("PUT", "/invoices/layout/texts")] = _ => Layout("""{ "a": "b" }"""),
        [("GET", "/invoices/layout/file")] = _ => Layout(null),
        [("PUT", "/invoices/layout/file")] = _ => Layout("x"),
        [("POST", "/invoices/own")] = _ => Task.FromResult(new Attempt("", new { company = "XY", kind = "invoice" }, "noCompany")),
        [("POST", "/invoices/import")] = _ => Task.FromResult(new Attempt("company=XY&name=a.xlsx", "x", "noCompany")),
        [("GET", "/invoices/uploads")] = async t =>
        {
            await t.Uploaded("XY");
            return new("company=XY", null, "noCompany");
        },
        [("GET", "/invoices/upload/file")] = async t => new("id=" + await t.Uploaded("XY"), null, "uploadMissing"),
        [("GET", "/invoices/own")] = t => t.OwnDraft(false),
        [("PUT", "/invoices/own")] = t => t.OwnDraft(true),
        [("DELETE", "/invoices/own")] = t => t.OwnDraft(false),
        [("POST", "/invoices/own/recalculate")] = t => t.OwnDraft(true),
        [("POST", "/invoices/own/preview")] = t => t.OwnDraft(true),
        [("POST", "/invoices/own/terms")] = t => t.OwnDraft(true),
        [("POST", "/invoices/own/issue")] = t => t.OwnDraft(true),
        [("POST", "/invoices/own/xrechnung")] = async t => new("id=" + P2PlusOwnInvoiceTests.Id(await t.Issued("XY")),
            new { version = 1, fields = new Dictionary<string, string> { ["BT-10"] = "1" } }, "missing"),
        [("PUT", "/invoices/own/issued")] = async t =>
        {
            var issued = await t.Issued("XY");
            return new("id=" + P2PlusOwnInvoiceTests.Id(issued), new { invoice = issued, reason = "Test" }, "missing");
        },
        [("GET", "/invoices/own/version")] = async t => new($"id={P2PlusOwnInvoiceTests.Id(await t.Issued("XY"))}&v=1", null, "noVersion"),
        [("GET", "/invoices/own/file")] = async t => new($"id={P2PlusOwnInvoiceTests.Id(await t.Issued("XY"))}&v=1&format=pdf", null, "noVersion"),
        [("POST", "/invoices/attachments")] = async t => new($"id={P2PlusOwnInvoiceTests.Id(await t.Draft("XY"))}&name=a.csv", "a;b", "missing"),
        [("GET", "/invoices/attachments")] = async t =>
        {
            string id = P2PlusOwnInvoiceTests.Id(await t.Draft("XY"));
            var added = await t.AsAdministrator("POST", "/invoices/attachments", $"id={id}&name=a.csv", "a;b");
            Assert.Equal(200, added.Status);
            return new($"id={id}&file={P2PlusOwnInvoiceTests.Json(added)["id"]}", null, "missing");
        },
        [("GET", "/p2plus/invoice")] = t => t.P2Plus(false),
        [("POST", "/p2plus/recalculate")] = t => t.P2Plus(true),
        [("POST", "/p2plus/terms")] = t => t.P2Plus(true),
        [("PUT", "/p2plus/draft")] = t => t.P2Plus(true),
        [("DELETE", "/p2plus/draft")] = t => t.P2Plus(false),
        [("GET", "/p2plus/pdf")] = t => t.P2Plus(false),
        [("GET", "/p2plus/check")] = t => t.P2Plus(false),
        [("GET", "/p2plus/einvoice")] = t => t.P2Plus(false, "&format=zugferd"),
        [("GET", "/p2plus/reference")] = t => t.P2Plus(false),
        [("POST", "/p2plus/preview")] = t => t.P2Plus(true),
        [("GET", "/p2plus/customers")] = _ => Task.FromResult(new Attempt("q=Exa&company=XY", null, "noConnector")),
    };

    /// <summary>Routes without a company in the request; their answers are tested on their own below.</summary>
    private static readonly (string, string)[] Lists = [("GET", "/invoices"), ("GET", "/invoices/me"), ("GET", "/invoices/companies"),
        ("PUT", "/invoices/companies"), ("GET", "/invoices/imports")];

    /// <summary>Drops an Excel file of one row for the company; returns the upload's id.</summary>
    private async Task<long> Uploaded(string company)
    {
        var companies = _store.Load();
        companies.First(c => c.Code == company).Imports = [InvoiceImportTests.Profile()];
        _store.Save(companies);
        var call = new ApiCall("POST", "/invoices/import", new Dictionary<string, string> { ["company"] = company, ["name"] = company + "-secret.xlsx" }, "")
            { RawBody = InvoiceImportTests.Excel(InvoiceImportTests.Row("03", 10m)), User = "clerk", Roles = Administrator, Person = Free };
        Assert.True(await _api.TryRoute(call, CancellationToken.None));
        Assert.Equal(200, call.Status);
        return JsonNode.Parse((await AsAdministrator("GET", "/invoices/uploads", "company=" + company)).Answer)![0]!["id"]!.GetValue<long>();
    }

    [Fact]
    public async Task AnUploadOfAnotherCompanyShowsNowhere()
    {
        long id = await Uploaded("XY");
        Assert.Empty(JsonNode.Parse((await As(Limited, "GET", "/invoices/uploads")).Answer)!.AsArray());
        Assert.Empty(JsonNode.Parse((await As(Limited, "GET", "/invoices", "upload=" + id)).Answer)!.AsArray());
        // This P2Plus answers every search with its own invoices, so only the uploaded one counts.
        async Task<int> Found(string? person, IReadOnlyCollection<string>? roles) => JsonNode.Parse((await As(person, "GET", "/invoices", "q=XY-secret", roles: roles)).Answer)!
            .AsArray().Count(r => r!["uploadName"]!.GetValue<string>().Length > 0);
        Assert.Equal((0, 1), (await Found(Limited, null), await Found(Free, Administrator)));
        Assert.Single(JsonNode.Parse((await AsAdministrator("GET", "/invoices/uploads")).Answer)!.AsArray());
        Assert.Single(JsonNode.Parse((await AsAdministrator("GET", "/invoices", "upload=" + id)).Answer)!.AsArray());
    }

    private static Task<Attempt> Layout(object? body) => Task.FromResult(new Attempt("company=XY&id=image1", body, "noCompany"));

    private async Task<Attempt> OwnDraft(bool send)
    {
        var draft = await Draft("XY");
        return new("id=" + P2PlusOwnInvoiceTests.Id(draft), send ? draft.ToJsonString() : null, "missing");
    }

    private async Task<Attempt> P2Plus(bool send, string more = "")
    {
        var opened = await AsAdministrator("GET", "/p2plus/invoice", "no=XY-1");
        Assert.Equal(200, opened.Status);
        return new("no=XY-1" + more, send ? P2PlusOwnInvoiceTests.Json(opened)["draft"]!.ToJsonString() : null, "p2plusNoInvoice");
    }

    public static TheoryData<string, string> Routes()
    {
        var data = new TheoryData<string, string>();
        foreach (var (method, path) in Guarded.Keys) data.Add(method, path);
        return data;
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task ARouteAnswersForAnotherCompanyAsIfItDidNotExist(string method, string path) // 1, 6
    {
        var attempt = await Guarded[(method, path)](this);
        var refused = await As(Limited, method, path, attempt.Query, attempt.Body);
        Assert.Equal(attempt.Refusal, Code(refused));
        Assert.InRange(refused.Status, 400, 404);
        var allowed = await AsAdministrator(method, path, attempt.Query, attempt.Body);
        Assert.NotEqual(attempt.Refusal, Code(allowed));
    }

    [Fact]
    public void EveryRouteOfTheInvoiceApiIsInThisTest()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HiveBDC.sln"))) dir = dir.Parent;
        string source = File.ReadAllText(Path.Combine(dir!.FullName, "P2Plus", "EditorApi.cs"));
        var routes = Regex.Matches(source, """case \("([A-Z]+)", (?:"([^"]+)"|AttachmentsPath)\)""")
            .Select(m => (m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : "/invoices/attachments")).ToList();
        Assert.True(routes.Count > 30);
        Assert.Empty(routes.Except(Guarded.Keys).Except(Lists));
    }

    [Fact]
    public async Task AnAttachmentOfAP2PlusInvoiceOfAnotherCompanyIsRefused() // 6
    {
        var added = await AsAdministrator("POST", "/invoices/attachments", "no=XY-1&name=a.csv", "a;b");
        string file = P2PlusOwnInvoiceTests.Json(added)["id"]!.ToString();
        Assert.Equal("p2plusNoInvoice", Code(await As(Limited, "GET", "/invoices/attachments", "no=XY-1&file=" + file)));
        Assert.Equal("p2plusNoInvoice", Code(await As(Limited, "POST", "/invoices/attachments", "no=XY-1&name=b.csv", "a;b")));
        Assert.Equal(200, (await As(Limited, "POST", "/invoices/attachments", "no=MB-1&name=b.csv", "a;b")).Status);
    }

    [Theory]
    [InlineData("copyNo", "XY-1")]
    [InlineData("correctsNo", "XY-1")]
    [InlineData("copyNo", "NO-1")]
    public async Task ANewInvoiceIsNotMadeFromAP2PlusInvoiceOfAnotherCompany(string field, string number)
    {
        var body = new JsonObject { ["company"] = "MB", ["kind"] = "invoice", [field] = number };
        Assert.Equal("p2plusNoInvoice", Code(await As(Limited, "POST", "/invoices/own", body: body.ToJsonString())));
        Assert.Equal(200, (await AsAdministrator("POST", "/invoices/own", body: body.ToJsonString())).Status);
    }

    [Theory]
    [InlineData("copyId", "missing")]
    [InlineData("correctsId", "missing")]
    public async Task ANewInvoiceIsNotMadeFromAnInvoiceOfAnotherCompany(string field, string code)
    {
        var body = new JsonObject { ["company"] = "MB", ["kind"] = "invoice", [field] = P2PlusOwnInvoiceTests.Id(await Issued("XY")) };
        Assert.Equal(code, Code(await As(Limited, "POST", "/invoices/own", body: body.ToJsonString())));
        Assert.Equal(200, (await AsAdministrator("POST", "/invoices/own", body: body.ToJsonString())).Status);
    }

    [Fact]
    public async Task TheIdInTheBodyIsCheckedWhenTheAddressHasNone() // 1
    {
        var draft = await Draft("XY");
        Assert.Equal("missing", Code(await As(Limited, "PUT", "/invoices/own", body: draft.ToJsonString())));
        Assert.Equal("missing", Code(await As(Limited, "POST", "/invoices/own/preview", body: draft.ToJsonString())));
    }

    [Fact]
    public async Task AnInvoiceCannotBeSavedIntoAnotherCompany() // 5
    {
        var draft = await Draft("MB");
        string id = P2PlusOwnInvoiceTests.Id(draft);
        draft["company"] = "XY";
        Assert.Equal("missing", Code(await As(Limited, "PUT", "/invoices/own", "id=" + id, draft.ToJsonString())));
        var stored = await As(Limited, "GET", "/invoices/own", "id=" + id);
        Assert.Equal("MB", P2PlusOwnInvoiceTests.Json(stored)["invoice"]!["company"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheWorkOnTheOwnCompanyGoesOn()
    {
        var draft = await Draft("MB");
        string id = "id=" + P2PlusOwnInvoiceTests.Id(draft);
        var saved = await As(Limited, "PUT", "/invoices/own", id, draft.ToJsonString());
        Assert.Equal(200, saved.Status);
        Assert.Equal(200, (await As(Limited, "POST", "/invoices/own/issue", id, P2PlusOwnInvoiceTests.Json(saved)["invoice"]!.ToJsonString())).Status);
        Assert.Equal(200, (await As(Limited, "GET", "/invoices/own/file", id + "&v=1&format=pdf")).Status);
        var opened = await As(Limited, "GET", "/p2plus/invoice", "no=MB-1");
        Assert.Equal(200, opened.Status);
        Assert.Equal(200, (await As(Limited, "PUT", "/p2plus/draft", "no=MB-1", P2PlusOwnInvoiceTests.Json(opened)["draft"]!.ToJsonString())).Status);
        var dropped = await As(Limited, "DELETE", "/p2plus/draft", "no=mb-1");
        Assert.True(P2PlusOwnInvoiceTests.Json(dropped)["deleted"]!.GetValue<bool>());
    }

    // ── lists ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheListShowsOnlyTheAssignedCompaniesAndNeverUnassignedInvoices()
    {
        await Draft("MB");
        await Draft("XY");
        Assert.Equal(["MB"], Companies(await As(Limited, "GET", "/invoices")));
        Assert.Equal(["MB"], Companies(await As(Limited, "GET", "/invoices", "company=MB")));
        Assert.Empty(Companies(await As(Limited, "GET", "/invoices", "company=XY")));
        Assert.Empty(Companies(await As(Limited, "GET", "/invoices", "company=")));
        Assert.Equal(["", "MB", "XY"], Companies(await AsAdministrator("GET", "/invoices")));
        Assert.Equal(["", "MB", "XY"], Companies(await As(Free, "GET", "/invoices")));
    }

    [Fact]
    public async Task TheCompaniesAreTheAssignedOnesAndThePageIsTold()
    {
        var limited = await As(Limited, "GET", "/invoices/companies");
        Assert.Equal(["MB"], Codes(limited));
        Assert.True(JsonNode.Parse(limited.Answer)!["restricted"]!.GetValue<bool>());
        var free = await As(Free, "GET", "/invoices/companies");
        Assert.Equal(["XY", "MB"], Codes(free));
        Assert.False(JsonNode.Parse(free.Answer)!["restricted"]!.GetValue<bool>());
    }

    [Theory] // 2, 7
    [InlineData("GONE")]
    [InlineData("")]
    public async Task ARemovedCompanyOrAnEmptyListNeverBecomesAllCompanies(string code)
    {
        await Draft("XY");
        Assign(Limited, code);
        Assert.Empty(Codes(await As(Limited, "GET", "/invoices/companies")));
        Assert.Empty(Companies(await As(Limited, "GET", "/invoices")));
        Assert.Empty(Companies(await As(Limited, "GET", "/invoices", "company=")));
        Assert.False(P2PlusOwnInvoiceTests.Json(await As(Limited, "GET", "/invoices/me"))["p2plus"]!.GetValue<bool>());
        Assert.Equal("noConnector", Code(await As(Limited, "GET", "/p2plus/customers", "q=Exa")));
    }

    [Fact]
    public async Task AnAdministratorSeesEveryCompanyDespiteAList() // 8
    {
        Assert.Equal(["XY", "MB"], Codes(await As(Limited, "GET", "/invoices/companies", roles: Administrator)));
        Assert.Equal(["MB"], Codes(await As(Limited, "GET", "/invoices/companies", roles: [AppRoles.Viewer])));
    }

    [Fact]
    public async Task ACallerNobodyCanNameSeesNothingWhileOthersAreLimited()
    {
        Assert.Empty(Codes(await As(null, "GET", "/invoices/companies")));
        _store.SetAccess(Limited, null);
        Assert.Equal(["XY", "MB"], Codes(await As(null, "GET", "/invoices/companies")));
    }

    [Fact]
    public async Task AChangeCountsFromTheNextCall()
    {
        Assign(Limited, "XY");
        Assert.Equal(["XY"], Codes(await As(Limited, "GET", "/invoices/companies")));
        _store.SetAccess(Limited, null);
        Assert.Equal(["XY", "MB"], Codes(await As(Limited, "GET", "/invoices/companies")));
    }

    // ── the Companies page ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SavingTheCompaniesKeepsTheOnesThePersonDoesNotSee() // 3, 13
    {
        string hidden = JsonSerializer.Serialize(_store.Load()[0]);
        var mine = Company("MB", "plant:17");
        mine.Name = "Renamed GmbH";
        Assert.Equal(200, (await As(Limited, "PUT", "/invoices/companies", body: new[] { mine })).Status);
        var stored = _store.Load();
        Assert.Equal(["XY", "MB"], stored.Select(c => c.Code));
        Assert.Equal(hidden, JsonSerializer.Serialize(stored[0]));
        Assert.Equal("Renamed GmbH", stored[1].Name);
        Assert.Equal(["MB"], _store.Access()[Limited].Companies);
    }

    [Theory] // 4
    [InlineData("XY")]
    [InlineData("xy ")]
    [InlineData("NEW")]
    public async Task ALimitedPersonAddsNoCompanyAndTakesNoCode(string code)
    {
        string before = File.ReadAllText(_store.File);
        var refused = await As(Limited, "PUT", "/invoices/companies", body: new[] { Company("MB", "plant:17"), Company(code, "plant:19") });
        Assert.Equal((403, "companyLimited"), (refused.Status, Code(refused)));
        Assert.Equal(before, File.ReadAllText(_store.File));
    }

    // ── the settings file ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFileWithoutAssignmentsShowsEverythingAsBefore() // 11
    {
        _store.SetAccess(Limited, null);
        Assert.DoesNotContain("CompanyAccess", File.ReadAllText(_store.File));
        Assert.Equal(["", "MB", "XY"], Companies(await As(Limited, "GET", "/invoices")));
    }

    [Theory] // 12
    [InlineData("{ broken")]
    [InlineData("""{ "HiveBDC": { "P2Plus": { "Companies": [ { "Code": "XY" } ], "CompanyAccess": [ "entra:t1:limited" ] } } }""")]
    public async Task AFileThatCannotBeReadFailsTheCall(string text)
    {
        File.WriteAllText(_store.File, text);
        await Assert.ThrowsAnyAsync<Exception>(() => As(Limited, "GET", "/invoices/companies"));
    }

    [Fact]
    public void TwoAdministratorsAtOnceLoseNoChange() // 10
    {
        Parallel.For(0, 40, i =>
        {
            if (i % 4 == 0) _store.Save(_store.Load());
            else Assign("entra:t1:p" + i, "MB");
        });
        Assert.Equal(31, _store.Access().Count);
        Assert.Equal(["XY", "MB"], _store.Load().Select(c => c.Code));
    }

    [Fact]
    public void ALimitedPersonStaysLimitedWhileOtherChangesRewriteTheFile()
    {
        Assign(Limited, "MB");
        int unlimited = 0;

        Parallel.For(0, 400, i =>
        {
            if (i % 4 == 0) _store.Save(_store.Load());
            else if (!_store.Access().ContainsKey(Limited) || _store.Load().Count != 2) Interlocked.Increment(ref unlimited);
        });

        Assert.Equal(0, unlimited);
    }

    [Fact]
    public async Task WithoutSignInTheWindowsAccountHasTheCompanies()
    {
        Assign(CompanyAccess.ForWindowsAccount(@"EXAMPLE\Clerk"), "MB");
        var options = new P2PlusOptions();
        string db = Path.Combine(_dir, "local.db");
        var api = new EditorApi(new TwoPlants(), new DraftStore(db), () => true, options, _store, null, new OwnInvoiceStore(db));
        Task<ApiCall> Ask() => P2PlusOwnInvoiceTests.Call(api, "GET", "/invoices/companies", user: "clerk", person: CompanyAccess.ForWindowsAccount("clerk"));
        Assert.Equal(["MB"], Codes(await Ask()));
        options.Roles[AppRoles.Administrator] = [@"EXAMPLE\clerk"];
        Assert.Equal(["XY", "MB"], Codes(await Ask()));
    }

    /// <summary>P2Plus with one invoice per plant: 17 (MB), 18 (XY) and 99, which no company claims. Numbers match like SQL Server's: case ignored.</summary>
    private sealed class TwoPlants : IP2PlusSource
    {
        private static readonly Dictionary<string, string> Plants = new(StringComparer.OrdinalIgnoreCase) { ["MB-1"] = "17", ["XY-1"] = "18", ["NO-1"] = "99" };

        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<InvoiceSummary>>(Plants.Select(p =>
                new InvoiceSummary(p.Key, p.Value + p.Key, "invoice", new DateOnly(2026, 1, 1), "Other", "", 1m) { Plant = p.Value }).ToList());

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct)
        {
            string? number = Plants.Keys.FirstOrDefault(k => string.Equals(k, invoiceNo, StringComparison.OrdinalIgnoreCase));
            if (number is null) return Task.FromResult<P2PlusInvoiceRecord?>(null);
            return Task.FromResult<P2PlusInvoiceRecord?>(new P2PlusInvoiceRecord
            {
                Invoice = P2PlusRow.Of(("RECHNUNG", number), ("AOWERK", Plants[number]), ("AOZIELGRP", "X"), ("AOPRODGRP", ""), ("ART", "R"),
                    ("DATUM", new DateTime(2026, 4, 14)), ("BRUTTO", 119m), ("ADRESSE", "K1"), ("PROJEKT", "P-1")),
                Positions = [P2PlusRow.Of(("POSITION", 3), ("NAME", "Item"), ("MENGE", 1m), ("VKME", "Stk"), ("STKERLOES", 100m), ("ERLOES", 100m),
                    ("UST", 19m), ("USTPREIS", 19m), ("ARTIKEL", "A"), ("TEXT", ""))],
                BillTo = P2PlusRow.Of(("ADRESSE", "K1"), ("FIRMA1", "Example GmbH"), ("STRASSE", "Weg 1"), ("PLZ", "54321"), ("ORT", "Stadt"), ("LAND", "D")),
            });
        }

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }
}