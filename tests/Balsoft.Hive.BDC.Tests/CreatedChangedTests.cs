using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Data.Sqlite;
using Xunit;
using static Balsoft.Hive.BDC.Tests.P2PlusOwnInvoiceTests;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Created and changed, by whom and when, on every invoice (design 2026-12-16 created-changed-and-excel-uploads, cases 1
/// to 5; the uploads are in <see cref="InvoiceImportTests"/>). Data is fictitious.
/// </summary>
public sealed class CreatedChangedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-changed-" + Guid.NewGuid());
    private readonly MovingClock _clock = new();
    private readonly PrintedSource _source = new();
    private readonly EditorApi _api;

    public CreatedChangedTests()
    {
        Directory.CreateDirectory(_dir);
        var companies = new CompanyStore(Path.Combine(_dir, "settings.json"));
        var company = Company();
        company.Match = ["plant:17"];
        companies.Save([company]);
        _api = new EditorApi(_source, new DraftStore(Db, _clock), () => true,
            new P2PlusOptions { Roles = new(StringComparer.OrdinalIgnoreCase) { [EditorRoles.EditIssued] = ["auditor"] } }, companies, _clock, new OwnInvoiceStore(Db, _clock));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string Db => Path.Combine(_dir, "drafts.db");

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PrintedSource : IP2PlusSource
    {
        public object? Entered { get; set; } = new DateTime(2026, 11, 30);

        private P2PlusRow Row() => new(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["RECHNUNG"] = "M-2026-AR-00042", ["AOWERK"] = "17", ["ART"] = "R", ["DATUM"] = new DateTime(2026, 12, 1), ["BRUTTO"] = 119m, ["NETTO"] = 100m,
            ["INSDATE"] = Entered,
        });

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<InvoiceSummary>>("M-2026-AR-00042".Contains(text, StringComparison.OrdinalIgnoreCase)
                ? [new InvoiceSummary("M-2026-AR-00042", "1700042", "invoice", new DateOnly(2026, 12, 1), "Example", "", 119m) { Plant = "17", CreatedAt = Row().Moment("INSDATE") }]
                : []);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct)
            => Task.FromResult<P2PlusInvoiceRecord?>(new P2PlusInvoiceRecord { Invoice = Row() });
    }

    private async Task<JsonObject> Listed(string query = "q=")
        => Json(await Call(_api, "GET", "/invoices", query)).AsArray().Single()!.AsObject();

    private static (string CreatedBy, string CreatedAt, string ModifiedBy, string ModifiedAt) Who(JsonNode n)
        => (Text(n, "createdBy"), Text(n, "createdAt"), Text(n, "modifiedBy"), Text(n, "modifiedAt"));

    private static string Text(JsonNode n, string name) => n[name]!.GetValue<string>();

    private string Pass(int minutes)
    {
        _clock.Now = _clock.Now.AddMinutes(minutes);
        return _clock.Now.ToString("O");
    }

    private void Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task EveryWriteSetsWhoAndWhen() // 1, 2
    {
        string created = _clock.Now.ToString("O");
        var invoice = await Ready(_api);
        string id = Id(invoice);
        Assert.Equal(("clerk", created, "clerk", created), Who(await Own(id)));

        string saved = Pass(5);
        foreach (var (name, value) in new[] { ("createdBy", "mallory"), ("createdAt", "2001-01-01T00:00:00Z"), ("modifiedBy", "mallory"), ("modifiedAt", "2001-01-01T00:00:00Z") })
            invoice[name] = value;
        var answer = await Call(_api, "PUT", "/invoices/own", "id=" + id, invoice.ToJsonString(), "anna");
        Assert.Equal(200, answer.Status);
        Assert.Equal(("clerk", created, "anna", saved), Who(Json(answer)["invoice"]!));

        Pass(5);
        Assert.Equal(409, (await Call(_api, "PUT", "/invoices/own", "id=" + id, invoice.ToJsonString(), "late")).Status);
        Assert.Equal(("clerk", created, "anna", saved), Who(await Own(id)));

        string issued = Pass(5);
        answer = await Call(_api, "POST", "/invoices/own/issue", "id=" + id, (await Own(id)).ToJsonString(), "boss");
        Assert.Equal(200, answer.Status);
        Assert.Equal(("clerk", created, "boss", issued), Who(Json(answer)["invoice"]!));

        string changed = Pass(5);
        answer = await Call(_api, "PUT", "/invoices/own/issued", "id=" + id, new { invoice = await Own(id), reason = "Typo" }, "auditor");
        Assert.Equal(200, answer.Status);
        Assert.Equal(("clerk", created, "auditor", changed), Who(Json(answer)["invoice"]!));
    }

    private async Task<JsonObject> Own(string id) => Json(await Call(_api, "GET", "/invoices/own", "id=" + id))["invoice"]!.AsObject();

    [Fact]
    public async Task AnXRechnungAddedLaterIsAChange() // 2
    {
        var invoice = await Ready(_api);
        string id = Id(invoice);
        Assert.Equal(200, (await Call(_api, "POST", "/invoices/own/issue", "id=" + id, invoice.ToJsonString())).Status);
        string added = Pass(5);
        var answer = await Call(_api, "POST", "/invoices/own/xrechnung", "id=" + id,
            new { version = (await Own(id))["version"]!.GetValue<long>(), fields = new Dictionary<string, string> { ["BT-10"] = "04011000-1-1", ["BT-49"] = "buyer@example.test" } }, "boss");
        Assert.True(answer.Status == 200, System.Text.Encoding.UTF8.GetString(answer.Answer));
        var (_, _, by, at) = Who(await Own(id));
        Assert.Equal(("boss", added), (by, at));
    }

    [Fact]
    public async Task AnInvoiceFromBeforeGetsNoInventedName() // 3, 4
    {
        string created = _clock.Now.ToString("O");
        const string forget = "UPDATE own_invoices SET body = json_remove(body, '$.modifiedBy', '$.modifiedAt')";
        var invoice = await Ready(_api);
        string id = Id(invoice);
        Sql(forget);
        Assert.Equal(("clerk", created, "clerk", created), Who(await Own(id)));

        string saved = Pass(5);
        Assert.Equal(200, (await Call(_api, "PUT", "/invoices/own", "id=" + id, invoice.ToJsonString(), "anna")).Status);
        Sql(forget);
        Assert.Equal(("clerk", created, "", saved), Who(await Own(id)));

        string issued = Pass(5);
        Assert.Equal(200, (await Call(_api, "POST", "/invoices/own/issue", "id=" + id, (await Own(id)).ToJsonString(), "boss")).Status);
        Sql(forget);
        Assert.Equal(("clerk", created, "boss", issued), Who(await Own(id)));

        string changed = Pass(5);
        Assert.Equal(200, (await Call(_api, "PUT", "/invoices/own/issued", "id=" + id, new { invoice = await Own(id), reason = "Typo" }, "auditor")).Status);
        Sql(forget);
        Assert.Equal(("clerk", created, "auditor", changed), Who(await Own(id)));
    }

    [Fact]
    public async Task AP2PlusInvoiceIsChangedByTheUserWhoSavedIt() // 1, 2
    {
        var row = await Listed();
        Assert.Equal(("", "2026-11-30", "", ""), Who(row));

        string saved = Pass(5);
        var opened = Json(await Call(_api, "GET", "/p2plus/invoice", "no=M-2026-AR-00042"));
        Assert.Equal("2026-11-30", Text(opened["printed"]!, "createdAt"));
        Assert.Null(opened["savedBy"]);
        var draft = opened["draft"]!.AsObject();
        draft["savedBy"] = "mallory";
        var answer = await Call(_api, "PUT", "/p2plus/draft", "no=M-2026-AR-00042", draft.ToJsonString(), "anna");
        Assert.Equal(200, answer.Status);
        Assert.Equal(("anna", saved), (Text(Json(answer), "savedBy"), Text(Json(answer), "savedAt")));
        Assert.Equal(("", "2026-11-30", "anna", saved), Who(await Listed()));
        opened = Json(await Call(_api, "GET", "/p2plus/invoice", "no=M-2026-AR-00042"));
        Assert.Equal(("anna", saved), (Text(opened, "savedBy"), Text(opened, "savedAt")));

        Pass(5);
        Assert.Equal(409, (await Call(_api, "PUT", "/p2plus/draft", "no=M-2026-AR-00042", draft.ToJsonString(), "late")).Status);
        Assert.Equal(("", "2026-11-30", "anna", saved), Who(await Listed()));

        Assert.Equal(200, (await Call(_api, "DELETE", "/p2plus/draft", "no=M-2026-AR-00042")).Status);
        Assert.Equal(("", "2026-11-30", "", ""), Who(await Listed()));
    }

    [Theory] // 5; P2Plus stores its server's local time, Berlin
    [InlineData(null, "")]
    [InlineData("2026-07-01 00:00:00", "2026-07-01")]
    [InlineData("2026-07-01 14:05:09", "2026-07-01T14:05:09+02:00")]
    [InlineData("2026-12-01 14:05:09", "2026-12-01T14:05:09+01:00")]
    [InlineData("2026-03-29 02:30:00", "2026-03-29T02:30:00+01:00")] // a time the clock change skipped
    public async Task TheP2PlusDateHasATimeOnlyWhenItWasStored(string? stored, string shown)
    {
        _source.Entered = stored is null ? null : DateTime.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(shown, Text(await Listed(), "createdAt"));
    }

    [Fact]
    public void AnOlderDraftsFileOpensAndAnOlderVersionCanStillWriteIt() // 3
    {
        string old = Path.Combine(_dir, "old.db");
        const string insert = "INSERT INTO p2plus_drafts (invoice_no, version, body, saved_at) VALUES ('A-1', 1, '{\"shape\":1,\"invoiceNo\":\"A-1\"}', '2026-12-01T08:00:00Z') " +
                              "ON CONFLICT(invoice_no) DO UPDATE SET version = version + 1, saved_at = '2026-12-03T08:00:00Z'";
        using (var conn = new SqliteConnection($"Data Source={old};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE p2plus_drafts (invoice_no TEXT NOT NULL PRIMARY KEY COLLATE NOCASE, version INTEGER NOT NULL, body TEXT NOT NULL, saved_at TEXT NOT NULL); " + insert;
            cmd.ExecuteNonQuery();
        }
        var store = new DraftStore(old);
        Assert.Equal(("", "2026-12-01T08:00:00Z"), (store.Load("A-1")!.SavedBy, store.Load("A-1")!.SavedAt));

        store = new DraftStore(old);
        Assert.True(store.Save(new ReworkDraft { InvoiceNo = "A-1" }, 1, "anna").Saved);
        Assert.Equal("anna", store.Load("A-1")!.SavedBy);
        Assert.Equal("anna", store.Saved()["a-1"].By);

        using (var conn = new SqliteConnection($"Data Source={old};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = insert;
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(("", "2026-12-03T08:00:00Z"), (store.Load("A-1")!.SavedBy, store.Load("A-1")!.SavedAt));
        Assert.Equal("", store.Saved()["A-1"].By);
    }

    [Fact]
    public async Task TheSearchFindsTheUserButNotTheMailDomain() // 7
    {
        var invoice = await Ready(_api);
        Assert.Equal(200, (await Call(_api, "PUT", "/invoices/own", "id=" + Id(invoice), invoice.ToJsonString(), "anna.berg@contoso.example")).Status);
        var draft = Json(await Call(_api, "GET", "/p2plus/invoice", "no=M-2026-AR-00042"))["draft"]!;
        Assert.Equal(200, (await Call(_api, "PUT", "/p2plus/draft", "no=M-2026-AR-00042", draft.ToJsonString(), "Anna.Berg@contoso.example")).Status);
        Assert.Equal(2, Json(await Call(_api, "GET", "/invoices", "q=anna.b")).AsArray().Count);
        Assert.Empty(Json(await Call(_api, "GET", "/invoices", "q=contoso")).AsArray());
        Assert.Empty(Json(await Call(_api, "GET", "/invoices", "q=an")).AsArray());
        Assert.Equal(200, (await Call(_api, "PUT", "/p2plus/draft", "no=M-2026-AR-00042", Json(await Call(_api, "GET", "/p2plus/invoice", "no=M-2026-AR-00042"))["draft"]!.ToJsonString(), @"CONTOSO\otto")).Status);
        Assert.Empty(Json(await Call(_api, "GET", "/invoices", "q=contoso")).AsArray());
        Assert.Single(Json(await Call(_api, "GET", "/invoices", "q=otto")).AsArray());
    }
}