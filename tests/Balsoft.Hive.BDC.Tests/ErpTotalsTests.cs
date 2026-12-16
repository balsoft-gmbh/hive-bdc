using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.EInvoice;
using Balsoft.Hive.BDC.Licensing;
using Balsoft.Hive.EInvoice;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The e-invoice against the totals the ERP posted: signs, VAT rounding and the stop for every other difference.
/// </summary>
public sealed class ErpTotalsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hivebdc-totals-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static string Json(string type, string header, string lines) => $$"""
        {
          "documentType": "SalesInvoice", "documentNumber": "2026000001", "eInvoiceType": "XRechnung", "dataAreaId": "001",
          "invoiceTypeCode": "{{type}}", "issueDate": "2026-12-14", "dueDate": "2027-01-13", "currency": "EUR", "vatRate": "19.00",
          "reference": "PO-4711", "senderName": "Muster Lieferant GmbH", "senderStreet": "Industriestr. 10", "senderPostcode": "50667",
          "senderCity": "Köln", "senderCountry": "DE", "senderVatId": "DE123456788", "senderEmail": "finance@muster-lieferant.de",
          "senderPhone": "+49 221 123456-0", "recipientName": "Muster Kunde GmbH", "recipientStreet": "Musterstr. 1",
          "recipientPostcode": "10115", "recipientCity": "Berlin", "recipientCountry": "DE", "recipientEmail": "ap@muster-kunde.de",
          "bankIban": "DE89370400440532013000"{{(header.Length > 0 ? ", " + header : "")}},
          "lineItems": [ {{lines}} ]
        }
        """;

    private static string Totals(string net, string vat, string gross) => $"\"netAmount\": \"{net}\", \"taxAmount\": \"{vat}\", \"grossAmount\": \"{gross}\"";

    private static string Line(string quantity, string price, string rate = "19.00", string more = "")
        => $$"""{ "description": "Item", "quantity": "{{quantity}}", "unit": "Stk", "unitPrice": "{{price}}", "vatRate": "{{rate}}"{{(more.Length > 0 ? ", " + more : "")}} }""";

    private const string Freight = "\"chargeTotalAmount\": \"75.00\", \"documentChargeVatRate\": \"19.00\"";
    private static readonly string ReturnedGoods = Line("-1.00", "20.00") + ", " + Line("-2.00", "20.00", "7.00");

    private static (Invoice Invoice, List<string> Warnings, List<string> Infos) Map(string json)
    {
        List<string> warnings = new(), infos = new();
        return (InvoiceMapper.Map(AxDocument.Parse(json), warnings.Add, infos.Add), warnings, infos);
    }

    private static string? Stopped(string json)
    {
        var data = AxDocument.Parse(json);
        var invoice = InvoiceMapper.Map(data);
        return Record.Exception(() => ErpTotalsCheck.Verify(invoice, data))?.Message;
    }

    // ── signs ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NegativeLinesWithAChargeAboveThemKeepTheirSigns(bool totalsSent)
    {
        string json = Json("380", Freight + (totalsSent ? ", " + Totals("15.00", "7.65", "22.65") : ""), ReturnedGoods);
        var totals = Map(json).Invoice.CalculateTotals();
        Assert.Equal(new[] { -20m, -40m }, totals.LineNetAmounts);
        Assert.Equal(15.00m, totals.TaxExclusiveAmount);
        Assert.Equal(7.65m, totals.VatTotal);
        Assert.Equal(22.65m, totals.TaxInclusiveAmount);
        Assert.Null(Stopped(json));
    }

    [Fact]
    public void WithoutATypeCodeTheTotalDecidesBetweenInvoiceAndCreditNote()
    {
        Assert.Equal(InvoiceTypeCode.CommercialInvoice, Map(Json("", Freight, ReturnedGoods)).Invoice.TypeCode);
        Assert.Equal(InvoiceTypeCode.CreditNote, Map(Json("", "", ReturnedGoods)).Invoice.TypeCode);
    }

    [Fact]
    public void NegativeInvoiceTotalIsStoppedAndAsksForACreditNote()
    {
        string? message = Stopped(Json("380", Totals("-100.00", "-19.00", "-119.00"), Line("-1", "100.00")));
        Assert.Contains("e-invoice total 119.00", message);
        Assert.Contains("ERP total -119.00", message);
        Assert.Contains("invoiceTypeCode 381", message);
    }

    [Fact]
    public void ACorrectionKeepsTheSignOfADeductedLine()
    {
        string json = Json("384", Totals("80.00", "15.20", "95.20"), Line("1", "100.00") + ", " + Line("-1", "20.00"));
        Assert.Equal(95.20m, Map(json).Invoice.CalculateTotals().TaxInclusiveAmount);
        Assert.Null(Stopped(json));
    }

    [Fact]
    public void ACorrectionWithANegativeTotalIsStoppedAndAsksForACreditNote()
        => Assert.Contains("invoiceTypeCode 381", Stopped(Json("384", Totals("-80.00", "-15.20", "-95.20"), Line("-1", "100.00") + ", " + Line("1", "20.00"))));

    [Theory]
    [InlineData("-100.00", "-19.00", "-119.00")]
    [InlineData("100.00", "19.00", "119.00")]
    public void CreditNotePassesWithEitherSignInTheExport(string net, string vat, string gross)
        => Assert.Null(Stopped(Json("381", Totals(net, vat, gross), Line("-1", "100.00"))));

    [Fact]
    public void CreditNoteWithAFeeKeptIsStopped()
    {
        string? message = Stopped(Json("381", Totals("-80.00", "-15.20", "-95.20"), Line("-1", "100.00") + ", " + Line("1", "20.00")));
        Assert.Contains("e-invoice total 142.80 (net 120.00, VAT 22.80) differs from the ERP total 95.20 (net 80.00, VAT 15.20)", message);
    }

    // ── the ERP's VAT ──

    [Fact]
    public void PostedVatOneCentOffIsTakenAndLogged()
    {
        // 1.71 at 19 % is 0.3249, the ERP posted 0.33.
        string json = Json("380", Totals("1.71", "0.33", "2.04"), Line("1", "1.71"));
        var (invoice, _, infos) = Map(json);
        var totals = invoice.CalculateTotals();
        Assert.Equal(0.33m, totals.VatTotal);
        Assert.Equal(2.04m, totals.AmountDue);
        Assert.Contains(infos, i => i == "e-invoice VAT 0.33 taken from the ERP (calculated 0.32)");
        Assert.Null(Stopped(json));
        Assert.True(EInvoiceGenerator.Preflight(invoice, InvoiceProfile.XRechnung, _ => { }).IsValid);
    }

    [Fact]
    public void PostedVatOfACreditNoteIsTakenPositive()
    {
        string json = Json("381", Totals("-1.71", "-0.33", "-2.04"), Line("-1", "1.71"));
        Assert.Equal(0.33m, Map(json).Invoice.CalculateTotals().VatTotal);
        Assert.Null(Stopped(json));
    }

    [Fact]
    public void WithTwoRatesTheCentsGoToTheLargerVat()
    {
        string json = Json("380", Totals("300.00", "26.01", "326.01"), Line("1", "100.00") + ", " + Line("1", "100.00", "7.00") + ", " + Line("1", "100.00", "0.00", "\"vatCategory\": \"E\""));
        var breakdown = Map(json).Invoice.CalculateTotals().VatBreakdown;
        Assert.Equal(19.01m, breakdown.Single(b => b.Rate == 19m).TaxAmount);
        Assert.Equal(7.00m, breakdown.Single(b => b.Rate == 7m).TaxAmount);
        Assert.Null(Stopped(json));
    }

    [Theory]
    [InlineData("19.02", "119.02")]   // two cents on one line
    [InlineData("19.01", "119.00")]   // the ERP's own totals do not add up
    [InlineData("0.00", "100.00")]
    public void AnyOtherVatDifferenceIsNotTaken(string vat, string gross)
        => Assert.Empty(Map(Json("380", Totals("100.00", vat, gross), Line("1", "100.00"))).Invoice.StatedVatAmounts);

    [Fact]
    public void VatDifferenceIsCappedHoweverManyLinesThereAre()
    {
        string lines = string.Join(", ", Enumerable.Repeat(Line("1", "10.00"), 80));   // 800.00, VAT 152.00
        Assert.Single(Map(Json("380", Totals("800.00", "152.50", "952.50"), lines)).Invoice.StatedVatAmounts);
        Assert.Contains("differs from the ERP total 952.51", Stopped(Json("380", Totals("800.00", "152.51", "952.51"), lines)));
    }

    [Fact]
    public void SkontoPercentUsesThePostedTotal()
    {
        // 0.50 of 2.04 is 24.51 %, of the calculated 2.03 it would be 24.63 %.
        string json = Json("380", Totals("1.71", "0.33", "2.04") + ", \"cashDiscountAmount\": \"0.50\", \"cashDiscountDays\": \"8\"", Line("1", "1.71"));
        Assert.Contains("24.51", EInvoiceXml(json));
    }

    private static string EInvoiceXml(string json)
        => System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(Map(json).Invoice, InvoiceProfile.XRechnung));

    // ── the stop ──

    [Fact]
    public void OneCentStopsTheInvoiceAndNamesTheLine()
    {
        string json = Json("380", Totals("30.96", "5.88", "36.84"), Line("2.50", "12.37", more: "\"lineNetAmount\": \"30.96\""));
        string? message = Stopped(json);
        Assert.Equal("Stopped: the e-invoice total 36.81 (net 30.93, VAT 5.88) differs from the ERP total 36.84 (net 30.96, VAT 5.88). "
                     + "Net amounts that differ: line 1 is 30.93, in the ERP 30.96. Nothing was sent.", message);
    }

    [Fact]
    public void ManyDifferentLinesAreCounted()
    {
        string lines = string.Join(", ", Enumerable.Repeat(Line("1", "10.00", more: "\"lineNetAmount\": \"11.00\""), 8));
        Assert.Contains("line 5 is 10.00, in the ERP 11.00 and 3 more.", Stopped(Json("380", "\"grossAmount\": \"104.72\"", lines)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"grossAmount\": \"\"")]
    [InlineData("\"grossAmount\": null")]
    [InlineData("\"taxAmount\": \"0.00\"")]
    public void WithoutAGrossTotalNothingIsCompared(string header)
        => Assert.Null(Stopped(Json("380", header, Line("1", "100.00"))));

    [Fact]
    public void AGrossTotalThatIsNoNumberIsAWarningOnly()
    {
        string json = Json("380", "\"grossAmount\": \"n/a\"", Line("1", "100.00"));
        Assert.Contains(Map(json).Warnings, w => w == "grossAmount 'n/a' is not a number; the total is not compared with it.");
        Assert.Null(Stopped(json));
    }

    [Theory]
    [InlineData("119")]
    [InlineData("\"119,00\"")]
    [InlineData("\"119.00\"")]
    public void NumbersAndGermanNotationCompareEqual(string gross)
        => Assert.Null(Stopped(Json("380", $"\"grossAmount\": {gross}", Line("1", "100.00"))));

    [Fact]
    public void PaidAmountAndRoundingDoNotStopTheInvoice()
    {
        Assert.Null(Stopped(Json("380", Totals("100.00", "19.00", "119.00") + ", \"prepaidAmount\": \"50.00\", \"amountDue\": \"69.00\"", Line("1", "100.00"))));
        // An ERP that rounds the invoice to 0.05 sends the rounded gross with the rounding amount (BT-114).
        Assert.Null(Stopped(Json("380", Totals("100.02", "19.00", "119.00") + ", \"roundingAmount\": \"-0.02\"", Line("1", "100.02"))));
    }

    // ── units ──

    [Theory]
    [InlineData("m²", "MTK")]
    [InlineData("qm", "MTK")]
    [InlineData("M2", "MTK")]
    [InlineData("to", "TNE")]
    [InlineData("t", "TNE")]
    [InlineData("Tfl", "H87")]
    [InlineData("Satz", "SET")]
    [InlineData("h87", "H87")]
    public void UnitsBecomeTheirUnEceCode(string unit, string code)
    {
        var (invoice, warnings, _) = Map(Json("380", "", Line("1", "100.00").Replace("Stk", unit)));
        Assert.Equal(code, invoice.Lines[0].UnitCode);
        Assert.DoesNotContain(warnings, w => w.Contains("Unknown unit"));
        Assert.True(Balsoft.Hive.EInvoice.CodeLists.CodeList.IsUnitCode(code));
    }

    [Fact]
    public void AnUnknownUnitStaysAWarning()
    {
        string json = Json("380", Totals("100.00", "19.00", "119.00"), Line("1", "100.00").Replace("Stk", "HL"));
        var (invoice, warnings, _) = Map(json);
        Assert.Equal("C62", invoice.Lines[0].UnitCode);
        Assert.Contains("Unknown unit 'HL' -> defaulting to C62.", warnings);
        Assert.Null(Stopped(json));
    }

    // ── the whole way through the folders ──

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private (DocumentProcessor.ScanResult Result, ListLogger Log) Scan(string input)
    {
        var options = new BDCOptions();
        options.DocumentTypes.Add(new DocumentTypeOptions
        {
            Id = "SalesInvoice", Handler = DocumentHandlerKind.EInvoice, Mail = false,
            Companies = new List<DocumentRoute> { new() { DataAreaId = "001", Input = input, Output = Path.Combine(_root, "out") } },
        });
        options.Normalize();
        var license = new LicenseResult { State = LicenseState.Valid, Info = new LicenseInfo { Features = new() { LicenseFeatures.EInvoice } } };
        var log = new ListLogger();
        var result = new DocumentProcessor(log, new DocumentTypeRegistry(Path.Combine(_root, "settings.json"), NullLogger.Instance), null)
            .ScanOnce(options, license, null, null);
        return (result, log);
    }

    [Fact]
    public void AStoppedInvoiceGoesToTheErrorFolderWithTheReasonInTheLogAndNoOutput()
    {
        string input = Path.Combine(_root, "in");
        Directory.CreateDirectory(input);
        string wrong = Json("380", Totals("2.00", "0.38", "2.38"), Line("1", "1.00"));
        File.WriteAllText(Path.Combine(input, "2026000001_1.json"), wrong);
        File.WriteAllText(Path.Combine(input, "2026000001_1.pdf"), "pdf of the pair");

        var (result, log) = Scan(input);
        Assert.Equal(1, result.Errors);
        Assert.Equal(0, result.Processed);
        Assert.True(File.Exists(Path.Combine(input, "error", "2026000001_1.json")));
        Assert.True(File.Exists(Path.Combine(input, "error", "2026000001_1.pdf")));
        Assert.False(Directory.Exists(Path.Combine(_root, "out")) && Directory.EnumerateFiles(Path.Combine(_root, "out"), "*", SearchOption.AllDirectories).Any());
        var error = Assert.Single(log.Lines, l => l.Level == LogLevel.Error);
        Assert.Contains("2026000001_1: failed - Stopped: the e-invoice total 1.19 (net 1.00, VAT 0.19) differs from the ERP total 2.38 (net 2.00, VAT 0.38).", error.Text);

        // Exported again with the right lines, the same invoice goes through.
        File.WriteAllText(Path.Combine(input, "2026000001_1.json"), wrong.Replace("\"unitPrice\": \"1.00\"", "\"unitPrice\": \"2.00\""));
        Assert.Equal(1, Scan(input).Result.Processed);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "out"), "2026000001.xml", SearchOption.AllDirectories));
    }
}