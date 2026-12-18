using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Invoices from a dropped Excel file (design 2026-12-15 invoices-from-excel): one draft per row, the number from the
/// file, all or nothing. One test per failure case X1 to X12 and X14 to X18. Companies and buyers are fictitious.
/// </summary>
public sealed class InvoiceImportTests : IDisposable
{
    private static readonly string[] Headings =
        ["Firma", "", "Adresse", "Ort", "PLZ", "Beleg-Nr.", "laufende\nBelegNr", "Datum", "Monat", "KundenNr", "Prozent", "Netto1", "Steuer1", "Text 1", "Ihre Ust-IdNr.", "Unsere USt-Id.-Nr."];

    private const string ReverseCharge = "Steuerschuldnerschaft des Leistungsempfängers";
    private const string OwnVatId = "Unsere USt-Id-Nr. DE 123 456 789";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-import-" + Guid.NewGuid());

    public InvoiceImportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string Db => Path.Combine(_dir, "drafts.db");

    internal static ImportProfile Profile(string name = "Umlage", string fileName = "") => new()
    {
        Name = name, FileName = fileName, Text = "Umlage {Month}", Initials = "mus", DueDays = 14, PaymentTerms = "14 Tage netto", MonthIsPeriod = true,
        Contact = new DraftContact { Name = "Eva Muster", Phone = "+49 1234 5678", Email = "eva@example.test" },
        Columns = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Buyer"] = "Firma", ["Street"] = "Adresse", ["City"] = "Ort", ["Postcode"] = "PLZ", ["NumberStart"] = "Beleg-Nr.", ["Number"] = "laufende BelegNr",
            ["Date"] = "Datum", ["Month"] = "Monat", ["CustomerNo"] = "KundenNr", ["VatRate"] = "Prozent", ["Net"] = "Netto1", ["Vat"] = "Steuer1",
            ["VatNote"] = "Text 1", ["BuyerVatNote"] = "Ihre Ust-IdNr.", ["SellerVatNote"] = "Unsere USt-Id.-Nr.",
        },
    };

    private static P2PlusCompany Company(string code = "HO", params ImportProfile[] imports) => new()
    {
        Code = code, Name = code + " GmbH", NumberPattern = "B{yy}{MM}/{nn}", Connectors = [], Imports = imports.Length > 0 ? [.. imports] : [Profile()],
        Seller = new(StringComparer.OrdinalIgnoreCase)
        {
            ["BT-27"] = code + " GmbH", ["BT-35"] = "Musterweg 1", ["BT-38"] = "12345", ["BT-37"] = "Musterstadt", ["BT-40"] = "DE",
            ["BT-31"] = "DE123456789", ["BT-84"] = "DE89370400440532013000", ["BT-86"] = "COBADEFFXXX",
        },
    };

    private EditorApi Api(params P2PlusCompany[] companies)
    {
        var store = new CompanyStore(Path.Combine(_dir, "editor.settings.json"));
        store.Save(companies.Length > 0 ? companies : [Company()]);
        return new EditorApi(new NoSource(), new DraftStore(Db), () => true, new P2PlusOptions(), store, null, new OwnInvoiceStore(Db));
    }

    /// <summary>A German buyer's row; a decimal becomes a number cell, "#REF!" an error cell, everything else text.</summary>
    internal static object?[] Row(object? number, object? net, string buyer = "Kunde Nord GmbH", object? postcode = null, object? rate = null, object? vat = null,
        string customer = "10109", string vatNote = "", string buyerVat = "", string sellerVat = "", object? date = null)
        => [buyer, null, "Weg 1", "Stadt", postcode ?? "51598", "B2611/", number, date ?? "01.11.2026", "November 2026", customer, rate ?? 19m, net, vat, vatNote, buyerVat, sellerVat];

    private static object?[] Foreign(string number, decimal net, string buyerVat = "Ihre Ust-Id-Nr. FR 40 303 265 045")
        => Row(number, net, "Client Sud S.A.S.", "F-77291", 0m, 0m, "10673", ReverseCharge, buyerVat, OwnVatId);

    internal static byte[] Excel(params object?[][] rows) => Excel(Headings, rows);

    private static byte[] Excel(string[] headings, object?[][] rows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var book = doc.AddWorkbookPart();
            var data = new SheetData();
            uint index = 0;
            foreach (var values in new[] { headings.Cast<object?>().ToArray() }.Concat(rows))
            {
                index++;
                var row = new Row { RowIndex = index };
                for (int c = 0; c < values.Length; c++)
                {
                    if (values[c] is null or "") continue;
                    string reference = $"{(char)('A' + c)}{index}";
                    row.Append(values[c] switch
                    {
                        decimal d => new Cell { CellReference = reference, CellValue = new CellValue(d) },
                        "#REF!" => new Cell { CellReference = reference, DataType = CellValues.Error, CellValue = new CellValue("#REF!") },
                        var text => new Cell { CellReference = reference, DataType = CellValues.InlineString, InlineString = new InlineString(new Text((string)text!)) },
                    });
                }
                data.Append(row);
            }
            var part = book.AddNewPart<WorksheetPart>();
            part.Worksheet = new Worksheet(data);
            book.Workbook = new Workbook(new Sheets(new Sheet { Id = book.GetIdOfPart(part), SheetId = 1, Name = "Tabelle1" }));
        }
        return ms.ToArray();
    }

    private static async Task<ApiCall> Call(EditorApi api, string method, string path, string query = "", byte[]? body = null, IReadOnlyCollection<string>? roles = null,
        string user = "clerk")
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        body ??= [];
        var call = new ApiCall(method, path, q, Encoding.UTF8.GetString(body)) { RawBody = body, User = user, Roles = roles };
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return call;
    }

    private static JsonNode Json(ApiCall call) => JsonNode.Parse(Encoding.UTF8.GetString(call.Answer))!;

    private static Task<ApiCall> Drop(EditorApi api, byte[] file, string more = "", string company = "HO", IReadOnlyCollection<string>? roles = null)
        => Call(api, "POST", "/invoices/import", $"company={company}&name=Umlage_November.xlsx{more}", file, roles);

    private static string[] Numbers(JsonNode answer, string list) => answer[list]!.AsArray().Select(r => r!["number"]!.GetValue<string>()).ToArray();

    private static string[] Codes(JsonNode answer, string list) => answer[list]!.AsArray().Select(r => r!["reason"]!["code"]!.GetValue<string>()).ToArray();

    private static async Task<ApiCall> Issue(EditorApi api, string id, Action<JsonObject>? change = null)
    {
        var invoice = Json(await Call(api, "GET", "/invoices/own", "id=" + id))["invoice"]!.AsObject();
        change?.Invoke(invoice);
        return await Call(api, "POST", "/invoices/own/issue", "id=" + id, Encoding.UTF8.GetBytes(invoice.ToJsonString()));
    }

    private int Count(string table)
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string Error(ApiCall call) => Json(call)["code"]!.GetValue<string>();

    [Fact]
    public async Task EveryRowBecomesADraftWithItsNumberBuyerAndAmount()
    {
        var api = Api();
        var answer = Json(await Drop(api, Excel(Row("03", 1365m, vat: 259.35m), Foreign("06", 10m),
            [null, null, null, null, null, null, null, null, null, null, null, 1375m], ["aktueller Monat", 11m], ["November 2026", 46356m], ["B2611/", "01.11.2026"])));
        Assert.Equal(["B2611/03", "B2611/06"], Numbers(answer, "created"));
        Assert.Empty(answer["skipped"]!.AsArray());
        Assert.Empty(answer["errors"]!.AsArray());
        Assert.All(answer["created"]!.AsArray(), r => Assert.Empty(r!["warnings"]!.AsArray()));

        var store = new OwnInvoiceStore(Db);
        var german = store.Load(answer["created"]![0]!["id"]!.GetValue<string>())!;
        Assert.Equal(1624.35m, german.Draft.Totals.RemainingGross);
        Assert.Equal("Umlage November 2026", german.Draft.Positions[0].Text);
        Assert.Equal(["Kunde Nord GmbH", "Weg 1", "51598 Stadt"], german.Draft.Recipient);
        Assert.Equal(new DateOnly(2026, 11, 1), german.Draft.Date);
        Assert.Equal(new DateOnly(2026, 11, 15), german.Draft.DueDate);
        Assert.Equal("DE", german.Buyer.Country);
        Assert.Equal("", german.Draft.VatCategory);
        Assert.Equal("", german.Number);
        var french = store.Load(answer["created"]![1]!["id"]!.GetValue<string>())!;
        Assert.Equal(("77291", "FR"), (french.Buyer.Postcode, french.Buyer.Country));
        Assert.Equal("F-77291 Stadt", french.Draft.Recipient[2]);
        Assert.Equal(("AE", "FR40303265045"), (french.Draft.VatCategory, french.Draft.BuyerVatId));
        Assert.Equal(1, Count("import_files"));
    }

    // ── the uploads (design 2026-12-16 created-changed-and-excel-uploads) ─────────────────────────

    private static async Task<List<JsonNode>> Uploads(EditorApi api, string query = "company=HO")
        => Json(await Call(api, "GET", "/invoices/uploads", query)).AsArray().Select(n => n!).ToList();

    private static async Task<string[]> Of(EditorApi api, long upload)
        => Json(await Call(api, "GET", "/invoices", $"upload={upload}&top=1")).AsArray().Select(r => r!["numberPrinted"]!.GetValue<string>()).Order().ToArray();

    private static (int Drafts, int Issued) Counted(JsonNode upload) => (upload["drafts"]!.GetValue<int>(), upload["issued"]!.GetValue<int>());

    [Fact]
    public async Task AnUploadSaysWhichInvoicesCameFromItWhenAndByWhom()
    {
        var api = Api();
        byte[] file = Excel(Row("03", 10m), Row("04", 20m));
        string before = DateTimeOffset.UtcNow.ToString("O");
        var dropped = await Call(api, "POST", "/invoices/import", "company=HO&name=Umlage_November.xlsx", file, user: "anna");
        Assert.Equal(200, dropped.Status);
        await Call(api, "POST", "/invoices/own", body: """{ "company": "HO", "kind": "invoice" }"""u8.ToArray());

        var upload = Assert.Single(await Uploads(api));
        Assert.Equal(("Umlage_November.xlsx", "Umlage", "anna", "HO"),
            (upload["name"]!.GetValue<string>(), upload["profile"]!.GetValue<string>(), upload["by"]!.GetValue<string>(), upload["company"]!.GetValue<string>()));
        Assert.InRange(upload["at"]!.GetValue<string>(), before, DateTimeOffset.UtcNow.ToString("O"));
        Assert.Equal((2, 0), Counted(upload));
        long id = upload["id"]!.GetValue<long>();
        Assert.Equal(["B2611/03", "B2611/04"], await Of(api, id));
        Assert.Empty(await Of(api, id + 1));
        Assert.Empty(Json(await Call(api, "GET", "/invoices", "upload=x")).AsArray());

        var rows = Json(await Call(api, "GET", "/invoices", "q=")).AsArray();
        Assert.Equal(3, rows.Count);
        Assert.Equal(2, rows.Count(r => r!["uploadId"]!.GetValue<long>() == id && r["uploadName"]!.GetValue<string>() == "Umlage_November.xlsx"));
        Assert.Equal(2, Json(await Call(api, "GET", "/invoices", "q=umlage_nov")).AsArray().Count);

        await Issue(api, Json(dropped)["created"]![0]!["id"]!.GetValue<string>());
        Assert.Equal((1, 1), Counted(Assert.Single(await Uploads(api))));
        var original = await Call(api, "GET", "/invoices/upload/file", "id=" + id);
        Assert.Equal((200, "Umlage_November.xlsx"), (original.Status, original.FileName));
        Assert.Equal(file, original.Answer);
        Assert.Equal((404, "uploadMissing"), ((await Call(api, "GET", "/invoices/upload/file", "id=99")).Status, Error(await Call(api, "GET", "/invoices/upload/file", "id=99"))));
    }

    [Fact]
    public async Task AReplacedDraftBelongsToTheNewUploadAndTheOldOneStays() // 6, 8
    {
        var api = Api();
        await Drop(api, Excel(Row("03", 10m), Row("04", 20m)));
        var again = await Call(api, "POST", "/invoices/import", "company=HO&name=Umlage_November.xlsx&replace=B2611/03", Excel(Row("03", 11m), Row("04", 20m)), user: "anna");
        Assert.Equal(["B2611/03"], Numbers(Json(again), "created"));

        var uploads = await Uploads(api);
        Assert.Equal([("anna", 1), ("clerk", 1)], uploads.Select(u => (u["by"]!.GetValue<string>(), u["drafts"]!.GetValue<int>())));
        Assert.Equal(["B2611/03"], await Of(api, uploads[0]["id"]!.GetValue<long>()));
        Assert.Equal(["B2611/04"], await Of(api, uploads[1]["id"]!.GetValue<long>()));
        var invoice = new OwnInvoiceStore(Db).Load(Json(again)["created"]![0]!["id"]!.GetValue<string>())!;
        Assert.Equal(("clerk", "anna"), (invoice.CreatedBy, invoice.ModifiedBy));
        Assert.True(string.CompareOrdinal(invoice.ModifiedAt, invoice.CreatedAt) > 0);

        await Call(api, "DELETE", "/invoices/own", "id=" + invoice.Id);
        Assert.Equal([0, 1], (await Uploads(api)).Select(u => u["drafts"]!.GetValue<int>()));
    }

    [Fact]
    public async Task AnUploadOfManyRowsIsListedInFull()
    {
        var api = Api();
        Assert.Equal(200, (await Drop(api, Excel([.. Enumerable.Range(1, 80).Select(n => Row(n.ToString("00"), 10m))]))).Status);
        Assert.Equal(80, (await Of(api, (await Uploads(api))[0]["id"]!.GetValue<long>())).Length);
    }

    [Fact]
    public async Task IssuingTakesTheNumberOfTheFileAndWritesReverseCharge()
    {
        var api = Api();
        var created = Json(await Drop(api, Excel(Foreign("06", 10m))))["created"]!.AsArray();
        string id = created[0]!["id"]!.GetValue<string>();
        var issued = await Issue(api, id, i => i["assignedNumber"] = "B2611/99"); // a client cannot change the number
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        Assert.Equal("B2611/06", Json(issued)["invoice"]!["number"]!.GetValue<string>());
        var invoice = new OwnInvoiceStore(Db).Load(id)!;
        var content = EInvoiceExport.Content(invoice.Draft, invoice.View(), Company().Seller, EInvoiceExport.Zugferd);
        Assert.Equal("FR40303265045", content.Fields["BT-48"]);
        Assert.Equal("AE", content.Lines[0]["BT-151"]);

        // The file itself, not only the content before it is written: both values once got lost on the way.
        invoice.Draft.BuyerReference = "PO-1";
        invoice.Draft.BuyerEInvoiceAddress = "invoice@client.example";
        var export = EInvoiceExport.EInvoice(invoice.Draft, invoice.View(), Company().Seller, EInvoiceExport.XRechnung);
        Assert.True(export.File is { Length: > 0 }, string.Join(" ", export.Problems.Concat(export.Warnings)));
        string xml = Encoding.UTF8.GetString(export.File!);
        Assert.Equal(2, xml.Split("<ram:CategoryCode>AE</ram:CategoryCode>").Length - 1);
        Assert.DoesNotContain("<ram:CategoryCode>E</ram:CategoryCode>", xml);
        Assert.Contains(">FR40303265045</ram:ID>", xml);
        Assert.Contains($"<ram:ExemptionReason>{ReverseCharge}</ram:ExemptionReason>", xml);
        Assert.Contains("<ram:Description>14 Tage netto</ram:Description>", xml);
        Assert.Matches(@"(?s)<ram:ApplicableHeaderTradeSettlement>.*<ram:BillingSpecifiedPeriod>.*>20261101<.*>20261130<.*</ram:BillingSpecifiedPeriod>", xml);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(xml, "<ram:BillingSpecifiedPeriod>")); // on the invoice, not on the line as well
    }

    [Fact]
    public async Task ATypedVatIdIsPrintedWithTheReverseChargeLines()
    {
        var api = Api();
        var row = Row("09", 10m, "Client Sud S.A.S.", "F-77291", 0m, 0m, "10826", ReverseCharge);
        string id = Json(await Drop(api, Excel(row)))["created"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(200, (await Issue(api, id, i => i["draft"]!["buyerVatId"] = "FR40303265045")).Status);
        var invoice = new OwnInvoiceStore(Db).Load(id)!;
        var printed = InvoiceLayout.Data(invoice.Draft, invoice.View(), Company()).Fields;
        Assert.Equal((ReverseCharge, "Ihre USt-Id-Nr. FR40303265045", "Unsere USt-Id-Nr. DE123456789", "14 Tage netto"),
            (printed["VatNote"], printed["BuyerVatNote"], printed["SellerVatNote"], printed["PaymentTerms"]));
    }

    [Fact]
    public async Task AMonthThatCannotBeReadGivesNoPeriodAndAWarning() // X16
    {
        var row = Row("03", 10m);
        row[8] = "laufend";
        var created = Json(await Drop(Api(), Excel(row)))["created"]![0]!;
        Assert.Equal("importPeriod", created["warnings"]![0]!["code"]!.GetValue<string>());
        Assert.Null(new OwnInvoiceStore(Db).Load(created["id"]!.GetValue<string>())!.Draft.PeriodStart);
    }

    [Fact]
    public async Task APrintedVatLineWithAnotherVatIdStopsTheIssue() // X17
    {
        var api = Api();
        string id = Json(await Drop(api, Excel(Foreign("06", 10m))))["created"]![0]!["id"]!.GetValue<string>();
        var refused = await Issue(api, id, i => i["draft"]!["buyerVatId"] = "FR90423337708");
        Assert.Equal(400, refused.Status);
        Assert.Contains("buyerVatNoteDiffers", Encoding.UTF8.GetString(refused.Answer));
        Assert.Equal(200, (await Issue(api, id, i => i["draft"]!["buyerVatId"] = "FR 40 303 265 045")).Status);
    }

    [Fact]
    public async Task APeriodThatEndsBeforeItStartsStopsTheIssue() // X18
    {
        var api = Api();
        string id = Json(await Drop(api, Excel(Row("03", 10m))))["created"]![0]!["id"]!.GetValue<string>();
        var refused = await Issue(api, id, i => (i["draft"]!["periodStart"], i["draft"]!["periodEnd"]) = ("2026-11-01", "2026-10-31"));
        Assert.Equal(400, refused.Status);
        Assert.Contains("periodInvalid", Encoding.UTF8.GetString(refused.Answer));
        Assert.False(new OwnInvoiceStore(Db).Load(id)!.IsIssued);
    }

    [Theory] // X18: BR-CO-19 asks for one of the two
    [InlineData("2026-11-01", null)]
    [InlineData(null, "2026-11-30")]
    public async Task OneDateOfThePeriodIsEnoughToIssue(string? start, string? end)
    {
        var api = Api();
        string id = Json(await Drop(api, Excel(Row("03", 10m))))["created"]![0]!["id"]!.GetValue<string>();
        var issued = await Issue(api, id, i => (i["draft"]!["periodStart"], i["draft"]!["periodEnd"]) = (start, end));
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        var draft = new OwnInvoiceStore(Db).Load(id)!.Draft;
        Assert.Equal((start, end), (draft.PeriodStart?.ToString("yyyy-MM-dd"), draft.PeriodEnd?.ToString("yyyy-MM-dd")));
    }

    [Fact]
    public async Task ATypedInvoiceDoesNotTakeANumberOfTheFile()
    {
        var api = Api();
        var created = Json(await Drop(api, Excel(Row("01", 10m), Row("02", 20m))))["created"]!.AsArray();
        Assert.Equal(200, (await Issue(api, created[1]!["id"]!.GetValue<string>())).Status);
        var typed = await Call(api, "POST", "/invoices/own", body: Encoding.UTF8.GetBytes("""{"company":"HO","copyId":"ID"}""".Replace("ID", created[1]!["id"]!.GetValue<string>())));
        var answer = await Issue(api, Json(typed)["invoice"]!["id"]!.GetValue<string>(), i => i["draft"]!["date"] = "2026-11-30");
        Assert.Equal("B2611/03", Json(answer)["invoice"]!["number"]!.GetValue<string>());
    }

    [Fact]
    public async Task AFileThatIsNoUsableExcelIsRefused() // X1
    {
        var api = Api();
        foreach (var (file, code) in new[]
                 {
                     (Encoding.UTF8.GetBytes("not a zip"), "excelUnreadable"), (Array.Empty<byte>(), "excelUnreadable"),
                     (Excel(Row("03", 1m))[..200], "excelUnreadable"), (new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1 }, "excelProtected"),
                 })
        {
            var answer = await Drop(api, file);
            Assert.Equal(422, answer.Status);
            Assert.Equal(code, Error(answer));
        }
        Assert.Equal("excelTooBig", Assert.Throws<ExcelFileException>(() => ExcelSheet.Read(Excel(Row("03", 1m)), maxUnpacked: 100)).Code);
        Assert.Equal(0, Count("own_invoices"));
        Assert.Equal(0, Count("import_files"));
    }

    [Fact]
    public async Task WhenSeveralOrNoImportsFitThePageAsksAndNothingIsSaved() // X2
    {
        var api = Api(Company("HO", Profile("Anzeigen", "*Anzeigen*"), Profile("Diverse", "*Diverse*"), Profile("Alles")));
        Assert.Equal(["Anzeigen", "Alles"], Json(await Call(api, "POST", "/invoices/import", "company=HO&name=Anzeigen_11.xlsx", Excel(Row("03", 1m))))["choose"]!
            .AsArray().Select(n => n!.GetValue<string>()));
        var other = Api(Company("HO", Profile("Anzeigen", "*Anzeigen*"), Profile("Diverse", "*Diverse*")));
        Assert.Equal(2, Json(await Drop(other, Excel(Row("03", 1m))))["choose"]!.AsArray().Count);
        Assert.Equal(0, Count("own_invoices"));
        Assert.Equal(["B2611/03"], Numbers(Json(await Drop(other, Excel(Row("03", 1m)), "&profile=Diverse")), "created"));
    }

    [Fact]
    public async Task AFileOfAnotherCompanyIsRefused() // X3
    {
        var api = Api();
        var answer = await Drop(api, Excel(Row("03", 1m), Row("04", 1m, sellerVat: "Unsere USt-Id-Nr. DE999999999")));
        Assert.Equal(422, answer.Status);
        Assert.Equal("importOtherCompany", Error(answer));
        Assert.Equal(0, Count("own_invoices"));
    }

    [Fact]
    public async Task AMissingColumnIsNamed() // X4
    {
        var renamed = Headings.Select(h => h == "Netto1" ? "Summe" : h).ToArray();
        var answer = await Drop(Api(), Excel(renamed, [Row("03", 1m)]), "&profile=Umlage");
        Assert.Equal(422, answer.Status);
        Assert.Equal("importColumns", Error(answer));
        Assert.Contains("Netto1", Json(answer)["error"]!.GetValue<string>());
        Assert.Equal(0, Count("own_invoices"));
    }

    [Fact]
    public async Task ABrokenRowIsListedAndTheOthersBecomeDrafts() // X5
    {
        var answer = Json(await Drop(Api(), Excel(Row("03", "#REF!"), Row("04", "viel"), Row("05", 5m, date: "bald"), Row("06", -5m), Row(null, 5m), Row("08", "1.365,50"), Row("09", 5m, date: 46356m))));
        Assert.Equal(["importCellError", "importAmount", "importDate", "importNegative", "importNoNumber"], Codes(answer, "errors"));
        Assert.Equal(["B2611/08", "B2611/09"], Numbers(answer, "created"));
        Assert.Equal(1365.50m, answer["created"]![0]!["net"]!.GetValue<decimal>());
        Assert.Equal(new DateOnly(2026, 11, 30), new OwnInvoiceStore(Db).Load(answer["created"]![1]!["id"]!.GetValue<string>())!.Draft.Date);
    }

    [Fact]
    public async Task RowsWithoutAnAmountAreSkippedAndListed() // X6
    {
        var answer = Json(await Drop(Api(), Excel(Row("03", 5m), Row(null, 0m), Row(null, null), Row("05", 0m))));
        Assert.Equal(["B2611/03"], Numbers(answer, "created"));
        Assert.Equal(["importNoAmount", "importNoAmount", "importNoAmount"], Codes(answer, "skipped"));
        Assert.Equal([3, 4, 5], answer["skipped"]!.AsArray().Select(r => r!["row"]!.GetValue<int>()));
    }

    // ── texts, several positions, a fixed rate (design 2026-12-16 excel-drop-in-new-invoice) ──

    private static readonly string[] More = [.. Headings, "Wert 1", "Wert 2", "Text A", "Text B"];

    private static object?[] Wide(object?[] row, object? one = null, object? two = null, string a = "", string b = "") => [.. row, one, two, a, b];

    private static ImportProfile With(Action<ImportProfile> change)
    {
        var profile = Profile();
        change(profile);
        return profile;
    }

    private static ImportResult ReadRows(ImportProfile profile, params object?[][] rows) => InvoiceImport.Read(profile, Company("HO", profile), Excel(More, rows), _ => "");

    [Fact]
    public void TheTextTakesItsLinesFromTheRowAndLeavesEmptyOnesOut()
    {
        var profile = With(p => { p.Text = "Umlage {Month}\n{Text A}\n{Text B}\n\nGem. Anlage\nRest {Wert 1:EUR}\nvom {Wert 2:date}\n"; p.Subject = "Berechnung für {Month}"; });
        var read = ReadRows(profile, Wide(Row("03", 10m), 954340m, 45078m, a: "gem. Vertrag  vom 21.12.2021"), Wide(Row("04", 10m)));
        var first = read.Invoices[0].Draft;
        Assert.Equal("Umlage November 2026", first.Positions.Single().Text);
        Assert.Equal("gem. Vertrag vom 21.12.2021\n\nGem. Anlage\nRest 954.340,00 €\nvom 01.06.2023", first.Positions.Single().Description);
        Assert.Equal(["Berechnung für November 2026"], first.Subject);
        Assert.Equal("\nGem. Anlage", read.Invoices[1].Draft.Positions.Single().Description);
    }

    [Fact]
    public void AHeadingOnlyATextNamesMustBeInTheFile()
    {
        var read = ReadRows(With(p => p.Text = "Umlage {Month}\n{Text C}"), Wide(Row("03", 10m)));
        Assert.Equal(("importColumns", "Text C"), (read.Refused!.Code, read.Refused.Args["columns"]));
        Assert.Empty(InvoiceImport.Fitting([With(p => p.Text = "{Text C}")], "x.xlsx", Excel(More, [Wide(Row("03", 10m))])));
    }

    [Fact]
    public void ARowCanHaveSeveralPositionsThatAddUpToItsNetAmount()
    {
        var profile = With(p => p.Positions = [new() { Net = "Wert 1", Text = "{Text A}" }, new() { Net = "Wert 2", Text = "{Text B}" }]);
        var read = ReadRows(profile, Wide(Row("03", 75m), 10m, 65m, "Umlage", "Telefonkosten"), Wide(Row("04", 10m), 10m, null, "Umlage"),
            Wide(Row("05", 80m), 10m, 65m, "Umlage", "Telefonkosten"), Wide(Row("06", 10m), "zehn", null, "Umlage"));
        Assert.Equal([(1, "Umlage", 10m), (2, "Telefonkosten", 65m)], read.Invoices[0].Draft.Positions.Select(p => (p.Position, p.Text, p.Total)));
        Assert.Equal((75m, 14.25m), (read.Invoices[0].Draft.Totals.RemainingNet, read.Invoices[0].Draft.Totals.RemainingVat));
        Assert.Single(read.Invoices[1].Draft.Positions);
        Assert.Equal([("B2611/05", "importSum"), ("B2611/06", "importAmount")], read.Errors.Select(e => (e.Number, e.Reason.Code)));
        Assert.Equal(("75,00", "80,00"), (read.Errors[0].Reason.Args["sum"], read.Errors[0].Reason.Args["net"]));
    }

    [Fact]
    public void AFileWithoutARateColumnTakesTheRateOfTheImport()
    {
        var profile = With(p => { p.VatRate = 0m; p.Columns.Remove("VatRate"); });
        Assert.Null(InvoiceImport.Problem(profile));
        var draft = ReadRows(profile, Wide(Row("15", 0.625m, vatNote: "Steuerfrei nach §4 Nr. 8a UStG"))).Invoices.Single().Draft;
        Assert.Equal((0.63m, 0m, "E", "Steuerfrei nach §4 Nr. 8a UStG"), (draft.Totals.RemainingNet, draft.Totals.RemainingVat, draft.VatCategory, draft.VatNote));
    }

    // ── the quantity is typed in the draft ─────────

    private static ImportProfile Hours(string fileName = "")
    {
        var profile = Profile("Hours", fileName);
        profile.Unit = "Std.";
        profile.AskQuantity = true;
        return profile;
    }

    private static void Position(JsonObject invoice, Action<JsonObject> change) => change(invoice["draft"]!["positions"]![0]!.AsObject());

    private async Task<(EditorApi Api, string Id)> DroppedHours(decimal net)
    {
        var api = Api(Company("HO", Hours()));
        var created = Assert.Single(Json(await Drop(api, Excel(Row("03", net))))["created"]!.AsArray());
        Assert.Equal("quantityMissing", Assert.Single(created!["warnings"]!.AsArray())!["code"]!.GetValue<string>());
        return (api, created["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnInvoiceWaitsForTheQuantityAndKeepsTheAmountOfTheFile()
    {
        var (api, id) = await DroppedHours(3000m);
        var draft = new OwnInvoiceStore(Db).Load(id)!.Draft;
        Assert.Equal((0m, "Std.", 0m, 3000m), (draft.Positions[0].Quantity, draft.Positions[0].Unit, draft.Positions[0].UnitPrice, draft.Positions[0].Total));
        Assert.Equal(3570m, draft.Totals.RemainingGross);

        foreach (decimal none in new[] { 0m, -5m })
        {
            var refused = await Issue(api, id, i => Position(i, p => p["quantity"] = none));
            Assert.Equal(400, refused.Status);
            Assert.Contains("quantityMissing", Encoding.UTF8.GetString(refused.Answer));
        }
        // The amount released by a typed price does not make the missing quantity good.
        var priced = await Issue(api, id, i => Position(i, p => { p["fixedNet"] = null; p["unitPrice"] = 12.5m; }));
        Assert.Contains("quantityMissing", Encoding.UTF8.GetString(priced.Answer));

        var issued = await Issue(api, id, i => Position(i, p => p["quantity"] = 240m));
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        var position = new OwnInvoiceStore(Db).Load(id)!.Draft.Positions[0];
        Assert.Equal((240m, 12.5m, 3000m), (position.Quantity, position.UnitPrice, position.Total));
    }

    [Theory]
    [InlineData(90, 1, 90)]
    [InlineData(100, 3, 33.333)]
    [InlineData(12345.67, 1234.25, 10.0026)]
    [InlineData(99999.99, 7777.75, 12.857188)]
    public void TheUnitPriceGivesTheFixedAmountAgain(double net, double quantity, double price)
    {
        var draft = new ReworkDraft { Positions = [new DraftPosition { Quantity = (decimal)quantity, FixedNet = (decimal)net, VatRate = 19m, UnitPrice = 5m }] };
        OwnInvoice.Recalculate(draft);
        var p = draft.Positions[0];
        Assert.Equal((decimal)net, p.Total);
        Assert.Equal((decimal)net, Math.Round(p.Quantity * p.UnitPrice, 2, MidpointRounding.AwayFromZero));
        Assert.Equal((double)p.UnitPrice, price, 2);
        Assert.Equal(p.UnitPrice, EInvoiceExport.UnitPriceFor(p));
    }

    [Fact]
    public async Task TheEInvoiceHasTheHoursAndAPriceThatGivesTheAmount()
    {
        var (api, id) = await DroppedHours(99999.99m);
        var issued = await Issue(api, id, i => Position(i, p => p["quantity"] = 7777.75m));
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        var invoice = new OwnInvoiceStore(Db).Load(id)!;
        var content = EInvoiceExport.Content(invoice.Draft, invoice.View(), null, EInvoiceExport.Zugferd);
        var line = Assert.Single(content.Lines);
        var german = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal("HUR", line["BT-130"]);
        Assert.Equal(99999.99m, decimal.Parse(line["BT-131"], german));
        Assert.Equal(99999.99m, Math.Round(decimal.Parse(line["BT-129"], german) * decimal.Parse(line["BT-146"], german), 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public async Task ACopyCalculatesFromThePriceAgain()
    {
        var (api, id) = await DroppedHours(3000m);
        await Issue(api, id, i => Position(i, p => p["quantity"] = 240m));
        var made = Json(await Call(api, "POST", "/invoices/own", "", Encoding.UTF8.GetBytes($$"""{"company":"HO","kind":"invoice","copyId":"{{id}}"}""")));
        string copy = made["invoice"]?["id"]?.GetValue<string>() ?? made["id"]!.GetValue<string>();
        var position = new OwnInvoiceStore(Db).Load(copy)!.Draft.Positions[0];
        Assert.Null(position.FixedNet);
        Assert.Equal((240m, 12.5m), (position.Quantity, position.UnitPrice));
    }

    [Fact]
    public async Task TheSameFileAgainKeepsTheTypedQuantity()
    {
        var (api, id) = await DroppedHours(3000m);
        var invoice = Json(await Call(api, "GET", "/invoices/own", "id=" + id))["invoice"]!.AsObject();
        Position(invoice, p => p["quantity"] = 240m);
        var saved = await Call(api, "PUT", "/invoices/own", "id=" + id, Encoding.UTF8.GetBytes(invoice.ToJsonString()));
        Assert.True(saved.Status == 200, Encoding.UTF8.GetString(saved.Answer));
        Assert.Empty(Json(await Drop(api, Excel(Row("03", 3000m))))["created"]!.AsArray());
        Assert.Equal(240m, new OwnInvoiceStore(Db).Load(id)!.Draft.Positions[0].Quantity);
    }

    [Fact]
    public async Task TheFileNamePicksTheImportAndAnotherNameAsks()
    {
        var api = Api(Company("HO", Profile("Umlage", "*Umlage*"), Hours("*Stunden*")));
        Assert.Equal("Umlage", Json(await Drop(api, Excel(Row("03", 10m))))["profile"]!.GetValue<string>());
        var hours = Json(await Call(api, "POST", "/invoices/import", "company=HO&name=Stunden_Dezember.xlsx", Excel(Row("04", 10m))));
        Assert.Equal("Hours", hours["profile"]!.GetValue<string>());
        var asked = Json(await Call(api, "POST", "/invoices/import", "company=HO&name=Dezember.xlsx", Excel(Row("05", 10m))));
        Assert.Equal(["Umlage", "Hours"], asked["choose"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task AnExemptInvoiceIsIssuedWithItsReason()
    {
        var api = Api(Company("HO", With(p => { p.VatRate = 0m; p.Columns.Remove("VatRate"); })));
        var row = Json(await Drop(api, Excel(Row("15", 10m, vatNote: "Steuerfrei nach §4 Nr. 8a UStG"))))["created"]![0]!;
        Assert.Empty(row["warnings"]!.AsArray());
        string id = row["id"]!.GetValue<string>();
        var issued = await Issue(api, id);
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        var invoice = new OwnInvoiceStore(Db).Load(id)!;
        invoice.Draft.BuyerReference = "PO-1";
        invoice.Draft.BuyerEInvoiceAddress = "invoice@client.example";
        string xml = Encoding.UTF8.GetString(EInvoiceExport.EInvoice(invoice.Draft, invoice.View(), Company().Seller, EInvoiceExport.XRechnung).File!);
        Assert.Contains("<ram:ExemptionReason>Steuerfrei nach §4 Nr. 8a UStG</ram:ExemptionReason>", xml);
        Assert.Contains("<ram:CategoryCode>E</ram:CategoryCode>", xml);
        Assert.DoesNotContain("<ram:CategoryCode>AE</ram:CategoryCode>", xml);
    }

    [Fact]
    public void AWordInTheNumberColumnSkipsTheRowEvenWithABrokenAmount()
    {
        var read = ReadRows(Profile(), Wide(Row("zurückgezahlt", 10m)), Wide(Row("zurückgezahlt", "#REF!")), Wide(Row("15", 10m)));
        Assert.Equal(["importNumberText", "importNumberText"], read.Skipped.Select(s => s.Reason.Code));
        Assert.Equal("zurückgezahlt", read.Skipped[0].Reason.Args["value"]);
        Assert.Empty(read.Errors);
        Assert.Equal("B2611/15", read.Invoices.Single().AssignedNumber);
    }

    [Fact]
    public void AnErrorInAColumnOnlyTheTextNamesIsAnError()
    {
        var read = ReadRows(With(p => p.Text = "Rest {Wert 1:N2}"), Wide(Row("03", 10m), "#REF!"), Wide(Row("04", 10m), 5m));
        Assert.Equal(("importCellError", "Wert 1"), (read.Errors.Single().Reason.Code, read.Errors.Single().Reason.Args["column"]));
        Assert.Equal("Rest 5,00", read.Invoices.Single().Draft.Positions.Single().Text);
    }

    [Fact]
    public void AnUnusableProfileIsNamed()
    {
        Assert.Contains("has the VAT rate 100", InvoiceImport.Problem(With(p => p.VatRate = 100m)));
        Assert.Contains("without an amount column", InvoiceImport.Problem(With(p => p.Positions = [new() { Text = "x" }])));
        Assert.Contains("no column for VatRate", InvoiceImport.Problem(With(p => p.Columns.Remove("VatRate"))));
    }

    [Fact]
    public async Task ANumberTwiceInTheFileMakesNeitherInvoice() // X7
    {
        var answer = Json(await Drop(Api(), Excel(Row("03", 5m), Row(3m, 6m), Row("04", 7m))));
        Assert.Equal(["B2611/04"], Numbers(answer, "created"));
        Assert.Equal(["importTwice", "importTwice"], Codes(answer, "errors"));
    }

    [Fact]
    public async Task TheSameFileAgainMakesNoDuplicatesAndNeverTouchesAnIssuedInvoice() // X8
    {
        var api = Api();
        var first = Json(await Drop(api, Excel(Row("03", 5m), Row("04", 6m))));
        Assert.Equal(200, (await Issue(api, first["created"]![0]!["id"]!.GetValue<string>())).Status);

        var again = Json(await Drop(api, Excel(Row("03", 5m), Row("04", 60m))));
        Assert.Empty(again["created"]!.AsArray());
        Assert.Equal([false, true], again["existing"]!.AsArray().Select(r => r!["different"]!.GetValue<bool>()));
        Assert.Equal(6m, again["existing"]![1]!["net"]!.GetValue<decimal>());

        var replaced = Json(await Drop(api, Excel(Row("03", 50m), Row("04", 60m)), "&replace=B2611/03,B2611/04"));
        Assert.Equal(["B2611/04"], Numbers(replaced, "created"));
        Assert.Equal(first["created"]![1]!["id"]!.GetValue<string>(), replaced["created"]![0]!["id"]!.GetValue<string>());
        var store = new OwnInvoiceStore(Db);
        Assert.Equal(60m, store.Load(first["created"]![1]!["id"]!.GetValue<string>())!.Draft.Totals.RemainingNet);
        Assert.Equal(5m, store.Load(first["created"]![0]!["id"]!.GetValue<string>())!.Draft.Totals.RemainingNet);
        Assert.Equal(2, Count("own_invoices"));
    }

    [Fact]
    public async Task TwoPeopleDroppingTheSameFileGetOneSetOfDrafts() // X8
    {
        var api = Api();
        byte[] file = Excel(Enumerable.Range(1, 20).Select(n => Row($"{n:00}", 5m)).ToArray());
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Drop(api, file))));
        Assert.All(answers, a => Assert.Equal(200, a.Status));
        Assert.Equal(20, answers.Sum(a => Json(a)["created"]!.AsArray().Count));
        Assert.Equal(20, Count("own_invoices"));
        Assert.Equal(1, Count("import_files"));
    }

    [Fact]
    public void AFailureWhileSavingLeavesNoDrafts() // X9
    {
        var store = new OwnInvoiceStore(Db);
        var read = InvoiceImport.Read(Profile(), Company(), Excel(Row("03", 5m), Row("04", 6m)), _ => "");
        read.Invoices[1].Import = null; // breaks the second row in the middle of the transaction
        Assert.ThrowsAny<Exception>(() => store.Import("HO", "Umlage", "x.xlsx", [1], read.Invoices, new HashSet<string>(), "clerk"));
        Assert.Equal(0, Count("own_invoices"));
        Assert.Equal(0, Count("import_files"));
    }

    [Fact]
    public async Task VatThatDoesNotFitTheRateIsAWarningAndTheRateCounts() // X10
    {
        var answer = Json(await Drop(Api(), Excel(Row("33", 10m, rate: 0m, vat: 1.9m, vatNote: ReverseCharge, buyerVat: "Ihre Ust-Id-Nr. FR40303265045"))));
        Assert.Equal("importVatDiffers", answer["created"]![0]!["warnings"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(10m, answer["created"]![0]!["gross"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task ReverseChargeWaitsForTheBuyersVatIdWhichIsThenRemembered() // X11
    {
        var api = Api();
        var first = Json(await Drop(api, Excel(Foreign("09", 10m, ""))))["created"]![0]!;
        Assert.Equal("buyerVatIdMissing", first["warnings"]![0]!["code"]!.GetValue<string>());
        string id = first["id"]!.GetValue<string>();
        var refused = await Issue(api, id);
        Assert.Equal(400, refused.Status);
        Assert.Contains("buyerVatIdMissing", Encoding.UTF8.GetString(refused.Answer));
        Assert.False(new OwnInvoiceStore(Db).Load(id)!.IsIssued);
        Assert.Equal(200, (await Issue(api, id, i => i["draft"]!["buyerVatId"] = "FR40303265045")).Status);

        var next = Json(await Drop(api, Excel(Foreign("10", 10m, ""))))["created"]![0]!;
        Assert.Empty(next["warnings"]!.AsArray());
        Assert.Equal("FR40303265045", new OwnInvoiceStore(Db).Load(next["id"]!.GetValue<string>())!.Draft.BuyerVatId);
    }

    [Fact]
    public async Task ZeroVatWithoutAReasonIsNotIssued()
    {
        var api = Api();
        var created = Json(await Drop(api, Excel(Row("05", 10m, rate: 0m))))["created"]![0]!;
        Assert.Equal("vatCategoryMissing", created["warnings"]![0]!["code"]!.GetValue<string>());
        var refused = await Issue(api, created["id"]!.GetValue<string>());
        Assert.Equal(400, refused.Status);
        Assert.Contains("vatCategoryMissing", Encoding.UTF8.GetString(refused.Answer));
    }

    [Fact]
    public async Task TwoCompaniesUseTheSameNumber() // X12
    {
        var api = Api(Company("HO"), Company("GS"));
        foreach (string company in new[] { "HO", "GS" })
        {
            var created = Json(await Drop(api, Excel(Row("06", 10m)), company: company))["created"]![0]!;
            var issued = await Issue(api, created["id"]!.GetValue<string>());
            Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
            Assert.Equal("B2611/06", Json(issued)["invoice"]!["number"]!.GetValue<string>());
        }
        Assert.Equal(2, Count("own_versions"));
    }

    [Fact]
    public async Task ADatabaseWithNumbersUniqueForAllCompaniesIsConvertedAndKeepsItsInvoices() // X14
    {
        var api = Api(Company("HO"), Company("GS"));
        string id = Json(await Drop(api, Excel(Row("06", 10m))))["created"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(200, (await Issue(api, id)).Status);
        OldTable("number TEXT NULL COLLATE NOCASE UNIQUE");

        var store = new OwnInvoiceStore(Db);
        Assert.Equal("B2611/06", store.Load(id)!.Number);
        Assert.Single(store.Versions(id));
        var other = Json(await Drop(api, Excel(Row("06", 10m)), company: "GS"))["created"]![0]!;
        Assert.Equal(200, (await Issue(api, other["id"]!.GetValue<string>())).Status);
    }

    [Fact]
    public void AFailedConversionLeavesTheOldTable() // X14
    {
        _ = new OwnInvoiceStore(Db);
        OldTable("number TEXT NULL COLLATE NOCASE UNIQUE");
        Sql("CREATE TABLE own_invoices_next (x TEXT)"); // in the way of the copy
        Sql("INSERT INTO own_invoices VALUES ('NEW-1', 'HO', 'B1', 'issued', 1, '{}', 'now')");
        Assert.Throws<SqliteException>(() => new OwnInvoiceStore(Db));
        Assert.Equal(1, Count("own_invoices"));
    }

    [Fact]
    public async Task ImportingNeedsTheWriteRole() // X15
    {
        var api = Api();
        Assert.Equal(403, (await Drop(api, Excel(Row("03", 5m)), roles: [EditorRoles.Read])).Status);
        Assert.Equal(0, Count("own_invoices"));
        Assert.Equal(200, (await Drop(api, Excel(Row("03", 5m)), roles: [EditorRoles.Write])).Status);
    }

    [Fact]
    public async Task SavingTheCompaniesPageKeepsTheImports()
    {
        var api = Api();
        var sent = JsonNode.Parse(JsonSerializer.Serialize(new[] { Company() }, DraftStore.Json))!;
        sent[0]!.AsObject().Remove("imports");
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/companies", body: Encoding.UTF8.GetBytes(sent.ToJsonString()))).Status);
        Assert.Equal(["B2611/03"], Numbers(Json(await Drop(api, Excel(Row("03", 5m)))), "created"));
    }

    [Fact]
    public void AnImportWithALayoutOfItsOwnPrintsWithItAndABrokenOneIsRefused()
    {
        var profile = Profile();
        profile.Layout = "layout/umlage.docx";
        var company = Company("HO", profile);
        Assert.Equal("layout/umlage.docx", company.PrintingFor(new OwnInvoice { Import = new ImportOrigin { Profile = "Umlage" } }).Layout);
        Assert.Equal("", company.PrintingFor(new OwnInvoice()).Layout);
        Assert.Empty(P2PlusCompanies.Validate([company]));
        profile.Layout = "../secret.docx";
        Assert.Contains(P2PlusCompanies.Validate([company]), p => p.Code == "companyLayoutPath");
        profile.Layout = "";
        profile.Columns.Remove("Net");
        Assert.Contains(P2PlusCompanies.Validate([company]), p => p.Code == "companyImportBad");
    }

    [Theory]
    [InlineData("Ihre Ust-Id-Nr. FR 934 435 021 66", "FR93443502166")]
    [InlineData("Ihre Ust-Id.-Nr. LU 24167439", "LU24167439")]
    [InlineData("Unsere USt-Id-Nr. DE 123 456 789", "DE123456789")]
    [InlineData("FR40303265045", "FR40303265045")]
    [InlineData("", "")]
    [InlineData("Ihre Ust-Id-Nr.", "")]
    public void TheVatIdIsReadFromThePrintedNote(string note, string id) => Assert.Equal(id, InvoiceImport.VatId(note));

    [Theory]
    [InlineData("01640", "01640", "DE")]
    [InlineData("D-51598", "51598", "DE")]
    [InlineData("CH-4806", "4806", "CH")]
    [InlineData("4806", "4806", "")]
    public void ThePostcodeGivesTheCountry(string cell, string postcode, string country)
    {
        var buyer = InvoiceImport.Read(Profile(), Company(), Excel(Row("03", 5m, postcode: cell)), _ => "").Invoices.Single().Buyer;
        Assert.Equal((postcode, country), (buyer.Postcode, buyer.Country));
    }

    [Fact]
    public void APostcodeStoredAsANumberGetsItsZeroBack()
    {
        var invoice = InvoiceImport.Read(Profile(), Company(), Excel(Row("03", 5m, postcode: 1640m)), _ => "").Invoices.Single();
        Assert.Equal(("01640", "DE", "01640 Stadt"), (invoice.Buyer.Postcode, invoice.Buyer.Country, invoice.Draft.Recipient[2]));
    }

    private void OldTable(string number)
    {
        Sql("DROP INDEX own_invoices_company_number");
        Sql("ALTER TABLE own_invoices RENAME TO before_old");
        Sql($"CREATE TABLE own_invoices (id TEXT NOT NULL PRIMARY KEY, company TEXT NOT NULL COLLATE NOCASE, {number}, status TEXT NOT NULL, version INTEGER NOT NULL, body TEXT NOT NULL, saved_at TEXT NOT NULL)");
        Sql("INSERT INTO own_invoices SELECT * FROM before_old");
        Sql("DROP TABLE before_old");
    }

    private void Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Imports never need P2Plus: every call fails the test.</summary>
    private sealed class NoSource : IP2PlusSource
    {
        private static Exception Asked() => new InvalidOperationException("P2Plus was asked.");
        public Task PingAsync(CancellationToken ct) => throw Asked();
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct) => throw Asked();
        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => throw Asked();
        public Task<IReadOnlyList<CustomerHit>> SearchCustomersAsync(string text, int top, CancellationToken ct) => throw Asked();
    }
}