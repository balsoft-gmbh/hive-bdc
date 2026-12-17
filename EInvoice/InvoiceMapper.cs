using System.Globalization;
using Balsoft.Hive.EInvoice;
using Balsoft.Hive.EInvoice.CodeLists;

namespace Balsoft.Hive.BDC.EInvoice;

/// <summary>
/// Builds a Balsoft.Hive.EInvoice <see cref="Invoice"/> (EN 16931 model) from the AX invoice JSON.
/// Amounts are recomputed from line items (quantity * unitPrice) and the VAT rate per line
/// (header rate as the default); the VAT the ERP posted is taken when it differs by rounding only,
/// and <see cref="ErpTotalsCheck"/> stops an invoice whose total is not the ERP's. Credit
/// notes carry positive amounts with the sign in the type code, and the seller/buyer
/// identifiers plus the ZR contract reference that a settlement house (Aktivbank) requires
/// are written when the export supplies them.
/// </summary>
public static partial class InvoiceMapper
{
    /// <summary>BT-23 of the XRechnung profile (PEPPOL-EN16931-R001); EN 16931 and so ZUGFeRD leave it out.</summary>
    public const string BusinessProcess = Invoice.PeppolBillingProcess;

    // mirror of UNIT_CODE_MAP in mapper.ts (+ a few lenient aliases for D365 units)
    private static readonly Dictionary<string, string> UnitMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qty"] = UnitCode.One,
        ["hour"] = UnitCode.Hour,
        ["day"] = UnitCode.Day,
        ["piece"] = UnitCode.Piece,
        ["kg"] = UnitCode.Kilogram,
        ["m"] = UnitCode.Metre,
        ["l"] = UnitCode.Litre,
        // lenient extras for common D365 SalesUnit values
        ["stk"] = UnitCode.Piece,
        ["st"] = UnitCode.Piece,      // AX 2009 "Stück" sales unit (customer data, 2026-08)
        ["stück"] = UnitCode.Piece,
        ["pcs"] = UnitCode.Piece,
        ["ea"] = UnitCode.Piece,
        ["std"] = UnitCode.Hour,
        ["h"] = UnitCode.Hour,
        ["tag"] = UnitCode.Day,
        ["kgm"] = UnitCode.Kilogram,
        ["ltr"] = UnitCode.Litre,
        ["mtr"] = UnitCode.Metre,
        ["m²"] = "MTK",
        ["m2"] = "MTK",
        ["qm"] = "MTK",
        ["to"] = "TNE",
        ["t"] = "TNE",
        ["tfl"] = UnitCode.Piece,     // Tafel, a metal sheet sold by the piece
        ["satz"] = "SET",
    };

    public static decimal Round2(decimal n) => Math.Round(n, 2, MidpointRounding.AwayFromZero);

    /// <summary>Header keys Hive BDC reads elsewhere or recomputes; not reported as "not used in the e-invoice".</summary>
    private static readonly HashSet<string> NotForTheXml = new[]
    {
        "amountDue", "grossAmount", "netAmount", "taxAmount", "lineTotalAmount", // recomputed from the lines, compared by ErpTotalsCheck
        "lineGrossAmount", "lineNetAmount", "lineTaxAmount", "lineId", // line totals recomputed, ids numbered 1..n
        "recipientEmailBcc", "aosInstance", "documentNumber", "party",
    }.Select(InvoiceFieldAliases.Normalize).ToHashSet();

    /// <param name="info">Receives one line per EN 16931 term taken from an extra JSON key, and the keys left out of the XML.</param>
    /// <param name="attachmentFolder">The folder of the JSON: a supporting document named by file name (BT-125-2) is read from it.</param>
    /// <param name="issueDateAsDeliveryDate">ERP JSON without a delivery date gets the issue date as BT-72 (documented); Hive BDC's own
    /// invoices pass false and write only a date the user gave.</param>
    public static Invoice Map(AxDocument data, Action<string>? warn = null, Action<string>? info = null, string? attachmentFolder = null,
        bool issueDateAsDeliveryDate = true)
    {
        var (extra, unusedHeader) = InvoiceFieldAliases.ReadHeader(data.Extra);
        string? Pick(InvoiceFieldAliases.Term term)
        {
            if (!extra.TryGetValue(term.Bt, out var f)) return null;
            info?.Invoke($"e-invoice {term.Bt} {term.Label} = '{Loggable(term, f.Value)}' (from JSON '{f.SourceKey}')");
            return f.Value;
        }

        string sellerCountry = ResolveCountry(data.SenderCountry, warn, "senderCountry");
        string buyerCountry = ResolveCountry(data.RecipientCountry, warn, "recipientCountry");
        var issueDate = ParseDate(data.IssueDate) ?? DateTime.Today;

        // ── Document type + sign ───────────────────────────────────────────
        // EN 16931 carries the sign in BT-3, not in the amounts: a credit note is 381 with
        // POSITIVE amounts (Aktivbank rejects negative values outright). AX exports returns
        // with negative quantities, so the lines are taken as absolute values once the type
        // is known. Without a type code, a negative total means credit note. The total counts, not the
        // lines: returned goods with a freight charge above their value are an invoice and keep their signs.
        decimal rawTotal = data.LineItems.Sum(i => i.Quantity * i.UnitPrice);
        var erpTotals = ErpTotals.Read(data, warn);
        decimal documentTotal = !string.IsNullOrWhiteSpace(data.InvoiceTypeCode) && erpTotals.Gross is { } erpGross ? erpGross : SignedTotal(data, extra);
        var type = ResolveInvoiceType(data.InvoiceTypeCode, documentTotal, warn);
        bool absolute = !KeepsTotalSign(type) || documentTotal < 0m;
        // Absolute values drop the ERP's relative signs: a line with the opposite sign (a fee kept on a credit note) is then
        // added instead of deducted, and the total differs from the ERP's. Not silent.
        if (absolute && data.LineItems.Any(i => i.Quantity * i.UnitPrice > 0m) && data.LineItems.Any(i => i.Quantity * i.UnitPrice < 0m))
            warn?.Invoke($"lines with opposite signs on a document written with absolute amounts (type {type.ToCode()}): the e-invoice total is {data.LineItems.Sum(i => Math.Abs(i.Quantity * i.UnitPrice)):0.00} net, the ERP's {Math.Abs(rawTotal):0.00}.");

        var inv = new Invoice
        {
            Number = data.ResolveNumber(""),   // the caller has already warned when neither number is present
            IssueDate = issueDate,
            TypeCode = type,
            Currency = ResolveCurrency(data.Currency),
            BusinessProcess = EInvoiceGenerator.ProfileFor(data) == InvoiceProfile.XRechnung ? BusinessProcess : null,
            DueDate = ParseDate(data.DueDate),
        };

        if (!string.IsNullOrWhiteSpace(data.Notes))
            inv.Notes.Add(new InvoiceNote(data.Notes.Trim(), Pick(InvoiceFieldAliases.NoteSubjectCode)));
        if (!string.IsNullOrWhiteSpace(data.LegalNotice))
            inv.Notes.Add(new InvoiceNote(data.LegalNotice.Trim(), "REG"));
        AddNotes(inv, data, Pick, warn, unusedHeader);
        AddDocumentTerms(inv, Pick, warn);

        // ── Seller ──────────────────────────────────────────────────────────
        // BT-29 identifier and BT-29-0 GLN are what a settlement house (Aktivbank
        // Zentralregulierung) uses to recognise the supplier; both optional.
        inv.Seller = new Party
        {
            Name = data.SenderName,
            Address = new PostalAddress
            {
                Line1 = NullIfEmpty(data.SenderStreet),
                PostCode = NullIfEmpty(data.SenderPostcode),
                City = NullIfEmpty(data.SenderCity),
                CountryCode = sellerCountry,
            },
            VatIdentifier = string.IsNullOrWhiteSpace(data.SenderVatId) ? null : NormalizeVat(data.SenderVatId, sellerCountry),
            TaxRegistrationIdentifier = NullIfEmpty(data.SenderTaxId),
            Contact = new Contact
            {
                Name = Pick(InvoiceFieldAliases.SellerContactName) ?? NullIfEmpty(data.SenderName),
                Email = Pick(InvoiceFieldAliases.SellerContactEmail) ?? NullIfEmpty(data.SenderEmail),
                Phone = Pick(InvoiceFieldAliases.SellerContactPhone) ?? NullIfEmpty(data.SenderPhone),
            },
            ElectronicAddress = string.IsNullOrWhiteSpace(data.SenderEmail)
                ? null : new SchemedIdentifier(data.SenderEmail.Trim(), ElectronicAddressScheme.Email),
        };
        CompletePartyTerms(inv.Seller, Pick, seller: true, warn);
        if (NullIfEmpty(data.SenderId) is { } senderId) inv.Seller.Identifiers.Add(new SchemedIdentifier(senderId.Trim(), Pick(InvoiceFieldAliases.SellerIdScheme)));
        if (Gln(data.SenderGln, "senderGln", warn) is { } senderGln) inv.Seller.Identifiers.Add(senderGln);

        // ── Buyer ───────────────────────────────────────────────────────────
        // BT-46 identifier (Anschlusshausnummer) or BT-46-0 GLN of the buying-group member.
        // EN 16931 allows one BT-46 (CII-SR-450 warns on both): the Anschlusshaus number wins,
        // it is what Aktivbank validates; the GLN is used only when there is no number.
        inv.Buyer = new Party
        {
            Name = data.RecipientName,
            Address = new PostalAddress
            {
                Line1 = NullIfEmpty(data.RecipientStreet),
                PostCode = NullIfEmpty(data.RecipientPostcode),
                City = NullIfEmpty(data.RecipientCity),
                CountryCode = buyerCountry,
            },
            VatIdentifier = string.IsNullOrWhiteSpace(data.RecipientVatId) ? null : NormalizeVat(data.RecipientVatId, buyerCountry),
            ElectronicAddress = BuyerElectronicAddress(Pick(InvoiceFieldAliases.BuyerElectronicAddress) ?? data.RecipientEmail),
        };
        CompletePartyTerms(inv.Buyer, Pick, seller: false, warn);
        var recipientGln = Gln(data.RecipientGln, "recipientGln", warn);
        if (NullIfEmpty(data.RecipientId) is { } recipientId) inv.Buyer.Identifiers.Add(new SchemedIdentifier(recipientId.Trim(), Pick(InvoiceFieldAliases.BuyerIdScheme)));
        else if (recipientGln is not null) inv.Buyer.Identifiers.Add(recipientGln);

        // BT-10 and BT-13: a dedicated key (buyerReference, purchOrderReference, "purchase order
        // reference", ...) wins; without one, the generic "reference" fills both, as it always did.
        // Exception: an ERP that sets "reference" to its own invoice number (AX 2012 export does)
        // must not end up with the invoice number as the buyer's purchase order (BT-13).
        string? reference = NullIfEmpty(data.Reference)?.Trim();
        bool referenceIsInvoiceNumber = reference is not null
            && string.Equals(reference, NullIfEmpty(data.InvoiceNumber)?.Trim(), StringComparison.OrdinalIgnoreCase);
        inv.BuyerReference = Pick(InvoiceFieldAliases.BuyerReference) ?? reference;
        // A Leitweg-ID in "reference" is the public buyer's routing id (BT-10), never its purchase order.
        inv.PurchaseOrderReference = Pick(InvoiceFieldAliases.PurchaseOrderReference)
            ?? (referenceIsInvoiceNumber || (reference is not null && LeitwegId.IsMatch(reference)) ? null : reference);
        if (referenceIsInvoiceNumber && inv.PurchaseOrderReference is null)
            info?.Invoke("e-invoice BT-13 Purchase order reference left empty: 'reference' holds the invoice number and no purchase order key (purchOrderReference, purchaseOrderReference, ...) was sent");
        inv.ProjectReference = Pick(InvoiceFieldAliases.ProjectReference);
        inv.ProjectName = Pick(InvoiceFieldAliases.ProjectName);
        if (inv.ProjectName is not null && inv.ProjectReference is null)
            info?.Invoke("e-invoice project name left out: it is written only next to a project reference (BT-11, projectReference)");
        inv.SalesOrderReference = Pick(InvoiceFieldAliases.SalesOrderReference);
        inv.ReceivingAdviceReference = Pick(InvoiceFieldAliases.ReceivingAdviceReference);
        inv.DespatchAdviceReference = Pick(InvoiceFieldAliases.DespatchAdviceReference);
        inv.TenderOrLotReference = Pick(InvoiceFieldAliases.TenderOrLotReference);
        inv.BuyerAccountingReference = Pick(InvoiceFieldAliases.BuyerAccountingReference);
        if (Pick(InvoiceFieldAliases.PrecedingInvoiceNumber) is { } preceding)
            inv.PrecedingInvoices.Add(new PrecedingInvoiceReference
            {
                Number = preceding,
                IssueDate = ParseDate(Pick(InvoiceFieldAliases.PrecedingInvoiceDate)),
            });
        AddPrecedingInvoices(inv, data.Extra, warn, unusedHeader);
        AddPayeeAndTaxRepresentative(inv, Pick, warn);

        // BT-12 contract reference = the Aktivbank ZR-Kennzeichen (Verband/Kampagne), 4 digits
        // zero-padded. Padded here rather than in AX so "42" and "0042" both come out right.
        string zr = new string((data.ZrKennzeichen ?? "").Where(char.IsDigit).ToArray());
        if (zr.Length > 0)
        {
            if (zr.Length > 4) warn?.Invoke($"zrKennzeichen '{data.ZrKennzeichen}' has more than 4 digits; sent as-is.");
            inv.ContractReference = zr.Length < 4 ? zr.PadLeft(4, '0') : zr;
        }
        else
            inv.ContractReference = Pick(InvoiceFieldAliases.ContractReference);

        // ── Delivery & payment ──────────────────────────────────────────────
        string? deliveryText = Pick(InvoiceFieldAliases.DeliveryDate);
        var deliveryDate = ParseDate(deliveryText);
        if (deliveryText is not null && deliveryDate is null)
            warn?.Invoke(issueDateAsDeliveryDate
                ? $"delivery date '{deliveryText}' is not a recognizable date; the issue date is used."
                : $"delivery date '{deliveryText}' is not a recognizable date; no delivery date is written.");
        inv.Delivery = new DeliveryInformation { ActualDeliveryDate = deliveryDate ?? (issueDateAsDeliveryDate ? issueDate : null) };
        // BG-13 deliver-to: name and address when the ERP sends any of them. BT-80 (country) is
        // what BR-IC-12 wants on intra-community supplies; the buyer's country is the fallback.
        string? shipName = Pick(InvoiceFieldAliases.ShipToName);
        string? shipStreet = Pick(InvoiceFieldAliases.ShipToStreet);
        string? shipCity = Pick(InvoiceFieldAliases.ShipToCity);
        string? shipPostcode = Pick(InvoiceFieldAliases.ShipToPostcode);
        string? shipCountry = Pick(InvoiceFieldAliases.ShipToCountry);
        string? shipLine2 = Pick(InvoiceFieldAliases.ShipToAddressLine2);
        string? shipLine3 = Pick(InvoiceFieldAliases.ShipToAddressLine3);
        string? shipSubdivision = Pick(InvoiceFieldAliases.ShipToSubdivision);
        inv.Delivery.LocationIdentifier = DeliveryLocation(Pick, warn);
        if (shipName is not null || shipStreet is not null || shipCity is not null || shipPostcode is not null || shipCountry is not null
            || shipLine2 is not null || shipLine3 is not null || shipSubdivision is not null)
        {
            var streetLines = (shipStreet ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            inv.Delivery.PartyName = shipName;
            inv.Delivery.Address = new PostalAddress
            {
                Line1 = streetLines.Length > 0 ? streetLines[0] : null,
                Line2 = shipLine2 ?? (streetLines.Length > 1 ? streetLines[1] : null),
                Line3 = shipLine3 ?? (streetLines.Length > 2 ? string.Join(", ", streetLines.Skip(2)) : null),
                PostCode = shipPostcode,
                City = shipCity,
                CountrySubdivision = shipSubdivision,
                CountryCode = ResolveCountry(shipCountry ?? data.RecipientCountry),
            };
        }

        // CII has to write the delivery element and validators refuse an empty one (PEPPOL-EN16931-R008): without a date or
        // deliver-to data the buyer is the deliver-to party (BT-70). A country alone is no way out: XRechnung wants city and
        // post code with any deliver-to address (BR-DE-10, BR-DE-11).
        if (inv.Delivery is { ActualDeliveryDate: null, PartyName: null, LocationIdentifier: null, Address: null })
            inv.Delivery.PartyName = NullIfEmpty(data.RecipientName);

        var unusedAccount = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var (accounts, accountSource) = ListedAccounts(data, unusedHeader, unusedAccount, warn, info);
        if (accounts.Count == 0 && Compact(data.BankIban) is { Length: > 0 } flatIban)
        {
            accounts.Add(new CreditTransferAccount
            {
                AccountIdentifier = flatIban,
                AccountName = Pick(InvoiceFieldAliases.AccountName),
                ServiceProviderIdentifier = Pick(InvoiceFieldAliases.Bic)?.Replace(" ", ""),
            });
            accountSource = "bankIban";
        }
        if (accounts.Count > 0)
        {
            inv.PaymentInstructions = new PaymentInstructions
            {
                MeansCode = CreditTransferCode(accounts, warn),
                RemittanceInformation = Pick(InvoiceFieldAliases.RemittanceInformation),
            };
            inv.PaymentInstructions.CreditTransfers.AddRange(accounts);
            inv.PaymentInstructions.MeansText = Pick(InvoiceFieldAliases.PaymentMeansText);
            info?.Invoke($"e-invoice BG-17: {accounts.Count} account{(accounts.Count == 1 ? "" : "s")} from '{accountSource}' ({string.Join(", ", accounts.Select(a => LastFour(a.AccountIdentifier)))})");
            if (accountSource != "bankIban" && Compact(data.BankIban) is { Length: > 0 } flat
                && !Iban.Compact(flat).Equals(Iban.Compact(accounts[0].AccountIdentifier), StringComparison.Ordinal))
                info?.Invoke($"e-invoice BG-17: bankIban {LastFour(flat)} differs from the first '{accountSource}' entry {LastFour(accounts[0].AccountIdentifier)}; the list is written");
        }

        AddCardAndDirectDebit(inv, Pick, warn);

        // ── Lines ───────────────────────────────────────────────────────────
        var periodStart = ParseDate(data.ServicePeriodFrom);
        var periodEnd = ParseDate(data.ServicePeriodTo);
        var unusedLine = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var lineTerms = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in data.LineItems)
        {
            decimal rate = item.HasOwnVatRate ? item.VatRate : data.VatRate;
            var category = LineCategory(item, data.VatCategory, rate, warn, info);
            rate = RateForCategory(category, rate, item.HasOwnVatRate, $"line '{item.Description}'", warn);
            var (lx, lunused) = InvoiceFieldAliases.ReadLine(item.Extra);
            foreach (var k in lunused) unusedLine.Add(k);
            string? L(InvoiceFieldAliases.Term t)
            {
                if (!lx.TryGetValue(t.Bt, out var f)) return null;
                lineTerms.Add($"{t.Bt} {t.Label} (from '{f.SourceKey}')");
                return f.Value;
            }
            var line = new InvoiceLine
            {
                Item = { Name = item.Description },
                // BT-146 (net price) must not be negative (BR-27): on a plain invoice a negative
                // unit price keeps its economic sign by moving it onto the quantity.
                Quantity = absolute ? Math.Abs(item.Quantity) : item.Quantity * (item.UnitPrice < 0m ? -1m : 1m),
                NetPrice = Math.Abs(item.UnitPrice),
                UnitCode = ResolveUnit(item.Unit, warn),
                VatCategory = category,
                VatRate = category == VatCategory.NotSubjectToVat ? null : rate,
                Period = periodStart is null && periodEnd is null ? null : new Period(periodStart, periodEnd),
                Note = L(InvoiceFieldAliases.LineNote),
                OrderLineReference = L(InvoiceFieldAliases.OrderLineReference),
                BuyerAccountingReference = L(InvoiceFieldAliases.LineAccountingReference),
            };
            CompleteLineTerms(line, item.Extra, L, warn, unusedLine);
            line.Item.SellersIdentifier = L(InvoiceFieldAliases.SellersItemId);
            line.Item.Description = L(InvoiceFieldAliases.ItemDescription);
            line.Item.BuyersIdentifier = L(InvoiceFieldAliases.BuyersItemId);
            if (L(InvoiceFieldAliases.Gtin) is { } gtin)
                line.Item.StandardIdentifier = new SchemedIdentifier(gtin, L(InvoiceFieldAliases.GtinScheme) ?? IdentifierScheme.Gtin);
            if (L(InvoiceFieldAliases.OriginCountry) is { } origin)
            {
                string iso = ResolveCountry(origin);
                if (iso == "DE" && !origin.Trim().Equals("DE", StringComparison.OrdinalIgnoreCase) && !CountryNameMap.ContainsKey(origin.Trim()))
                    warn?.Invoke($"line origin country '{origin}' is not a known country; not written.");
                else line.Item.OriginCountryCode = iso;
            }
            // BT-149 / BT-146: a price per base quantity (an AX "price unit" of 100) keeps the exact
            // price; the per-piece unitPrice stays the fallback. BT-141 / BT-136: a line charge
            // (AX SalesMarkup) or discount the ERP folded into its line amount, so the line adds up.
            decimal baseQuantity = Decimal(L(InvoiceFieldAliases.PriceBaseQuantity), "price base quantity", warn);
            decimal pricePerBase = Decimal(L(InvoiceFieldAliases.PricePerBaseQuantity), "price per base quantity", warn);
            if (baseQuantity > 0m && baseQuantity != 1m)
            {
                line.PriceBaseQuantity = baseQuantity;
                line.NetPrice = pricePerBase > 0m ? Math.Abs(pricePerBase) : Math.Round(line.NetPrice * baseQuantity, 4, MidpointRounding.AwayFromZero);
            }
            decimal chargeBase = Decimal(L(InvoiceFieldAliases.LineChargeBase), "line charge base amount", warn);
            decimal chargePercent = Decimal(L(InvoiceFieldAliases.LineChargePercentage), "line charge percentage", warn);
            decimal charge = AmountOrPercentOfBase(Decimal(L(InvoiceFieldAliases.LineChargeAmount), "line charge", warn), chargeBase, chargePercent);
            if (charge != 0m)
                line.AllowancesAndCharges.Add(new AllowanceCharge
                {
                    IsCharge = absolute || charge > 0m, Amount = Math.Abs(charge),
                    BaseAmount = chargeBase != 0m ? Math.Abs(chargeBase) : null,
                    Percentage = chargePercent != 0m ? Math.Abs(chargePercent) : null,
                    Reason = L(InvoiceFieldAliases.LineChargeReason) ?? (absolute || charge > 0m ? "Zuschlag" : "Rabatt"),
                    ReasonCode = L(absolute || charge > 0m ? InvoiceFieldAliases.LineChargeReasonCode : InvoiceFieldAliases.LineAllowanceReasonCode),
                    VatCategory = category, VatRate = line.VatRate,
                });
            decimal allowanceBase = Decimal(L(InvoiceFieldAliases.LineAllowanceBase), "line discount base amount", warn);
            decimal allowancePercent = Decimal(L(InvoiceFieldAliases.LineAllowancePercentage), "line discount percentage", warn);
            decimal allowance = AmountOrPercentOfBase(Decimal(L(InvoiceFieldAliases.LineAllowanceAmount), "line discount", warn), allowanceBase, allowancePercent);
            if (allowance != 0m)
                line.AllowancesAndCharges.Add(new AllowanceCharge
                {
                    IsCharge = !absolute && allowance < 0m, Amount = Math.Abs(allowance),
                    BaseAmount = allowanceBase != 0m ? Math.Abs(allowanceBase) : null,
                    Percentage = allowancePercent != 0m ? Math.Abs(allowancePercent) : null,
                    Reason = L(InvoiceFieldAliases.LineAllowanceReason) ?? (absolute || allowance > 0m ? "Rabatt" : "Zuschlag"),
                    ReasonCode = L(absolute || allowance > 0m ? InvoiceFieldAliases.LineAllowanceReasonCode : InvoiceFieldAliases.LineChargeReasonCode),
                    VatCategory = category, VatRate = line.VatRate,
                });
            inv.AddLine(line);
        }
        if (lineTerms.Count > 0)
            info?.Invoke("e-invoice line fields from the JSON: " + string.Join("; ", lineTerms));

        // BT-99 / BT-104: the ERP's header charges (AX misc charges: freight, small-quantity surcharge,
        // ...) as one document level charge, taxed with the header category and rate. Absolute-value
        // documents keep the sign in BT-3; on a plain invoice a negative total is an allowance (BG-20).
        decimal headerChargeBase = Decimal(Pick(InvoiceFieldAliases.DocumentChargeBase), "header charge base amount", warn);
        decimal headerChargePercent = Decimal(Pick(InvoiceFieldAliases.DocumentChargePercentage), "header charge percentage", warn);
        decimal headerCharge = AmountOrPercentOfBase(Decimal(Pick(InvoiceFieldAliases.DocumentChargeAmount), "header charge total", warn), headerChargeBase, headerChargePercent);
        if (absolute) headerCharge = Math.Abs(headerCharge);
        if (headerCharge != 0m)
        {
            var (headerCategory, headerRate) = DocumentVat(Pick(InvoiceFieldAliases.DocumentChargeVatCategory), Pick(InvoiceFieldAliases.DocumentChargeVatRate), data, warn);
            inv.AllowancesAndCharges.Add(new AllowanceCharge
            {
                IsCharge = headerCharge > 0m, Amount = Math.Abs(headerCharge),
                BaseAmount = headerChargeBase != 0m ? Math.Abs(headerChargeBase) : null,
                Percentage = headerChargePercent != 0m ? Math.Abs(headerChargePercent) : null,
                Reason = Pick(InvoiceFieldAliases.DocumentChargeReason) ?? (headerCharge > 0m ? "Zuschläge" : "Rabatt"),
                ReasonCode = Pick(InvoiceFieldAliases.DocumentChargeReasonCode),
                VatCategory = headerCategory,
                VatRate = headerRate,
            });
        }
        AddDocumentAllowance(inv, Pick, data, absolute, warn);
        AddListedAllowancesCharges(inv, data, absolute, warn, unusedHeader);
        AddSupportingDocuments(inv, data.Extra, Pick, attachmentFolder, warn, unusedHeader);

        var leftOut = unusedHeader.Concat(unusedAccount).Concat(unusedLine.Select(k => "lineItems." + k))
            .Where(k => !NotForTheXml.Contains(InvoiceFieldAliases.Normalize(k.Replace("lineItems.", ""))))
            .ToList();
        if (leftOut.Count > 0)
            info?.Invoke("JSON fields not written to the e-invoice (no EN 16931 term for them): " + string.Join(", ", leftOut));

        // BT-113: payments already made on a final construction invoice (the earlier partial invoices). The XML keeps
        // the full totals and only the amount due (BT-115) drops by this amount.
        decimal prepaid = Decimal(Pick(InvoiceFieldAliases.PrepaidAmount), "prepaid amount", warn);
        if (absolute) prepaid = Math.Abs(prepaid);
        if (prepaid != 0m) inv.PrepaidAmount = prepaid;

        // BR-IC-12: an intra-community supply needs the deliver-to country; the buyer's country when none was sent.
        if (inv.Lines.Any(l => l.VatCategory == VatCategory.IntraCommunitySupply)
            || inv.AllowancesAndCharges.Any(a => a.VatCategory == VatCategory.IntraCommunitySupply))
            inv.Delivery.Address ??= new PostalAddress { CountryCode = buyerCountry };

        ErpTotalsCheck.TakePostedVat(inv, erpTotals.For(type), info);

        // After the lines, the header charge and the VAT: a cash discount given as an amount only needs the gross total.
        AddPaymentTerms(inv, data, issueDate, warn);

        ApplyNotSubjectToVat(inv, warn, info);

        // ── VAT exemption reasons ───────────────────────────────────────────
        // E, AE, K, G and O need a reason in the breakdown (BT-120). The export's vatNote and vatExemptionReasonCode belong
        // to one category; with several, each further category gets its own default text so no reason lands on the wrong one.
        var exemptCategories = inv.Lines.Select(l => l.VatCategory).Concat(inv.AllowancesAndCharges.Select(a => a.VatCategory))
            .Distinct().Where(c => c.RequiresExemptionReason()).ToList();
        string? vatNote = string.IsNullOrWhiteSpace(data.VatNote) ? null : data.VatNote.Trim();
        string? reasonCode = Pick(InvoiceFieldAliases.VatExemptionReasonCode);
        if (exemptCategories.Count > 1 && (vatNote is not null || reasonCode is not null))
            warn?.Invoke($"vatNote / vatExemptionReasonCode apply to {exemptCategories[0].ToCode()} only; {string.Join(", ", exemptCategories.Skip(1).Select(c => c.ToCode()))} get the default reason.");
        for (int i = 0; i < exemptCategories.Count; i++)
        {
            var category = exemptCategories[i];
            bool own = i == 0;
            inv.VatExemptions.Add(new VatExemption
            {
                Category = category,
                Reason = (own ? vatNote : null) ?? DefaultExemptionReason(category),
                ReasonCode = own ? reasonCode : null,
            });
        }

        return inv;
    }

    /// <summary>UNTDID 1001 codes the service accepts; anything else falls back to 380 with a warning.</summary>
    private static readonly HashSet<int> SupportedTypeCodes = new() { 380, 381, 384, 383, 389, 261, 326, 386, 83, 84, 875, 876, 877 };

    /// <summary>
    /// Construction invoices (875 partial, 876 partial final, 877 final) are invoices like 380: a line that deducts an
    /// earlier partial invoice stays negative instead of being turned into a charge.
    /// </summary>
    private static bool KeepsLineSigns(InvoiceTypeCode type)
        => type is InvoiceTypeCode.PartialConstructionInvoice or InvoiceTypeCode.PartialFinalConstructionInvoice
                or InvoiceTypeCode.FinalConstructionInvoice;

    /// <summary>
    /// The types whose amounts keep their sign in the XML: an invoice, a corrected invoice (384, it replaces or adjusts an
    /// invoice and is no credit note) and the construction invoices. Every other type is written with positive amounts.
    /// </summary>
    internal static bool KeepsTotalSign(InvoiceTypeCode type)
        => type is InvoiceTypeCode.CommercialInvoice or InvoiceTypeCode.CorrectedInvoice || KeepsLineSigns(type);

    /// <summary>The net total with the signs of the export: lines with their charge and discount, plus the header charge, minus the header discount.</summary>
    private static decimal SignedTotal(AxDocument data, Dictionary<string, InvoiceFieldAliases.Found> header)
    {
        static decimal Amount(Dictionary<string, InvoiceFieldAliases.Found> found, InvoiceFieldAliases.Term amount, InvoiceFieldAliases.Term baseAmount, InvoiceFieldAliases.Term percent)
            => AmountOrPercentOfBase(Decimal(Value(found, amount), "", null), Decimal(Value(found, baseAmount), "", null), Decimal(Value(found, percent), "", null));

        decimal total = 0m;
        foreach (var item in data.LineItems)
        {
            var (line, _) = InvoiceFieldAliases.ReadLine(item.Extra);
            total += item.Quantity * item.UnitPrice
                + Amount(line, InvoiceFieldAliases.LineChargeAmount, InvoiceFieldAliases.LineChargeBase, InvoiceFieldAliases.LineChargePercentage)
                - Amount(line, InvoiceFieldAliases.LineAllowanceAmount, InvoiceFieldAliases.LineAllowanceBase, InvoiceFieldAliases.LineAllowancePercentage);
        }
        return total
            + Amount(header, InvoiceFieldAliases.DocumentChargeAmount, InvoiceFieldAliases.DocumentChargeBase, InvoiceFieldAliases.DocumentChargePercentage)
            - Amount(header, InvoiceFieldAliases.DocumentAllowanceAmount, InvoiceFieldAliases.DocumentAllowanceBase, InvoiceFieldAliases.DocumentAllowancePercentage);
    }

    // Leitweg-ID: Grobadressierung (2 to 12 digits), optional Feinadressierung, two check digits, e.g. 991-80032-33.
    private static readonly System.Text.RegularExpressions.Regex LeitwegId =
        new(@"^\d{2,12}(-[A-Za-z0-9]{1,30})?-\d{2}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>BT-49: a mail address with scheme EM, a Leitweg-ID (public buyers) with scheme 0204.</summary>
    internal static SchemedIdentifier? BuyerElectronicAddress(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) return null;
        return !v.Contains('@') && LeitwegId.IsMatch(v)
            ? new SchemedIdentifier(v, ElectronicAddressScheme.LeitwegId)
            : new SchemedIdentifier(v, ElectronicAddressScheme.Email);
    }

    /// <summary>
    /// BG-17 from the ERP's account list ("bankAccounts", also "BG-17"): JSON order, an entry without an IBAN
    /// skipped, a repeated IBAN written once. Empty when no list carries an account, so the flat bank keys apply.
    /// </summary>
    private static (List<CreditTransferAccount> Accounts, string Source) ListedAccounts(AxDocument data, List<string> unusedHeader,
        ISet<string> unusedAccount, Action<string>? warn, Action<string>? info)
    {
        var lists = new List<(string Key, List<AxBankAccount>? Entries)> { ("bankAccounts", data.BankAccounts) };
        foreach (var (key, value) in data.Extra)
        {
            if (InvoiceFieldAliases.Normalize(key) != "bg17") continue;
            unusedHeader.Remove(key);
            lists.Add((key, AxBankAccount.ListFrom(value)));
        }

        foreach (var (key, entries) in lists)
        {
            if (entries is null)
            {
                warn?.Invoke($"'{key}' is not a list of bank accounts; ignored.");
                continue;
            }
            var accounts = new List<CreditTransferAccount>();
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                int position = i + 1;
                var (found, unused) = InvoiceFieldAliases.ReadAccount(entries[i].Extra);
                foreach (var k in unused) unusedAccount.Add(key + "." + k);
                string id = found.TryGetValue(InvoiceFieldAliases.AccountIdentifier.Bt, out var identifier) ? Compact(identifier.Value) : "";
                if (id.Length == 0)
                {
                    warn?.Invoke($"'{key}' entry {position} has no IBAN; skipped.");
                    continue;
                }
                if (positions.TryGetValue(Iban.Compact(id), out int first))
                {
                    info?.Invoke($"e-invoice BG-17: '{key}' entry {position} repeats the account of entry {first} ({LastFour(id)}); written once");
                    continue;
                }
                positions[Iban.Compact(id)] = position;
                accounts.Add(new CreditTransferAccount
                {
                    AccountIdentifier = id,
                    AccountName = found.TryGetValue(InvoiceFieldAliases.AccountName.Bt, out var name) ? name.Value : null,
                    ServiceProviderIdentifier = found.TryGetValue(InvoiceFieldAliases.Bic.Bt, out var bic) ? bic.Value.Replace(" ", "") : null,
                });
            }
            if (accounts.Count > 0) return (accounts, key);
        }
        return (new List<CreditTransferAccount>(), "");
    }

    private static readonly System.Text.RegularExpressions.Regex IbanShape =
        new(@"^[A-Z]{2}[0-9]{2}[A-Z0-9]{11,30}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// BT-81, one code for every account because CII-SR-467 demands it: 58 when each is a valid IBAN, else 30.
    /// An identifier shaped like an IBAN whose check digits fail gets a warning.
    /// </summary>
    private static string CreditTransferCode(IReadOnlyList<CreditTransferAccount> accounts, Action<string>? warn)
    {
        bool sepa = true;
        foreach (var account in accounts)
        {
            if (Iban.IsValid(account.AccountIdentifier)) continue;
            sepa = false;
            if (IbanShape.IsMatch(Iban.Compact(account.AccountIdentifier)))
                warn?.Invoke($"bank account {LastFour(account.AccountIdentifier)} looks like an IBAN but its check digits are wrong; written as an account number with payment means 30.");
        }
        return sepa ? PaymentMeansCode.SepaCreditTransfer : PaymentMeansCode.CreditTransfer;
    }

    /// <summary>The log form of a term value: card number and debited account by their last four characters, an attachment by its size.</summary>
    internal static string Loggable(InvoiceFieldAliases.Term term, string value)
    {
        if (term == InvoiceFieldAliases.SupportingDocumentContent) return $"{value.Length} base64 characters";
        if (term == InvoiceFieldAliases.CardNumber || term == InvoiceFieldAliases.DebitedAccount) return LastFour(value);
        return value;
    }

    private static string Compact(string? value) => new((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static string LastFour(string accountIdentifier)
    {
        string compact = Iban.Compact(accountIdentifier);
        return "…" + (compact.Length <= 4 ? compact : compact[^4..]);
    }

    private static InvoiceTypeCode ResolveInvoiceType(string? code, decimal documentTotal, Action<string>? warn)
    {
        string c = (code ?? "").Trim().TrimStart('0');
        if (c.Length > 0)
        {
            if (int.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && SupportedTypeCodes.Contains(n))
                return (InvoiceTypeCode)n;
            warn?.Invoke($"invoiceTypeCode '{code}' is not a supported UNTDID 1001 code; using 380 (invoice).");
        }
        else if (documentTotal < 0m)
        {
            warn?.Invoke("no invoiceTypeCode and a negative total: treated as a credit note (381) with absolute amounts.");
            return InvoiceTypeCode.CreditNote;
        }
        return InvoiceTypeCode.CommercialInvoice;
    }

    /// <summary>
    /// BR-O-02/03/04: an invoice with a line, allowance or charge in category O carries no seller, buyer or tax
    /// representative VAT identifier (BT-31, BT-48, BT-63); BR-56 makes the tax representative go with its VAT id.
    /// BR-CO-26 still needs a seller identifier: the register number (BT-30) when sent, else the VAT id as BT-29.
    /// </summary>
    private static void ApplyNotSubjectToVat(Invoice inv, Action<string>? warn, Action<string>? info)
    {
        if (!inv.Lines.Any(l => l.VatCategory == VatCategory.NotSubjectToVat)
            && !inv.AllowancesAndCharges.Any(a => a.VatCategory == VatCategory.NotSubjectToVat)) return;

        string? sellerVat = inv.Seller.VatIdentifier;
        if (sellerVat is not null || inv.Buyer.VatIdentifier is not null)
            info?.Invoke("e-invoice VAT category O: seller and buyer VAT identifiers (BT-31, BT-48) left out (BR-O-02)");
        inv.Seller.VatIdentifier = null;
        inv.Buyer.VatIdentifier = null;
        if (inv.SellerTaxRepresentative is not null)
        {
            warn?.Invoke("VAT category O: the seller tax representative (BG-11) is left out, it cannot be written without its VAT identifier (BR-O-02, BR-56).");
            inv.SellerTaxRepresentative = null;
        }

        if (sellerVat is null || inv.Seller.LegalRegistrationIdentifier is not null || inv.Seller.Identifiers.Count > 0) return;
        inv.Seller.Identifiers.Add(new SchemedIdentifier(sellerVat, null));
        warn?.Invoke("VAT category O: the seller VAT identifier is written as seller identifier (BT-29); send the commercial register number as senderLegalRegistrationId (BT-30) instead.");
    }

    /// <summary>UNTDID 5305 category from the export, else S, or E for a 0 % rate.</summary>
    private static VatCategory ResolveCategory(string? category, decimal rate, Action<string>? warn)
    {
        string c = (category ?? "").Trim();
        if (c.Length > 0)
        {
            if (CodeExtensions.TryParseVatCategory(c, out var parsed)) return parsed;
            warn?.Invoke($"vatCategory '{category}' is not a known UNTDID 5305 code; derived from the rate instead.");
        }
        return rate == 0m ? VatCategory.Exempt : VatCategory.StandardRate;
    }

    /// <summary>
    /// BT-151 of a line: its own category; else the invoice's (BT-118) when that fits the line's rate (BR-S-05, BR-E-05,
    /// BR-Z-05, BR-AE-05, BR-IC-05, BR-G-05); else derived from the rate. A header category never moves a line's own rate.
    /// </summary>
    private static VatCategory LineCategory(AxLineItem item, string? headerCategory, decimal rate, Action<string>? warn, Action<string>? info)
    {
        if (!string.IsNullOrWhiteSpace(item.VatCategory) || string.IsNullOrWhiteSpace(headerCategory))
            return ResolveCategory(item.VatCategory, rate, warn);
        var header = ResolveCategory(headerCategory, rate, warn);
        if (!CodeExtensions.TryParseVatCategory(headerCategory.Trim(), out _)) return header;
        bool fits = header switch
        {
            VatCategory.Exempt or VatCategory.ZeroRated or VatCategory.ReverseCharge
                or VatCategory.IntraCommunitySupply or VatCategory.ExportOutsideEu => rate == 0m,
            VatCategory.StandardRate => rate > 0m,
            _ => true,
        };
        if (fits) return header;
        var derived = ResolveCategory(null, rate, warn);
        info?.Invoke($"line '{item.Description}': invoice VAT category (BT-118) {header.ToCode()} does not fit the rate {rate}; {derived.ToCode()} is written.");
        return derived;
    }

    /// <summary>
    /// The rate of a category that has none (E, Z, AE, K, G: 0 % by BR-E-05, BR-Z-05, BR-AE-05, BR-IC-05, BR-G-05): a header
    /// rate inherited by such a line becomes 0, a different rate sent for it is a warning and becomes 0 too.
    /// </summary>
    internal static decimal RateForCategory(VatCategory category, decimal rate, bool ownRate, string where, Action<string>? warn)
    {
        if (category is not (VatCategory.Exempt or VatCategory.ZeroRated or VatCategory.ReverseCharge
                or VatCategory.IntraCommunitySupply or VatCategory.ExportOutsideEu) || rate == 0m) return rate;
        if (ownRate) warn?.Invoke($"{where}: VAT category {category.ToCode()} has the rate 0, not {rate}; 0 is written.");
        return 0m;
    }

    /// <summary>The BT-120 text for a category when the export sends none (the wording of the EN 16931 rule titles).</summary>
    private static string DefaultExemptionReason(VatCategory category) => category switch
    {
        VatCategory.ReverseCharge => "Reverse charge",
        VatCategory.IntraCommunitySupply => "Intra-community supply",
        VatCategory.ExportOutsideEu => "Export outside the EU",
        VatCategory.NotSubjectToVat => "Not subject to VAT",
        _ => "Exempt from VAT",
    };

    /// <summary>A GS1 GLN (scheme 0088) when the value is 13 digits; otherwise null with a warning.</summary>
    private static SchemedIdentifier? Gln(string? value, string field, Action<string>? warn)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) return null;
        if (v.Length == 13 && v.All(char.IsDigit)) return new SchemedIdentifier(v, IdentifierScheme.Gln);
        warn?.Invoke($"{field} '{v}' is not a 13-digit GLN; not written.");
        return null;
    }

    private static string ResolveUnit(string unit, Action<string>? warn)
    {
        if (string.IsNullOrWhiteSpace(unit)) return UnitCode.One;
        if (UnitMap.TryGetValue(unit.Trim(), out var code)) return code;
        // accept a raw UN/ECE Rec 20 code if AX already provides one
        string upper = unit.Trim().ToUpperInvariant();
        if (CodeList.IsUnitCode(upper)) return upper;
        warn?.Invoke($"Unknown unit '{unit}' -> defaulting to C62.");
        return UnitCode.One;
    }

    /// <summary>`{country}{vatId without leading 2 alpha}` — mirrors mapper.ts.</summary>
    /// <summary>
    /// A VAT identifier with its ISO 3166-1 prefix (BR-CO-09): spaces and dots removed, upper case, a prefix the ERP sent
    /// kept, a missing one taken from the party's country (Greece: EL, the prefix of Greek VAT numbers).
    /// </summary>
    internal static string NormalizeVat(string vatId, string country)
    {
        var compact = new string(vatId.Where(c => !char.IsWhiteSpace(c) && c != '.').ToArray()).ToUpperInvariant();
        if (compact.Length >= 2 && char.IsAsciiLetter(compact[0]) && char.IsAsciiLetter(compact[1]))
            return compact;
        return (country == "GR" ? "EL" : country) + compact;
    }

    /// <summary>ISO 3166-1 alpha-2 code for a code or an English/German country name; DE when unknown.</summary>
    public static string ResolveCountry(string country) => ResolveCountry(country, null, "country");

    /// <summary>The same, with a warning when a given value is no country Hive BDC knows (it then writes DE).</summary>
    public static string ResolveCountry(string? country, Action<string>? warn, string field)
    {
        if (string.IsNullOrWhiteSpace(country)) return "DE";
        var c = country.Trim();
        if (c.Length == 2 && CodeList.IsCountryCode(c.ToUpperInvariant())) return c.ToUpperInvariant();
        if (CountryNameMap.TryGetValue(c, out var iso)) return iso;
        if (c.Length == 3 && Alpha3.Value.TryGetValue(c, out var fromAlpha3)) return fromAlpha3;
        warn?.Invoke($"{field} '{c}' is no ISO 3166 code or known country name; DE is written.");
        return "DE";
    }

    // ISO 3166-1 alpha-3 codes (AUT, USA, ...) to alpha-2, from the regions .NET knows.
    private static readonly Lazy<Dictionary<string, string>> Alpha3 = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new System.Globalization.RegionInfo(culture.Name);
                if (region.TwoLetterISORegionName.Length == 2 && CodeList.IsCountryCode(region.TwoLetterISORegionName))
                    map.TryAdd(region.ThreeLetterISORegionName, region.TwoLetterISORegionName);
            }
            catch (ArgumentException) { }
        }
        return map;
    });

    private static string ResolveCurrency(string currency)
    {
        string c = (currency ?? "").Trim().ToUpperInvariant();
        return CodeList.IsCurrencyCode(c) ? c : "EUR";
    }

    /// <summary>
    /// BT-20 payment terms: the net due date AND every cash discount (Skonto) the ERP offers.
    /// The readable lines ("Zahlbar ohne Abzug bis ...", "Bei Zahlung bis ... 2 % Skonto") go
    /// into the free text; each discount is also added as a <see cref="CashDiscount"/>, which
    /// the writer renders in the XRechnung syntax (#SKONTO#TAGE=n#PROZENT=p.pp#) so a
    /// receiver's software can apply it. Without this, the receiver saw only the net date while
    /// the PDF promised a discount (customer report, 2026-09-10).
    /// </summary>
    private static void AddPaymentTerms(Invoice inv, AxDocument data, DateTime issueDate, Action<string>? warn)
    {
        var dueDate = ParseDate(data.DueDate);
        var lines = new List<string>();

        string netText = !string.IsNullOrWhiteSpace(data.PaymentTermsText)
            ? data.PaymentTermsText.Trim()
            : dueDate.HasValue ? $"Zahlbar ohne Abzug bis {dueDate.Value:dd.MM.yyyy}" : "";
        // A non-empty description is required: an empty <ram:Description/> violates
        // PEPPOL-EN16931-R008 ("Document MUST not contain empty elements").
        if (dueDate.HasValue || netText.Length > 0)
            lines.Add(netText.Length > 0 ? netText : "Zahlbar ohne Abzug");

        foreach (var d in data.EffectiveCashDiscounts())
        {
            var date = ParseDate(d.Date);
            int? days = d.Days > 0 ? d.Days : date.HasValue ? Math.Max(0, (date.Value.Date - issueDate.Date).Days) : null;
            // A credit note exports the discount with the document's sign; the e-invoice carries it positive.
            decimal discountAmount = Math.Abs(d.Amount);
            decimal percentValue = Math.Abs(d.Percent);
            if (percentValue == 0m && discountAmount == 0m)
            {
                warn?.Invoke($"cash discount until {d.Date} has neither a percentage nor an amount; skipped.");
                continue;
            }
            if (percentValue == 0m)
            {
                // AX 2009 journals carry the discount amount and date, not the percent: derive it
                // from the gross total so the text and the #SKONTO# term carry the real rate.
                decimal gross = Math.Abs(inv.CalculateTotals().TaxInclusiveAmount);
                if (gross > 0m) percentValue = Math.Round(discountAmount / gross * 100m, 2, MidpointRounding.AwayFromZero);
            }
            if (days is null)
            {
                warn?.Invoke($"cash discount ({percentValue} %) has no date and no day count; skipped.");
                continue;
            }
            string amount = discountAmount > 0m ? $" ({discountAmount.ToString("0.00", CultureInfo.InvariantCulture)} {inv.Currency})" : "";
            string percent = percentValue.ToString("0.##", CultureInfo.InvariantCulture);
            lines.Add(date.HasValue
                ? $"Bei Zahlung bis {date.Value:dd.MM.yyyy} {percent} % Skonto{amount}"
                : $"Bei Zahlung innerhalb von {days} Tagen {percent} % Skonto{amount}");
            if (percentValue > 0m)
                inv.CashDiscounts.Add(new CashDiscount { Days = days.Value, Percent = percentValue });
        }

        inv.PaymentTerms = lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>A decimal from an optional JSON text; unparsable text is warned about and ignored.</summary>
    private static decimal Decimal(string? s, string what, Action<string>? warn)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0m;
        s = s.Trim();
        if (TolerantDecimalConverter.TryParseNumber(s, out var d)) return d;
        warn?.Invoke($"{what} '{s}' is not a number; ignored.");
        return 0m;
    }

    private static DateTime? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        // The documented formats first: the invariant culture reads "05.03.2026" month first (2026-05-03).
        if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d.Date;
        // An ISO date with a time (AX and D365 export "2026-11-20T00:00:00"); nothing that could be read day or month first.
        if (s.Length > 10 && s[4] == '-' && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out d))
            return d.Date;
        return null;
    }

    private static readonly string[] DateFormats = { "yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "yyyy/MM/dd", "yyyyMMdd" };

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    // mirror of resolveCountryCode() in mapper.ts
    private static readonly Dictionary<string, string> CountryNameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["germany"] = "DE", ["deutschland"] = "DE",
        ["turkey"] = "TR", ["türkiye"] = "TR",
        ["austria"] = "AT", ["österreich"] = "AT",
        ["switzerland"] = "CH", ["schweiz"] = "CH",
        ["france"] = "FR", ["frankreich"] = "FR",
        ["netherlands"] = "NL", ["niederlande"] = "NL",
        ["belgium"] = "BE", ["belgien"] = "BE",
        ["italy"] = "IT", ["italien"] = "IT",
        ["spain"] = "ES", ["spanien"] = "ES",
        ["portugal"] = "PT",
        ["poland"] = "PL", ["polen"] = "PL",
        ["czech republic"] = "CZ", ["tschechien"] = "CZ",
        ["denmark"] = "DK", ["dänemark"] = "DK",
        ["sweden"] = "SE", ["schweden"] = "SE",
        ["norway"] = "NO", ["norwegen"] = "NO",
        ["finland"] = "FI", ["finnland"] = "FI",
        ["ireland"] = "IE", ["irland"] = "IE",
        ["united kingdom"] = "GB", ["großbritannien"] = "GB",
        ["united states"] = "US",
        ["luxembourg"] = "LU", ["luxemburg"] = "LU",
        ["greece"] = "GR", ["griechenland"] = "GR",
        ["hungary"] = "HU", ["ungarn"] = "HU",
        ["romania"] = "RO", ["rumänien"] = "RO",
        ["bulgaria"] = "BG", ["bulgarien"] = "BG",
        ["croatia"] = "HR", ["kroatien"] = "HR",
        ["slovakia"] = "SK", ["slowakei"] = "SK",
        ["slovenia"] = "SI", ["slowenien"] = "SI",
        ["estonia"] = "EE", ["estland"] = "EE",
        ["latvia"] = "LV", ["lettland"] = "LV",
        ["lithuania"] = "LT", ["litauen"] = "LT",
        ["malta"] = "MT",
        ["cyprus"] = "CY", ["zypern"] = "CY",
    };
}
