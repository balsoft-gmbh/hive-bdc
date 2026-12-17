using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The P2Plus invoice editor (design 2026-12-04-p2plus-editor.md): mapper, rework rules, draft store, API, host.</summary>
public sealed class P2PlusEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-p2plus-" + Guid.NewGuid());

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static P2PlusRow Invoice(string no = "M-2026-AR-21001", string art = "A", decimal gross = 119m, string original = "", DateTime? date = null, bool noPosting = false, DateTime? value = null,
        DateTime? termin = null) => P2PlusRow.Of(
        ("RECHNUNG", no + "   "), ("AOWERK", "12"), ("AOZIELGRP", "C"), ("AOPRODGRP", ""), ("ART", art),
        ("DATUM", date ?? new DateTime(2026, 3, 10)), ("BUCHUNGSPERIODE", noPosting ? null : new DateTime(2026, 3, 31)), ("PROJEKT", "P-1"),
        ("RECHNUNGADR", ""), ("ADRESSE", "K100"), ("AUFTRAG", "M-2025-AB-10001"), ("IHREBESTELLUNG", "PO 7"),
        ("BESTELLDATUM", new DateTime(2025, 11, 2)), ("IHRTEXT", "ref"), ("TERMIN", termin), ("FIRMA", "F1"),
        ("NETTOERLOES", 100m), ("USTPREIS", 19m), ("BRUTTO", gross), ("AOBETREFF", "Line one\r\n  Line   two\r\n\r\n"),
        ("VERTRETER", "V1"), ("PERSONAL", "S1"), ("AOURRECHNUNG", original), ("VALUTADATUM", value));

    private static P2PlusRow Position(int pos, decimal total, string article = "ART1", string reference = "", decimal rate = 19m) => P2PlusRow.Of(
        ("POSITION", pos), ("NAME", $" Item  {pos} "), ("MENGE", 1m), ("VKME", "Stück"), ("STKERLOES", total), ("ERLOES", total),
        ("UST", rate), ("USTPREIS", Math.Round(total * rate / 100m, 2)), ("ARTIKEL", article), ("TEXT", reference));

    private static P2PlusInvoiceRecord Record(P2PlusRow? invoice = null, IReadOnlyList<P2PlusRow>? positions = null,
        Dictionary<string, P2PlusRow>? referenced = null, DateTime? accepted = null, P2PlusRow? billTo = null) => new()
    {
        Invoice = invoice ?? Invoice(),
        Positions = positions ?? [Position(2, 40m), Position(1, 60m)],
        Order = P2PlusRow.Of(("AUFTRAG", "M-2025-AB-10001"), ("AOWERK", "1"), ("AOZIELGRP", "1C"), ("AOPRODGRP", "M")),
        BillTo = billTo ?? P2PlusRow.Of(("ADRESSE", "K100"), ("FIRMA", "F1"), ("FIRMA1", "Example GmbH "), ("FIRMA2", ""), ("ANREDE", "Herr"),
            ("VORNAME", "Max"), ("NACHNAME", "Muster"), ("FIRMA3", "Bau"), ("STRASSE", "Weg 1"), ("AOINDZONE", ""), ("LAND", "D"),
            ("PLZ", "12345"), ("ORT", "Stadt")),
        Company = P2PlusRow.Of(("FIRMA", "F1"), ("DEBITORKONTO", "30001")),
        Representative = P2PlusRow.Of(("VERTRETER", "V1"), ("NAME", "Mustermann, Erika"), ("ADRESSE", "A2")),
        RepresentativeAddress = P2PlusRow.Of(("TELEFON", "0123"), ("EMAIL", "e@example.com")),
        ContactAddress = P2PlusRow.Of(("NAME", "Office"), ("TELEFON", "0456"), ("EMAIL", "o@example.com")),
        Project = P2PlusRow.Of(("PROJEKT", "P-1"), ("AO_ISTABNAHME", accepted)),
        SerialNumbers = [P2PlusRow.Of(("SERIENNR", "S-0002"), ("STATUS", "1")), P2PlusRow.Of(("SERIENNR", "S-0001"), ("STATUS", "1")),
            P2PlusRow.Of(("SERIENNR", "S-0000"), ("STATUS", "4"))],
        ReferencedInvoices = referenced ?? new Dictionary<string, P2PlusRow>(StringComparer.OrdinalIgnoreCase),
    };

    // ── Mapper (failure case 4: the printed values) ───────────────────────────────────────────────

    [Fact]
    public void MapperReproducesThePrintedHeader()
    {
        var v = P2PlusInvoiceMapper.Map(Record(accepted: new DateTime(2026, 3, 1)));
        Assert.Equal("M-2026-AR-21001", v.InvoiceNo);
        Assert.Equal("12C21001", v.NumberPrinted);
        Assert.Equal("prepayment", v.Kind);
        Assert.Equal("1-1CM-M-2025-AB-10001", v.OrderNo);
        Assert.Equal("PO 7 vom 02.11.2025", v.YourOrder);
        Assert.Equal("K100", v.CustomerNo);
        Assert.Equal("30001", v.DebtorNo);
        Assert.Equal("S-0001 - S-0002 (2)", v.SerialRange);
        Assert.Equal(new DateOnly(2026, 3, 1), v.AcceptanceDate);
        Assert.Null(v.DeliveryDate);
        Assert.Equal(["Line one", "Line two"], v.Subject);
        Assert.Equal(["Example GmbH", "Herr Max Muster", "Bau", "Weg 1", "D 12345 Stadt"], v.Recipient);
        Assert.Equal(new ContactView("Erika Mustermann", "0123", "e@example.com"), v.OnSite);
        Assert.Equal("Office", v.Contact.Name);
        Assert.Equal([1, 2], v.Positions.Select(p => p.Position));
        Assert.Equal("Item 1", v.Positions[0].Text);
    }

    [Fact]
    public void AcceptanceAfterTheInvoiceDateIsNotPrinted()
        => Assert.Null(P2PlusInvoiceMapper.Map(Record(accepted: new DateTime(2026, 3, 11))).AcceptanceDate);

    /// <summary>Without an acceptance date the Liefertermin (TERMIN) fills the field, by the same rule: not after the invoice date.</summary>
    [Theory]
    [InlineData("2026-03-01", "2026-03-05", "2026-03-01")]
    [InlineData(null, "2026-03-05", "2026-03-05")]
    [InlineData(null, "2026-03-10", "2026-03-10")]
    [InlineData(null, "2026-03-11", null)]
    [InlineData("2026-03-11", "2026-03-05", "2026-03-05")]
    [InlineData(null, null, null)]
    public void WithoutAnAcceptanceDateTheLieferterminFillsTheField(string? accepted, string? termin, string? expected)
    {
        static DateTime? Day(string? text) => text is null ? null : DateTime.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var printed = P2PlusInvoiceMapper.Map(Record(Invoice(termin: Day(termin)), accepted: Day(accepted)));
        Assert.Equal(expected, printed.AcceptanceDate?.ToString("yyyy-MM-dd"));
        Assert.Equal(expected, ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>()).AcceptanceDate?.ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("R", "2026-04-09", "2026-04-09", "2026-04-09")]
    [InlineData("R", "2026-03-10", "2026-03-10", "2026-03-10")]
    [InlineData("R", "2026-03-09", "2026-03-09", null)]    // before the invoice date: shown, not proposed
    [InlineData("A", null, null, null)]
    [InlineData("G", "2026-04-09", null, null)]            // a credit note asks for no payment
    public void TheDueDateIsProposedFromTheValueDate(string art, string? stored, string? shown, string? proposed)
    {
        var printed = P2PlusInvoiceMapper.Map(Record(Invoice(art: art, value: stored is null ? null : DateTime.Parse(stored, System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Equal(shown, printed.ValueDate?.ToString("yyyy-MM-dd"));
        Assert.Equal(proposed, ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>()).DueDate?.ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("M-2026-AR-21007", "12C21007")]
    [InlineData("M-2026-GD-01234", "12CG1234")]
    public void PrintedNumberUsesTheTypeLetterOutsideAr(string no, string printed)
        => Assert.Equal(printed, P2PlusInvoiceMapper.NumberPrinted(Invoice(no)));

    [Fact]
    public void BillingAddressWinsOverTheCustomerAddress()
    {
        var invoice = P2PlusRow.Of(("RECHNUNGADR", "R9 "), ("ADRESSE", "K100"));
        Assert.Equal("R9", P2PlusInvoiceMapper.BillToNo(invoice));
    }

    // ── Rework rules R1, R3, R10 ─────────────────────────────────────────────────────────────────

    private static (InvoiceView Printed, ReworkDraft Draft) Final(decimal bookedGross, bool resolveEarlier = true)
    {
        var positions = new[]
        {
            Position(1, 1000m), Position(2, 500m),
            Position(3, -300m, "ANZUST", "M-2025-AR-20001 1 300.0"), Position(4, -200m, "ANZUST", "M-2025-AR-20001 2 200.0"),
            Position(5, -400m, "ANZUST", "M-2025-AR-20002 1 400.0"),
        };
        var earlier = new Dictionary<string, P2PlusRow>(StringComparer.OrdinalIgnoreCase)
        {
            ["M-2025-AR-20001"] = Invoice("M-2025-AR-20001"),
        };
        if (resolveEarlier) earlier["M-2025-AR-20002"] = Invoice("M-2025-AR-20002");
        var record = Record(Invoice(gross: bookedGross), positions, earlier);
        var printed = P2PlusInvoiceMapper.Map(record);
        var referenced = record.ReferencedInvoices.ToDictionary(kv => kv.Key,
            kv => (InvoiceView?)P2PlusInvoiceMapper.Map(new P2PlusInvoiceRecord { Invoice = kv.Value }), StringComparer.OrdinalIgnoreCase);
        return (printed, ReworkEngine.Propose(printed, referenced));
    }

    [Fact]
    public void DeductionLinesLeaveThePositionsAndBecomeOneBlockPerInvoice()
    {
        var (_, draft) = Final(714m);
        Assert.Equal([true, true, false, false, false], draft.Positions.Select(p => p.Included));
        Assert.All(draft.Positions.Where(p => !p.Included), p => Assert.Equal("R1", p.Rule));
        Assert.Equal(["M-2025-AR-20001", "M-2025-AR-20002"], draft.Deductions.Select(d => d.InvoiceNo));
        Assert.Equal(500m, draft.Deductions[0].Net);
        Assert.Equal(95m, draft.Deductions[0].Vat);
        Assert.Equal("12C20001", draft.Deductions[0].NumberPrinted);
        Assert.Equal(new DateOnly(2026, 3, 10), draft.Deductions[0].Date);
        Assert.Equal("Schlussrechnung", draft.Title);
    }

    [Fact]
    public void RemainingAmountMatchingTheBookingGivesNoWarning()
    {
        var (_, draft) = Final(714m);
        Assert.Equal(600m, draft.Totals.RemainingNet);
        Assert.Equal(714m, draft.Totals.RemainingGross);
        Assert.Null(draft.Totals.Warning);
    }

    [Theory]
    [InlineData(714.01, false)]
    [InlineData(713.99, false)]
    [InlineData(714.02, true)]
    [InlineData(713.98, true)]
    public void BookingDifferenceWarnsOnlyAboveOneCent(double booked, bool warns)
    {
        var (_, draft) = Final((decimal)booked);
        Assert.Equal(warns, draft.Totals.Warning is not null);
        if (warns) Assert.Contains("714,00", draft.Totals.Warning);
    }

    [Fact]
    public void AnUnknownDeductedInvoiceIsMarkedNotDropped()
    {
        var (_, draft) = Final(714m, resolveEarlier: false);
        var block = Assert.Single(draft.Deductions, d => d.InvoiceNo == "M-2025-AR-20002");
        Assert.True(block.Unresolved);
        Assert.Equal(400m, block.Net);
    }

    [Fact]
    public void EditedPositionsAreRecalculatedAndExcludedOnesLeaveTheTotal()
    {
        var (printed, draft) = Final(714m);
        draft.Positions[0].Quantity = 2m;
        draft.Positions[0].UnitPrice = 1000m;
        draft.Positions[0].Edited = true;
        draft.Positions[1].Included = false;
        ReworkEngine.Recalculate(draft, printed.Gross);
        Assert.Equal(2000m, draft.Positions[0].Total);
        Assert.Equal(380m, draft.Positions[0].Vat);
        Assert.Equal(1100m, draft.Totals.RemainingNet);
        Assert.NotNull(draft.Totals.Warning);
    }

    [Fact]
    public void ADeductionTheClerkLeavesOutIsNotDeducted()
    {
        var (printed, draft) = Final(714m);
        draft.Deductions[1].Included = false;
        ReworkEngine.Recalculate(draft, printed.Gross);
        Assert.Equal(1000m, draft.Totals.RemainingNet);
    }

    // ── Draft store (failure cases 8, 9) ─────────────────────────────────────────────────────────

    [Fact]
    public void ASecondWindowCannotOverwriteANewerSave()
    {
        var store = new DraftStore(Path.Combine(_dir, "d.db"));
        var (_, draft) = Final(714m);
        Assert.True(store.Save(draft, 0, "clerk").Saved);
        var stale = new DraftStore(Path.Combine(_dir, "d.db"));
        var result = stale.Save(Final(714m).Draft, 0, "clerk");
        Assert.False(result.Saved);
        Assert.Equal(1, result.Version);
        Assert.Equal(1, store.Load("m-2026-ar-21001")!.Version);
        Assert.True(store.Save(draft, 1, "clerk").Saved);
    }

    [Fact]
    public void ABrokenDraftIsReportedAndKept()
    {
        string path = Path.Combine(_dir, "d.db");
        var store = new DraftStore(path);
        store.Save(Final(714m).Draft, 0, "clerk");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE p2plus_drafts SET body = '{broken'";
            cmd.ExecuteNonQuery();
        }
        var loaded = store.Load("M-2026-AR-21001")!;
        Assert.Null(loaded.Draft);
        Assert.NotNull(loaded.Problem);
        Assert.Equal(1, loaded.Version);
    }

    // ── API (failure cases 1, 2, 6) ──────────────────────────────────────────────────────────────

    private sealed class FakeSource(P2PlusInvoiceRecord? record, bool down = false) : IP2PlusSource
    {
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => down ? throw new P2PlusUnavailableException("The P2Plus database is not reachable.")
                : Task.FromResult<IReadOnlyList<InvoiceSummary>>([new("M-2026-AR-21001", "12C21001", "prepayment", null, "Example GmbH", "P-1", 119m)]);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct)
            => down ? throw new P2PlusUnavailableException("The P2Plus database is not reachable.")
                : Task.FromResult(record is not null && string.Equals(invoiceNo, record.Invoice.Text("RECHNUNG"), StringComparison.OrdinalIgnoreCase) ? record : null);

        public Task PingAsync(CancellationToken ct)
            => down ? throw new P2PlusUnavailableException("The P2Plus database is not reachable.") : Task.CompletedTask;
    }

    private EditorApi Api(bool licensed = true, bool down = false)
        => new(new FakeSource(Record(), down), new DraftStore(Path.Combine(_dir, "api.db")), () => licensed);

    private static async Task<(int Status, JsonNode? Body)> Call(EditorApi api, string method, string path, string query = "", string body = "")
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(method, path, q, body);
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return (call.Status, JsonNode.Parse(call.Answer));
    }

    [Fact]
    public async Task WithoutTheFeatureEveryRouteButStatusIsRefused()
    {
        var api = Api(licensed: false);
        Assert.Equal(403, (await Call(api, "GET", "/invoices")).Status);
        Assert.Equal(403, (await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001")).Status);
        Assert.Equal(403, (await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-21001", "{}")).Status);
        var status = await Call(api, "GET", "/p2plus/status");
        Assert.Equal(200, status.Status);
        Assert.False(status.Body!["licensed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnUnreachableDatabaseAnswers503WithItsReason()
    {
        var api = Api(down: true);
        var (status, body) = await Call(api, "GET", "/invoices", "q=x");
        Assert.Equal(503, status);
        Assert.Contains("not reachable", body!["error"]!.GetValue<string>());
        Assert.Equal("unreachable", (await Call(api, "GET", "/p2plus/status")).Body!["database"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnUnknownInvoiceAnswers404AndAMissingNumber400()
    {
        var api = Api();
        Assert.Equal(404, (await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-99999")).Status);
        Assert.Equal(400, (await Call(api, "GET", "/p2plus/invoice")).Status);
    }

    [Fact]
    public async Task OpenSaveAndReopenKeepsTheRework()
    {
        var api = Api();
        var (status, body) = await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        Assert.Equal(200, status);
        Assert.False(body!["saved"]!.GetValue<bool>());
        var draft = body["draft"]!.AsObject();
        draft["title"] = "Rechnung (überarbeitet)";
        var saved = await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-21001", draft.ToJsonString());
        Assert.Equal(200, saved.Status);
        Assert.Equal(1, saved.Body!["version"]!.GetValue<long>());
        var again = await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-21001", draft.ToJsonString());
        Assert.Equal(409, again.Status);
        var reopened = await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        Assert.True(reopened.Body!["saved"]!.GetValue<bool>());
        Assert.Equal("Rechnung (überarbeitet)", reopened.Body["draft"]!["title"]!.GetValue<string>());
        var list = await Call(api, "GET", "/invoices");
        Assert.True(list.Body![0]!["hasDraft"]!.GetValue<bool>());
        Assert.True((await Call(api, "DELETE", "/p2plus/draft", "no=M-2026-AR-21001")).Body!["deleted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ABrokenRequestBodyIsRefused()
        => Assert.Equal(400, (await Call(Api(), "PUT", "/p2plus/draft", "no=M-2026-AR-21001", "{not json")).Status);

    // ── Reader statements (failure cases 3, 5, 13) ───────────────────────────────────────────────

    [Fact]
    public void ReaderStatementsOnlyReadUseParametersAndAvoidNewerSyntax()
    {
        string[] newer = ["STRING_AGG", "OPENJSON", "TRIM(", "CONCAT_WS", "STRING_SPLIT", "JSON_VALUE", "IIF(", "TRY_CONVERT", "FORMAT("];
        foreach (var sql in P2PlusReader.Statements)
        {
            Assert.StartsWith("SELECT", sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
            foreach (var word in new[] { "INSERT", "UPDATE ", "DELETE", "MERGE", "EXEC", "DROP", "ALTER", "CREATE" })
                Assert.DoesNotContain(word, sql, StringComparison.OrdinalIgnoreCase);
            foreach (var word in newer)
                Assert.DoesNotContain(word, sql.Replace("LTRIM(", "").Replace("RTRIM(", ""), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("@", sql);
        }
    }

    [Fact]
    public void ConnectionsAreOpenedReadOnly()
        => Assert.Equal(Microsoft.Data.SqlClient.ApplicationIntent.ReadOnly,
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(P2PlusReader.ReadOnlyConnection("Server=x;Database=y;User ID=u")).ApplicationIntent);

    [Fact]
    public void SearchTextCannotWidenTheLikePattern()
        => Assert.Equal("100[%][_]x[[]", P2PlusReader.EscapeLike("100%_x["));

    // ── Host (failure cases 7, 12) ───────────────────────────────────────────────────────────────

    private ConsoleWebHost Host()
    {
        string console = Path.Combine(_dir, "console");
        Directory.CreateDirectory(Path.Combine(console, "p2plus"));
        File.WriteAllText(Path.Combine(console, "index.html"), "<html>root</html>");
        File.WriteAllText(Path.Combine(console, "p2plus", "index.html"), "<html>editor</html>");
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"), "{\"secret\":1}");
        return new ConsoleWebHost(Api(), new ConsoleSite(console), NullLogger.Instance, "9.9.9", 0);
    }

    private const int EditorPort = 5090;

    private static async Task<(int Status, string Body, string? Location)> Serve(ConsoleWebHost host, string path, IPAddress remote,
        string method = "GET", string? hostHeader = "127.0.0.1:5090", string? origin = null, string body = "")
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        if (hostHeader is not null) http.Request.Host = HostString.FromUriComponent(hostHeader);
        if (origin is not null) http.Request.Headers.Origin = origin;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Connection.RemoteIpAddress = remote;
        http.Connection.LocalPort = EditorPort;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, new StreamReader(http.Response.Body, Encoding.UTF8).ReadToEnd(), http.Response.Headers.Location);
    }

    [Fact]
    public async Task OnlyThisMachineIsServed()
    {
        var host = Host();
        Assert.Equal(403, (await Serve(host, "/api/p2plus/status", IPAddress.Parse("10.0.0.5"))).Status);
        Assert.Equal(403, (await Serve(host, "/p2plus/", IPAddress.Parse("192.168.1.20"))).Status);
        Assert.Equal(200, (await Serve(host, "/api/p2plus/status", IPAddress.Loopback)).Status);
        Assert.Equal(200, (await Serve(host, "/api/p2plus/status", IPAddress.IPv6Loopback)).Status);
    }

    // ── Host and Origin (design 2026-12-05-p2plus-editor-host-origin-guard.md, H1 to H7) ─────────────────────────

    [Theory]
    [InlineData("evil.example:5090")]
    [InlineData("127.0.0.1:5091")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1.evil.example:5090")]
    [InlineData(null)]
    public async Task AnUnknownHostIsRefusedBeforeAnythingIsServed(string? hostHeader)
    {
        var host = Host();
        var api = await Serve(host, "/api/p2plus/status", IPAddress.Loopback, hostHeader: hostHeader);
        Assert.Equal(403, api.Status);
        Assert.Contains("unknown host", api.Body);
        Assert.Equal(403, (await Serve(host, "/p2plus/", IPAddress.Loopback, hostHeader: hostHeader)).Status);
        Assert.Equal(403, (await Serve(host, "/api/me", IPAddress.Loopback, hostHeader: hostHeader)).Status);
    }

    [Theory]
    [InlineData("127.0.0.1:5090")]
    [InlineData("localhost:5090")]
    [InlineData("LOCALHOST:5090")]
    [InlineData("[::1]:5090")]
    public async Task TheLoopbackNamesOnTheEditorPortAreServed(string hostHeader)
    {
        var host = Host();
        Assert.Equal(200, (await Serve(host, "/api/p2plus/status", IPAddress.Loopback, hostHeader: hostHeader)).Status);
        Assert.Equal(200, (await Serve(host, "/p2plus/", IPAddress.Loopback, hostHeader: hostHeader)).Status);
    }

    [Theory]
    [InlineData("PUT", "/api/p2plus/draft")]
    [InlineData("DELETE", "/api/p2plus/draft")]
    [InlineData("POST", "/api/p2plus/recalculate")]
    public async Task AWriteFromAForeignOriginIsRefused(string method, string path)
    {
        var host = Host();
        var foreign = await Serve(host, path, IPAddress.Loopback, method, origin: "http://evil.example", body: "{}");
        Assert.Equal(403, foreign.Status);
        Assert.Contains("foreign origin", foreign.Body);
        Assert.Equal(403, (await Serve(host, path, IPAddress.Loopback, method, origin: "http://127.0.0.1:5091", body: "{}")).Status);
        Assert.Equal(403, (await Serve(host, path, IPAddress.Loopback, method, origin: "null", body: "{}")).Status);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5090")]
    [InlineData(null)]
    public async Task AWriteFromTheEditorItselfOrWithoutOriginReachesTheApi(string? origin)
    {
        var host = Host();
        var answer = await Serve(host, "/api/p2plus/draft", IPAddress.Loopback, "PUT", origin: origin, body: "{}");
        Assert.NotEqual(403, answer.Status);
        Assert.DoesNotContain("foreign origin", answer.Body);
    }

    [Fact]
    public async Task AReadWithAForeignOriginIsServedBecauseTheHostIsChecked()
    {
        var host = Host();
        Assert.Equal(200, (await Serve(host, "/api/p2plus/status", IPAddress.Loopback, origin: "http://evil.example")).Status);
    }

    [Fact]
    public async Task ConsoleFilesOnlyAndTheRootOpensTheEditor()
    {
        var host = Host();
        var editor = await Serve(host, "/p2plus/", IPAddress.Loopback);
        Assert.Equal(200, editor.Status);
        Assert.Contains("editor", editor.Body);
        Assert.Equal("/invoices/", (await Serve(host, "/", IPAddress.Loopback)).Location);
        var escape = await Serve(host, "/../appsettings.json", IPAddress.Loopback);
        Assert.Equal(404, escape.Status);
        Assert.DoesNotContain("secret", escape.Body);
        Assert.Equal(404, (await Serve(host, "/api/status", IPAddress.Loopback)).Status);
        var me = JsonNode.Parse((await Serve(host, "/api/me", IPAddress.Loopback)).Body)!;
        Assert.Equal("editor", me["mode"]!.GetValue<string>());
    }

    // ── PDF and e-invoice (design 2026-12-04-p2plus-editor-pdf-einvoice.md) ─────────────────────────────────────

    private static readonly Dictionary<string, string> Seller = new()
    {
        ["BT-27"] = "Beispiel Modulbau GmbH", ["BT-35"] = "Werkstraße 1", ["BT-38"] = "12345", ["BT-37"] = "Musterstadt",
        ["BT-40"] = "DE", ["BT-31"] = "DE123456788", ["BT-32"] = "12/345/67890", ["BT-84"] = "DE02120300000000202051",
        ["BT-86"] = "BYLADEM1001",
    };

    private static ReworkDraft Ready(ReworkDraft draft)
    {
        draft.BuyerReference = "991-12345-67";
        draft.BuyerEInvoiceAddress = "rechnung@kunde.example";
        draft.DueDate = new DateOnly(2026, 4, 10);
        return draft;
    }

    [Theory]
    [InlineData("A", false, "875")]
    [InlineData("R", false, "380")]
    [InlineData("G", false, "384")]
    [InlineData("A", true, "877")]
    [InlineData("G", true, "384")]
    public void TypeCodeFollowsKindAndDeductions(string art, bool deducts, string code)
        => Assert.Equal(code, EInvoiceExport.TypeCode(P2PlusInvoiceMapper.Map(Record(Invoice(art: art))), deducts));

    [Theory]
    [InlineData("Stück", "H87")]
    [InlineData("", "LS")]
    [InlineData("m²", "MTK")]
    [InlineData("Satz", "C62")]
    public void UnitsBecomeUneceCodes(string unit, string code) => Assert.Equal(code, EInvoiceExport.UnitCode(unit));

    // ── Buyer name (design 2026-12-06-p2plus-buyer-name-and-row-alignment.md, N1 to N6) ──────────

    private static P2PlusRow BillTo(string firma1, string firma2, string firma3 = "") => P2PlusRow.Of(("ADRESSE", "K200"), ("FIRMA", "F1"),
        ("FIRMA1", firma1), ("FIRMA2", firma2), ("ANREDE", ""), ("FIRMA3", firma3), ("STRASSE", "Weg 1"), ("AOINDZONE", ""),
        ("LAND", "D"), ("PLZ", "12345"), ("ORT", "Stadt"));

    [Fact]
    public void TheInvoiceDateIsTheP2PlusDateOnTheDraftThePrintAndTheEInvoice()
    {
        var printed = P2PlusInvoiceMapper.Map(Record(Invoice(date: new DateTime(2026, 4, 7))));
        var draft = ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(new DateOnly(2026, 3, 31), printed.PostingDate);
        Assert.Equal(new DateOnly(2026, 4, 7), draft.Date);
        Assert.Equal("07.04.2026", InvoiceLayout.Data(draft, printed, null).Fields["InvoiceDate"]);
        Assert.Equal("2026-04-07", EInvoiceExport.Content(Ready(draft), printed, Seller, EInvoiceExport.XRechnung).Fields["BT-2"]);
    }

    [Fact]
    public void WithoutAPostingDateTheInvoiceDateIsTheP2PlusDate()
    {
        var record = Record(Invoice(date: new DateTime(2026, 4, 7), noPosting: true));
        var draft = ReworkEngine.Propose(P2PlusInvoiceMapper.Map(record), new Dictionary<string, InvoiceView?>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(new DateOnly(2026, 4, 7), draft.Date);
    }

    private static (InvoiceView Printed, ReworkDraft Draft) WithBuyer(P2PlusRow billTo)
    {
        var printed = P2PlusInvoiceMapper.Map(Record(billTo: billTo));
        return (printed, ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(StringComparer.OrdinalIgnoreCase)));
    }

    private static string BuyerName(InvoiceView printed, ReworkDraft draft)
        => EInvoiceExport.Content(Ready(draft), printed, Seller, EInvoiceExport.XRechnung).Fields["BT-44"];

    [Theory]
    [InlineData("Musteramt für", "Liegenschaftsverwaltung", "", "Musteramt für Liegenschaftsverwaltung")]
    [InlineData("Example GmbH", "", "", "Example GmbH")]
    [InlineData("Beispielbetrieb Land", "Rechnungsstelle", "", "Beispielbetrieb Land Rechnungsstelle")]
    [InlineData("Musteramt für", "Liegenschaftsverwaltung", "Vergabestelle", "Musteramt für Liegenschaftsverwaltung")]
    public void TheBuyerNameJoinsBothP2PlusNameLines(string firma1, string firma2, string firma3, string expected)
    {
        var (printed, draft) = WithBuyer(BillTo(firma1, firma2, firma3));
        Assert.Equal(expected, printed.BuyerAddress.Name);
        Assert.Equal(expected, BuyerName(printed, draft));
    }

    [Theory]
    [InlineData("corr", "G")]
    [InlineData("Invoice", "R")]
    [InlineData("PREPAY", "A")]
    [InlineData("in", "")]
    [InlineData("11CG0042", "")]
    public void AKindWordSearchesByItsArt(string text, string art) => Assert.Equal(art, P2PlusReader.ArtFor(text));

    [Theory]
    [InlineData("1.302.736,74", "130273674")]
    [InlineData("302.647", "302647")]
    [InlineData("-0,03 €", "003")]
    [InlineData("11CG0042", "")]
    [InlineData("Saved", "")]
    [InlineData(" ", "")]
    public void AnAmountAsShownIsSearchedByItsDigits(string text, string digits) => Assert.Equal(digits, P2PlusReader.AmountDigits(text));

    [Fact]
    public void TheListSearchCoversEveryShownColumn()
    {
        string sql = P2PlusReader.SearchSql;
        Assert.Contains("P.Printed LIKE @compact", sql);                    // printed number, built as NumberPrinted builds it
        Assert.Contains("WHEN PARSENAME(N.Dotted, 2) = 'AR' THEN RIGHT(PARSENAME(N.Dotted, 1), 5)", sql);
        Assert.Contains("CONVERT(varchar(10), R.DATUM, 104) LIKE @like", sql);  // dd.MM.yyyy
        Assert.Contains("R.ART = @art", sql);
        Assert.Contains("LIKE @digits", sql);
        Assert.Contains("R.PROJEKT LIKE @like", sql);
        Assert.Contains("+ ' ' + ISNULL(RTRIM(A.FIRMA2), '')) LIKE @like", sql);   // a name over both lines
    }

    [Fact]
    public void TheListSearchesAndShowsBothNameLines()
    {
        Assert.Contains("A.FIRMA2 LIKE @like", P2PlusReader.SearchSql);
        Assert.Contains("A.FIRMA1, A.FIRMA2", P2PlusReader.SearchSql);
        Assert.Equal("Musteramt für Liegenschaftsverwaltung", P2PlusInvoiceMapper.BuyerName(BillTo("Musteramt für", "Liegenschaftsverwaltung")));
    }

    [Fact]
    public void TheClerksNameLinesWinInTheBuyerName()
    {
        var (printed, draft) = WithBuyer(BillTo("Musteramt für", "Liegenschaftsverwaltung"));
        draft.Recipient[0] = "MLV";
        draft.Recipient[1] = "Abteilung Nord";
        Assert.Equal("MLV Abteilung Nord", BuyerName(printed, draft));
    }

    [Fact]
    public void WithoutRecipientLinesTheBuyerNameComesFromP2Plus()
    {
        var (printed, draft) = WithBuyer(BillTo("Musteramt für", "Liegenschaftsverwaltung"));
        draft.Recipient.Clear();
        Assert.Equal("Musteramt für Liegenschaftsverwaltung", BuyerName(printed, draft));
    }

    // ── Corrected invoice (design 2026-12-06-p2plus-corrected-invoice-reference.md, C1 to C4) ─────

    private static (InvoiceView Printed, ReworkDraft Draft) Correction(string art, string? original, P2PlusRow? corrected,
        IReadOnlyList<P2PlusRow>? positions = null, decimal gross = 119m)
    {
        var record = Record(Invoice(art: art, gross: gross, original: original ?? ""), positions);
        record = new P2PlusInvoiceRecord
        {
            Invoice = record.Invoice, Positions = record.Positions, Order = record.Order, BillTo = record.BillTo, Company = record.Company,
            Representative = record.Representative, RepresentativeAddress = record.RepresentativeAddress, ContactAddress = record.ContactAddress,
            Project = record.Project, SerialNumbers = record.SerialNumbers, CorrectedInvoice = corrected,
        };
        var printed = P2PlusInvoiceMapper.Map(record);
        return (printed, ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(StringComparer.OrdinalIgnoreCase)));
    }

    private static IReadOnlyDictionary<string, string> Fields(InvoiceView printed, ReworkDraft draft)
        => EInvoiceExport.Content(Ready(draft), printed, Seller, EInvoiceExport.XRechnung).Fields;

    [Fact]
    public void ACorrectionNamesThePrintedNumberAndDateOfTheInvoiceItCorrects()
    {
        var (printed, draft) = Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)));
        Assert.Equal(P2PlusInvoiceMapper.NumberPrinted(Invoice("M-2026-AR-21000", art: "R")), printed.CorrectedInvoiceNo);
        Assert.Equal(new DateOnly(2026, 6, 12), printed.CorrectedInvoiceDate);
        var f = Fields(printed, draft);
        Assert.Equal("384", f["BT-3"]);
        Assert.Equal(printed.CorrectedInvoiceNo, f["BT-25"]);
        Assert.Equal(printed.CorrectedInvoiceDate!.Value.ToString("yyyy-MM-dd"), f["BT-26"]);
    }

    [Theory]
    [InlineData(EInvoiceExport.XRechnung)]
    [InlineData(EInvoiceExport.Zugferd)]
    public void ACorrectionWithADeductedPositionKeepsTheTotalOfThePdf(string format)
    {
        var (printed, draft) = Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)),
            [Position(1, 100m), Position(2, -20m)], 95.20m);
        Assert.Equal("95,20", EInvoiceExport.Content(Ready(draft), printed, Seller, format).Fields["BT-112"]);
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, format);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        string xml;
        if (format == EInvoiceExport.XRechnung) xml = Encoding.UTF8.GetString(r.File!);
        else
        {
            Directory.CreateDirectory(_dir);
            string file = Path.Combine(_dir, r.FileName);
            File.WriteAllBytes(file, r.File!);
            xml = Balsoft.Hive.BDC.EInvoice.EInvoiceGenerator.ExtractEmbeddedXml(file)!;
        }
        Assert.Contains("GrandTotalAmount>95.20<", xml);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("opposite signs"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACorrectionWithANegativeTotalIsRefusedWithTheReason(bool produce)
    {
        var (printed, draft) = Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)),
            [Position(1, 100m), Position(2, -120m)], -23.80m);
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.XRechnung, produce);
        Assert.False(r.Ok);
        Assert.Contains(r.Problems, p => p.Contains("ERP total -23.80"));
    }

    [Fact]
    public void TheCorrectedInvoiceReachesTheXRechnung()
    {
        var (printed, draft) = Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)));
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.XRechnung);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        var xml = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(r.File!));
        System.Xml.Linq.XNamespace ram = "urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100";
        var reference = Assert.Single(xml.Descendants(ram + "InvoiceReferencedDocument"));
        Assert.Equal(printed.CorrectedInvoiceNo, reference.Element(ram + "IssuerAssignedID")?.Value);
        Assert.Contains("20260612", reference.ToString());
    }

    [Fact]
    public void TheBlankWordTemplateHasNoCorrectionRow()
    {
        using var ms = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(ms);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(ms.ToArray()), false);
        Assert.DoesNotContain("Korrektur zu Rechnung", doc.MainDocumentPart!.Document.InnerText);
    }

    // ── Seller legal details (design 2026-12-06-p2plus-seller-legal-details.md, S1 to S4) ───────

    private static readonly System.Xml.Linq.XNamespace Ram = "urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100";

    private static (System.Xml.Linq.XElement Seller, string Footer) SellerParty(Dictionary<string, string> seller)
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, seller, EInvoiceExport.XRechnung);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        var xml = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(r.File!));
        using var ms = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(ms, EInvoiceExport.Content(Ready(draft), printed, seller, EInvoiceExport.XRechnung));
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(ms.ToArray()), false);
        return (xml.Descendants(Ram + "SellerTradeParty").Single(), string.Concat(doc.MainDocumentPart!.FooterParts.Select(f => f.Footer.InnerText)));
    }

    [Fact]
    public void TheSellersRegisterAndLegalDetailsReachTheEInvoiceAndTheFooter()
    {
        var seller = new Dictionary<string, string>(Seller) { ["BT-30"] = "HRB 12345", ["BT-33"] = "Sitz Musterstadt, Geschäftsführer Max Muster" };
        var (party, footer) = SellerParty(seller);
        Assert.Equal("HRB 12345", party.Element(Ram + "SpecifiedLegalOrganization")?.Element(Ram + "ID")?.Value);
        Assert.Equal("Sitz Musterstadt, Geschäftsführer Max Muster", party.Element(Ram + "Description")?.Value);
        Assert.Contains("Handelsregister: HRB 12345 · Sitz Musterstadt, Geschäftsführer Max Muster", footer);
    }

    [Fact]
    public void WithoutLegalDetailsNothingIsAddedAndNoSampleIsPrinted()
    {
        var (party, footer) = SellerParty(Seller);
        Assert.Null(party.Element(Ram + "SpecifiedLegalOrganization"));
        Assert.Null(party.Element(Ram + "Description"));
        Assert.DoesNotContain("Handelsregister", footer);
    }

    [Fact]
    public void OnlyLegalDetailsLeaveOutTheRegisterLabel()
    {
        var (party, footer) = SellerParty(new Dictionary<string, string>(Seller) { ["BT-33"] = "Sitz Musterstadt" });
        Assert.Equal("Sitz Musterstadt", party.Element(Ram + "Description")?.Value);
        Assert.DoesNotContain("Handelsregister", footer);
        Assert.Contains("Sitz Musterstadt", footer);
    }

    [Fact]
    public void WritesTheP2PlusPartOfTheReleaseCorpus()
    {
        if (EInvoiceCorpusTests.Folder is not { } folder) return;
        Directory.CreateDirectory(folder);
        var seller = new Dictionary<string, string>(Seller) { ["BT-31"] = "DE123456788", ["BT-30"] = "HRB 12345", ["BT-33"] = "Sitz Musterstadt, Geschäftsführer Max Muster" };
        var cases = new[]
        {
            ("p2plus-invoice", WithBuyer(BillTo("Musteramt für", "Liegenschaftsverwaltung"))),
            ("p2plus-references", WithReferences()),
            ("p2plus-correction", Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)))),
            ("p2plus-correction-deduction", Correction("G", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R", date: new DateTime(2026, 6, 12)),
                [Position(1, 100m), Position(2, -20m)], 95.20m)),
        };
        foreach (var (name, (printed, draft)) in cases)
        {
            Ready(draft).BuyerReference = "04011000-12345-03";
            foreach (var (format, ext) in new[] { (EInvoiceExport.XRechnung, "xml"), (EInvoiceExport.Zugferd, "pdf") })
            {
                var r = EInvoiceExport.EInvoice(draft, printed, seller, format);
                Assert.True(r.Ok, string.Join("\n", r.Problems));
                File.WriteAllBytes(Path.Combine(folder, $"{name}_{format}.{ext}"), r.File!);
            }
        }
    }

    // ── Header references, customer contact, service period (design 2026-12-10-invoice-header-references.md, H1 to H7) ──

    private static readonly System.Xml.Linq.XNamespace Udt = "urn:un:unece:uncefact:data:standard:UnqualifiedDataType:100";

    private static (InvoiceView Printed, ReworkDraft Draft) WithReferences()
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        draft.ContractNo = "V-2026-1";
        draft.TenderNo = "2025_Z002";
        draft.CustomerOrderNo = "A-4711";
        draft.PeriodStart = new DateOnly(2026, 1, 1);
        draft.PeriodEnd = new DateOnly(2026, 3, 31);
        draft.AcceptanceDate = new DateOnly(2026, 2, 27);
        draft.CustomerContact = new DraftContact { Name = "Petra Kunde", Phone = "0789", Email = "p.kunde@example.com" };
        return (printed, draft);
    }

    private static System.Xml.Linq.XDocument XRechnungOf(InvoiceView printed, ReworkDraft draft)
    {
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.XRechnung);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        return System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(r.File!));
    }

    private static string? Id(System.Xml.Linq.XDocument xml, string element)
        => xml.Descendants(Ram + element).SingleOrDefault()?.Element(Ram + "IssuerAssignedID")?.Value;

    private static string? Day(System.Xml.Linq.XDocument xml, string element)
        => xml.Descendants(Ram + element).SingleOrDefault()?.Descendants(Udt + "DateTimeString").Single().Value;

    [Fact]
    public void TheHeaderReferencesReachTheXRechnung()
    {
        var (printed, draft) = WithReferences();
        var xml = XRechnungOf(printed, draft);
        Assert.Equal("PO 7", Id(xml, "BuyerOrderReferencedDocument"));
        Assert.Equal("V-2026-1", Id(xml, "ContractReferencedDocument"));
        Assert.Equal("2025_Z002", Id(xml, "AdditionalReferencedDocument"));
        Assert.Equal("20260227", Day(xml, "ActualDeliverySupplyChainEvent"));
        Assert.Equal("20260101", Day(xml, "StartDateTime"));
        Assert.Equal("20260331", Day(xml, "EndDateTime"));
        Assert.Equal(Ram + "ApplicableHeaderTradeSettlement", xml.Descendants(Ram + "BillingSpecifiedPeriod").Single().Parent!.Name);
        string buyer = xml.Descendants(Ram + "BuyerTradeParty").Single().Element(Ram + "DefinedTradeContact")!.ToString();
        Assert.Contains("Petra Kunde", buyer);
        Assert.Contains("0789", buyer);
        Assert.Contains("p.kunde@example.com", buyer);
    }

    [Fact]
    public void TheCustomersOrderNumberIsANoteNeverTheSellersOrder()
    {
        var (printed, draft) = WithReferences();
        var xml = XRechnungOf(printed, draft);
        Assert.Null(Id(xml, "SellerOrderReferencedDocument"));
        Assert.Contains(xml.Descendants(Ram + "IncludedNote"), n => n.Value.Contains("Auftragsnummer: A-4711"));
    }

    [Fact]
    public void ADraftWithoutTheNewFieldsWritesNoneOfThem() // H1, H5
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        var node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(draft, DraftStore.Json))!.AsObject();
        foreach (var key in new[] { "contractNo", "tenderNo", "customerOrderNo", "periodStart", "periodEnd", "customerContact" }) Assert.True(node.Remove(key), key);
        var old = System.Text.Json.JsonSerializer.Deserialize<ReworkDraft>(node.ToJsonString(), DraftStore.Json)!;
        var xml = XRechnungOf(printed, old);
        foreach (var name in new[] { "ContractReferencedDocument", "AdditionalReferencedDocument", "BillingSpecifiedPeriod" }) Assert.Empty(xml.Descendants(Ram + name));
        Assert.Null(xml.Descendants(Ram + "BuyerTradeParty").Single().Element(Ram + "DefinedTradeContact"));
        Assert.DoesNotContain("Auftragsnummer", xml.ToString());
        Assert.Empty(xml.Descendants(Ram + "ActualDeliverySupplyChainEvent"));
        Assert.Equal("Example GmbH", xml.Descendants(Ram + "ShipToTradeParty").Single().Element(Ram + "Name")?.Value);
    }

    [Theory] // H2
    [InlineData("PO 7 vom 02.11.2025", "PO 7")]
    [InlineData("Auftrag 2024_0048 vom 01.02.2024 ", "Auftrag 2024_0048")]
    [InlineData("vom 16.12.2025", null)]
    [InlineData("PO 7", "PO 7")]
    [InlineData("Vertrag vom 03.04./28.05.2025", "Vertrag vom 03.04./28.05.2025")]
    [InlineData("", null)]
    public void ThePurchaseOrderNumberIsSentWithoutItsDate(string typed, string? sent)
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        draft.YourOrder = typed;
        Assert.Equal(sent, Fields(printed, draft).GetValueOrDefault("BT-13"));
        Assert.Equal(typed, InvoiceLayout.Data(draft, printed, null).Fields["YourOrder"]);
    }

    [Theory] // H3
    [InlineData(EInvoiceExport.XRechnung)]
    [InlineData(EInvoiceExport.Zugferd)]
    public void AServicePeriodThatEndsBeforeItStartsStopsTheEInvoice(string format)
    {
        var (printed, draft) = WithReferences();
        draft.PeriodEnd = new DateOnly(2025, 12, 31);
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, format);
        Assert.False(r.Ok);
        Assert.Contains(r.Problems, p => p.Contains("BT-74") && p.Contains("31.12.2025"));
    }

    [Fact] // H4
    public void OneEndOfTheServicePeriodIsEnough()
    {
        var (printed, draft) = WithReferences();
        draft.PeriodStart = null;
        var xml = XRechnungOf(printed, draft);
        Assert.Null(Day(xml, "StartDateTime"));
        Assert.Equal("20260331", Day(xml, "EndDateTime"));
    }

    [Fact] // H7
    public void TheContactTheClerkTypedIsTheSellerContactOfTheEInvoice()
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        draft.Contact = new DraftContact { Name = "Nora Neu", Phone = "0555 123", Email = "n.neu@example.com" };
        var f = Fields(printed, draft);
        Assert.Equal(("Nora Neu", "0555 123", "n.neu@example.com"), (f["BT-41"], f["BT-42"], f["BT-43"]));
        Assert.Equal("Nora Neu", InvoiceLayout.Data(draft, printed, null).Fields["ContactName"]);
        draft.Contact = null;
        Assert.Equal("Office", Fields(printed, draft)["BT-41"]);
    }

    [Fact]
    public void AContactWithoutAPhoneNeverSendsTheTemplatesSamplePhone()
    {
        var (printed, draft) = WithBuyer(BillTo("Example GmbH", ""));
        draft.Contact = new DraftContact { Name = "Nora Neu", Email = "n.neu@example.com" };
        var docx = EInvoiceExport.Docx(EInvoiceExport.Content(Ready(draft), printed, Seller, EInvoiceExport.Zugferd));
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(docx), false);
        Assert.DoesNotContain("+49 123 4567-0", doc.MainDocumentPart!.Document.InnerText);
    }

    [Fact]
    public void TheBlankWordTemplateHasNoneOfTheOptionalReferenceRows()
    {
        using var ms = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(ms);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(ms.ToArray()), false);
        foreach (var label in new[] { "Vertragsnummer", "Vergabenummer", "Abnahmedatum", "Ansprechpartner Kunde" })
            Assert.DoesNotContain(label, doc.MainDocumentPart!.Document.InnerText);
    }

    [Fact]
    public void TheBlankWordTemplateHasNoLegalLine()
    {
        using var ms = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(ms);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(ms.ToArray()), false);
        Assert.DoesNotContain("Handelsregister", string.Concat(doc.MainDocumentPart!.FooterParts.Select(f => f.Footer.InnerText)));
    }

    [Fact]
    public void TheReferenceBlockGivesLeitwegIdAndAddressTheRoomOfTwentyCharacters()
    {
        using var ms = new MemoryStream();
        Balsoft.Hive.BDC.Documents.Word.WordTemplateBuilder.Write(ms);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(ms.ToArray()), false);
        var grid = doc.MainDocumentPart!.Document.Descendants<DocumentFormat.OpenXml.Wordprocessing.Table>()
            .Single(t => t.InnerText.Contains("E-Rechnungsadresse"))
            .GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.TableGrid>()!
            .Elements<DocumentFormat.OpenXml.Wordprocessing.GridColumn>().Select(c => int.Parse(c.Width!.Value!)).ToList();
        Assert.Equal(9500, grid.Sum());
        Assert.True(grid[1] >= 2900, $"left value column {grid[1]} twips: a 20-character Leitweg-ID wraps mid-word below 2900");
        Assert.True(grid[0] >= 2650, $"left label column {grid[0]} twips: 'Leitweg-ID / Ihre Referenz:' wraps below 2650");

        var contact = doc.MainDocumentPart!.Document.Descendants<DocumentFormat.OpenXml.Wordprocessing.Table>()
            .First(t => t.InnerText.Contains("Ansprechpartner"))
            .GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.TableGrid>()!
            .Elements<DocumentFormat.OpenXml.Wordprocessing.GridColumn>().Select(c => int.Parse(c.Width!.Value!)).ToList();
        Assert.Equal(9500, contact.Sum());
        Assert.True(contact[1] - 1700 >= 3000, $"contact value room {contact[1] - 1700} twips: a 28-character mail address wraps below 3000");
    }

    [Fact]
    public void AnOriginalInvoiceMissingInP2PlusKeepsItsNumberWithoutDate()
    {
        var (printed, draft) = Correction("G", "M-2026-AR-99999", null);
        var f = Fields(printed, draft);
        Assert.Equal("M-2026-AR-99999", f["BT-25"]);
        Assert.False(f.ContainsKey("BT-26"));
    }

    [Fact]
    public void WithoutAnOriginalInvoiceThereIsNoPrecedingReference()
    {
        var (printed, draft) = Correction("G", null, null);
        Assert.Equal("", printed.CorrectedInvoiceNo);
        Assert.False(Fields(printed, draft).ContainsKey("BT-25"));
    }

    [Fact]
    public void AnOrdinaryInvoiceWithAnOriginalAlsoNamesIt()
    {
        var (printed, draft) = Correction("R", "M-2026-AR-21000", Invoice("M-2026-AR-21000", art: "R"));
        var f = Fields(printed, draft);
        Assert.Equal("380", f["BT-3"]);
        Assert.Equal(printed.CorrectedInvoiceNo, f["BT-25"]);
    }

    [Fact]
    public void TheReaderLoadsTheOriginalInvoiceWithTheInvoiceStatement()
        => Assert.Contains(P2PlusReader.InvoiceSql, P2PlusReader.Statements);

    [Fact]
    public void DeductionsBecomeThePaidAmountAndTheNote()
    {
        var (printed, draft) = Final(714m);
        var c = EInvoiceExport.Content(Ready(draft), printed, Seller, EInvoiceExport.XRechnung);
        Assert.Equal(2, c.Lines.Count);
        Assert.Equal("877", c.Fields["BT-3"]);
        Assert.Equal("1.500,00", c.Fields["BT-109"]);
        Assert.Equal("285,00", c.Fields["BT-110"]);
        Assert.Equal("1.785,00", c.Fields["BT-112"]);
        Assert.Equal("1.071,00", c.Fields["BT-113"]);
        Assert.Equal("714,00", c.Fields["BT-115"]);
        Assert.Contains("12C20001", c.Fields["BT-22"]);
        Assert.Equal("Example GmbH", c.Fields["BT-44"]);
        Assert.Equal("12345", c.Fields["BT-53"]);
        Assert.Equal("991-12345-67", c.Fields["BT-10"]);
    }

    [Fact]
    public void AStoredPriceThatNoLongerFitsTheAmountIsDerived()
    {
        var p = new DraftPosition { Quantity = 3m, UnitPrice = 10m, Total = 31m };
        Assert.Equal(10.3333m, EInvoiceExport.UnitPriceFor(p));
        Assert.Equal(10m, EInvoiceExport.UnitPriceFor(new DraftPosition { Quantity = 3m, UnitPrice = 10m, Total = 30m }));
    }

    [Fact]
    public void XRechnungOfAFinalInvoiceCarriesPaidAndDueAmounts()
    {
        var (printed, draft) = Final(714m);
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.XRechnung);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        Assert.Equal("application/xml", r.ContentType);
        var xml = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(r.File!));
        string text = xml.ToString();
        Assert.Contains("12C21001", text);
        Assert.Contains(">1071.00<", text);
        Assert.Contains(">714.00<", text);
    }

    [Fact]
    public void ZugferdIsAPdfWithTheInvoiceInside()
    {
        var (printed, draft) = Final(714m);
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.Zugferd);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, r.FileName);
        File.WriteAllBytes(file, r.File!);
        Assert.Contains("12C21001", Balsoft.Hive.BDC.EInvoice.EInvoiceGenerator.ExtractEmbeddedXml(file));
    }

    [Fact]
    public void XRechnungWithoutBuyerReferenceIsRefusedWithTheReason()
    {
        var (printed, draft) = Final(714m);
        var r = EInvoiceExport.EInvoice(draft, printed, Seller, EInvoiceExport.XRechnung);
        Assert.False(r.Ok);
        Assert.Contains(r.Problems, p => p.Contains("BT-10"));
    }

    [Fact]
    public void WithoutSellerDataTheEInvoiceIsRefusedButThePdfShowsIt()
    {
        var (printed, draft) = Final(714m);
        var refused = EInvoiceExport.EInvoice(Ready(draft), printed, null, EInvoiceExport.Zugferd);
        Assert.False(refused.Ok);
        Assert.Contains(refused.Problems, p => p.Contains("plant 12"));
        var pdf = EInvoiceExport.Pdf(draft, printed, null);
        Assert.True(pdf.Ok, string.Join("\n", pdf.Problems));
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf.File!, 0, 4));
        Assert.Contains(pdf.Warnings, w => w.Contains("plant 12"));
    }

    [Fact]
    public async Task ASavedDraftKeepsItsDueDateWhenP2PlusChanges()
    {
        EditorApi Api(DateTime? value) => new(new FakeSource(Record(Invoice(value: value))), new DraftStore(Path.Combine(_dir, "due.db")), () => true);
        var open = await Call(Api(new DateTime(2026, 4, 9)), "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        Assert.Equal("2026-04-09", open.Body!["draft"]!["dueDate"]!.GetValue<string>());
        Assert.Equal(200, (await Call(Api(new DateTime(2026, 4, 9)), "PUT", "/p2plus/draft", "no=M-2026-AR-21001", open.Body["draft"]!.ToJsonString())).Status);
        var later = await Call(Api(new DateTime(2026, 5, 20)), "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        Assert.Equal(("2026-04-09", "2026-05-20"), (later.Body!["draft"]!["dueDate"]!.GetValue<string>(), later.Body["printed"]!["valueDate"]!.GetValue<string>()));
    }

    private EditorApi FileApi()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "ref"));
        File.WriteAllBytes(Path.Combine(_dir, "ref", "M-2026-AR-21001.sent.pdf"), Encoding.ASCII.GetBytes("%PDF-1.4 sent"));
        File.WriteAllText(Path.Combine(_dir, "secret.pdf"), "%PDF secret");
        var options = new P2PlusOptions { ReferenceFolder = Path.Combine(_dir, "ref") };
        options.Sellers["12"] = Seller;
        return new EditorApi(new FakeSource(Record()), new DraftStore(Path.Combine(_dir, "files.db")), () => true, options);
    }

    [Fact]
    public async Task FilesAreMadeOnlyFromTheSavedVersion()
    {
        var api = FileApi();
        Assert.Equal(409, (await Call(api, "GET", "/p2plus/pdf", "no=M-2026-AR-21001")).Status);
        Assert.Equal(409, (await Call(api, "GET", "/p2plus/einvoice", "no=M-2026-AR-21001&format=zugferd")).Status);
        Assert.Equal(400, (await Call(api, "GET", "/p2plus/einvoice", "no=M-2026-AR-21001&format=pdf")).Status);
        var open = await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        var draft = open.Body!["draft"]!.AsObject();
        draft["buyerReference"] = "991-12345-67";
        draft["buyerEInvoiceAddress"] = "rechnung@kunde.example";
        draft["dueDate"] = "2026-04-10";
        Assert.Equal(200, (await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-21001", draft.ToJsonString())).Status);

        var call = new ApiCall("GET", "/p2plus/pdf", new Dictionary<string, string> { ["no"] = "M-2026-AR-21001" }, "");
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        Assert.Equal(("application/pdf", true), (call.ContentType, call.Inline));
        var xml = new ApiCall("GET", "/p2plus/einvoice", new Dictionary<string, string> { ["no"] = "M-2026-AR-21001", ["format"] = "xrechnung" }, "");
        Assert.True(await api.TryRoute(xml, CancellationToken.None));
        Assert.Equal(200, xml.Status);
        Assert.Equal(("application/xml", false, "12C21001.xml"), (xml.ContentType, xml.Inline, xml.FileName));
        var check = await Call(api, "GET", "/p2plus/check", "no=M-2026-AR-21001");
        Assert.True(check.Body!["xrechnung"]!["ok"]!.GetValue<bool>(), check.Body.ToJsonString());
    }

    [Fact]
    public async Task EarlierPrintedVersionsAreListedAndCannotLeaveTheirFolder()
    {
        var api = FileApi();
        var open = await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001");
        Assert.Equal(["sent"], open.Body!["references"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(open.Body["sellerMissing"]!.GetValue<bool>());
        var call = new ApiCall("GET", "/p2plus/reference", new Dictionary<string, string> { ["no"] = "M-2026-AR-21001", ["which"] = "sent" }, "");
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        Assert.Equal("application/pdf", call.ContentType);
        Assert.Equal(400, (await Call(api, "GET", "/p2plus/reference", "no=..%2Fsecret")).Status);
        Assert.Equal(400, (await Call(api, "GET", "/p2plus/reference", "no=M-2026-AR-21001&which=..%2F..%2Fsecret")).Status);
        Assert.Equal(404, (await Call(api, "GET", "/p2plus/reference", "no=M-2026-AR-21001&which=final")).Status);
    }

    // ── Part 3: position texts, added positions, clean PDF (design 2026-12-05, T1 to T9) ─────────

    [Fact]
    public void ADraftSavedBeforeTextsExistedStillLoads()
    {
        var draft = JsonSerializer.Deserialize<ReworkDraft>(
            """{"shape":1,"invoiceNo":"M-2026-AR-21001","positions":[{"position":1,"text":"Item 1","total":60}]}""", DraftStore.Json)!;
        Assert.Equal("", draft.Positions[0].Description);
        Assert.Equal(ReworkEngine.FromP2Plus, draft.Positions[0].Source);
        Assert.Equal("", draft.OrderNo);
    }

    [Fact]
    public void TextsComeFromTheNewestSavedInvoiceOfTheSameOrder()
    {
        var store = new DraftStore(Path.Combine(_dir, "d.db"));
        ReworkDraft Earlier(string no, string order, string description) => new()
        {
            InvoiceNo = no, OrderNo = order,
            Positions =
            [
                new DraftPosition { Position = 1, Text = "item 1", Description = "" },
                new DraftPosition { Position = 2, Text = "ITEM 1 ", Description = description },
            ],
        };
        store.Save(Earlier("M-2025-AR-20001", "M-2025-AB-10001", "older text"), 0, "clerk");
        store.Save(Earlier("M-2025-AR-20002", "M-2025-AB-10001", "newer text\nsecond line"), 0, "clerk");
        store.Save(Earlier("M-2025-AR-20003", "M-2025-AB-99999", "other order"), 0, "clerk");
        store.Save(Earlier("M-2026-AR-21001", "M-2025-AB-10001", "the invoice itself"), 0, "clerk");

        var previous = store.LatestForOrder("M-2025-AB-10001", "M-2026-AR-21001");
        Assert.Equal("M-2025-AR-20002", previous!.InvoiceNo);
        var printed = P2PlusInvoiceMapper.Map(Record());
        var draft = ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(), previous);
        Assert.Equal("M-2025-AB-10001", draft.OrderNo);
        Assert.Equal("newer text\nsecond line", draft.Positions.Single(p => p.Position == 1).Description);
        Assert.Equal("", draft.Positions.Single(p => p.Position == 2).Description);
        Assert.Null(store.LatestForOrder("", "x"));
    }

    [Fact]
    public void AP2PlusLongTextWinsAndKeepsItsLines()
    {
        var record = Record(positions: [Position(1, 60m, reference: "zweigeschossig\r\nLänge: 51,03 m  \r\n\r\n")]);
        var printed = P2PlusInvoiceMapper.Map(record);
        var previous = new ReworkDraft { Positions = [new DraftPosition { Text = "Item 1", Description = "carried" }] };
        var draft = ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(), previous);
        Assert.Equal("zweigeschossig\nLänge: 51,03 m", draft.Positions[0].Description);
    }

    private static P2PlusRow LinkedPosition(int pos, decimal total, int orderPos, string reference = "") => P2PlusRow.Of(
        ("POSITION", pos), ("NAME", $" Item  {pos} "), ("MENGE", 1m), ("VKME", "Stück"), ("STKERLOES", total), ("ERLOES", total),
        ("UST", 19m), ("USTPREIS", Math.Round(total * 0.19m, 2)), ("ARTIKEL", "TEXT"), ("TEXT", reference), ("AUFTRAGPOS", orderPos));

    private static InvoiceView WithOrderTexts(params P2PlusRow[] invoicePositions)
    {
        var record = Record(positions: invoicePositions);
        return P2PlusInvoiceMapper.Map(new P2PlusInvoiceRecord
        {
            Invoice = record.Invoice, Positions = record.Positions, Order = record.Order, BillTo = record.BillTo,
            Company = record.Company,
            OrderPositions = [Position(3, 500m, reference: "Haus A\r\nLänge: 10 m\r\n"), Position(4, 200m)],
        });
    }

    [Fact]
    public void AnEmptyInvoiceTextTakesTheLongTextOfItsOrderPosition()
    {
        var printed = WithOrderTexts(LinkedPosition(1, 500m, orderPos: 3), LinkedPosition(2, 200m, orderPos: 4),
            LinkedPosition(5, 10m, orderPos: 0), LinkedPosition(6, 10m, orderPos: 9));
        Assert.Equal(3, printed.Positions.Single(p => p.Position == 1).OrderPosition);
        var draft = ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>());
        Assert.Equal("Haus A\nLänge: 10 m", draft.Positions.Single(p => p.Position == 1).Description);
        Assert.Equal("", draft.Positions.Single(p => p.Position == 2).Description);
        Assert.Equal("", draft.Positions.Single(p => p.Position == 5).Description);
        Assert.Equal("", draft.Positions.Single(p => p.Position == 6).Description);
    }

    [Fact]
    public void TheInvoiceTextAndTheSavedReworkComeBeforeTheOrderText()
    {
        var printed = WithOrderTexts(LinkedPosition(1, 500m, orderPos: 3, reference: "own text"), LinkedPosition(2, 500m, orderPos: 3));
        var previous = new ReworkDraft { Positions = [new DraftPosition { Text = "Item 2", Description = "clerk's text" }] };
        var draft = ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>(), previous);
        Assert.Equal("own text", draft.Positions.Single(p => p.Position == 1).Description);
        Assert.Equal("clerk's text", draft.Positions.Single(p => p.Position == 2).Description);
    }

    [Fact]
    public void AnAnzahlungLineNeverCountsAsAPositionAndCannotBeSavedAsOne()
    {
        var (printed, draft) = Final(bookedGross: 0m);
        decimal remaining = draft.Totals.RemainingGross;
        foreach (var p in draft.Positions.Where(p => p.Rule == "R1")) p.Included = true;

        var problems = ReworkEngine.CheckPositions(draft, printed);
        Assert.Equal([3, 4, 5], problems.Where(m => m.Code == "deductionAsPosition").Select(m => int.Parse(m.Args["position"])).ToArray());

        ReworkEngine.Recalculate(draft, printed.Gross);
        Assert.All(draft.Positions.Where(p => p.Rule == "R1"), p => Assert.False(p.Included));
        Assert.Equal(remaining, draft.Totals.RemainingGross);
        Assert.Empty(ReworkEngine.CheckPositions(draft, printed));
    }

    [Fact]
    public void TheOrderPositionsAreOfferedAndAnInvoiceWithoutOrderHasNone()
    {
        var record = Record();
        var withOrder = new P2PlusInvoiceRecord
        {
            Invoice = record.Invoice, Positions = record.Positions, Order = record.Order,
            OrderPositions = [Position(2, 6505.61m), Position(1, 1000m)],
        };
        var printed = P2PlusInvoiceMapper.Map(withOrder);
        Assert.Equal([1, 2], printed.OrderPositions.Select(p => p.Position));
        Assert.Equal("Item 2", printed.OrderPositions[1].Text);
        Assert.Empty(P2PlusInvoiceMapper.Map(Record()).OrderPositions);
        Assert.Contains(P2PlusReader.OrderPositionsSql, P2PlusReader.Statements);
    }

    [Fact]
    public void AddedPositionsAreRecalculatedAndMayCostNothing()
    {
        var (_, draft) = Final(714m);
        draft.Positions.Add(new DraftPosition { Position = 6, Text = "N01", Source = ReworkEngine.FromOrder, Quantity = 2m, UnitPrice = 10m, VatRate = 19m, Total = 999m });
        draft.Positions.Add(new DraftPosition { Position = 7, Text = "", Source = ReworkEngine.Manual, Quantity = 1m, UnitPrice = 0m, VatRate = 19m });
        ReworkEngine.Recalculate(draft, 714m);
        Assert.Equal(20m, draft.Positions[^2].Total);
        Assert.Equal(3.80m, draft.Positions[^2].Vat);
        Assert.Equal(1520m, draft.Totals.PositionsNet);
        Assert.Empty(ReworkEngine.CheckPositions(draft, Final(714m).Printed));
    }

    [Fact]
    public void PositionsTheEditorCannotSendAreRefused()
    {
        var (printed, draft) = Final(714m);
        draft.Positions.Add(new DraftPosition { Position = 9, Source = ReworkEngine.FromP2Plus });
        draft.Positions.Add(new DraftPosition { Position = 1, Source = ReworkEngine.Manual });
        draft.Positions.Add(new DraftPosition { Position = 10, Source = "import" });
        draft.Positions.Add(new DraftPosition { Position = 11, Source = ReworkEngine.Manual, Description = new string('x', ReworkEngine.MaxDescription + 1) });
        var problems = ReworkEngine.CheckPositions(draft, printed);
        Assert.Contains(problems, m => m.Code == "positionNotInP2Plus" && m.Args["position"] == "9" && m.Text.Contains("Position 9 is not on invoice"));
        Assert.Contains(problems, m => m.Code == "positionTwice" && m.Args["position"] == "1" && m.Text.Contains("number 1 is used twice"));
        Assert.Contains(problems, m => m.Code == "positionSource" && m.Args["source"] == "import" && m.Text.Contains("unknown source 'import'"));
        Assert.Contains(problems, m => m.Code == "positionTooLong" && m.Args["position"] == "11" && m.Text.Contains("Position 11: the text is longer"));
    }

    [Fact]
    public async Task SavingAPositionP2PlusDoesNotHaveAnswers400()
    {
        var api = Api();
        var draft = (await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-21001")).Body!["draft"]!.AsObject();
        draft["positions"]!.AsArray().Add(JsonNode.Parse("""{"position":8,"text":"x","source":"p2plus"}"""));
        var (status, body) = await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-21001", draft.ToJsonString());
        Assert.Equal(400, status);
        Assert.Contains("Position 8", body!["error"]!.GetValue<string>());
    }

    [Fact]
    public void TheDescriptionIsTheLineDescriptionOfTheEInvoice()
    {
        var (printed, draft) = Final(714m);
        draft.Positions[0].Description = "zweigeschossig\nBruttofläche: 3.031 m²";
        var r = EInvoiceExport.EInvoice(Ready(draft), printed, Seller, EInvoiceExport.XRechnung);
        Assert.True(r.Ok, string.Join("\n", r.Problems.Concat(r.Warnings)));
        string xml = Encoding.UTF8.GetString(r.File!);
        Assert.Contains("zweigeschossig", xml);
        Assert.Contains("Bruttofläche: 3.031 m²", xml);
    }

    [Fact]
    public void ThePdfPrintsNoPlaceholders()
    {
        var (printed, draft) = Final(714m);
        draft.Positions[0].Description = "zweigeschossig";
        byte[] docx = EInvoiceExport.Docx(EInvoiceExport.Content(draft, printed, Seller, EInvoiceExport.Zugferd));
        List<string> Drawn(bool clear)
        {
            using var ms = new MemoryStream();
            ms.Write(docx);
            if (clear) EInvoiceExport.ClearPlaceholders(ms);
            ms.Position = 0;
            var text = new List<string>();
            Balsoft.Hive.BDC.Documents.Word.DocxPdfRenderer.Render(ms, "t", null, text);
            return text;
        }
        string raw = string.Join(" ", Drawn(false)), clean = string.Join(" ", Drawn(true));
        Assert.Contains("TT.MM.JJJJ", raw);
        Assert.DoesNotContain("TT.MM.JJJJ", clean);
        Assert.DoesNotContain("Beschreibung", clean);
        Assert.Contains("zweigeschossig", clean);
        Assert.Contains("12C21001", clean);
    }

    [Fact]
    public void ALongTextStoredAsWordXmlBecomesItsLines()
    {
        const string xml = """
            <?xml version="1.0" standalone="yes"?>
            <?mso-application progid="Word.Document"?>
            <w:wordDocument xmlns:w="http://schemas.microsoft.com/office/word/2003/wordml">
              <w:styles><w:style><w:name w:val="Normal"/></w:style></w:styles>
              <w:body>
                <w:p><w:pPr><w:tabs><w:tab w:val="left" w:pos="1440"/></w:tabs></w:pPr></w:p>
                <w:p><w:r><w:t>2 - geschossig</w:t></w:r></w:p>
                <w:p><w:r><w:tab/><w:t>Länge:</w:t><w:tab/><w:t>42,78 m</w:t></w:r></w:p>
                <w:p><w:r><w:t>BGF: ca. </w:t></w:r><w:r><w:t>1.554 m²</w:t><w:br/><w:t>zweite Zeile</w:t></w:r></w:p>
                <w:p/>
              </w:body>
            </w:wordDocument>
            """;
        Assert.Equal("2 - geschossig\n\tLänge:\t42,78 m\nBGF: ca. 1.554 m²\nzweite Zeile", P2PlusInvoiceMapper.LongText(xml));
        Assert.Equal("Nachtrag N1", P2PlusInvoiceMapper.LongText("Nachtrag N1\r\n"));
        string refused = P2PlusInvoiceMapper.LongText("<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>");
        Assert.DoesNotContain("root:", refused);
        Assert.DoesNotContain("<", refused);
    }
}