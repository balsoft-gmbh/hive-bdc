using System.Globalization;
using System.Text.RegularExpressions;
using Balsoft.Hive.BDC.Documents.Word;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// The values a customer's letterhead is filled with, from the reworked invoice. Field names (all optional in a
/// layout): ArchiveNo, Number, Title, DebtorNo, PostingDate, InvoiceDate, Initials, InvoiceDateInitials, ProjectNo,
/// CustomerNo, OnSiteName/Phone/Email, ContactName/Phone/Email, Recipient, OrderNo, YourOrder, YourReference,
/// CustomerOrderNo, ContractNo, TenderNo, PeriodStart, PeriodEnd, CustomerContactName/Phone/Email, BuyerReference,
/// EInvoiceTo (the e-invoice address, else the customer contact's e-mail), EInvoiceFormat (XRechnung, ZUGFeRD or empty),
/// SerialRange, DeliveryDate, AcceptanceDate, Subject, DueDate, Net, Vat, Gross, PaidNet, PaidVat, PaidVatRate (empty when
/// the deductions have different rates), PaidGross (the sum of the deductions, BT-113), RemainingGross, SellerName,
/// PaymentTerms, VatNote, BuyerVatNote, SellerVatNote, Remark (its bold words with {{Remark:rich}}), DueDateUnlessRemark (the
/// due date, empty when the remark names it); lists
/// Positions (Position.No, Position.Number, Position.Title, Position.Description, Position.Quantity, Position.Unit,
/// Position.UnitPrice, Position.QuantityText ("240 Stück", empty for a quantity of 1 or less), Position.UnitPriceExact (two
/// to four decimals, as in the e-invoice), Position.Net, Position.VatRate), VatRates (VatRate.Rate "19,0", VatRate.RateExact "19,00", VatRate.RateShort "19", VatRate.Net, VatRate.Vat) and
/// Deductions (Deduction.Ordinal, Deduction.Kind, Deduction.Number, Deduction.Date, Deduction.PaymentDate,
/// Deduction.Net, Deduction.VatRate, Deduction.Vat, Deduction.Gross). Amounts and dates are set as German invoices
/// print them.
/// </summary>
public static partial class InvoiceLayout
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public static LayoutScope Data(ReworkDraft draft, InvoiceView printed, P2PlusCompany? company)
    {
        var d = new LayoutScope();
        d["ArchiveNo"] = printed.InvoiceNo;
        d["Number"] = printed.NumberPrinted.Length > 0 ? printed.NumberPrinted : printed.InvoiceNo;
        d["Title"] = draft.Title;
        d["DebtorNo"] = printed.DebtorNo;
        d["PostingDate"] = Date(draft.PostingDate);
        d["InvoiceDate"] = Date(draft.Date);
        d["Initials"] = draft.Initials.Trim();
        d["InvoiceDateInitials"] = Date(draft.Date) + (draft.Initials.Trim().Length > 0 ? "/" + draft.Initials.Trim() : "");
        d["ProjectNo"] = printed.ProjectNo;
        d["CustomerNo"] = printed.CustomerNo;
        var onSite = draft.OnSite ?? new DraftContact { Name = printed.OnSite.Name, Phone = printed.OnSite.Phone, Email = printed.OnSite.Email };
        var contact = draft.Contact ?? new DraftContact { Name = printed.Contact.Name, Phone = printed.Contact.Phone, Email = printed.Contact.Email };
        d["OnSiteName"] = onSite.Name.Trim();
        d["OnSitePhone"] = onSite.Phone.Trim();
        d["OnSiteEmail"] = onSite.Email.Trim();
        d["ContactName"] = contact.Name.Trim();
        d["ContactPhone"] = contact.Phone.Trim();
        d["ContactEmail"] = contact.Email.Trim();
        d["Recipient"] = string.Join("\n", draft.Recipient.Select(l => l.TrimEnd()));
        d["OrderNo"] = printed.OrderNo;
        d["YourOrder"] = draft.YourOrder;
        d["YourReference"] = draft.YourReference;
        d["CustomerOrderNo"] = draft.CustomerOrderNo.Trim();
        d["ContractNo"] = draft.ContractNo.Trim();
        d["TenderNo"] = draft.TenderNo.Trim();
        d["PeriodStart"] = Date(draft.PeriodStart);
        d["PeriodEnd"] = Date(draft.PeriodEnd);
        d["CustomerContactName"] = draft.CustomerContact?.Name.Trim() ?? "";
        d["CustomerContactPhone"] = draft.CustomerContact?.Phone.Trim() ?? "";
        d["CustomerContactEmail"] = draft.CustomerContact?.Email.Trim() ?? "";
        d["BuyerReference"] = draft.BuyerReference.Trim();
        string address = draft.BuyerEInvoiceAddress.Trim();
        d["EInvoiceTo"] = address.Length > 0 ? address : draft.CustomerContact?.Email.Trim() ?? "";
        d["EInvoiceFormat"] = draft.EInvoiceFormat switch { EInvoiceExport.XRechnung => "XRechnung", EInvoiceExport.Zugferd => "ZUGFeRD", _ => "" };
        d["SerialRange"] = printed.SerialRange;
        d["DeliveryDate"] = Date(printed.DeliveryDate);
        d["AcceptanceDate"] = Date(draft.AcceptanceDate);
        d["Subject"] = string.Join("\n", draft.Subject.Select(l => l.TrimEnd()));
        d["DueDate"] = Date(draft.DueDate);
        d["Remark"] = draft.Remark.Replace("\r\n", "\n").Trim();
        d["DueDateUnlessRemark"] = draft.DueDate is { } due && Names(draft.Remark, due) ? "" : Date(draft.DueDate);
        d["PaymentTerms"] = draft.PaymentTerms.Trim();
        (d["VatNote"], d["BuyerVatNote"], d["SellerVatNote"]) = InvoiceImport.PrintedVatNotes(draft, company?.Seller.GetValueOrDefault("BT-31") ?? "");
        d["SellerName"] = company?.Seller.GetValueOrDefault("BT-27") ?? "";

        int number = 0;
        var byRate = new SortedDictionary<decimal, decimal>(Comparer<decimal>.Create((a, b) => b.CompareTo(a)));
        foreach (var p in draft.Positions.Where(p => p.Included))
        {
            number++;
            var item = d.Add("Positions");
            item["Position.No"] = number.ToString(CultureInfo.InvariantCulture) + ".0";
            item["Position.Number"] = number.ToString(CultureInfo.InvariantCulture);
            item["Position.Title"] = p.Text.Trim();
            var lines = PrintLines(p.Description, p.DescriptionLayout);
            item["Position.Description"] = string.Join("\n", lines.Select(l => l.Text));
            item.Formats["Position.Description"] = lines.Select(l => l.Align.Length == 0 && l.Tabs.Count == 0 ? null : new LineFormat(l.Align, l.Tabs)).ToList();
            item["Position.Quantity"] = Amount(p.Quantity);
            item["Position.Unit"] = p.Unit.Trim();
            item["Position.UnitPrice"] = Amount(EInvoiceExport.UnitPriceFor(p));
            item["Position.QuantityText"] = QuantityText(p);
            item["Position.UnitPriceExact"] = EInvoiceExport.UnitPriceFor(p).ToString("#,##0.00##", German);
            item["Position.Net"] = Amount(p.Total);
            item["Position.VatRate"] = Rate(p.VatRate);
            byRate[p.VatRate] = byRate.GetValueOrDefault(p.VatRate) + p.Total;
        }
        decimal net = 0, vat = 0;
        foreach (var (rate, rateNet) in byRate)
        {
            decimal rateVat = Round(rateNet * rate / 100m);
            var item = d.Add("VatRates");
            item["VatRate.Rate"] = Rate(rate);
            item["VatRate.RateExact"] = Amount(rate);
            item["VatRate.RateShort"] = rate.ToString("0.##", German);
            item["VatRate.Net"] = Amount(rateNet);
            item["VatRate.Vat"] = Amount(rateVat);
            net += rateNet;
            vat += rateVat;
        }
        if (byRate.Count == 0) d.Lists["VatRates"] = [];
        d["Net"] = Amount(net);
        d["Vat"] = Amount(vat);
        d["Gross"] = Amount(net + vat);

        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        decimal paidNet = 0, paidVat = 0;
        var paidRates = new HashSet<string>();
        d.Lists["Deductions"] = [];
        foreach (var block in draft.Deductions.Where(b => b.Included))
        {
            string kind = KindText(block.Kind);
            ordinals[kind] = ordinals.GetValueOrDefault(kind) + 1;
            var item = d.Add("Deductions");
            item["Deduction.Ordinal"] = ordinals[kind].ToString(CultureInfo.InvariantCulture);
            item["Deduction.Kind"] = kind;
            item["Deduction.Number"] = block.NumberPrinted.Length > 0 ? block.NumberPrinted : block.InvoiceNo;
            item["Deduction.Date"] = Date(block.Date);
            item["Deduction.PaymentDate"] = string.Join(", ", block.Payments.Where(x => x.Date is not null).Select(x => x.Date!.Value).Order().Select(x => Date(x)));
            item["Deduction.Net"] = Amount(block.Net);
            item["Deduction.VatRate"] = block.Net == 0 ? "" : WholeRate(block.Vat / block.Net * 100m);
            item["Deduction.Vat"] = Amount(block.Vat);
            item["Deduction.Gross"] = Amount(block.Net + block.Vat);
            paidNet += block.Net;
            paidVat += block.Vat;
            if (block.Net != 0 || block.Vat != 0) paidRates.Add(item.Fields["Deduction.VatRate"]);
        }
        bool paid = d.Lists["Deductions"].Count > 0;
        d["PaidNet"] = paid ? Amount(paidNet) : "";
        d["PaidVat"] = paid ? Amount(paidVat) : "";
        d["PaidGross"] = paid ? Amount(paidNet + paidVat) : "";
        d["PaidVatRate"] = paidRates.Count == 1 ? paidRates.Single() : "";
        d["RemainingGross"] = Amount(net + vat - paidNet - paidVat);
        return d;
    }

    /// <summary>
    /// The description's lines, each with the format P2Plus gave it: a line takes the format of the next stored line
    /// with the same text; an edited line takes the format of the stored line in its place. Blank lines print as they
    /// are, so the clerk decides the spacing.
    /// </summary>
    public static List<DescriptionLine> PrintLines(string description, IReadOnlyList<DescriptionLine> layout)
    {
        string text = description.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.Trim().Length == 0) return [];
        var lines = text.Split('\n');
        var result = new List<DescriptionLine>();
        int cursor = 0;
        foreach (var line in lines)
        {
            int match = -1;
            for (int j = cursor; j < layout.Count; j++)
                if (Same(layout[j].Text, line)) { match = j; break; }
            if (match < 0 && cursor < layout.Count && layout[cursor].Text.Trim().Length > 0 && !lines.Any(l => Same(layout[cursor].Text, l)))
                match = cursor;
            if (match >= 0)
            {
                result.Add(layout[match] with { Text = line.TrimEnd() });
                cursor = match + 1;
            }
            else result.Add(new DescriptionLine(line.TrimEnd(), "", []));
        }
        return result;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);

    public static string KindText(string kind) => kind switch
    {
        "prepayment" => "Anzahlungsrechnung",
        "invoice" => "Teilschlussrechnung",
        "correction" => "Rechnungskorrektur",
        _ => "Rechnung",
    };

    /// <summary>
    /// The PDF of the draft in the company's letterhead: filled, drawn by Hive BDC's renderer. Problems stop the print
    /// (layout unreadable, something the renderer cannot draw, a required value missing); warnings are shown.
    /// </summary>
    public static ExportResult Pdf(byte[] layout, ReworkDraft draft, InvoiceView printed, P2PlusCompany company)
    {
        var problems = Required(draft, printed);
        if (problems.Count > 0) return new ExportResult(null, "", "", problems.Select(p => p.Text).ToList(), []);
        var filled = LayoutTemplate.Fill(layout, Data(draft, printed, company));
        var warnings = filled.Warnings.ToList();
        if (draft.Remark.Trim().Length > 0 && !LayoutTemplate.Names(layout).Contains("Remark"))
            warnings.Add("The layout has no field {{Remark:rich}}; the remark is in the e-invoice but not on the PDF.");
        if (filled.Problems.Count > 0) return new ExportResult(null, "", "", filled.Problems, warnings);
        WordRenderResult rendered;
        using (var ms = new MemoryStream(filled.Docx)) rendered = DocxPdfRenderer.Render(ms, printed.NumberPrinted);
        warnings.AddRange(rendered.MissingFonts.Select(f => $"Font {f} is not installed; {SystemFontResolver.FallbackFamily} is used."));
        if (rendered.Unsupported.Count > 0)
            return new ExportResult(null, "", "", rendered.Unsupported.Select(u => "The PDF cannot draw: " + u).ToList(), warnings);
        return new ExportResult(rendered.Pdf, EInvoiceExport.FileStem(printed) + ".pdf", "application/pdf", [], warnings);
    }

    /// <summary>The values an invoice cannot be printed without.</summary>
    public static List<EditorMessage> Required(ReworkDraft draft, InvoiceView printed)
    {
        var problems = new List<EditorMessage>();
        if ((printed.NumberPrinted.Length > 0 ? printed.NumberPrinted : printed.InvoiceNo).Trim().Length == 0) problems.Add(new("printNoNumber", "The invoice has no number."));
        if (draft.Date is null) problems.Add(new("dateMissing", "The invoice date is missing."));
        if (draft.Recipient.All(l => l.Trim().Length == 0)) problems.Add(new("printNoRecipient", "The recipient is missing."));
        return problems;
    }

    [GeneratedRegex(@"(?<!\d)([0-9]{1,2})\.\s?([0-9]{1,2})\.\s?([0-9]{4}|[0-9]{2})(?!\d)")]
    private static partial Regex TypedDate();

    private static bool Names(string text, DateOnly date) => TypedDate().Matches(text).Any(m =>
        int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) == date.Day && int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) == date.Month
        && int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) % 100 == date.Year % 100);

    private static string Date(DateOnly? date) => date?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "";

    private static string Amount(decimal value) => value.ToString("#,##0.00", German);

    /// <summary>Quantity and unit of a position of more than one; a correction's negative quantity counts by its size.</summary>
    private static string QuantityText(DraftPosition p)
        => Math.Abs(p.Quantity) > 1m ? (p.Quantity.ToString("#,##0.####", German) + " " + p.Unit.Trim()).TrimEnd() : "";

    /// <summary>A VAT rate with one decimal, as in the totals: "19,0".</summary>
    private static string Rate(decimal rate) => rate.ToString("0.0", German);

    /// <summary>A VAT rate as in the deduction blocks: "19", or "7,5" when it has decimals.</summary>
    private static string WholeRate(decimal rate)
    {
        decimal r = Math.Round(rate, 1, MidpointRounding.AwayFromZero);
        return r == Math.Round(r) ? ((int)r).ToString(CultureInfo.InvariantCulture) : r.ToString("0.0", German);
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}