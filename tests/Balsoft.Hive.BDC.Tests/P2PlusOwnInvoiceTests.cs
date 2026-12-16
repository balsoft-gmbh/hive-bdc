using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Invoices made in Hive BDC (design 2026-12-06 p2plus-new-invoices): the number range, issuing in one transaction,
/// the roles and the kept versions. One test per failure case N1 to N14 where it applies. Data is fictitious.
/// </summary>
public sealed class P2PlusOwnInvoiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-own-" + Guid.NewGuid());
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeSource _source = new();

    public P2PlusOwnInvoiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    internal static P2PlusCompany Company(string code = "MB", string pattern = "H-{yyyy}-{nnnn}", bool fullSeller = true, bool p2plus = true) => new()
    {
        Code = code, Name = code + " GmbH", Match = [], NumberPattern = pattern, Connectors = p2plus ? ["p2plus"] : [],
        Seller = fullSeller
            ? new(StringComparer.OrdinalIgnoreCase)
            {
                ["BT-27"] = code + " GmbH", ["BT-35"] = "Musterweg 1", ["BT-38"] = "12345", ["BT-37"] = "Musterstadt", ["BT-40"] = "DE",
                ["BT-31"] = "DE123456789", ["BT-84"] = "DE89370400440532013000", ["BT-86"] = "COBADEFFXXX",
            }
            : new(StringComparer.OrdinalIgnoreCase) { ["BT-27"] = code + " GmbH" },
    };

    private string Db => Path.Combine(_dir, "drafts.db");

    private EditorApi Api(Dictionary<string, List<string>>? roles = null, params P2PlusCompany[] companies)
    {
        var store = new CompanyStore(Path.Combine(_dir, "editor.settings.json"));
        if (companies.Length > 0) store.Save(companies.ToList());
        else if (store.Load().Count == 0) store.Save([Company()]);
        return new EditorApi(_source, new DraftStore(Db), () => true, new P2PlusOptions { Roles = roles ?? new(StringComparer.OrdinalIgnoreCase) }, store, _clock,
            new OwnInvoiceStore(Db, _clock));
    }

    internal static async Task<ApiCall> Call(EditorApi api, string method, string path, string query = "", object? body = null, string user = "clerk",
        IReadOnlyCollection<string>? roles = null, string? person = null)
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        string json = body switch { null => "", string s => s, _ => JsonSerializer.Serialize(body, DraftStore.Json) };
        var call = new ApiCall(method, path, q, json) { RawBody = Encoding.UTF8.GetBytes(json), User = user, Roles = roles, Person = person };
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return call;
    }

    internal static JsonNode Json(ApiCall call) => JsonNode.Parse(Encoding.UTF8.GetString(call.Answer))!;

    /// <summary>A new invoice with buyer, date and one position, ready to issue; returns the invoice as the page sends it.</summary>
    internal static async Task<JsonObject> Ready(EditorApi api, string date = "2026-12-02", string company = "MB", IReadOnlyCollection<string>? roles = null)
    {
        var created = await Call(api, "POST", "/invoices/own", body: new { company, kind = "invoice" }, roles: roles);
        Assert.Equal(200, created.Status);
        var invoice = Json(created)["invoice"]!.AsObject();
        invoice["buyer"] = new JsonObject { ["name"] = "Example GmbH", ["street"] = "Weg 1", ["postcode"] = "54321", ["city"] = "Stadt", ["country"] = "DE", ["nameLines"] = 1 };
        var draft = invoice["draft"]!.AsObject();
        draft["date"] = date;
        draft["recipient"] = new JsonArray("Example GmbH", "Weg 1", "54321 Stadt");
        draft["contact"] = new JsonObject { ["name"] = "Eva Muster", ["phone"] = "+49 1234 5678", ["email"] = "eva@example.test" };
        draft["positions"] = new JsonArray(new JsonObject
        {
            ["position"] = 1, ["text"] = "Leistung", ["quantity"] = 1, ["unit"] = "Stk", ["unitPrice"] = 100, ["vatRate"] = 19,
            ["source"] = "manual", ["included"] = true,
        });
        return invoice;
    }

    internal static string Id(JsonObject invoice) => invoice["id"]!.GetValue<string>();

    private static Task<ApiCall> Issue(EditorApi api, JsonObject invoice, string user = "clerk")
        => Call(api, "POST", "/invoices/own/issue", "id=" + Id(invoice), invoice.ToJsonString(), user);

    // ── number range ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void APatternPrintsTheDateAndTheCounterAndCountsPerPeriod()
    {
        Assert.Equal("B2611/06", NumberRange.Format("B{yy}{MM}/{nn}", new DateOnly(2026, 11, 30), 6));
        Assert.Equal("H-2026-0042", NumberRange.Format("H-{yyyy}-{nnnn}", new DateOnly(2026, 1, 1), 42));
        Assert.Equal("B2611/{n}", NumberRange.Period("B{yy}{MM}/{nn}", new DateOnly(2026, 11, 30)));
        Assert.NotEqual(NumberRange.Period("B{yy}{MM}/{nn}", new DateOnly(2026, 11, 30)), NumberRange.Period("B{yy}{MM}/{nn}", new DateOnly(2026, 12, 1)));
        Assert.Equal(99, NumberRange.Last("B{yy}{MM}/{nn}"));
    }

    [Theory]
    [InlineData("H-{yyyy}", "counter")]
    [InlineData("H-{nn}-{nn}", "counter")]
    [InlineData("H-{dd}-{nn}", "unknown part")]
    [InlineData("H {nn}", "character")]
    [InlineData("H-{nn", "without")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ-{nnnnnnn}", "longer")]
    public void ABrokenPatternIsRefusedWithTheReason(string pattern, string reason) // N5
        => Assert.Contains(reason, NumberRange.Problem(pattern));

    [Theory]
    [InlineData("B{yy}{MM}/{nn}", "B2611/10", 10L)]
    [InlineData("B{yy}{MM}/{nn}", "b2611/06", 6L)]
    [InlineData("B{yy}{MM}/{nn}", "B2612/10", null)] // another month
    [InlineData("B{yy}{MM}/{nn}", "B2611/100", null)]
    [InlineData("B{yy}{MM}/{nn}", "X1", null)]
    [InlineData("", "B2611/10", null)]
    public void TheCounterIsReadBackFromANumberOfTheRange(string pattern, string number, long? counter)
        => Assert.Equal(counter, NumberRange.CounterOf(pattern, new DateOnly(2026, 11, 30), number));

    [Fact]
    public async Task TheCompaniesPageAllowsTheSameRangeTwiceAndRefusesARangeWithoutCounter() // N5
    {
        var api = Api();
        var same = await Call(api, "PUT", "/invoices/companies", body: new[] { Company("MB"), Company("XY", "H-2026-{nnnn}") });
        Assert.Equal(200, same.Status);
        var noCounter = await Call(api, "PUT", "/invoices/companies", body: new[] { Company("MB", "H-{yyyy}") });
        Assert.Equal(400, noCounter.Status);
        var fine = await Call(api, "PUT", "/invoices/companies", body: new[] { Company("MB"), Company("XY", "B{yy}{MM}/{nn}") });
        Assert.Equal(200, fine.Status);
        Assert.Equal("B{yy}{MM}/{nn}", Json(fine)["companies"]![1]!["numberPattern"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACompanyColorIsSavedForEveryoneAndOnlyAsHex()
    {
        var api = Api();
        var bad = Company("MB");
        bad.Color = "blue";
        var refused = await Call(api, "PUT", "/invoices/companies", body: new[] { bad });
        Assert.Equal(400, refused.Status);
        Assert.Contains("is not a color", Json(refused)["error"]!.GetValue<string>());
        var good = Company("MB");
        good.Color = " #1f6fb2 ";
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/companies", body: new[] { good })).Status);
        var listed = await Call(api, "GET", "/invoices/companies", user: "clerk");
        Assert.Equal("#1F6FB2", Json(listed)["companies"]![0]!["color"]!.GetValue<string>());
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/companies", body: new[] { Company("MB") })).Status);
        Assert.Equal("", Json(await Call(api, "GET", "/invoices/companies"))["companies"]![0]!["color"]!.GetValue<string>());
    }

    // ── issue ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IssuingTakesTheNextNumberAndKeepsThePdfAndTheEInvoices()
    {
        var api = Api();
        var first = await Issue(api, await Ready(api));
        Assert.True(first.Status == 200, Encoding.UTF8.GetString(first.Answer));
        var issued = Json(first)["invoice"]!;
        Assert.Equal("H-2026-0001", issued["number"]!.GetValue<string>());
        Assert.Equal("issued", issued["status"]!.GetValue<string>());
        Assert.Equal("clerk", issued["issuedBy"]!.GetValue<string>());
        var versions = Json(first)["versions"]!.AsArray();
        Assert.Single(versions);
        Assert.True(versions[0]!["zugferd"]!.GetValue<bool>());
        Assert.NotNull(versions[0]!["xrechnung"]); // the console reads this name for the XRechnung download

        var pdf = await Call(api, "GET", "/invoices/own/file", $"id={issued["id"]}&v=1&format=pdf");
        Assert.Equal(200, pdf.Status);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf.Answer, 0, 4));
        Assert.Equal("H-2026-0001.pdf", pdf.FileName);
        var zugferd = await Call(api, "GET", "/invoices/own/file", $"id={issued["id"]}&v=1&format=zugferd");
        Assert.Contains("/EmbeddedFile", Encoding.Latin1.GetString(zugferd.Answer));

        var second = await Issue(api, await Ready(api));
        Assert.Equal("H-2026-0002", Json(second)["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheNumberComesFromTheInvoiceDatesPeriod() // N13
    {
        var api = Api(null, Company("MB", "B{yy}{MM}/{nn}"));
        var november = await Issue(api, await Ready(api, date: "2026-11-30"));
        Assert.Equal("B2611/01", Json(november)["invoice"]!["number"]!.GetValue<string>());
        var december = await Issue(api, await Ready(api, date: "2026-12-02"));
        Assert.Equal("B2612/01", Json(december)["invoice"]!["number"]!.GetValue<string>());
        var november2 = await Issue(api, await Ready(api, date: "2026-11-29"));
        Assert.Equal("B2611/02", Json(november2)["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task ParallelIssuesGetDistinctNumbersWithoutGaps() // N1
    {
        var api = Api();
        var ready = new List<JsonObject>();
        for (int i = 0; i < 20; i++) ready.Add(await Ready(api));
        var calls = await Task.WhenAll(ready.Select(r => Task.Run(() => Issue(api, r))));
        Assert.All(calls, c => Assert.Equal(200, c.Status));
        var numbers = calls.Select(c => Json(c)["invoice"]!["number"]!.GetValue<string>()).OrderBy(n => n).ToList();
        Assert.Equal(Enumerable.Range(1, 20).Select(n => $"H-2026-{n:0000}"), numbers);
    }

    [Fact]
    public async Task AFailedEInvoiceCheckIssuesNothingAndGivesTheNumberBack() // N2
    {
        var api = Api(null, Company("MB", fullSeller: false));
        var invoice = await Ready(api);
        var failed = await Issue(api, invoice);
        Assert.Equal(422, failed.Status);
        Assert.Contains("nothing was issued", Json(failed)["error"]!.GetValue<string>());
        var stored = Json(await Call(api, "GET", "/invoices/own", "id=" + Id(invoice)))["invoice"]!;
        Assert.Equal("draft", stored["status"]!.GetValue<string>());
        Assert.Equal("", stored["number"]!.GetValue<string>());

        var fixedApi = Api(null, Company("MB"));
        var again = await Issue(fixedApi, invoice);
        Assert.Equal("H-2026-0001", Json(again)["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task ANumberThatExistsInP2PlusIsRefusedAndNotUsed() // N3
    {
        var api = Api();
        _source.Known = ["H-2026-0001"];
        var invoice = await Ready(api);
        var refused = await Issue(api, invoice);
        Assert.Equal(409, refused.Status);
        Assert.Contains("exists in P2Plus", Json(refused)["error"]!.GetValue<string>());
        _source.Known = [];
        Assert.Equal("H-2026-0001", Json(await Issue(api, invoice))["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutP2PlusTheIssueStopsAndTheDraftStays() // N4
    {
        var api = Api();
        var invoice = await Ready(api);
        _source.Down = true;
        var refused = await Issue(api, invoice);
        Assert.Equal(503, refused.Status);
        Assert.Contains("nothing was issued", Json(refused)["error"]!.GetValue<string>());
        _source.Down = false;
        Assert.Equal("H-2026-0001", Json(await Issue(api, invoice))["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task AFullRangeRefusesTheIssueInsteadOfWrapping() // N5
    {
        var api = Api(null, Company("MB", "T{n}"));
        for (int i = 1; i <= 9; i++) Assert.Equal($"T{i}", Json(await Issue(api, await Ready(api)))["invoice"]!["number"]!.GetValue<string>());
        var full = await Issue(api, await Ready(api));
        Assert.Equal(409, full.Status);
        Assert.Contains("number range is full", Json(full)["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACompanyWithoutRangeCannotIssue()
    {
        var api = Api(null, Company("MB", ""));
        var invoice = await Ready(api);
        var answer = Json(await Call(api, "GET", "/invoices/own", "id=" + Id(invoice)));
        Assert.Contains(answer["companyProblems"]!.AsArray(), p => p!.GetValue<string>().Contains("no number range"));
        var refused = await Issue(api, invoice);
        Assert.Equal(400, refused.Status);
        Assert.Contains("no number range", Json(refused)["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnIncompleteInvoiceSaysWhatIsMissing()
    {
        var api = Api();
        var created = Json(await Call(api, "POST", "/invoices/own", body: new { company = "MB", kind = "invoice" }))["invoice"]!.AsObject();
        var refused = await Issue(api, created);
        Assert.Equal(400, refused.Status);
        string error = Json(refused)["error"]!.GetValue<string>();
        Assert.Contains("buyer's name", error);
        Assert.Contains("no position", error);
    }

    // ── after issue ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task OnlyTheRoleChangesAnIssuedInvoiceAndAlwaysWithAReason() // N6, N7
    {
        var roles = new Dictionary<string, List<string>> { [EditorRoles.EditIssued] = ["DOMAIN\\Boss"] };
        var api = Api(roles);
        var issued = Json(await Issue(api, await Ready(api)))["invoice"]!.AsObject();
        issued["draft"]!["subject"] = new JsonArray("Neuer Betreff");

        var save = await Call(api, "PUT", "/invoices/own", "id=" + Id(issued), issued.ToJsonString());
        Assert.Equal(409, save.Status);
        var clerk = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = "Betreff" }, user: "clerk");
        Assert.Equal(403, clerk.Status);
        var noReason = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = " " }, user: "boss");
        Assert.Equal(400, noReason.Status);

        var changed = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = "Betreff korrigiert" }, user: "boss");
        Assert.True(changed.Status == 200, Encoding.UTF8.GetString(changed.Answer));
        var answer = Json(changed);
        Assert.Equal("H-2026-0001", answer["invoice"]!["number"]!.GetValue<string>());
        Assert.Equal(2, answer["invoice"]!["issue"]!.GetValue<int>());
        Assert.Equal("Betreff korrigiert", answer["invoice"]!["changes"]![0]!["reason"]!.GetValue<string>());
        Assert.Equal(2, answer["versions"]!.AsArray().Count);
        var first = Json(await Call(api, "GET", "/invoices/own/version", $"id={Id(issued)}&v=1"));
        Assert.Empty(first["draft"]!["subject"]!.AsArray());
    }

    [Fact]
    public async Task WithoutRolesEveryoneIssuesAndNobodyChangesAnIssuedInvoice() // N12
    {
        var api = Api();
        var me = Json(await Call(api, "GET", "/invoices/me"));
        Assert.True(me["issue"]!.GetValue<bool>());
        Assert.True(me["manageCompanies"]!.GetValue<bool>());
        Assert.True(me["write"]!.GetValue<bool>());
        Assert.False(me["signedIn"]!.GetValue<bool>());
        Assert.False(me["editIssued"]!.GetValue<bool>());
        var issued = Json(await Issue(api, await Ready(api)))["invoice"]!.AsObject();
        var change = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = "x" });
        Assert.Equal(403, change.Status);
    }

    [Fact]
    public async Task IssueAndCompanyRolesAreCheckedByTheService()
    {
        var api = Api(new Dictionary<string, List<string>> { [EditorRoles.Issue] = ["boss"], [EditorRoles.ManageCompanies] = ["admin"] });
        var invoice = await Ready(api);
        Assert.Equal(403, (await Issue(api, invoice, user: "clerk")).Status);
        Assert.Equal(200, (await Issue(api, invoice, user: "Boss")).Status);
        Assert.Equal(403, (await Call(api, "PUT", "/invoices/companies", body: new[] { Company() }, user: "clerk")).Status);
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/companies", body: new[] { Company() }, user: "admin")).Status);
    }

    [Fact]
    public async Task ASaveFromAnOlderWindowIsRefused() // N8
    {
        var api = Api();
        var invoice = await Ready(api);
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/own", "id=" + Id(invoice), invoice.ToJsonString())).Status);
        var stale = await Call(api, "PUT", "/invoices/own", "id=" + Id(invoice), invoice.ToJsonString());
        Assert.Equal(409, stale.Status);
        Assert.Equal(409, (await Issue(api, invoice)).Status);
    }

    [Fact]
    public async Task ADraftCanBeDeletedAnIssuedInvoiceCannot() // N9
    {
        var api = Api();
        var draft = await Ready(api);
        Assert.Equal(200, (await Call(api, "DELETE", "/invoices/own", "id=" + Id(draft))).Status);
        Assert.Equal(404, (await Call(api, "GET", "/invoices/own", "id=" + Id(draft))).Status);
        var issued = Json(await Issue(api, await Ready(api)))["invoice"]!.AsObject();
        Assert.Equal("H-2026-0001", issued["number"]!.GetValue<string>());
        Assert.Equal(405, (await Call(api, "DELETE", "/invoices/own", "id=" + Id(issued))).Status);
    }

    [Fact]
    public async Task TheKeptFilesStayWhenTheCompanyChangesLater() // N10
    {
        var api = Api();
        var issued = Json(await Issue(api, await Ready(api)))["invoice"]!.AsObject();
        byte[] before = (await Call(api, "GET", "/invoices/own/file", $"id={Id(issued)}&v=1&format=pdf")).Answer;
        var renamed = Company();
        renamed.Seller["BT-27"] = "Renamed GmbH";
        var later = Api(null, renamed);
        byte[] after = (await Call(later, "GET", "/invoices/own/file", $"id={Id(issued)}&v=1&format=pdf")).Answer;
        Assert.Equal(before, after);
    }

    [Fact]
    public void AnOlderDraftsFileGetsTheNewTablesAndKeepsItsDrafts() // N14
    {
        using (var conn = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE p2plus_drafts (invoice_no TEXT NOT NULL PRIMARY KEY COLLATE NOCASE, version INTEGER NOT NULL, body TEXT NOT NULL, saved_at TEXT NOT NULL);
                INSERT INTO p2plus_drafts VALUES ('M-1', 3, '{"shape":1,"invoiceNo":"M-1"}', '2026-12-01');
                """;
            cmd.ExecuteNonQuery();
        }
        var own = new OwnInvoiceStore(Db, _clock);
        Assert.Empty(own.All());
        Assert.Equal(3, new DraftStore(Db).Load("M-1")!.Version);
    }

    // ── create, copy, list ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACopyOfAP2PlusInvoiceTakesBuyerAndPositionsButNoLinks() // N11
    {
        var api = Api();
        var created = await Call(api, "POST", "/invoices/own", body: new { company = "MB", kind = "invoice", copyNo = "M-2026-AR-00042" });
        Assert.Equal(200, created.Status);
        var invoice = Json(created)["invoice"]!;
        Assert.Equal("Example GmbH", invoice["buyer"]!["name"]!.GetValue<string>());
        Assert.Equal("K1", invoice["customerNo"]!.GetValue<string>());
        Assert.Equal("manual", invoice["draft"]!["positions"]![0]!["source"]!.GetValue<string>());
        Assert.Empty(invoice["draft"]!["deductions"]!.AsArray());
        Assert.Equal("Rechnung", invoice["draft"]!["title"]!.GetValue<string>());
        Assert.Equal("2026-12-02", invoice["draft"]!["date"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACopyTakesTheReferencesAndTheCustomerContactButNotTheServicePeriod() // H6
    {
        var api = Api();
        var invoice = await Ready(api);
        var draft = invoice["draft"]!.AsObject();
        draft["contractNo"] = "V-1";
        draft["tenderNo"] = "T-2";
        draft["customerOrderNo"] = "A-3";
        draft["periodStart"] = "2026-01-01";
        draft["periodEnd"] = "2026-03-31";
        draft["remark"] = "Davon war ein Teil fällig.";
        draft["customerContact"] = new JsonObject { ["name"] = "Petra Kunde", ["phone"] = "0789", ["email"] = "p@example.test" };
        Assert.Equal(200, (await Issue(api, invoice)).Status);
        var copy = Json(await Call(api, "POST", "/invoices/own", body: new { company = "MB", kind = "invoice", copyId = Id(invoice) }))["invoice"]!["draft"]!;
        Assert.Equal(["V-1", "T-2", "A-3"], new[] { "contractNo", "tenderNo", "customerOrderNo" }.Select(k => copy[k]!.GetValue<string>()));
        Assert.Equal("Petra Kunde", copy["customerContact"]!["name"]!.GetValue<string>());
        Assert.Null(copy["periodStart"]);
        Assert.Null(copy["periodEnd"]);
        Assert.Equal("", copy["remark"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACorrectionNamesTheInvoiceItCorrects()
    {
        var api = Api();
        var issued = Json(await Issue(api, await Ready(api)))["invoice"]!.AsObject();
        var draftOnly = await Ready(api);
        Assert.Equal(400, (await Call(api, "POST", "/invoices/own", body: new { company = "MB", correctsId = Id(draftOnly) })).Status);
        var correction = Json(await Call(api, "POST", "/invoices/own", body: new { company = "MB", correctsId = Id(issued) }))["invoice"]!;
        Assert.Equal("correction", correction["kind"]!.GetValue<string>());
        Assert.Equal("H-2026-0001", correction["correctedNumber"]!.GetValue<string>());
        Assert.Equal("Rechnungskorrektur", correction["draft"]!["title"]!.GetValue<string>());
        Assert.Equal("Example GmbH", correction["buyer"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheListShowsTheCompanysHiveInvoicesAndSearchesThem()
    {
        var api = Api(null, Company("MB"), Company("XY", "X-{yyyy}-{nnnn}"));
        await Issue(api, await Ready(api));
        await Ready(api);
        await Ready(api, company: "XY");
        var mb = Json(await Call(api, "GET", "/invoices", "q=&company=MB")).AsArray().Where(r => r!["source"]!.GetValue<string>() == "hive").ToList();
        Assert.Equal(2, mb.Count);
        var drafts = Json(await Call(api, "GET", "/invoices", "q=Draft&company=MB")).AsArray().Where(r => r!["source"]!.GetValue<string>() == "hive").ToList();
        Assert.Single(drafts);
        var byNumber = Json(await Call(api, "GET", "/invoices", "q=2026-0001&company=MB")).AsArray().Where(r => r!["source"]!.GetValue<string>() == "hive").ToList();
        Assert.Equal("H-2026-0001", Assert.Single(byNumber)!["invoiceNo"]!.GetValue<string>());
        var byGross = Json(await Call(api, "GET", "/invoices", "q=119,00&company=MB")).AsArray().Where(r => r!["source"]!.GetValue<string>() == "hive").ToList();
        Assert.Equal("H-2026-0001", Assert.Single(byGross)!["invoiceNo"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheDraftPreviewPrintsWithoutANumber()
    {
        var api = Api();
        var invoice = await Ready(api);
        var preview = await Call(api, "POST", "/invoices/own/preview", $"id={Id(invoice)}&keep=1", invoice.ToJsonString());
        Assert.True(preview.Status == 200, Encoding.UTF8.GetString(preview.Answer));
        string id = Json(preview)["id"]!.GetValue<string>();
        var pdf = await Call(api, "GET", "/invoices/preview", "id=" + id);
        Assert.Equal("ENTWURF.pdf", pdf.FileName);
    }

    [Fact]
    public async Task TheBuyerSearchAsksP2Plus()
    {
        var api = Api();
        var hits = Json(await Call(api, "GET", "/p2plus/customers", "q=Exa")).AsArray();
        Assert.Equal("K1", Assert.Single(hits)!["customerNo"]!.GetValue<string>());
        Assert.Empty(Json(await Call(api, "GET", "/p2plus/customers", "q=E")).AsArray());
    }

    [Fact]
    public void TheCustomerSearchNamesItsColumnsAndNeverReadsThePassword()
    {
        Assert.DoesNotContain("*", P2PlusReader.CustomerSearchSql.Replace("COUNT(*)", ""));
        Assert.DoesNotContain("PASSWORT", P2PlusReader.CustomerSearchSql);
    }

    // ── fakes ──────────────────────────────────────────────────────────────────────────────────

    internal sealed class FakeSource : IP2PlusSource
    {
        public List<string> Known { get; set; } = [];
        public bool Down { get; set; }

        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
        {
            if (Down) throw new P2PlusUnavailableException("The P2Plus database is not reachable.");
            return Task.FromResult<IReadOnlyList<InvoiceSummary>>(Known.Where(k => k.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Select(k => new InvoiceSummary("M-" + k, k, "invoice", new DateOnly(2026, 1, 1), "Other", "", 1m)).ToList());
        }

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => Task.FromResult<P2PlusInvoiceRecord?>(
            new P2PlusInvoiceRecord
            {
                Invoice = P2PlusRow.Of(("RECHNUNG", invoiceNo), ("AOWERK", "17"), ("AOZIELGRP", "X"), ("AOPRODGRP", ""), ("ART", "R"),
                    ("DATUM", new DateTime(2026, 4, 14)), ("BRUTTO", 119m), ("ADRESSE", "K1"), ("PROJEKT", "P-1")),
                Positions = [P2PlusRow.Of(("POSITION", 3), ("NAME", "Item"), ("MENGE", 1m), ("VKME", "Stk"), ("STKERLOES", 100m), ("ERLOES", 100m),
                    ("UST", 19m), ("USTPREIS", 19m), ("ARTIKEL", "A"), ("TEXT", ""))],
                BillTo = P2PlusRow.Of(("ADRESSE", "K1"), ("FIRMA1", "Example GmbH"), ("STRASSE", "Weg 1"), ("PLZ", "54321"), ("ORT", "Stadt"), ("LAND", "D")),
            });

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<CustomerHit>> SearchCustomersAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<CustomerHit>>([new CustomerHit("K1", "Example GmbH", ["Example GmbH", "Weg 1", "54321 Stadt"],
                new AddressView("Example GmbH", "Weg 1", "54321", "Stadt", "DE"))]);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // ── connector ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACompanyWithoutTheConnectorNeverAsksP2Plus() // C1
    {
        var api = Api(null, Company("MB", p2plus: false));
        _source.Down = true;
        var status = Json(await Call(api, "GET", "/p2plus/status"));
        Assert.Equal("unused", status["database"]!.GetValue<string>());
        var issued = await Issue(api, await Ready(api));
        Assert.Equal(200, issued.Status);
        var list = await Call(api, "GET", "/invoices", "q=&company=MB");
        Assert.Equal(200, list.Status);
        Assert.All(Json(list).AsArray(), r => Assert.Equal("hive", r!["source"]!.GetValue<string>()));
        Assert.False(Json(await Call(api, "GET", "/invoices/me"))["p2plus"]!.GetValue<bool>());
    }

    [Fact]
    public async Task P2PlusRoutesRefuseACompanyWithoutTheConnector() // C2
    {
        var api = Api(null, Company("MB", p2plus: false), Company("SB", "S-{yyyy}-{nnnn}"));
        var customers = await Call(api, "GET", "/p2plus/customers", "q=Exa&company=MB");
        Assert.Equal(400, customers.Status);
        Assert.Equal("noConnector", Json(customers)["code"]!.GetValue<string>());
        Assert.Equal(400, (await Call(api, "POST", "/invoices/own", body: new { company = "MB", copyNo = "M-1" })).Status);
        Assert.Equal(200, (await Call(api, "GET", "/p2plus/customers", "q=Exa&company=SB")).Status);
        Assert.Equal(200, (await Call(api, "POST", "/invoices/own", body: new { company = "SB", copyNo = "M-1" })).Status);
    }

    [Fact]
    public void MatchRulesCountOnlyWithTheConnector()
    {
        var plain = Company("MB", p2plus: false);
        plain.Match = ["*"];
        var sb = Company("SB", "S-{yyyy}-{nnnn}");
        sb.Match = ["17C"];
        Assert.Empty(P2PlusCompanies.Validate([plain, sb]));
        Assert.Equal("SB", P2PlusCompanies.For([plain, sb], "17C10001", "17").Company?.Code);
        Assert.Null(P2PlusCompanies.For([plain, sb], "11CG0042", "11").Company);
        var legacy = new P2PlusCompany { Code = "OLD", Match = ["*"] };
        Assert.True(P2PlusCompanies.HasP2Plus(legacy));
    }

    // ── Entra roles ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SignedInTheTokensRolesDecideAndTheSettingsListsDoNot()
    {
        var api = Api(new Dictionary<string, List<string>> { [EditorRoles.Issue] = ["clerk"] });
        var invoice = await Ready(api);
        string[] reader = [EditorRoles.Read];
        Assert.Equal(200, (await Call(api, "GET", "/invoices", "q=", roles: reader)).Status);
        var save = await Call(api, "PUT", "/invoices/own", "id=" + Id(invoice), invoice.ToJsonString(), roles: reader);
        Assert.Equal(403, save.Status);
        Assert.Equal("roleEntra", Json(save)["code"]!.GetValue<string>());
        Assert.Equal(403, (await Call(api, "POST", "/invoices/own/issue", "id=" + Id(invoice), invoice.ToJsonString(), roles: [EditorRoles.Write])).Status);
        Assert.Equal(200, (await Call(api, "POST", "/invoices/own/issue", "id=" + Id(invoice), invoice.ToJsonString(), roles: [EditorRoles.Issue])).Status);
        Assert.Equal(403, (await Call(api, "GET", "/invoices", "q=", roles: [])).Status); // E4
        Assert.Equal(403, (await Call(api, "PUT", "/invoices/companies", body: new[] { Company() }, roles: [EditorRoles.Write])).Status);
    }

    [Fact]
    public async Task AFinanceUserSavesDraftsButCannotIssueAndAFinanceManagerCan()
    {
        var api = Api();
        var invoice = await Ready(api);
        string[] user = AppRoles.Expand([AppRoles.FinanceUser]).ToArray();
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/own", "id=" + Id(invoice), invoice.ToJsonString(), roles: user)).Status);
        var refused = await Call(api, "POST", "/invoices/own/issue", "id=" + Id(invoice), invoice.ToJsonString(), roles: [AppRoles.FinanceUser]);
        Assert.Equal(403, refused.Status);
        var me = Json(await Call(api, "GET", "/invoices/me", roles: [AppRoles.FinanceUser]));
        Assert.False(me["issue"]!.GetValue<bool>());
        Assert.True(me["write"]!.GetValue<bool>());
        var other = await Ready(api);
        Assert.Equal(200, (await Call(api, "POST", "/invoices/own/issue", "id=" + Id(other), other.ToJsonString(), roles: [AppRoles.FinanceManager])).Status);
    }

    // ── XRechnung beside ZUGFeRD ───────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, List<string>> Boss = new(StringComparer.OrdinalIgnoreCase) { [EditorRoles.EditIssued] = ["boss"] };

    private static Task<ApiCall> AddXRechnung(EditorApi api, JsonNode invoice, params (string Term, string Value)[] fields)
        => AddXRechnung(api, invoice, "clerk", null, fields);

    private static Task<ApiCall> AddXRechnung(EditorApi api, JsonNode invoice, string user, IReadOnlyCollection<string>? roles, params (string Term, string Value)[] fields)
        => Call(api, "POST", "/invoices/own/xrechnung", "id=" + Id(invoice.AsObject()),
            new { version = invoice["version"]!.GetValue<long>(), fields = fields.ToDictionary(f => f.Term, f => f.Value) }, user, roles);

    private static string[] Codes(ApiCall call) => Json(call)["messages"]!.AsArray().Select(m => m!["code"]!.GetValue<string>()).ToArray();

    private static string[] Needs(ApiCall call) => Json(call)["xrechnungNeeds"]!.AsArray().Select(t => t!.GetValue<string>()).ToArray();

    private static async Task<byte[]?> Kept(EditorApi api, JsonNode invoice, string format, int version = 1)
        => await Call(api, "GET", "/invoices/own/file", $"id={Id(invoice.AsObject())}&v={version}&format={format}") is { Status: 200 } file ? file.Answer : null;

    private static async Task<JsonObject> IssuedAsZugferd(EditorApi api, Action<JsonObject>? change = null)
    {
        var invoice = await Ready(api);
        invoice["draft"]!["eInvoiceFormat"] = "zugferd";
        invoice["draft"]!["dueDate"] = "2026-12-30";
        change?.Invoke(invoice["draft"]!.AsObject());
        var issued = await Issue(api, invoice);
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        return Json(issued)["invoice"]!.AsObject();
    }

    [Fact]
    public async Task AChosenXRechnungWithoutItsFieldsIssuesNothingAndNamesThem()
    {
        var api = Api();
        var invoice = await Ready(api);
        invoice["draft"]!["dueDate"] = "2026-12-30";
        async Task<string> Marked(string term) => Json(await Call(api, "POST", "/invoices/own/terms", "id=" + Id(invoice), invoice.ToJsonString()))["terms"]!.AsArray()
            .Single(t => t!["term"]!.GetValue<string>() == term)!["level"]!.GetValue<string>();
        Assert.Equal(("xrechnung", "xrechnung"), (await Marked("BT-10"), await Marked("BT-49")));
        invoice["draft"]!["eInvoiceFormat"] = "xrechnung";
        Assert.Equal(("always", "always"), (await Marked("BT-10"), await Marked("BT-49")));
        var refused = await Issue(api, invoice);
        Assert.Equal(400, refused.Status);
        Assert.Equal(["xrechnungChosen", "xrechnungBT-10", "xrechnungBT-49"], Codes(refused));
        Assert.Equal("draft", Json(await Call(api, "GET", "/invoices/own", "id=" + Id(invoice)))["invoice"]!["status"]!.GetValue<string>());

        invoice["draft"]!["buyerReference"] = "991-12345-06";
        invoice["draft"]!["buyerEInvoiceAddress"] = "Einkauf";
        Assert.Equal(["xrechnungChosen", "xrechnungAddress"], Codes(await Issue(api, invoice)));
        invoice["draft"]!["buyerEInvoiceAddress"] = "invoice@example.test";
        var issued = await Issue(api, invoice);
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        Assert.Equal("H-2026-0001", Json(issued)["invoice"]!["number"]!.GetValue<string>());
        Assert.NotNull(await Kept(api, invoice, "xrechnung"));
        Assert.Empty(Needs(issued));
    }

    [Fact]
    public async Task AnIssuedZugferdGetsItsXRechnungFromTheMissingFieldsAlone()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api);
        Assert.Equal(["BT-10", "BT-49"], Needs(await Call(api, "GET", "/invoices/own", "id=" + Id(issued))));
        byte[]? pdf = await Kept(api, issued, "pdf"), zugferd = await Kept(api, issued, "zugferd");
        Assert.Null(await Kept(api, issued, "xrechnung"));

        var added = await AddXRechnung(api, issued, ("BT-10", " 991-12345-06 "), ("BT-49", "invoice@example.test"));
        Assert.True(added.Status == 200, Encoding.UTF8.GetString(added.Answer));
        var now = Json(added);
        Assert.Empty(Needs(added));
        Assert.Single(now["versions"]!.AsArray());
        Assert.True(now["versions"]![0]!["xrechnung"]!.GetValue<bool>());
        Assert.Equal("", now["versions"]![0]!["notes"]!.GetValue<string>());
        Assert.Equal("991-12345-06", now["invoice"]!["draft"]!["buyerReference"]!.GetValue<string>());
        Assert.Equal("invoice@example.test", now["invoice"]!["draft"]!["buyerEInvoiceAddress"]!.GetValue<string>());
        var entry = now["invoice"]!["changes"]![0]!;
        Assert.Equal(("clerk", 1, "991-12345-06"), (entry["by"]!.GetValue<string>(), entry["issue"]!.GetValue<int>(), entry["added"]!["BT-10"]!.GetValue<string>()));

        Assert.Equal(pdf, await Kept(api, issued, "pdf"));
        Assert.Equal(zugferd, await Kept(api, issued, "zugferd"));
        var stored = new OwnInvoiceStore(Db, _clock).Load(Id(issued))!;
        var direct = EInvoiceExport.EInvoice(stored.Draft, stored.View(), Company().Seller, EInvoiceExport.XRechnung);
        Assert.Equal(Encoding.UTF8.GetString(direct.File!), Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
    }

    [Fact]
    public async Task OnlyAMissingFieldIsOpenAfterTheIssue()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api, d => d["buyerReference"] = "991-12345-06");
        Assert.Equal(["BT-49"], Needs(await Call(api, "GET", "/invoices/own", "id=" + Id(issued))));
        foreach (string closed in new[] { "BT-10", "BT-44", "BT-112", "" })
        {
            var refused = await AddXRechnung(api, issued, (closed, "other"), ("BT-49", "invoice@example.test"));
            Assert.Equal((400, "xrechnungClosed"), (refused.Status, Json(refused)["code"]!.GetValue<string>()));
        }
        Assert.Null(await Kept(api, issued, "xrechnung"));
        Assert.Equal(200, (await AddXRechnung(api, issued, ("BT-49", "invoice@example.test"))).Status);
        Assert.Contains("991-12345-06", Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
    }

    [Fact]
    public async Task AnEmptyFieldOrAnAddressXRechnungCannotCarryKeepsNothing()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api);
        var empty = await AddXRechnung(api, issued, ("BT-10", " "));
        Assert.Equal(422, empty.Status);
        Assert.Equal(["xrechnungBT-10", "xrechnungBT-49"], Codes(empty));
        Assert.Equal(["xrechnungAddress"], Codes(await AddXRechnung(api, issued, ("BT-10", "1"), ("BT-49", "Einkauf"))));
        var same = Json(await Call(api, "GET", "/invoices/own", "id=" + Id(issued)))["invoice"]!;
        Assert.Equal(issued["version"]!.GetValue<long>(), same["version"]!.GetValue<long>());
        Assert.Empty(same["changes"]!.AsArray());
        Assert.Equal(200, (await AddXRechnung(api, issued, ("BT-10", "1"), ("BT-49", "991-12345-06"))).Status);
        Assert.Contains("schemeID=\"0204\"", Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
    }

    [Fact]
    public async Task AnAddressIssuedWithoutACheckIsStillOpen()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api, d => { d["buyerReference"] = "1"; d["buyerEInvoiceAddress"] = "Einkauf"; });
        Assert.Null(await Kept(api, issued, "xrechnung"));
        Assert.Equal(["BT-49"], Needs(await Call(api, "GET", "/invoices/own", "id=" + Id(issued))));
        Assert.Equal(200, (await AddXRechnung(api, issued, ("BT-49", "invoice@example.test"))).Status);
        Assert.DoesNotContain("Einkauf", Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
    }

    [Fact]
    public async Task TheSellersPhoneAndMailAreOpenWhenTheyAreEmpty()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api, d => d["contact"] = null);
        Assert.Equal(["BT-10", "BT-42", "BT-43", "BT-49"], Needs(await Call(api, "GET", "/invoices/own", "id=" + Id(issued))));
        var added = await AddXRechnung(api, issued, ("BT-10", "1"), ("BT-42", "+49 1234 5678"), ("BT-43", "eva@example.test"), ("BT-49", "invoice@example.test"));
        Assert.True(added.Status == 200, Encoding.UTF8.GetString(added.Answer));
        var stored = new OwnInvoiceStore(Db, _clock).Load(Id(issued))!;
        Assert.Equal("eva@example.test", stored.Draft.Contact!.Email);
        var direct = EInvoiceExport.EInvoice(stored.Draft, stored.View(), Company().Seller, EInvoiceExport.XRechnung);
        Assert.Equal(Encoding.UTF8.GetString(direct.File!), Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
    }

    [Fact]
    public async Task TheAddedXRechnungHasTheCompanysDataOfTheIssue()
    {
        var issued = await IssuedAsZugferd(Api());
        var moved = Company();
        moved.Seller["BT-27"] = "Renamed GmbH";
        moved.Seller["BT-84"] = "DE02120300000000202051";
        var later = Api(null, moved);
        Assert.Equal(200, (await AddXRechnung(later, issued, ("BT-10", "1"), ("BT-49", "invoice@example.test"))).Status);
        string xml = Encoding.UTF8.GetString((await Kept(later, issued, "xrechnung"))!);
        Assert.Contains("DE89370400440532013000", xml);
        Assert.DoesNotContain("DE02120300000000202051", xml);
        Assert.DoesNotContain("Renamed GmbH", xml);
        Assert.Equal(200, (await AddXRechnung(Api(null, Company("XY")), await IssuedAsZugferd(Api(null, Company())), ("BT-10", "1"), ("BT-49", "invoice@example.test"))).Status);
    }

    [Fact]
    public async Task TwoUsersAtOnceKeepOneXRechnung()
    {
        var api = Api();
        var issued = await IssuedAsZugferd(api);
        var both = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(() => AddXRechnung(api, issued, ("BT-10", "ref-" + i), ("BT-49", "invoice@example.test")))));
        Assert.Single(both, c => c.Status == 200);
        Assert.Equal(5, both.Count(c => c.Status == 409));
        var kept = Json(await Call(api, "GET", "/invoices/own", "id=" + Id(issued)))["invoice"]!;
        string reference = Assert.Single(kept["changes"]!.AsArray())!["added"]!["BT-10"]!.GetValue<string>();
        Assert.Contains(reference, Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung"))!));
        Assert.Equal(409, (await AddXRechnung(api, kept)).Status);
    }

    [Fact]
    public async Task TheXRechnungGoesToTheCurrentVersionAndAChangeFollowsTheChoiceToo()
    {
        var api = Api(Boss);
        var issued = await IssuedAsZugferd(api);
        issued["draft"]!["subject"] = new JsonArray("Neuer Betreff");
        issued["draft"]!["eInvoiceFormat"] = "xrechnung";
        var refused = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = "Betreff" }, user: "boss");
        Assert.Equal(422, refused.Status);
        Assert.Equal(["xrechnungChosenChange", "xrechnungBT-10", "xrechnungBT-49"], Codes(refused));
        issued["draft"]!["eInvoiceFormat"] = "zugferd";
        var changed = await Call(api, "PUT", "/invoices/own/issued", "id=" + Id(issued), new { invoice = issued, reason = "Betreff" }, user: "boss");
        Assert.Equal(200, changed.Status);
        var added = await AddXRechnung(api, Json(changed)["invoice"]!, ("BT-10", "1"), ("BT-49", "invoice@example.test"));
        Assert.Equal(200, added.Status);
        Assert.Null(await Kept(api, issued, "xrechnung", 1));
        Assert.Contains("Neuer Betreff", Encoding.UTF8.GetString((await Kept(api, issued, "xrechnung", 2))!));
        Assert.Equal([2, 2], Json(added)["invoice"]!["changes"]!.AsArray().Select(c => c!["issue"]!.GetValue<int>()));
    }

    [Fact]
    public async Task AnXRechnungIsAddedOnlyToAnIssuedInvoiceByWhoMayIssue()
    {
        var api = Api();
        var draft = await Ready(api);
        Assert.Empty(Needs(await Call(api, "GET", "/invoices/own", "id=" + Id(draft))));
        Assert.Equal(409, (await AddXRechnung(api, draft, ("BT-10", "1"), ("BT-49", "invoice@example.test"))).Status);
        var issued = await IssuedAsZugferd(api);
        Assert.Equal(403, (await AddXRechnung(api, issued, "clerk", [AppRoles.FinanceUser], ("BT-10", "1"), ("BT-49", "invoice@example.test"))).Status);
        Assert.Equal(400, (await Call(api, "POST", "/invoices/own/xrechnung", "id=" + Id(issued), "no json")).Status);
        var gone = issued.DeepClone().AsObject();
        gone["id"] = "NEW-none";
        Assert.Equal(404, (await AddXRechnung(api, gone, ("BT-10", "1"))).Status);
        Assert.Equal(200, (await AddXRechnung(api, issued, "clerk", [AppRoles.FinanceManager], ("BT-10", "1"), ("BT-49", "invoice@example.test"))).Status);
    }

    [Theory]
    [InlineData("GET", "/invoices", EditorRoles.Read)]
    [InlineData("POST", "/invoices/own/preview", EditorRoles.Read)]
    [InlineData("POST", "/p2plus/recalculate", EditorRoles.Read)]
    [InlineData("PUT", "/p2plus/draft", EditorRoles.Write)]
    [InlineData("POST", "/invoices/own", EditorRoles.Write)]
    [InlineData("DELETE", "/invoices/own", EditorRoles.Write)]
    [InlineData("POST", "/invoices/own/issue", EditorRoles.Issue)]
    [InlineData("POST", "/invoices/own/xrechnung", EditorRoles.Issue)]
    [InlineData("PUT", "/invoices/own/issued", EditorRoles.EditIssued)]
    [InlineData("PUT", "/invoices/companies", EditorRoles.ManageCompanies)]
    [InlineData("PUT", "/invoices/layout/texts", EditorRoles.ManageCompanies)]
    public void EachRouteNeedsItsRole(string method, string path, string role)
        => Assert.Equal(role, EditorApi.Needed(new ApiCall(method, path, new Dictionary<string, string>(), "")));
}