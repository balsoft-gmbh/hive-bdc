using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.EInvoice;
using Balsoft.Hive.EInvoice;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

public class InvoiceMapperTests
{
    // Aktivbank (and EN 16931 practice) want the sign of a credit note in BT-3 only: it is written with absolute
    // quantities and prices, like every document whose total is negative. An invoice, a corrected one (384) too,
    // keeps its offset lines.
    [Theory]
    [InlineData("381", "-1", "1", 120)]
    [InlineData("381", "1", "-1", 120)]
    [InlineData("384", "1", "-1", 80)]
    [InlineData("384", "-1", "1", 120)]
    [InlineData("84", "1", "-1", 120)]
    [InlineData("380", "-1", "1", 120)]
    [InlineData("380", "1", "-1", 80)]
    public void NonInvoiceAndNegativeTotalDocumentsUseAbsoluteValues(string code, string firstQuantity, string secondQuantity, decimal expectedNet)
    {
        var doc = Invoice($""", "invoiceTypeCode": "{code}" """, $$"""
            [ { "description": "Main", "quantity": "{{firstQuantity}}", "unitPrice": "100" },
              { "description": "Offset", "quantity": "{{secondQuantity}}", "unitPrice": "20" } ]
            """);
        var mapped = InvoiceMapper.Map(doc);
        var totals = mapped.CalculateTotals();
        Assert.Equal(expectedNet, totals.LineNetTotal);
        Assert.Equal(expectedNet * 1.19m, totals.TaxInclusiveAmount);
        Assert.All(mapped.Lines, line => Assert.True(line.NetPrice >= 0));
        if (expectedNet == 120m)
            Assert.All(mapped.Lines, line => Assert.True(line.Quantity >= 0));
    }

    [Fact]
    public void NegativeUnitPriceOnAPlainInvoiceMovesItsSignToTheQuantity()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "invoiceTypeCode": "380" """, """
            [ { "description": "Main", "quantity": "2", "unitPrice": "100" },
              { "description": "Discount", "quantity": "1", "unitPrice": "-20" } ]
            """));
        Assert.Equal(180m, mapped.CalculateTotals().LineNetTotal);
        var discount = mapped.Lines.Single(l => l.Item.Name == "Discount");
        Assert.Equal(-1m, discount.Quantity);
        Assert.Equal(20m, discount.NetPrice);
    }

    // ── 1.1.0: price base quantity, line charge / discount, deliver-to, Skonto percent, "st" ──

    [Fact]
    public void PriceUnitAndLineChargeReproduceTheErpLineAmount()
    {
        // AX 2009 customer invoice: 2000 pieces at 60.45 per 100 plus a 315.00 line surcharge = 1524.00,
        // and a plain 2000 at 50.00 per 100 = 1000.00; the ERP totals are 2524.00 / 479.56 / 3003.56.
        var mapped = InvoiceMapper.Map(Invoice("", """
            [ { "description": "Formteil", "quantity": "2000.00", "unit": "st", "unitPrice": "0.6045",
                "priceUnit": "100.00", "priceUnitPrice": "60.45", "lineChargeAmount": "315.00", "lineChargeReason": "Zuschlag" },
              { "description": "Werkzeugamortisation", "quantity": "2000.00", "unit": "st", "unitPrice": "0.5000",
                "priceUnit": "100.00", "priceUnitPrice": "50.00" } ]
            """));
        var first = mapped.Lines[0];
        Assert.Equal(60.45m, first.NetPrice);
        Assert.Equal(100m, first.PriceBaseQuantity);
        Assert.Equal(UnitCode.Piece, first.UnitCode);
        var charge = Assert.Single(first.AllowancesAndCharges);
        Assert.True(charge.IsCharge);
        Assert.Equal(315m, charge.Amount);
        Assert.Equal("Zuschlag", charge.Reason);
        Assert.Equal(1524m, InvoiceCalculator.LineNetAmount(first));
        var totals = mapped.CalculateTotals();
        Assert.Equal(2524m, totals.LineNetTotal);
        Assert.Equal(479.56m, totals.VatTotal);
        Assert.Equal(3003.56m, totals.TaxInclusiveAmount);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.Contains("<ram:BasisQuantity unitCode=\"H87\">100</ram:BasisQuantity>", xml);
        Assert.Contains("<ram:ChargeIndicator>", xml);
    }

    [Fact]
    public void PriceUnitWithoutAPerBasePriceScalesTheUnitPrice()
    {
        var mapped = InvoiceMapper.Map(Invoice("", """
            [ { "description": "A", "quantity": "31680", "unitPrice": "0.0335", "priceUnit": "100" } ]
            """));
        Assert.Equal(3.35m, mapped.Lines[0].NetPrice);
        Assert.Equal(100m, mapped.Lines[0].PriceBaseQuantity);
        Assert.Equal(1061.28m, mapped.CalculateTotals().LineNetTotal);
    }

    [Fact]
    public void LineDiscountIsAnAllowanceAndKeepsTheLineAddingUp()
    {
        var mapped = InvoiceMapper.Map(Invoice("", """
            [ { "description": "A", "quantity": "10", "unitPrice": "100", "lineDiscountAmount": "50.00" } ]
            """));
        var allowance = Assert.Single(mapped.Lines[0].AllowancesAndCharges);
        Assert.False(allowance.IsCharge);
        Assert.Equal(50m, allowance.Amount);
        Assert.Equal("Rabatt", allowance.Reason);
        Assert.Equal(950m, mapped.CalculateTotals().LineNetTotal);
    }

    [Fact]
    public void DeliverToAddressIsWrittenWithItsCountry()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "deliveryName": "Lager Süd GmbH", "deliveryStreet": "Werk 1\nIndustriestraße 5", "deliveryPostcode": "12345", "deliveryCity": "Musterstadt", "deliveryCountry": "DE" """));
        Assert.Equal("Lager Süd GmbH", mapped.Delivery!.PartyName);
        Assert.Equal("Werk 1", mapped.Delivery.Address!.Line1);
        Assert.Equal("Industriestraße 5", mapped.Delivery.Address.Line2);
        Assert.Equal("12345", mapped.Delivery.Address.PostCode);
        Assert.Equal("DE", mapped.Delivery.Address.CountryCode);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.Contains("<ram:ShipToTradeParty>", xml);
        Assert.Contains("<ram:CountryID>DE</ram:CountryID>", xml);
    }

    [Fact]
    public void DeliverToCountryFallsBackToTheBuyerCountryAndIsAbsentWithoutAnyField()
    {
        var withName = InvoiceMapper.Map(Invoice(""", "deliveryName": "Lager Nord" """));
        Assert.Equal("DE", withName.Delivery!.Address!.CountryCode);
        var without = InvoiceMapper.Map(Invoice());
        Assert.Null(without.Delivery!.Address);
        Assert.Null(without.Delivery.PartyName);
    }

    [Fact]
    public void CashDiscountPercentIsDerivedFromTheAmountWhenMissing()
    {
        // 2 x 150 = 300 net, 357 gross; 10.71 is 3 % of the gross total.
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice(""", "cashDiscountDate": "2026-10-01", "cashDiscountAmount": "10.71" """), warnings.Add);
        Assert.Contains("3 % Skonto (10.71 EUR)", mapped.PaymentTerms);
        var discount = Assert.Single(mapped.CashDiscounts);
        Assert.Equal(3m, discount.Percent);
        Assert.Equal(9, discount.Days);
        Assert.DoesNotContain(warnings, w => w.Contains("Skonto") || w.Contains("cash discount"));
    }

    [Fact]
    public void CashDiscountPercentFromTheErpWins()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "cashDiscountDate": "2026-10-01", "cashDiscountAmount": "10.71", "cashDiscountPercent": "3.00", "cashDiscountDays": "25" """));
        Assert.Contains("3 % Skonto", mapped.PaymentTerms);
        Assert.Equal(25, Assert.Single(mapped.CashDiscounts).Days);
    }

    [Fact]
    public void NegativeCashDiscountAmountOnACreditNoteKeepsTheSkonto()
    {
        // AX 2012 credit note: 8041.02 net, 1527.79 VAT, 9568.81 gross, all negative; Skonto -287.06 is 3 % of the gross.
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice("""
            , "invoiceTypeCode": "381", "issueDate": "2025-02-18", "dueDate": "2025-03-20",
              "paymentTermsText": "14 Tage 3%  / 30 Tage netto", "cashDiscountDate": "2025-03-04", "cashDiscountAmount": "-287.06"
            """, """
            [ { "description": "A", "quantity": "-157.00", "unit": "kg", "unitPrice": "22.79", "lineChargeAmount": "157.00", "lineNetAmount": "-3735.03" },
              { "description": "B", "quantity": "-90.00", "unit": "kg", "unitPrice": "22.79", "lineChargeAmount": "90.00", "lineNetAmount": "-2141.10" },
              { "description": "C", "quantity": "-91.00", "unit": "kg", "unitPrice": "22.79", "lineChargeAmount": "91.00", "lineNetAmount": "-2164.89" } ]
            """), warnings.Add);
        Assert.Equal(9568.81m, mapped.CalculateTotals().TaxInclusiveAmount);
        var discount = Assert.Single(mapped.CashDiscounts);
        Assert.Equal(3m, discount.Percent);
        Assert.Equal(14, discount.Days);
        Assert.Contains("Bei Zahlung bis 04.03.2025 3 % Skonto (287.06 EUR)", mapped.PaymentTerms);
        Assert.DoesNotContain(warnings, w => w.Contains("cash discount"));
    }

    [Fact]
    public void NegativeCashDiscountPercentIsUsedAsItsAbsoluteValue()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "invoiceTypeCode": "381", "cashDiscountDate": "2026-10-01", "cashDiscountPercent": "-2" """));
        Assert.Equal(2m, Assert.Single(mapped.CashDiscounts).Percent);
        Assert.Contains("2 % Skonto", mapped.PaymentTerms);
    }

    // ── Category O (not subject to VAT): BR-O-02/03/04, BR-56, BR-CO-26 ──

    private const string NotSubjectLines = """
        [ { "description": "Service", "quantity": "1", "unitPrice": "9580.25", "vatCategory": "O", "vatRate": "0" },
          { "description": "Fee", "quantity": "1", "unitPrice": "670.62", "vatCategory": "O", "vatRate": "0" } ]
        """;

    [Fact]
    public void CategoryOLeavesOutEveryVatIdentifierAndUsesTheVatIdAsSellerIdWithoutRegisterNumber()
    {
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice("""
            , "vatRate": "0", "vatNote": "not taxable - § 3a UStG", "recipientCountry": "MY", "recipientVatId": "MY123456",
              "senderTaxId": "122/5730/0123", "taxRepresentativeName": "Rep GmbH", "taxRepresentativeVatId": "DE123456788", "taxRepresentativeCountry": "DE"
            """, NotSubjectLines), warnings.Add);
        Assert.Null(mapped.Seller.VatIdentifier);
        Assert.Null(mapped.Buyer.VatIdentifier);
        Assert.Null(mapped.SellerTaxRepresentative);
        Assert.Equal("122/5730/0123", mapped.Seller.TaxRegistrationIdentifier);
        var id = Assert.Single(mapped.Seller.Identifiers);
        Assert.Equal("DE123456788", id.Value);
        Assert.Null(id.Scheme);
        Assert.Contains(warnings, w => w.Contains("senderLegalRegistrationId"));
        Assert.Contains(warnings, w => w.Contains("tax representative"));
        var issues = Balsoft.Hive.EInvoice.Validation.InvoiceValidator.Validate(mapped, InvoiceProfile.EN16931).Issues;
        Assert.DoesNotContain(issues, i => i.RuleId is "BR-O-02" or "BR-CO-26" or "BR-56");
    }

    [Fact]
    public void CategoryOWithARegisterNumberIdentifiesTheSellerByIt()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "vatRate": "0", "senderLegalRegistrationId": "HRB 12345" """, NotSubjectLines));
        Assert.Null(mapped.Seller.VatIdentifier);
        Assert.Equal("HRB 12345", mapped.Seller.LegalRegistrationIdentifier?.Value);
        Assert.Empty(mapped.Seller.Identifiers);
    }

    [Fact]
    public void CategoryOWithASellerIdAddsNoVatIdAsIdentifier()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "vatRate": "0", "senderId": "99001" """, NotSubjectLines));
        Assert.Null(mapped.Seller.VatIdentifier);
        Assert.Equal("99001", Assert.Single(mapped.Seller.Identifiers).Value);
    }

    [Fact]
    public void CategoryOOnAHeaderChargeAlsoLeavesOutTheVatIdentifiers()
    {
        var mapped = InvoiceMapper.Map(Invoice("""
            , "vatRate": "0", "chargeTotalAmount": "20.00", "documentChargeVatCategory": "O"
            """, """[ { "description": "A", "quantity": "1", "unitPrice": "100", "vatCategory": "O" } ]"""));
        Assert.Null(mapped.Seller.VatIdentifier);
    }

    [Fact]
    public void StandardRateKeepsTheVatIdentifiers()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "recipientVatId": "DE123456788" """));
        Assert.Equal("DE123456788", mapped.Seller.VatIdentifier);
        Assert.Equal("DE123456788", mapped.Buyer.VatIdentifier);
        Assert.Empty(mapped.Seller.Identifiers);
    }

    // ── 1.3.4: header charge total (BT-99) and sellerItemId ──

    // What the minimal fixture lacks for a clean XRechnung pre-flight (BR-DE-3/4/6/7/8/9/15, PEPPOL R010/R020).
    private const string XRechnungComplete = """
        , "buyerReference": "04011000-12345-03", "senderStreet": "Weg 1", "senderPostcode": "10115", "senderCity": "Berlin",
        "senderEmail": "rechnung@example.com", "senderPhone": "+49 30 000000", "recipientPostcode": "20095", "recipientCity": "Hamburg",
        "recipientEmail": "ap@example.com"
        """;

    [Fact]
    public void HeaderChargeTotalBecomesADocumentLevelChargeWithTheHeaderVat()
    {
        // 300.00 net at 19 % plus 25.50 freight and small-quantity surcharges on the header.
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice(XRechnungComplete + """, "chargeTotalAmount": "25.50" """), warnings.Add);

        var charge = Assert.Single(mapped.AllowancesAndCharges);
        Assert.True(charge.IsCharge);
        Assert.Equal(25.5m, charge.Amount);
        Assert.Equal("Zuschläge", charge.Reason);
        Assert.Equal(VatCategory.StandardRate, charge.VatCategory);
        Assert.Equal(19m, charge.VatRate);
        var totals = mapped.CalculateTotals();
        Assert.Equal(300m, totals.LineNetTotal);
        Assert.Equal(25.5m, totals.ChargeTotal);
        Assert.Equal(325.5m, totals.TaxExclusiveAmount);
        Assert.Equal(61.85m, totals.VatTotal);
        Assert.Equal(387.35m, totals.TaxInclusiveAmount);
        Assert.Equal(325.5m, Assert.Single(totals.VatBreakdown).TaxableAmount);

        Assert.True(EInvoiceGenerator.Preflight(mapped, InvoiceProfile.XRechnung, warnings.Add).IsValid, string.Join("\n", warnings));
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.Contains("<ram:ChargeTotalAmount>25.50</ram:ChargeTotalAmount>", xml);
        Assert.Contains("<ram:TaxBasisTotalAmount>325.50</ram:TaxBasisTotalAmount>", xml);
        Assert.Contains("<ram:GrandTotalAmount>387.35</ram:GrandTotalAmount>", xml);
        int settlement = xml.IndexOf("<ram:ApplicableHeaderTradeSettlement>", StringComparison.Ordinal);
        int headerCharge = xml.IndexOf("<ram:SpecifiedTradeAllowanceCharge>", settlement, StringComparison.Ordinal);
        Assert.True(headerCharge > settlement, "no header SpecifiedTradeAllowanceCharge");
        string block = xml.Substring(headerCharge, xml.IndexOf("</ram:SpecifiedTradeAllowanceCharge>", headerCharge, StringComparison.Ordinal) - headerCharge);
        Assert.Contains("<udt:Indicator>true</udt:Indicator>", block);
        Assert.Contains("<ram:ActualAmount>25.50</ram:ActualAmount>", block);
        Assert.Contains("<ram:Reason>Zuschläge</ram:Reason>", block);
        Assert.Contains("<ram:CategoryCode>S</ram:CategoryCode>", block);
        Assert.Contains("<ram:RateApplicablePercent>19", block);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "chargeTotalAmount": "" """)]
    [InlineData(""", "chargeTotalAmount": "0" """)]
    [InlineData(""", "chargeTotalAmount": "0.00" """)]
    public void MissingOrZeroHeaderChargeAddsNothing(string extraJson)
    {
        var mapped = InvoiceMapper.Map(Invoice(extraJson));
        Assert.Empty(mapped.AllowancesAndCharges);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.DoesNotContain("ChargeTotalAmount", xml);
        Assert.DoesNotContain("<ram:SpecifiedTradeAllowanceCharge>", xml);
    }

    [Fact]
    public void HeaderChargeOnACreditNoteIsPositive()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "invoiceTypeCode": "381", "chargeTotalAmount": "-10" """, """
            [ { "description": "A", "quantity": "-1", "unitPrice": "100" } ]
            """));
        var charge = Assert.Single(mapped.AllowancesAndCharges);
        Assert.True(charge.IsCharge);
        Assert.Equal(10m, charge.Amount);
        Assert.Equal(110m, mapped.CalculateTotals().TaxExclusiveAmount);
    }

    [Fact]
    public void NegativeHeaderChargeOnAPlainInvoiceIsAnAllowance()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "chargeTotalAmount": "-10" """));
        var allowance = Assert.Single(mapped.AllowancesAndCharges);
        Assert.False(allowance.IsCharge);
        Assert.Equal(10m, allowance.Amount);
        Assert.Equal("Rabatt", allowance.Reason);
        var totals = mapped.CalculateTotals();
        Assert.Equal(10m, totals.AllowanceTotal);
        Assert.Equal(290m, totals.TaxExclusiveAmount);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.Contains("<ram:AllowanceTotalAmount>10.00</ram:AllowanceTotalAmount>", xml);
        Assert.DoesNotContain("ChargeTotalAmount", xml);
    }

    [Fact]
    public void HeaderChargeFollowsTheHeaderVatCategoryNotTheLines()
    {
        // Header: category E at 0 %; the lines carry their own 19 %. The charge sits in E with a reason (BR-E-10).
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice(XRechnungComplete + """, "vatRate": "0", "vatCategory": "E", "vatNote": "Steuerfrei nach § 4 UStG", "chargeTotalAmount": "12", "chargeReason": "Fracht" """, """
            [ { "description": "A", "quantity": "1", "unitPrice": "100", "vatRate": "19" } ]
            """), warnings.Add);
        var charge = Assert.Single(mapped.AllowancesAndCharges);
        Assert.Equal(VatCategory.Exempt, charge.VatCategory);
        Assert.Equal(0m, charge.VatRate);
        Assert.Equal("Fracht", charge.Reason);
        Assert.Equal(VatCategory.StandardRate, mapped.Lines[0].VatCategory);
        var totals = mapped.CalculateTotals();
        Assert.Equal(19m, totals.VatTotal);
        Assert.Equal(2, totals.VatBreakdown.Count);
        var exempt = totals.VatBreakdown.Single(b => b.Category == VatCategory.Exempt);
        Assert.Equal(12m, exempt.TaxableAmount);
        Assert.Equal("Steuerfrei nach § 4 UStG", exempt.ExemptionReason);
        Assert.True(EInvoiceGenerator.Preflight(mapped, InvoiceProfile.XRechnung, warnings.Add).IsValid, string.Join("\n", warnings));
    }

    [Fact]
    public void UnparsableHeaderChargeWarnsAndIsIgnored()
    {
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice(""", "chargeTotalAmount": "abc" """), warnings.Add);
        Assert.Empty(mapped.AllowancesAndCharges);
        Assert.Contains(warnings, w => w.Contains("header charge total") && w.Contains("abc"));
        Assert.Equal(300m, mapped.CalculateTotals().TaxExclusiveAmount);
    }

    [Theory]
    [InlineData("sellerItemId")]
    [InlineData("itemId")]
    public void SellerItemIdLandsInSellerAssignedId(string key)
    {
        var mapped = InvoiceMapper.Map(Invoice("", $$"""
            [ { "description": "A", "quantity": "1", "unitPrice": "10", "{{key}}": "4711" } ]
            """));
        Assert.Equal("4711", mapped.Lines[0].Item.SellersIdentifier);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        int product = xml.IndexOf("<ram:SpecifiedTradeProduct>", StringComparison.Ordinal);
        int id = xml.IndexOf("<ram:SellerAssignedID>4711</ram:SellerAssignedID>", StringComparison.Ordinal);
        Assert.True(product >= 0 && id > product && id < xml.IndexOf("</ram:SpecifiedTradeProduct>", product, StringComparison.Ordinal));
    }

    [Fact]
    public void CashDiscountAmountDerivesItsPercentFromTheGrossIncludingTheHeaderCharge()
    {
        // 300.00 + 20.00 charge = 320.00 net, 380.80 gross; a 7.616 Skonto amount is 2 %.
        var mapped = InvoiceMapper.Map(Invoice(""", "chargeTotalAmount": "20", "cashDiscounts": [ { "date": "2026-10-06", "amount": "7.616" } ] """));
        var discount = Assert.Single(mapped.CashDiscounts);
        Assert.Equal(2m, discount.Percent);
    }

    // ── 1.4.0: construction invoices, seller contact, item description, Leitweg-ID ──

    [Theory]
    [InlineData("875")]
    [InlineData("876")]
    [InlineData("877")]
    public void ConstructionInvoiceKeepsADeductionLineNegative(string code)
    {
        var warnings = new List<string>();
        var mapped = InvoiceMapper.Map(Invoice($""", "invoiceTypeCode": "{code}" """, """
            [ { "description": "Abschlag", "quantity": "1", "unitPrice": "1000" },
              { "description": "abzüglich 1. Abschlag", "quantity": "1", "unitPrice": "-200" } ]
            """), warnings.Add);
        Assert.Equal(code, mapped.TypeCode.ToCode());
        Assert.Equal(800m, mapped.CalculateTotals().LineNetTotal);
        Assert.Equal(-1m, mapped.Lines.Single(l => l.Item.Name.StartsWith("abzüglich")).Quantity);
        Assert.DoesNotContain(warnings, w => w.Contains("not a supported"));
    }

    [Fact]
    public void SellerContactNameComesFromBt41AndFallsBackToTheSellerName()
    {
        var withContact = InvoiceMapper.Map(Invoice(""", "BT-41": "Erika Muster" """));
        Assert.Equal("Erika Muster", withContact.Seller.Contact!.Name);
        Assert.Equal("Muster Lieferant", withContact.Seller.Name);
        Assert.Equal("Muster Lieferant", InvoiceMapper.Map(Invoice()).Seller.Contact!.Name);
    }

    [Fact]
    public void ItemDescriptionComesFromBt154()
    {
        var mapped = InvoiceMapper.Map(Invoice("", """
            [ { "description": "Modulgebäude", "BT-154": "9 Gebäude\nje 40 Module", "quantity": "1", "unitPrice": "100" } ]
            """));
        var line = mapped.Lines.Single();
        Assert.Equal("Modulgebäude", line.Item.Name);
        Assert.Equal("9 Gebäude\nje 40 Module", line.Item.Description);
    }

    [Theory]
    [InlineData("991-80032-33", "0204")]
    [InlineData("04011000-1234512345-06", "0204")]
    [InlineData("rechnung@example.org", "EM")]
    [InlineData("12345", "EM")]
    public void BuyerElectronicAddressSchemeFollowsTheValue(string value, string scheme)
    {
        var fromKey = InvoiceMapper.Map(Invoice($""", "recipientEmail": "mail@example.org", "BT-49": "{value}" """));
        Assert.Equal(value, fromKey.Buyer.ElectronicAddress!.Value);
        Assert.Equal(scheme, fromKey.Buyer.ElectronicAddress.Scheme);

        var mapped = InvoiceMapper.Map(Invoice($""", "recipientEmail": "{value}" """));
        Assert.Equal(value, mapped.Buyer.ElectronicAddress!.Value);
        Assert.Equal(scheme, mapped.Buyer.ElectronicAddress.Scheme);
    }

    // BT-113: a final construction invoice deducts the payments on the earlier partial invoices from the amount due only.
    [Theory]
    [InlineData("prepaidAmount", "100.00")]
    [InlineData("BT-113", "100.00")]
    [InlineData("anzahlungen", "100")]
    public void PaidAmountLowersOnlyTheAmountDue(string key, string value)
    {
        var mapped = InvoiceMapper.Map(Invoice($""", "invoiceTypeCode": "877", "{key}": "{value}" """));
        var totals = mapped.CalculateTotals();
        Assert.Equal(100m, mapped.PrepaidAmount);
        Assert.Equal(357m, totals.TaxInclusiveAmount);
        Assert.Equal(257m, totals.AmountDue);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung));
        Assert.Contains("<ram:TotalPrepaidAmount>100.00</ram:TotalPrepaidAmount>", xml);
        Assert.Contains("<ram:DuePayableAmount>257.00</ram:DuePayableAmount>", xml);
    }

    [Fact]
    public void WithoutPaidAmountTheAmountDueIsTheGross()
    {
        var mapped = InvoiceMapper.Map(Invoice(""", "invoiceTypeCode": "877" """));
        Assert.Null(mapped.PrepaidAmount);
        Assert.Equal(357m, mapped.CalculateTotals().AmountDue);
        Assert.DoesNotContain("TotalPrepaidAmount", System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(mapped, InvoiceProfile.XRechnung)));
    }

    private static AxDocument Invoice(string extraJson = "", string lines = """
        [ { "description": "A", "quantity": "2", "unit": "piece", "unitPrice": "150.00" } ]
        """) => AxDocument.Parse($$"""
        {
          "documentType": "SalesInvoice", "documentNumber": "2026000001", "eInvoiceType": "XRechnung",
          "issueDate": "2026-09-22", "dueDate": "2026-10-22", "currency": "EUR", "vatRate": "19",
          "senderName": "Muster Lieferant", "senderCountry": "DE", "senderVatId": "DE123456788",
          "recipientName": "Balsoft", "recipientCountry": "DE", "bankIban": "DE89370400440532013000",
          "lineItems": {{lines}}{{extraJson}}
        }
        """);

    [Fact]
    public void AktivbankIdentifiersLandInTheRightElements()
    {
        var doc = Invoice(""", "zrKennzeichen": "42", "senderId": "99001", "senderGln": "4000001000005", "recipientId": "99002", "recipientGln": "11111111111" """);
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(doc, warnings.Add);

        Assert.Equal("0042", inv.ContractReference);
        Assert.Equal("99001", inv.Seller.Identifiers[0].Value);
        Assert.Null(inv.Seller.Identifiers[0].Scheme);
        Assert.Equal("4000001000005", inv.Seller.Identifiers[1].Value);
        Assert.Equal(IdentifierScheme.Gln, inv.Seller.Identifiers[1].Scheme);
        Assert.Equal("99002", Assert.Single(inv.Buyer.Identifiers).Value);
        Assert.Contains(warnings, w => w.Contains("recipientGln"));   // 11 digits is not a GLN
    }

    [Fact]
    public void NegativeTotalWithoutTypeCodeBecomesCreditNoteWithPositiveAmounts()
    {
        var doc = Invoice(lines: """[ { "description": "Return", "quantity": "-1", "unit": "piece", "unitPrice": "150.00" } ]""");
        var inv = InvoiceMapper.Map(doc);

        Assert.Equal(InvoiceTypeCode.CreditNote, inv.TypeCode);
        Assert.Equal(1m, inv.Lines.Single().Quantity);
        Assert.Equal(178.50m, inv.CalculateTotals().TaxInclusiveAmount);
    }

    [Theory]
    [InlineData("380", InvoiceTypeCode.CommercialInvoice)]
    [InlineData("381", InvoiceTypeCode.CreditNote)]
    [InlineData("84", InvoiceTypeCode.DebitNoteFinancialAdjustments)]
    [InlineData("875", InvoiceTypeCode.PartialConstructionInvoice)]
    [InlineData("876", InvoiceTypeCode.PartialFinalConstructionInvoice)]
    [InlineData("877", InvoiceTypeCode.FinalConstructionInvoice)]
    public void TypeCodeIsMapped(string code, InvoiceTypeCode expected)
        => Assert.Equal(expected, InvoiceMapper.Map(Invoice($""", "invoiceTypeCode": "{code}" """)).TypeCode);

    [Fact]
    public void MixedVatRatesProduceOneBreakdownPerRate()
    {
        var doc = Invoice(lines: """
            [ { "description": "19", "quantity": "1", "unit": "piece", "unitPrice": "100.00", "vatRate": "19" },
              { "description": "7",  "quantity": "2", "unit": "piece", "unitPrice": "10.00",  "vatRate": "7" } ]
            """);
        var totals = InvoiceMapper.Map(doc).CalculateTotals();
        var taxes = totals.VatBreakdown.OrderByDescending(t => t.Rate).ToList();

        Assert.Equal(2, taxes.Count);
        Assert.Equal((100m, 19m), (taxes[0].TaxableAmount, taxes[0].Rate!.Value));
        Assert.Equal((20m, 7m), (taxes[1].TaxableAmount, taxes[1].Rate!.Value));
        Assert.Equal(140.40m, totals.TaxInclusiveAmount);
    }

    [Fact]
    public void CashDiscountBecomesASkontoTermWithDaysFromIssueDate()
    {
        var doc = Invoice(""", "cashDiscountDate": "2026-10-02", "cashDiscountPercent": "2", "cashDiscountAmount": "7.14" """);
        var inv = InvoiceMapper.Map(doc);

        var skonto = Assert.Single(inv.CashDiscounts);
        Assert.Equal(10, skonto.Days);
        Assert.Equal(2m, skonto.Percent);
        Assert.Equal(new DateTime(2026, 10, 22), inv.DueDate);
        Assert.Equal("Zahlbar ohne Abzug bis 22.10.2026\nBei Zahlung bis 02.10.2026 2 % Skonto (7.14 EUR)", inv.PaymentTerms);
    }

    [Fact]
    public void PlainInvoiceHasNoSettlementIdentifiers()
    {
        var inv = InvoiceMapper.Map(Invoice());
        Assert.Null(inv.ContractReference);
        Assert.Empty(inv.Seller.Identifiers);
        Assert.Equal(InvoiceTypeCode.CommercialInvoice, inv.TypeCode);
        Assert.Equal(357.00m, inv.CalculateTotals().TaxInclusiveAmount);
    }

    [Fact]
    public void ExemptCategoriesGetTheExportsVatNoteAsReason()
    {
        var inv = InvoiceMapper.Map(Invoice(""", "vatRate": "0", "vatNote": "Steuerfreie innergemeinschaftliche Lieferung" """));
        var exemption = Assert.Single(inv.VatExemptions);
        Assert.Equal(VatCategory.Exempt, exemption.Category);
        Assert.Equal("Steuerfreie innergemeinschaftliche Lieferung", exemption.Reason);
    }

    // Customer case 2026-10-07: AX maps CustomerRef to the JSON key "purchase order reference"; the
    // customer wants it in BT-13 (CII BuyerOrderReferencedDocument/IssuerAssignedID).
    [Theory]
    [InlineData("purchase order reference")]
    [InlineData("PurchaseOrderReference")]
    [InlineData("purchaseOrderReference")]
    [InlineData("BT-13")]
    public void ExtraJsonKeysReachTheirBusinessTermsInTheXml(string poKey)
    {
        var doc = Invoice($$"""
            , "reference": "2026004721", "{{poKey}}": "45001234", "buyerReference": "LW-4711",
              "orderReference": "2026120033", "bankSwift": "COBADEFFXXX",
              "bankAccountHolder": "Muster Lieferant GmbH", "bankName": "Musterbank"
            """, """
            [ { "description": "A", "quantity": "1", "unitPrice": "1.53", "itemId": "W-100", "gtin": "4006209000001" } ]
            """);
        var info = new List<string>();
        var inv = InvoiceMapper.Map(doc, null, info.Add);

        Assert.Equal("45001234", inv.PurchaseOrderReference);
        Assert.Equal("LW-4711", inv.BuyerReference);
        Assert.Equal("2026120033", inv.SalesOrderReference);
        Assert.Equal("COBADEFFXXX", inv.PaymentInstructions!.CreditTransfers[0].ServiceProviderIdentifier);
        Assert.Equal("W-100", inv.Lines[0].Item.SellersIdentifier);

        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:BuyerOrderReferencedDocument>\s*<ram:IssuerAssignedID>45001234</ram:IssuerAssignedID>", xml);
        Assert.Contains("<ram:BuyerReference>LW-4711</ram:BuyerReference>", xml);
        Assert.Matches(@"<ram:SellerOrderReferencedDocument>\s*<ram:IssuerAssignedID>2026120033</ram:IssuerAssignedID>", xml);
        Assert.Contains("COBADEFFXXX", xml);
        Assert.Contains(info, m => m.Contains("BT-13") && m.Contains(poKey));
        Assert.Contains(info, m => m.Contains("not written") && m.Contains("bankName"));
    }

    [Fact]
    public void WithoutDedicatedKeysTheGenericReferenceStillFillsBt10AndBt13()
    {
        var inv = InvoiceMapper.Map(Invoice(""", "reference": "R-1" """));
        Assert.Equal("R-1", inv.BuyerReference);
        Assert.Equal("R-1", inv.PurchaseOrderReference);
        Assert.Null(inv.SalesOrderReference);
    }

    // AX 2012 export (2026-10-12): "reference" carries the invoice number and the customer's
    // purchase order comes as "purchOrderReference"; BT-13 must be the purchase order.
    [Fact]
    public void Ax2012PurchOrderReferenceIsThePurchaseOrderNotTheInvoiceNumber()
    {
        var inv = InvoiceMapper.Map(Invoice("""
            , "invoiceNumber": "RE-2026-0815", "reference": "RE-2026-0815", "purchOrderReference": "4500123456",
              "buyerReference": "4500123456", "orderReference": "SO-2026-0042"
            """));
        Assert.Equal("4500123456", inv.PurchaseOrderReference);
        Assert.Equal("4500123456", inv.BuyerReference);
        Assert.Equal("SO-2026-0042", inv.SalesOrderReference);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:BuyerOrderReferencedDocument>\s*<ram:IssuerAssignedID>4500123456</ram:IssuerAssignedID>", xml);
        Assert.DoesNotMatch(@"<ram:BuyerOrderReferencedDocument>\s*<ram:IssuerAssignedID>RE-2026-0815<", xml);
    }

    // AX 2012 export (2026-10-20): next to "purchOrderReference" a customer field mapping sent
    // "purchaseOrderReference", and AX writes the keys alphabetically, so the mapping won BT-13.
    // purchOrderReference wins whatever the key order; BT-10 still comes from buyerReference.
    [Theory]
    [InlineData("\"purchaseOrderReference\": \"CUST-REF-1\", \"purchOrderReference\": \"PO-4711\"")]
    [InlineData("\"purchOrderReference\": \"PO-4711\", \"purchaseOrderReference\": \"CUST-REF-1\"")]
    public void PurchOrderReferenceWinsBt13OverPurchaseOrderReference(string poKeys)
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(Invoice($$"""
            , "invoiceNumber": "RE-2026-0815", "reference": "RE-2026-0815", "buyerReference": "CUST-REF-1", {{poKeys}}
            """), null, info.Add);
        Assert.Equal("PO-4711", inv.PurchaseOrderReference);
        Assert.Equal("CUST-REF-1", inv.BuyerReference);
        Assert.Contains(info, m => m.Contains("BT-13") && m.Contains("'purchOrderReference'"));
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:BuyerOrderReferencedDocument>\s*<ram:IssuerAssignedID>PO-4711</ram:IssuerAssignedID>", xml);
    }

    [Fact]
    public void EmptyPurchOrderReferenceLeavesBt13ToPurchaseOrderReference()
    {
        var inv = InvoiceMapper.Map(Invoice("""
            , "purchOrderReference": " ", "customerRequisition": "REQ-9", "purchaseOrderReference": "CUST-REF-1"
            """));
        Assert.Equal("CUST-REF-1", inv.PurchaseOrderReference);
    }

    [Fact]
    public void GenericReferenceEqualToTheInvoiceNumberDoesNotBecomeBt13()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(Invoice(""", "invoiceNumber": "RE-77", "reference": "re-77" """), null, info.Add);
        Assert.Null(inv.PurchaseOrderReference);
        Assert.Equal("re-77", inv.BuyerReference);
        Assert.Contains(info, m => m.Contains("BT-13") && m.Contains("invoice number"));
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.DoesNotContain("<ram:BuyerOrderReferencedDocument>", xml);
    }

    // Validators warn when the register court, number, seat and managing directors are missing from
    // the XML (customer, 2026-10-20). The export's legalNotice becomes a BT-22 note with BT-21 REG,
    // next to the general notes, which keep no subject code.
    [Fact]
    public void LegalNoticeBecomesARegNoteNextToTheGeneralNotes()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(Invoice("""
            , "notes": "Es gelten unsere AGB.\n",
              "legalNotice": "Muster Lieferant GmbH mit Sitz in Musterstadt.\nAmtsgericht Musterstadt - HRB 12345\nGeschäftsführer: Max Muster\n"
            """), null, info.Add);

        Assert.Equal(2, inv.Notes.Count);
        Assert.Equal(("Es gelten unsere AGB.", null), (inv.Notes[0].Text, inv.Notes[0].SubjectCode));
        Assert.Equal("REG", inv.Notes[1].SubjectCode);
        Assert.Equal("Muster Lieferant GmbH mit Sitz in Musterstadt.\nAmtsgericht Musterstadt - HRB 12345\nGeschäftsführer: Max Muster", inv.Notes[1].Text);
        Assert.DoesNotContain(info, m => m.Contains("not written") && m.Contains("legalNotice"));

        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:IncludedNote>\s*<ram:Content>Muster Lieferant GmbH[^<]*HRB 12345[^<]*</ram:Content>\s*<ram:SubjectCode>REG</ram:SubjectCode>\s*</ram:IncludedNote>", xml);
        Assert.Matches(@"<ram:IncludedNote>\s*<ram:Content>Es gelten unsere AGB.</ram:Content>\s*</ram:IncludedNote>", xml);
    }

    [Fact]
    public void EmptyLegalNoticeAddsNoNote()
    {
        var inv = InvoiceMapper.Map(Invoice(""", "legalNotice": "  " """));
        Assert.Empty(inv.Notes);
    }

    [Fact]
    public void ProjectNameIsWrittenNextToTheProjectReference()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(Invoice(""", "projectReference": "001-PRJ-0815", "projectName": "Reparaturen Kleinaufträge" """), null, info.Add);
        Assert.Equal("Reparaturen Kleinaufträge", inv.ProjectName);
        Assert.Contains(info, m => m.Contains("Project name") && m.Contains("'projectName'"));
        Assert.DoesNotContain(info, m => m.StartsWith("JSON fields not written", StringComparison.Ordinal) && m.Contains("projectName"));
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:SpecifiedProcuringProject>\s*<ram:ID>001-PRJ-0815</ram:ID>\s*<ram:Name>Reparaturen Kleinaufträge</ram:Name>", xml);
    }

    [Theory]
    [InlineData("projektname")]
    [InlineData("Projektbezeichnung")]
    [InlineData("project name")]
    public void ProjectNameIsRecognisedUnderItsUsualSpellings(string key)
    {
        var inv = InvoiceMapper.Map(Invoice($$""", "projectReference": "PRJ-1", "{{key}}": "Werk Süd" """));
        Assert.Equal("Werk Süd", inv.ProjectName);
    }

    [Fact]
    public void WithoutAProjectNameTheXmlKeepsTheRequiredPlaceholder()
    {
        var inv = InvoiceMapper.Map(Invoice(""", "projectReference": "PRJ-1", "projectName": " " """));
        Assert.Null(inv.ProjectName);
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Matches(@"<ram:ID>PRJ-1</ram:ID>\s*<ram:Name>Project reference</ram:Name>", xml);
    }

    [Fact]
    public void ProjectNameWithoutAProjectReferenceIsLeftOutAndLogged()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(Invoice(""", "projectName": "Werk Süd" """), null, info.Add);
        Assert.Contains(info, m => m.Contains("project name left out"));
        string xml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.DoesNotContain("SpecifiedProcuringProject", xml);
        Assert.DoesNotContain("Werk Süd", xml);
    }

    [Fact]
    public void EmptyExtraValuesAreNotWritten()
    {
        var inv = InvoiceMapper.Map(Invoice(""", "reference": "R-1", "purchase order reference": "  ", "projectReference": "" """));
        Assert.Equal("R-1", inv.PurchaseOrderReference);
        Assert.Null(inv.ProjectReference);
    }

    private static readonly System.Xml.Linq.XNamespace Ram = "urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100";
    private static readonly System.Xml.Linq.XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly System.Xml.Linq.XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    private static List<System.Xml.Linq.XElement> CiiPaymentMeans(Invoice inv)
        => System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung)))
            .Descendants(Ram + "SpecifiedTradeSettlementPaymentMeans").ToList();

    private static System.Xml.Linq.XDocument Ubl(Invoice inv)
        => System.Xml.Linq.XDocument.Parse(Balsoft.Hive.EInvoice.Ubl.UblWriter.WriteToString(inv, InvoiceProfile.XRechnung, new Balsoft.Hive.EInvoice.Cii.WriterOptions { ValidateBeforeWriting = false }));

    [Fact]
    public void BankAccountsMissingKeepsTheFlatAccount()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat()), null, info.Add);
        var account = Assert.Single(inv.PaymentInstructions!.CreditTransfers);
        Assert.Equal((BankAccountSamples.Ibans[0], "MUSTDEFFXXX", "Muster Lieferant GmbH"), (account.AccountIdentifier, account.ServiceProviderIdentifier, account.AccountName));
        Assert.Equal(PaymentMeansCode.SepaCreditTransfer, inv.PaymentInstructions.MeansCode);
        Assert.Equal("RE-2026-0101", inv.PaymentInstructions.RemittanceInformation);
        Assert.Single(CiiPaymentMeans(inv));
        Assert.Contains("e-invoice BG-17: 1 account from 'bankIban' (…3000)", info);
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("null", false)]
    [InlineData("\"DE89370400440532013000\"", true)]
    [InlineData("{ \"bankIban\": \"DE89370400440532013000\" }", true)]
    [InlineData("42", true)]
    public void BankAccountsEmptyOrNotAListFallBackToTheFlatKeys(string list, bool warned)
    {
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat(1) + ", \"bankAccounts\": " + list), warnings.Add);
        Assert.Equal(BankAccountSamples.Ibans[1], Assert.Single(inv.PaymentInstructions!.CreditTransfers).AccountIdentifier);
        Assert.Equal(warned, warnings.Contains("'bankAccounts' is not a list of bank accounts; ignored."));
        Assert.Equal(warned ? 1 : 0, warnings.Count);
    }

    [Fact]
    public void BankAccountsWithOneEntryEqualToTheFlatKeysGiveTheSameXml()
    {
        var flat = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat()));
        var listed = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat() + ", " + BankAccountSamples.List(1)));
        Assert.Equal(EInvoiceGenerator.BuildCiiXml(flat, InvoiceProfile.XRechnung), EInvoiceGenerator.BuildCiiXml(listed, InvoiceProfile.XRechnung));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void BankAccountsWriteOnePaymentMeansPerEntryInJsonOrder(int count)
    {
        var info = new List<string>();
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Export(count)), warnings.Add, info.Add);
        Assert.Empty(warnings);
        Assert.Equal(BankAccountSamples.Ibans.Take(count), inv.PaymentInstructions!.CreditTransfers.Select(a => a.AccountIdentifier));
        Assert.Equal(BankAccountSamples.Bics.Take(count), inv.PaymentInstructions.CreditTransfers.Select(a => a.ServiceProviderIdentifier));
        Assert.Contains($"e-invoice BG-17: {count} accounts from 'bankAccounts' ({string.Join(", ", BankAccountSamples.Ibans.Take(count).Select(i => "…" + i[^4..]))})", info);
        Assert.Contains(info, m => m.StartsWith("JSON fields not written", StringComparison.Ordinal) && m.Contains("bankAccounts.bankName"));

        var cii = CiiPaymentMeans(inv);
        Assert.Equal(count, cii.Count);
        Assert.All(cii, m => Assert.Equal("58", m.Element(Ram + "TypeCode")!.Value));
        Assert.Equal(BankAccountSamples.Ibans.Take(count), cii.Select(m => m.Element(Ram + "PayeePartyCreditorFinancialAccount")!.Element(Ram + "IBANID")!.Value));
        var ciiXml = System.Text.Encoding.UTF8.GetString(EInvoiceGenerator.BuildCiiXml(inv, InvoiceProfile.XRechnung));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ciiXml, "<ram:PaymentReference>"));

        var ubl = Ubl(inv).Root!.Elements(Cac + "PaymentMeans").ToList();
        Assert.Equal(count, ubl.Count);
        Assert.All(ubl, m => Assert.Equal("58", m.Element(Cbc + "PaymentMeansCode")!.Value));
        Assert.All(ubl, m => Assert.Equal("RE-2026-0101", m.Element(Cbc + "PaymentID")!.Value));
        Assert.Equal(BankAccountSamples.Ibans.Take(count), ubl.Select(m => m.Element(Cac + "PayeeFinancialAccount")!.Element(Cbc + "ID")!.Value));
        Assert.Empty(EInvoiceGenerator.Preflight(inv, InvoiceProfile.XRechnung, _ => { }).Issues);
    }

    [Theory]
    [InlineData("BG-17", "iban", "bic")]
    [InlineData("bg17", "BT-84", "BT-86")]
    public void BankAccountsAreReadUnderTheirAliases(string listKey, string ibanKey, string bicKey)
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice($$"""
            "bankIban": "{{BankAccountSamples.Ibans[0]}}",
            "{{listKey}}": [ { "{{ibanKey}}": "{{BankAccountSamples.Ibans[0]}}", "{{bicKey}}": "MUSTDEFFXXX", "kontoinhaber": "Muster Lieferant GmbH" },
                             { "{{ibanKey}}": "{{BankAccountSamples.Ibans[1]}}", "{{bicKey}}": "BEISDEB1XXX" } ]
            """), null, info.Add);
        Assert.Equal(BankAccountSamples.Ibans.Take(2), inv.PaymentInstructions!.CreditTransfers.Select(a => a.AccountIdentifier));
        Assert.Equal("Muster Lieferant GmbH", inv.PaymentInstructions.CreditTransfers[0].AccountName);
        Assert.Equal("BEISDEB1XXX", inv.PaymentInstructions.CreditTransfers[1].ServiceProviderIdentifier);
        Assert.Contains($"e-invoice BG-17: 2 accounts from '{listKey}' (…3000, …2051)", info);
        Assert.DoesNotContain(info, m => m.StartsWith("JSON fields not written", StringComparison.Ordinal) && m.Contains(listKey));
    }

    [Fact]
    public void BankAccountsEntryWithoutIbanIsSkippedWithAWarning()
    {
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat() + """
            , "bankAccounts": [ { "bankIban": " ", "bankSwift": "MUSTDEFFXXX" }, "not an object", {{ENTRY}} ]
            """.Replace("{{ENTRY}}", BankAccountSamples.Entry(1))), warnings.Add);
        Assert.Equal(BankAccountSamples.Ibans[1], Assert.Single(inv.PaymentInstructions!.CreditTransfers).AccountIdentifier);
        Assert.Equal(new[] { "'bankAccounts' entry 1 has no IBAN; skipped.", "'bankAccounts' entry 2 has no IBAN; skipped." }, warnings);
    }

    [Fact]
    public void BankAccountsWithoutAnyIbanFallBackToTheFlatKeys()
    {
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat(2) + """
            , "bankAccounts": [ { "bankSwift": "MUSTDEFFXXX" }, { "bankIban": "" } ]
            """), warnings.Add);
        var account = Assert.Single(inv.PaymentInstructions!.CreditTransfers);
        Assert.Equal((BankAccountSamples.Ibans[2], "TESTGB2LXXX"), (account.AccountIdentifier, account.ServiceProviderIdentifier));
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void BankAccountsNoneAnywhereLeaveBg16OutAndThePreflightReportsBrDe1()
    {
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice("\"bankAccounts\": [ { \"bankIban\": \"\" } ]"));
        Assert.Null(inv.PaymentInstructions);
        Assert.Empty(CiiPaymentMeans(inv));
        var findings = new List<string>();
        EInvoiceGenerator.Preflight(inv, InvoiceProfile.XRechnung, findings.Add);
        Assert.Contains(findings, f => f.Contains("BR-DE-1"));
        Assert.Null(InvoiceMapper.Map(BankAccountSamples.Invoice("")).PaymentInstructions);
    }

    [Fact]
    public void BankAccountsRepeatedIbanIsWrittenOnce()
    {
        var info = new List<string>();
        string spaced = "de02 1203 0000 0000 2020 51";
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat() + ", \"bankAccounts\": [ "
            + BankAccountSamples.Entry(0) + ", " + BankAccountSamples.Entry(1) + ", { \"bankIban\": \"" + spaced + "\" }, " + BankAccountSamples.Entry(0) + " ]"), null, info.Add);
        Assert.Equal(BankAccountSamples.Ibans.Take(2), inv.PaymentInstructions!.CreditTransfers.Select(a => a.AccountIdentifier));
        Assert.Contains("e-invoice BG-17: 'bankAccounts' entry 3 repeats the account of entry 2 (…2051); written once", info);
        Assert.Contains("e-invoice BG-17: 'bankAccounts' entry 4 repeats the account of entry 1 (…3000); written once", info);
        Assert.Equal(2, CiiPaymentMeans(inv).Count);
    }

    [Fact]
    public void BankAccountsEntryWithoutBicOrHolderLeavesThatElementOut()
    {
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat() + ", \"bankAccounts\": [ "
            + BankAccountSamples.Entry(0) + ", " + BankAccountSamples.Entry(1, bic: false) + ", " + BankAccountSamples.Entry(2, holder: false) + " ]"));
        var accounts = inv.PaymentInstructions!.CreditTransfers;
        Assert.Null(accounts[1].ServiceProviderIdentifier);
        Assert.Equal("Muster Lieferant GmbH", accounts[1].AccountName);
        Assert.Null(accounts[2].AccountName);
        Assert.Equal("TESTGB2LXXX", accounts[2].ServiceProviderIdentifier);

        var cii = CiiPaymentMeans(inv);
        Assert.Null(cii[1].Element(Ram + "PayeeSpecifiedCreditorFinancialInstitution"));
        Assert.NotNull(cii[1].Element(Ram + "PayeePartyCreditorFinancialAccount")!.Element(Ram + "AccountName"));
        Assert.Null(cii[2].Element(Ram + "PayeePartyCreditorFinancialAccount")!.Element(Ram + "AccountName"));
        Assert.Equal("TESTGB2LXXX", cii[2].Element(Ram + "PayeeSpecifiedCreditorFinancialInstitution")!.Element(Ram + "BICID")!.Value);
        Assert.Empty(EInvoiceGenerator.Preflight(inv, InvoiceProfile.XRechnung, _ => { }).Issues);
    }

    [Fact]
    public void BankAccountsWithANonIbanAccountNumberUseCode30ForEveryAccount()
    {
        var warnings = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat() + ", \"bankAccounts\": [ "
            + BankAccountSamples.Entry(0) + ", { \"bankIban\": \"1234567890\", \"bankSwift\": \"BEISDEB1XXX\" } ]"), warnings.Add);
        Assert.Equal(PaymentMeansCode.CreditTransfer, inv.PaymentInstructions!.MeansCode);
        Assert.Empty(warnings);
        var cii = CiiPaymentMeans(inv);
        Assert.All(cii, m => Assert.Equal("30", m.Element(Ram + "TypeCode")!.Value));
        Assert.Equal(BankAccountSamples.Ibans[0], cii[0].Element(Ram + "PayeePartyCreditorFinancialAccount")!.Element(Ram + "IBANID")!.Value);
        Assert.Equal("1234567890", cii[1].Element(Ram + "PayeePartyCreditorFinancialAccount")!.Element(Ram + "ProprietaryID")!.Value);
        var findings = new List<string>();
        EInvoiceGenerator.Preflight(inv, InvoiceProfile.XRechnung, findings.Add);
        Assert.DoesNotContain(findings, f => f.Contains("BR-DE-19") || f.Contains("BR-DE-23"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BankAccountsIbanWithAWrongChecksumIsAnAccountNumberWithCode30(bool listed)
    {
        var warnings = new List<string>();
        string bank = listed
            ? BankAccountSamples.Flat() + ", \"bankAccounts\": [ " + BankAccountSamples.Entry(1) + ", { \"bankIban\": \"" + BankAccountSamples.WrongCheckDigits + "\" } ]"
            : "\"bankIban\": \"DE89 3704 0044 0532 0130 01\"";
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(bank), warnings.Add);
        Assert.Equal(PaymentMeansCode.CreditTransfer, inv.PaymentInstructions!.MeansCode);
        Assert.Equal(new[] { "bank account …3001 looks like an IBAN but its check digits are wrong; written as an account number with payment means 30." }, warnings);
        var wrong = CiiPaymentMeans(inv).Last().Element(Ram + "PayeePartyCreditorFinancialAccount")!;
        Assert.Equal(BankAccountSamples.WrongCheckDigits, wrong.Element(Ram + "ProprietaryID")!.Value);
        Assert.Null(wrong.Element(Ram + "IBANID"));
        var findings = new List<string>();
        EInvoiceGenerator.Preflight(inv, InvoiceProfile.XRechnung, findings.Add);
        Assert.DoesNotContain(findings, f => f.Contains("BR-DE-19"));
    }

    [Fact]
    public void BankAccountsWinWhenTheFlatIbanDiffersFromTheFirstEntry()
    {
        var info = new List<string>();
        var inv = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat(4) + ", " + BankAccountSamples.List(2)), null, info.Add);
        Assert.Equal(BankAccountSamples.Ibans.Take(2), inv.PaymentInstructions!.CreditTransfers.Select(a => a.AccountIdentifier));
        Assert.Contains("e-invoice BG-17: bankIban …3201 differs from the first 'bankAccounts' entry …3000; the list is written", info);
        Assert.DoesNotContain(info, m => m.Contains("BT-85") || m.Contains("BT-86"));
    }

    // An older Hive BDC does not bind the list: the header reader turns the array into an unused key and
    // the flat fields give account 1, which is the first account the current version writes.
    [Fact]
    public void BankAccountsFirstAccountIsTheOneOlderVersionsWrite()
    {
        string json = BankAccountSamples.Export(3);
        var current = InvoiceMapper.Map(BankAccountSamples.Invoice(json)).PaymentInstructions!;
        var older = InvoiceMapper.Map(BankAccountSamples.Invoice(BankAccountSamples.Flat())).PaymentInstructions!;
        var first = current.CreditTransfers[0];
        var only = Assert.Single(older.CreditTransfers);
        Assert.Equal((only.AccountIdentifier, only.AccountName, only.ServiceProviderIdentifier), (first.AccountIdentifier, first.AccountName, first.ServiceProviderIdentifier));
        Assert.Equal(older.MeansCode, current.MeansCode);

        using var raw = System.Text.Json.JsonDocument.Parse("{" + json + "}");
        var extra = raw.RootElement.EnumerateObject().Where(p => p.Name == "bankAccounts").ToDictionary(p => p.Name, p => p.Value);
        var (found, unused) = InvoiceFieldAliases.ReadHeader(extra);
        Assert.Empty(found);
        Assert.Equal(new[] { "bankAccounts" }, unused);
    }
}
