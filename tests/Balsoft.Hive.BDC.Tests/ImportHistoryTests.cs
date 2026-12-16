using System.Text;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Balsoft.Hive.BDC.Tests.InvoiceImportTests;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// One line for everything that comes in: Excel, P2Plus and the ERP (design 2026-12-16-one-import-history, cases 1 to 9).
/// Two companies, HO (Excel and plant 17) and XY (plant 18); the limited person has HO. Data is fictitious.
/// </summary>
public sealed class ImportHistoryTests : IDisposable
{
    private const string Limited = "entra:t1:limited";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-history-" + Guid.NewGuid());
    private readonly TwoPlants _source = new();
    private readonly CompanyStore _companies;

    public ImportHistoryTests()
    {
        Directory.CreateDirectory(_dir);
        _companies = new CompanyStore(Path.Combine(_dir, "settings.json"));
        _companies.Save([Company("HO", "plant:17"), Company("XY", "plant:18")]);
        _companies.SetAccess(Limited, new CompanyAccess { Name = "Test", Companies = ["HO"] });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string Db => Path.Combine(_dir, "drafts.db");

    private EditorApi Api() => new(_source, new DraftStore(Db), () => true, new P2PlusOptions(), _companies, null, new OwnInvoiceStore(Db));

    private static P2PlusCompany Company(string code, string match)
    {
        var company = P2PlusOwnInvoiceTests.Company(code, code + "-{yyyy}-{nnnn}");
        (company.Match, company.Connectors, company.Imports) = ([match], ["p2plus"], [Profile(), Profile("Zinsen", "Zinsen*")]);
        return company;
    }

    private sealed class TwoPlants : IP2PlusSource
    {
        public bool Down { get; set; }
        public int Loads { get; private set; }

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct) => Task.FromResult<IReadOnlyList<InvoiceSummary>>([]);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct)
        {
            Loads++;
            if (Down) throw new P2PlusUnavailableException("down");
            string plant = invoiceNo.StartsWith("HO", StringComparison.Ordinal) ? "17" : "18";
            return Task.FromResult<P2PlusInvoiceRecord?>(invoiceNo.StartsWith("GONE", StringComparison.Ordinal) ? null : new P2PlusInvoiceRecord
            {
                Invoice = P2PlusRow.Of(("RECHNUNG", invoiceNo), ("AOWERK", plant), ("ART", "R"), ("DATUM", new DateTime(2026, 12, 1)), ("BRUTTO", 119m), ("NETTO", 100m)),
            });
        }
    }

    private static async Task<ApiCall> Call(EditorApi api, string method, string path, string query = "", byte[]? body = null, string user = "anna", string? person = null)
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        body ??= [];
        var call = new ApiCall(method, path, q, Encoding.UTF8.GetString(body)) { RawBody = body, User = user, Person = person ?? "entra:t1:free", Roles = [AppRoles.FinanceManager] };
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return call;
    }

    private static JsonNode Json(ApiCall call) => JsonNode.Parse(call.Answer)!;

    private static Task<ApiCall> Drop(EditorApi api, byte[] file, string name = "Umlage.xlsx", string more = "&profile=Umlage", string company = "HO", string user = "anna")
        => Call(api, "POST", "/invoices/import", $"company={company}&name={name}{more}", file, user);

    private static async Task<List<JsonNode>> Lines(EditorApi api, string query = "", string? person = null)
        => Json(await Call(api, "GET", "/invoices/imports", query, person: person))["imports"]!.AsArray().Select(n => n!).ToList();

    private static string Text(JsonNode line, string name) => line[name]!.GetValue<string>();

    private static int? Count(JsonNode line, string name) => line[name]?.GetValue<int>();

    private static async Task<int> SaveP2Plus(EditorApi api, string no, string user = "otto", JsonNode? draft = null)
    {
        draft ??= Json(await Call(api, "GET", "/p2plus/invoice", "no=" + no))["draft"]!;
        return (await Call(api, "PUT", "/p2plus/draft", "no=" + no, Encoding.UTF8.GetBytes(draft.ToJsonString()), user)).Status;
    }

    private void Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ── Excel ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnExcelFileLeavesOneLineWithItsCountsUserAndTime() // 1, 3
    {
        var api = Api();
        byte[] file = Excel(Row("03", 10m), Row("04", 20m), Row("05", null), Row("03", 30m));
        string before = DateTimeOffset.UtcNow.ToString("O");
        var answer = Json(await Drop(api, file));
        int created = answer["created"]!.AsArray().Count, errors = answer["errors"]!.AsArray().Count, skipped = answer["skipped"]!.AsArray().Count;
        Assert.True(created > 0 && errors + skipped > 0);

        var line = Assert.Single(await Lines(api));
        Assert.Equal(("excel", "Umlage.xlsx", "Umlage", "HO", "anna"), (Text(line, "source"), Text(line, "subject"), Text(line, "profile"), Text(line, "company"), Text(line, "by")));
        Assert.InRange(Text(line, "at"), before, DateTimeOffset.UtcNow.ToString("O"));
        Assert.Equal((created, 0, errors, skipped), (Count(line, "created"), Count(line, "existing"), Count(line, "errors"), Count(line, "skipped")));
        Assert.Equal((created, 0), (Count(line, "drafts"), Count(line, "issued")));
        Assert.Null(line["reason"]);

        await Drop(api, file, user: "otto");
        var lines = await Lines(api);
        Assert.Equal(2, lines.Count);
        Assert.Equal(("otto", 0, created, 0L), (Text(lines[0], "by"), Count(lines[0], "created"), Count(lines[0], "existing"), lines[0]["uploadId"]!.GetValue<long>()));
        Assert.Equal(created, Count(lines[1], "drafts"));
    }

    [Fact]
    public async Task ARefusedFileLeavesALineWithTheReasonAndImportsNothing() // 1
    {
        var api = Api();
        var refused = await Drop(api, "no Excel"u8.ToArray(), "Kaputt.xlsx", "", user: "ben");
        Assert.Equal(422, refused.Status);
        Assert.Equal(404, (await Drop(api, Excel(Row("03", 10m)), more: "&profile=Nope")).Status);

        var lines = await Lines(api);
        Assert.Equal(2, lines.Count);
        Assert.Equal("importUnknown", Text(lines[0]["reason"]!, "code"));
        Assert.Equal("Nope", Text(lines[0]["reason"]!["args"]!, "import"));
        Assert.Equal(("Kaputt.xlsx", "ben", "HO"), (Text(lines[1], "subject"), Text(lines[1], "by"), Text(lines[1], "company")));
        Assert.Equal((Text(Json(refused), "code"), Text(Json(refused), "error")), (Text(lines[1]["reason"]!, "code"), Text(lines[1]["reason"]!, "text")));
        Assert.Null(Count(lines[1], "created"));
        Assert.Empty(Json(await Call(api, "GET", "/invoices/uploads")).AsArray());
        Assert.Equal(400, (await Drop(api, [1], company: "NO")).Status);
        Assert.Equal(2, (await Lines(api)).Count);
    }

    [Fact]
    public async Task TheQuestionWhichImportItIsLeavesNoLine() // 2
    {
        _companies.Save([new P2PlusCompany { Code = "HO", Name = "HO", Imports = [Profile("A"), Profile("B")] }]);
        var api = Api();
        Assert.NotNull(Json(await Drop(api, Excel(Row("03", 10m)), more: ""))["choose"]);
        Assert.Empty(await Lines(api));
        Assert.Equal(200, (await Drop(api, Excel(Row("03", 10m)), more: "&profile=B")).Status);
        Assert.Equal("B", Text(Assert.Single(await Lines(api)), "profile"));
    }

    [Fact]
    public async Task AFailedImportLeavesNoLineAndARefusalIsAnsweredWithoutTheTable() // 1
    {
        var api = Api();
        Sql("CREATE TRIGGER broken BEFORE INSERT ON own_invoices BEGIN SELECT RAISE(ABORT, 'broken'); END");
        await Assert.ThrowsAsync<SqliteException>(() => Drop(api, Excel(Row("03", 10m))));
        Assert.Empty(await Lines(api));
        Sql("DROP TABLE imports");
        Assert.Equal(422, (await Drop(api, "no Excel"u8.ToArray(), more: "")).Status);
    }

    // ── P2Plus ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task OnlyTheFirstSaveOfAP2PlusInvoiceIsAnImport() // 1, 3
    {
        var api = Api();
        var draft = Json(await Call(api, "GET", "/p2plus/invoice", "no=HO-1"))["draft"]!;
        Assert.Empty(await Lines(api));
        Assert.Equal(200, await SaveP2Plus(api, "HO-1", draft: draft));
        Assert.Equal(409, await SaveP2Plus(api, "HO-1", "late", draft));
        Assert.Equal(200, await SaveP2Plus(api, "HO-1", "anna"));
        var line = Assert.Single(await Lines(api));
        Assert.Equal(("p2plus", "HO-1", "HO", "otto"), (Text(line, "source"), Text(line, "subject"), Text(line, "company"), Text(line, "by")));
        Assert.Null(line["reason"]);

        Assert.Equal(200, (await Call(api, "DELETE", "/p2plus/draft", "no=HO-1")).Status);
        Assert.Equal(200, await SaveP2Plus(api, "HO-1", "anna"));
        Assert.Equal(["anna", "otto"], (await Lines(api)).Select(l => Text(l, "by")));
    }

    // ── the past ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WhatWasThereBeforeGetsOneLineWithOnlyWhatIsKnown() // 4
    {
        var api = Api();
        await Drop(api, Excel(Row("03", 10m), Row("04", 20m)));
        await SaveP2Plus(api, "HO-1");
        await SaveP2Plus(api, "XY-1");
        await SaveP2Plus(api, "XY-1");
        Sql("DROP TABLE imports; UPDATE p2plus_drafts SET saved_by = NULL, saved_by_version = NULL WHERE invoice_no = 'HO-1'");

        for (int opened = 0; opened < 2; opened++)
        {
            var lines = await Lines(Api());
            Assert.Equal(["XY-1", "HO-1", "Umlage.xlsx"], lines.Select(l => Text(l, "subject")));
            Assert.Equal(["otto", "", "anna"], lines.Select(l => Text(l, "by")));
            Assert.Equal(["XY", "HO", "HO"], lines.Select(l => Text(l, "company")));
            Assert.Equal(ImportHistory.LastSave, Text(lines[0]["reason"]!, "code"));
            Assert.Null(lines[1]["reason"]);
            Assert.Null(Count(lines[2], "created"));
            Assert.Equal((2, 0), (Count(lines[2], "drafts"), Count(lines[2], "issued")));
        }
        // An older version wrote in between: its upload is added at the next start, the rest stays as it is.
        Sql("INSERT INTO import_files (company, profile, name, content, at, by) VALUES ('HO', 'Umlage', 'Old.xlsx', x'00', '2026-12-01T08:00:00.0000000+00:00', 'eva')");
        Assert.Equal(["XY-1", "HO-1", "Umlage.xlsx", "Old.xlsx"], (await Lines(Api())).Select(l => Text(l, "subject")));
    }

    [Fact]
    public async Task WithoutP2PlusAnOldReworkHasNoCompanyYetAndALimitedPersonDoesNotSeeIt() // 5, 6
    {
        var first = Api();
        await SaveP2Plus(first, "HO-1");
        await SaveP2Plus(first, "GONE-1", draft: Json(await Call(first, "GET", "/p2plus/invoice", "no=HO-1"))["draft"]);
        Sql("UPDATE imports SET company = NULL; INSERT INTO imports (source, subject, profile, company, at, by) VALUES ('p2plus', 'GONE-2', '', NULL, '2026-01-01', '')");
        var api = Api();
        _source.Down = true;
        Assert.All(await Lines(api), l => Assert.Equal("", Text(l, "company")));
        Assert.Empty(await Lines(api, person: Limited));

        _source.Down = false;
        Assert.Equal("HO-1", Text(Assert.Single(await Lines(api, person: Limited)), "subject"));
        int asked = _source.Loads;
        Assert.Equal("", Text((await Lines(api))[^1], "company"));
        Assert.Equal(asked, _source.Loads);
    }

    // ── who sees what, the search, the limit ──────────────────────────────────────────────────────

    [Fact]
    public async Task ALimitedPersonGetsOnlyTheirCompaniesAlsoThroughTheSearch() // 6
    {
        var api = Api();
        await Drop(api, Excel(Row("03", 10m)), "Mine.xlsx");
        await Drop(api, Excel(Row("03", 10m)), "Theirs.xlsx", company: "XY");
        await Drop(api, "x"u8.ToArray(), "TheirsBad.xlsx", "", "XY");
        await SaveP2Plus(api, "XY-1");
        Assert.Equal(4, (await Lines(api)).Count);
        Assert.Equal("Mine.xlsx", Text(Assert.Single(await Lines(api, person: Limited)), "subject"));
        Assert.Empty(await Lines(api, "search=Theirs", Limited));
        Assert.Empty(await Lines(api, "search=XY", Limited));
    }

    [Fact]
    public async Task TheSearchFindsFileNumberImportCompanyAndUserAndOlderLinesAreAnnounced() // 9
    {
        var api = Api();
        await Drop(api, Excel(Row("03", 10m)), "November.xlsx", user: "anna.berg@contoso.example");
        await Drop(api, Excel(Row("04", 10m)), "Oktober.xlsx", company: "XY");
        await SaveP2Plus(api, "HO-77", @"CONTOSO\otto");
        foreach (var (text, count) in new[] { ("novem", 1), ("ho-77", 1), ("umlage", 2), ("XY", 1), ("anna.b", 1), ("contoso", 0), ("otto", 1), ("", 3) })
            Assert.Equal(count, (await Lines(api, "search=" + text)).Count);
        var two = Json(await Call(api, "GET", "/invoices/imports", "limit=2"));
        Assert.Equal((2, true), (two["imports"]!.AsArray().Count, two["more"]!.GetValue<bool>()));
        Assert.False(Json(await Call(api, "GET", "/invoices/imports", "limit=3"))["more"]!.GetValue<bool>());
    }

    // ── ERP documents ─────────────────────────────────────────────────────────────────────────────

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }

    private (LocalStatusServer Server, ExportLedger Ledger) Service(BDCOptions? options = null)
    {
        var ledger = ExportLedger.CreateIfMissing(NullLogger.Instance, Path.Combine(_dir, "hive.db"));
        return (new LocalStatusServer(new Monitor(options ?? new BDCOptions()), ledger, NullLogger<LocalStatusServer>.Instance, null, "9.9.9",
            Path.Combine(_dir, "appsettings.json"), _dir), ledger);
    }

    private static async Task<JsonNode> Ask(LocalStatusServer server, string path, string query = "", bool limited = false, string method = "GET", string body = "")
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(method, path, q, body);
        if (limited) call.Scope = CompanyScope.For(new Dictionary<string, CompanyAccess> { [Limited] = new() { Companies = ["HO"] } }, Limited);
        await server.Route(call);
        Assert.Equal(200, call.Status);
        return Json(call);
    }

    private static void Arrive(IStateStore ledger, string id, string? company, string end = EventSteps.Done, string input = "a.json", int reads = 1)
    {
        ledger.RecordEvent(new DocumentEvent(id, input, EventSteps.Received, EventStates.Ok, "received " + company));
        for (int i = 0; i < reads && company is not null; i++)
            ledger.RecordEvent(new DocumentEvent(id, input, EventSteps.Read, EventStates.Ok, "read " + company, "N-" + id, "SalesInvoice", company));
        ledger.RecordEvent(new DocumentEvent(id, input, end, end == EventSteps.Done ? EventStates.Ok : EventStates.Failed, end + " " + company,
            company is null ? null : "N-" + id, company is null ? null : "SalesInvoice", company));
    }

    [Fact]
    public async Task ADocumentIsOneLineWithItsNewestStepAndATimeWithOffset() // 8, 9
    {
        var (server, ledger) = Service();
        Arrive(ledger, "1", "HO", reads: 300);
        Arrive(ledger, "2", "XY");
        Arrive(ledger, "1", null, EventSteps.Failed); // the same document again, not readable this time: still one line
        var answer = await Ask(server, "/history/documents");
        var lines = answer["documents"]!.AsArray().Select(n => n!).ToList();
        Assert.Equal([("1", "HO", "failed"), ("2", "XY", "done")], lines.Select(l => (Text(l, "documentId"), Text(l, "dataAreaId"), Text(l, "step"))));
        Assert.Equal(("N-1", "SalesInvoice", ""), (Text(lines[0], "documentNumber"), Text(lines[0], "documentType"), Text(lines[0], "source")));
        Assert.InRange(DateTimeOffset.Parse(Text(lines[0], "at")), DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddSeconds(2));
        Assert.Matches(@"[+-]\d\d:\d\d$", Text(lines[0], "at"));
        Assert.False(answer["more"]!.GetValue<bool>());
        Assert.True((await Ask(server, "/history/documents", "limit=1"))["more"]!.GetValue<bool>());
        Assert.Equal("2", Text(Assert.Single((await Ask(server, "/history/documents", "search=n-2"))["documents"]!.AsArray())!, "documentId"));
    }

    [Fact]
    public async Task ADocumentOfAnInboundFlowNamesItsSystem()
    {
        var (server, ledger) = Service();
        ledger.RecordEvent(new DocumentEvent("17", "DocuWare document 17", EventSteps.Done, EventStates.Ok, "done", "17", "Requisitions", "HO"));
        Assert.Equal("DocuWare", Text((await Ask(server, "/history/documents"))["documents"]![0]!, "source"));
    }

    [Fact]
    public async Task ALimitedPersonSeesNoStepOfAnotherCompany() // 6
    {
        var (server, ledger) = Service();
        Arrive(ledger, "1", "HO");
        Arrive(ledger, "2", "XY", EventSteps.Failed);
        Arrive(ledger, "3", null, EventSteps.Failed);
        Arrive(ledger, "4", null, EventSteps.Failed, "same.json");
        Arrive(ledger, "4", "HO", EventSteps.Failed, "same.json");
        string[] Ids(JsonNode answer, string list) => answer[list]!.AsArray().Select(n => Text(n!, "documentId")).Distinct().Order().ToArray();

        Assert.Equal(["1", "2", "3", "4"], Ids(await Ask(server, "/history/documents"), "documents"));
        Assert.Equal(["1", "4"], Ids(await Ask(server, "/history/documents", limited: true), "documents"));
        Assert.Equal(["1", "4"], Ids(await Ask(server, "/history", limited: true), "events"));
        Assert.Equal(["received HO", "read HO", "failed HO"], (await Ask(server, "/history", "document=4", true))["events"]!.AsArray().Select(e => Text(e!, "message")));
        Assert.Equal(["4"], Ids(await Ask(server, "/history/attention", limited: true), "events"));
        Assert.Equal(["2", "3", "4"], Ids(await Ask(server, "/history/attention"), "events"));
        foreach (string query in new[] { "document=2", "document=3", "search=2", "search=N-2" })
            Assert.Empty((await Ask(server, "/history", query, true))["events"]!.AsArray());
    }

    [Fact]
    public async Task ALimitedPersonPutsNoDocumentOfAnotherCompanyBack() // 6
    {
        string input = Path.Combine(_dir, "in");
        var options = new BDCOptions();
        options.DocumentTypes.Add(new DocumentTypeOptions { Id = "SalesInvoice", Companies = { new DocumentRoute { DataAreaId = "XY", Input = input } } });
        options.Normalize();
        string failed = Path.Combine(Assert.Single(options.ScanFolders()).ErrorDir, "RE-2_1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(failed)!);
        var (server, ledger) = Service(options);
        Arrive(ledger, "RE-2", "XY", EventSteps.Failed);
        File.WriteAllText(failed, "{}");

        var refused = await Ask(server, "/history/retry", limited: true, method: "POST", body: """{ "documentId": "RE-2" }""");
        Assert.False(refused["ok"]!.GetValue<bool>());
        Assert.True(File.Exists(failed));
        Assert.True((await Ask(server, "/history/retry", method: "POST", body: """{ "documentId": "RE-2" }"""))["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheStepsOfOneDocumentAreFoundByItsWholeId()
    {
        var (server, ledger) = Service();
        Arrive(ledger, "1", "HO");
        for (int i = 10; i < 40; i++) Arrive(ledger, i + "1", "HO");
        Assert.Equal(["1"], (await Ask(server, "/history", "document=1"))["events"]!.AsArray().Select(e => Text(e!, "documentId")).Distinct());
    }
}