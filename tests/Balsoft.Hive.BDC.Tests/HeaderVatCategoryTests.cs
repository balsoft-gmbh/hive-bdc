using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.EInvoice;
using Balsoft.Hive.EInvoice;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The invoice VAT category (BT-118) is the default for lines without their own, as long as it fits the line's rate
/// (design 2026-12-05-header-vat-category-line-default.md, V1 to V7; V8 is the parity golden set).
/// </summary>
public sealed class HeaderVatCategoryTests
{
    private static AxDocument Doc(string header, string line, string buyerCountry = "FR", string buyerVatId = "FR11123456782") => AxDocument.Parse($$"""
        {
          "documentType": "SalesInvoice", "documentNumber": "2026000001", "eInvoiceType": "ZUGFeRD", "invoiceTypeCode": "380",
          "issueDate": "2026-11-30", "dueDate": "2026-12-14", "currency": "EUR"{{header}},
          "senderName": "Muster Holding", "senderCountry": "DE", "senderVatId": "DE123456788", "senderStreet": "Weg 1",
          "senderPostcode": "10115", "senderCity": "Berlin", "senderPhone": "+49 30 000000", "senderEmail": "rechnung@example.com",
          "senderLegalRegistrationId": "HRB 12345", "legalNotice": "Muster Holding, Sitz Berlin, Amtsgericht Berlin HRB 12345",
          "recipientName": "Kunde", "recipientCountry": "{{buyerCountry}}", "recipientVatId": "{{buyerVatId}}", "recipientPostcode": "75001",
          "recipientCity": "Paris", "recipientEmail": "ap@example.org", "buyerReference": "REF-1", "bankIban": "DE89370400440532013000",
          "lineItems": [ { "description": "Umlage", "quantity": "1", "unit": "LS", "unitPrice": "1000.00"{{line}} } ]
        }
        """);

    private static (Invoice Invoice, List<string> Warnings, List<string> Infos) Map(AxDocument doc)
    {
        var warnings = new List<string>();
        var infos = new List<string>();
        return (InvoiceMapper.Map(doc, warnings.Add, infos.Add), warnings, infos);
    }

    private static IEnumerable<string> Issues(Invoice inv)
        => EInvoiceGenerator.Preflight(inv, InvoiceProfile.EN16931, _ => { }).Issues.Select(i => i.RuleId);

    [Fact]
    public void AReverseChargeInvoiceSetOnceInTheHeaderGivesReverseChargeLines()
    {
        var (inv, warnings, _) = Map(Doc(""", "vatCategory": "AE", "vatRate": "0" """, ""));
        var line = Assert.Single(inv.Lines);
        Assert.Equal(VatCategory.ReverseCharge, line.VatCategory);
        Assert.Equal(0m, line.VatRate);
        Assert.Equal("Reverse charge", Assert.Single(inv.VatExemptions).Reason);
        Assert.Empty(warnings);
        Assert.Empty(Issues(inv));
    }

    [Fact]
    public void ALineWithItsOwnZeroRateTakesTheHeaderReverseCharge()
    {
        var (inv, _, _) = Map(Doc(""", "vatCategory": "AE", "vatRate": "0" """, """, "vatRate": "0" """));
        Assert.Equal(VatCategory.ReverseCharge, inv.Lines.Single().VatCategory);
    }

    [Fact]
    public void AStandardHeaderDoesNotTurnAZeroRateLineIntoStandard()
    {
        var (inv, _, infos) = Map(Doc(""", "vatCategory": "S", "vatRate": "19" """, """, "vatRate": "0" """, "DE", "DE987654321"));
        Assert.Equal(VatCategory.Exempt, inv.Lines.Single().VatCategory);
        Assert.Contains(infos, i => i.Contains("Umlage") && i.Contains("BT-118"));
    }

    [Fact]
    public void AnExemptHeaderLeavesALineWithItsOwnRateStandard()
    {
        var (inv, warnings, infos) = Map(Doc(""", "vatCategory": "E", "vatRate": "0" """, """, "vatRate": "19" """, "DE", "DE987654321"));
        var line = inv.Lines.Single();
        Assert.Equal(VatCategory.StandardRate, line.VatCategory);
        Assert.Equal(19m, line.VatRate);
        Assert.DoesNotContain(warnings, w => w.Contains("has the rate 0"));
        Assert.Contains(infos, i => i.Contains("Umlage") && i.Contains("BT-118"));
    }

    [Fact]
    public void AZeroRatedHeaderIsKeptOnZeroRateLines()
    {
        var (inv, _, _) = Map(Doc(""", "vatCategory": "Z", "vatRate": "0" """, "", "DE", "DE987654321"));
        Assert.Equal(VatCategory.ZeroRated, inv.Lines.Single().VatCategory);
    }

    [Fact]
    public void ALineCategoryWinsOverTheHeader()
    {
        var (inv, _, _) = Map(Doc(""", "vatCategory": "AE", "vatRate": "0" """, """, "vatCategory": "K", "vatRate": "0" """));
        Assert.Equal(VatCategory.IntraCommunitySupply, inv.Lines.Single().VatCategory);
    }

    [Fact]
    public void AnUnknownHeaderCategoryIsAWarningAndTheRateDecides()
    {
        var (inv, warnings, _) = Map(Doc(""", "vatCategory": "XX", "vatRate": "0" """, ""));
        Assert.Equal(VatCategory.Exempt, inv.Lines.Single().VatCategory);
        Assert.Contains(warnings, w => w.Contains("'XX'"));
    }

    [Fact]
    public void AReverseChargeBuyerWithoutVatIdIsStillCaughtByTheRules()
    {
        var (inv, _, _) = Map(Doc(""", "vatCategory": "AE", "vatRate": "0" """, "", "CH", ""));
        Assert.Equal(VatCategory.ReverseCharge, inv.Lines.Single().VatCategory);
        Assert.Contains("BR-AE-02", Issues(inv));
    }
}