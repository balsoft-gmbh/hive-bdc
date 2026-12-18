namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A position of the reworked invoice. Edited and added positions get their total and VAT recalculated.</summary>
public sealed class DraftPosition
{
    public int Position { get; set; }
    public string Text { get; set; } = "";
    public decimal Quantity { get; set; }
    public string Unit { get; set; } = "";
    public decimal UnitPrice { get; set; }

    /// <summary>The line's amount when it is given and the unit price follows from the quantity (an import that asks for the quantity).</summary>
    public decimal? FixedNet { get; set; }
    public decimal Total { get; set; }
    public decimal VatRate { get; set; }
    public decimal Vat { get; set; }
    public string ArticleNo { get; set; } = "";

    /// <summary>The long text printed under the position (BT-154). P2Plus rarely has it; the clerk types it.</summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// The long text's lines as P2Plus sets them (alignment, tab stops, blank lines). The print takes each line's format
    /// from here by its text, so an edited description keeps the layout of the lines it still has.
    /// </summary>
    public List<DescriptionLine> DescriptionLayout { get; set; } = [];

    /// <summary>Where the position comes from: <see cref="ReworkEngine.FromP2Plus"/>, <see cref="ReworkEngine.FromOrder"/> or <see cref="ReworkEngine.Manual"/>.</summary>
    public string Source { get; set; } = ReworkEngine.FromP2Plus;

    /// <summary>False when the position is left out of the reworked invoice.</summary>
    public bool Included { get; set; } = true;

    /// <summary>The rule that set <see cref="Included"/> (R1 for Anzahlung lines); null when the clerk decided.</summary>
    public string? Rule { get; set; }

    /// <summary>Set by the editor when quantity, price or rate changed; total and VAT are then recalculated.</summary>
    public bool Edited { get; set; }
}

/// <summary>A contact printed in the header (P2Plus proposes it, the clerk may change it).</summary>
public sealed class DraftContact
{
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
}

/// <summary>A payment received on an earlier invoice, typed in by the clerk (P2Plus holds no payment receipts).</summary>
public sealed class PaymentEntry
{
    public DateOnly? Date { get; set; }
    public decimal? Amount { get; set; }
}

/// <summary>An earlier invoice deducted from this one (rule R3), with its payments (rule R4).</summary>
public sealed class DeductionBlock
{
    public string InvoiceNo { get; set; } = "";
    public string NumberPrinted { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateOnly? Date { get; set; }
    public decimal Net { get; set; }
    public decimal Vat { get; set; }
    public decimal Gross { get; set; }
    public bool Included { get; set; } = true;
    public List<PaymentEntry> Payments { get; set; } = [];

    /// <summary>The deduction line names an invoice P2Plus does not have.</summary>
    public bool Unresolved { get; set; }
}

public sealed class DraftTotals
{
    public decimal PositionsNet { get; set; }
    public decimal PositionsVat { get; set; }
    public decimal DeductionsNet { get; set; }
    public decimal DeductionsVat { get; set; }

    /// <summary>BT-113, the sum of the amounts already paid.</summary>
    public decimal DeductionsGross { get; set; }
    public decimal RemainingNet { get; set; }
    public decimal RemainingVat { get; set; }
    public decimal RemainingGross { get; set; }
    public decimal BookedGross { get; set; }
    public decimal Difference { get; set; }

    /// <summary>Set when the remaining amount differs from the P2Plus booking by more than <see cref="ReworkEngine.Tolerance"/>.</summary>
    public string? Warning { get; set; }
}

/// <summary>The reworked invoice the clerk edits and saves.</summary>
public sealed class ReworkDraft
{
    public const int CurrentShape = 1;

    public int Shape { get; set; } = CurrentShape;
    public string InvoiceNo { get; set; } = "";

    /// <summary>The P2Plus order (AUFTRAG); position texts are carried forward between invoices of one order.</summary>
    public string OrderNo { get; set; } = "";

    /// <summary>Save counter; a save with an older version is refused (two windows on one invoice).</summary>
    public long Version { get; set; }
    public string Title { get; set; } = "";
    public DateOnly? Date { get; set; }
    public DateOnly? PostingDate { get; set; }
    public DateOnly? AcceptanceDate { get; set; }

    /// <summary>The buyer's order as P2Plus prints it ("PO 7 vom 02.11.2025"); BT-13 is sent without the date.</summary>
    public string YourOrder { get; set; } = "";
    public string YourReference { get; set; } = "";

    /// <summary>The buyer's second order number. EN 16931 has no term for it (BT-14 is the seller's own), so it goes into the note.</summary>
    public string CustomerOrderNo { get; set; } = "";

    /// <summary>BT-12. Not in P2Plus; typed by the clerk.</summary>
    public string ContractNo { get; set; } = "";

    /// <summary>BT-17. Not in P2Plus; typed by the clerk.</summary>
    public string TenderNo { get; set; } = "";

    /// <summary>BT-73 and BT-74, the service period; one of the two is enough. Typed by the clerk, or the month of an imported file.</summary>
    public DateOnly? PeriodStart { get; set; }
    public DateOnly? PeriodEnd { get; set; }

    /// <summary>BT-10: the buyer's reference, for a public buyer the Leitweg-ID. Not in P2Plus; typed by the clerk.</summary>
    public string BuyerReference { get; set; } = "";

    /// <summary>BT-49: the buyer's electronic address for e-invoices. Not in P2Plus; typed by the clerk.</summary>
    public string BuyerEInvoiceAddress { get; set; } = "";

    /// <summary>The e-invoice the buyer gets, only printed: xrechnung, zugferd or empty for no print.</summary>
    public string EInvoiceFormat { get; set; } = "";

    /// <summary>BG-24: the files the e-invoice carries.</summary>
    public List<DraftAttachment> Attachments { get; set; } = [];

    /// <summary>BT-151 for the positions at 0 %: AE reverse charge, E exempt, K intra-community supply, G export, O outside VAT; empty: not said.</summary>
    public string VatCategory { get; set; } = "";

    /// <summary>BT-48: the buyer's VAT ID, which reverse charge needs.</summary>
    public string BuyerVatId { get; set; } = "";

    /// <summary>The VAT lines an imported file prints under the totals, word for word.</summary>
    public string VatNote { get; set; } = "";
    public string BuyerVatNote { get; set; } = "";
    public string SellerVatNote { get; set; } = "";

    /// <summary>BT-20 as the letterhead prints it; empty: the e-invoice writes the due date as text.</summary>
    public string PaymentTerms { get; set; } = "";

    /// <summary>A text below the remaining amount, with bold words between ** and **; the e-invoice has it in the note (BT-22).</summary>
    public string Remark { get; set; } = "";

    /// <summary>BT-9: when payment is due. Proposed from P2Plus (VALUTADATUM), which often has none.</summary>
    public DateOnly? DueDate { get; set; }
    public List<string> Subject { get; set; } = [];
    public List<string> Recipient { get; set; } = [];

    /// <summary>The clerk's initials printed after the invoice date ("14.04.2026/sci"); empty prints the date alone.</summary>
    public string Initials { get; set; } = "";

    /// <summary>The contacts printed in the header; null on a draft saved before they were editable (the P2Plus ones print).</summary>
    public DraftContact? OnSite { get; set; }
    public DraftContact? Contact { get; set; }

    /// <summary>BT-56 to BT-58: the buyer's contact. Not in P2Plus; typed by the clerk.</summary>
    public DraftContact? CustomerContact { get; set; }
    public List<DraftPosition> Positions { get; set; } = [];
    public List<DeductionBlock> Deductions { get; set; } = [];
    public DraftTotals Totals { get; set; } = new();

    /// <summary>The same draft for a print that names another e-invoice format: the PDF inside a ZUGFeRD file is one.</summary>
    internal ReworkDraft PrintedAs(string format)
    {
        var copy = (ReworkDraft)MemberwiseClone();
        copy.EInvoiceFormat = format;
        return copy;
    }
}

/// <summary>
/// Turns a printed P2Plus invoice into the proposed rework and keeps its totals right. It proposes; the clerk can change
/// everything. The remaining amount is compared with the P2Plus booking and only warns (decision 2026-12-03).
/// </summary>
public static class ReworkEngine
{
    public const decimal Tolerance = 0.01m;
    public const string FromP2Plus = "p2plus";
    public const string FromOrder = "order";
    public const string Manual = "manual";
    public const int MaxDescription = 20000;

    /// <summary>The proposed draft; its invoice date is the P2Plus invoice date (DATUM), never the posting date.</summary>
    /// <param name="previous">The newest saved rework of another invoice of the same order: its position texts are proposed again.</param>
    public static ReworkDraft Propose(InvoiceView printed, IReadOnlyDictionary<string, InvoiceView?> referenced, ReworkDraft? previous = null)
    {
        var draft = new ReworkDraft
        {
            InvoiceNo = printed.InvoiceNo,
            OrderNo = printed.OrderKey,
            Title = TitleFor(printed),
            Date = printed.Date,
            PostingDate = printed.PostingDate,
            AcceptanceDate = printed.AcceptanceDate,
            DueDate = printed.ValueDate < printed.Date ? null : printed.ValueDate,
            YourOrder = printed.YourOrder,
            YourReference = printed.YourReference,
            Subject = printed.Subject.ToList(),
            Recipient = printed.Recipient.ToList(),
            OnSite = new DraftContact { Name = printed.OnSite.Name, Phone = printed.OnSite.Phone, Email = printed.OnSite.Email },
            Contact = new DraftContact { Name = printed.Contact.Name, Phone = printed.Contact.Phone, Email = printed.Contact.Email },
        };

        foreach (var p in printed.Positions)
        {
            bool deduction = IsDeduction(p);
            var (description, layout) = deduction ? ("", []) : ProposedText(p, previous, printed.OrderPositions);
            draft.Positions.Add(new DraftPosition
            {
                Position = p.Position, Text = p.Text, Quantity = p.Quantity, Unit = p.Unit, UnitPrice = p.UnitPrice,
                Total = p.Total, VatRate = p.VatRate, Vat = p.Vat, ArticleNo = p.ArticleNo,
                Description = description, DescriptionLayout = layout,
                Included = !deduction, Rule = deduction ? "R1" : null,
            });
        }

        foreach (var group in printed.Positions.Where(IsDeduction).GroupBy(p => ReferencedInvoiceNo(p), StringComparer.OrdinalIgnoreCase))
        {
            referenced.TryGetValue(group.Key, out var earlier);
            decimal net = -group.Sum(p => p.Total), vat = -group.Sum(p => p.Vat);
            draft.Deductions.Add(new DeductionBlock
            {
                InvoiceNo = group.Key,
                NumberPrinted = earlier?.NumberPrinted ?? "",
                Kind = earlier?.Kind ?? "",
                Date = earlier?.Date,
                Net = net,
                Vat = vat,
                Gross = net + vat,
                Unresolved = earlier is null,
            });
        }

        Recalculate(draft, printed.Gross);
        return draft;
    }

    /// <summary>
    /// The long text a position starts with: its own P2Plus text, else the clerk's text from the newest saved rework of
    /// the same order, else the long text of the order position it comes from.
    /// </summary>
    private static (string Description, List<DescriptionLine> Layout) ProposedText(PrintedPosition p, ReworkDraft? previous,
        IReadOnlyList<PrintedPosition> orderPositions)
    {
        if (p.Reference.Length > 0) return (PrintedText(p), p.ReferenceLines.ToList());
        string carried = DescriptionFrom(previous, p.Text);
        if (carried.Length > 0) return (carried, LayoutFrom(previous, p.Text));
        var order = p.OrderPosition > 0 ? orderPositions.FirstOrDefault(o => o.Position == p.OrderPosition) : null;
        return order is { Reference.Length: > 0 } ? (PrintedText(order), order.ReferenceLines.ToList()) : ("", []);
    }

    /// <summary>
    /// Recalculates edited positions and all totals; the booking is the P2Plus gross amount. An Anzahlung line (R1) is a
    /// deduction block and never counts as a position, also in a draft saved before it was hidden.
    /// </summary>
    public static void Recalculate(ReworkDraft draft, decimal bookedGross)
    {
        foreach (var p in draft.Positions.Where(p => p.Rule == "R1")) p.Included = false;
        foreach (var p in draft.Positions.Where(p => p.Edited || p.Source != FromP2Plus))
        {
            if (p.FixedNet is { } net) p.UnitPrice = PriceFor(net, p.Quantity);
            p.Total = p.FixedNet ?? Round(p.Quantity * p.UnitPrice);
            p.Vat = Round(p.Total * p.VatRate / 100m);
        }
        var t = draft.Totals = new DraftTotals { BookedGross = bookedGross };
        foreach (var p in draft.Positions.Where(p => p.Included))
        {
            t.PositionsNet += p.Total;
            t.PositionsVat += p.Vat;
        }
        foreach (var d in draft.Deductions.Where(d => d.Included))
        {
            t.DeductionsNet += d.Net;
            t.DeductionsVat += d.Vat;
        }
        t.DeductionsGross = t.DeductionsNet + t.DeductionsVat;
        t.RemainingNet = t.PositionsNet - t.DeductionsNet;
        t.RemainingVat = t.PositionsVat - t.DeductionsVat;
        t.RemainingGross = Round(t.RemainingNet + t.RemainingVat);
        t.Difference = t.RemainingGross - bookedGross;
        t.Warning = Math.Abs(t.Difference) > Tolerance
            ? string.Format(InvoiceCulture, "The remaining amount {0:N2} differs from the P2Plus booking {1:N2} by {2:N2}.",
                t.RemainingGross, bookedGross, t.Difference)
            : null;
    }

    /// <summary>The shortest unit price, of two to eight decimals, that gives the amount again; 0 without a quantity.</summary>
    private static decimal PriceFor(decimal net, decimal quantity)
    {
        if (quantity == 0m) return 0m;
        decimal price = 0m;
        for (int decimals = 2; decimals <= 8; decimals++)
        {
            price = Math.Round(net / quantity, decimals, MidpointRounding.AwayFromZero);
            if (Round(quantity * price) == net) break;
        }
        return price;
    }

    /// <summary>The first description in <paramref name="earlier"/> of a position with the same text (trimmed, case ignored).</summary>
    public static string DescriptionFrom(ReworkDraft? earlier, string text)
    {
        string key = text.Trim();
        if (earlier is null || key.Length == 0) return "";
        return earlier.Positions.FirstOrDefault(p => p.Description.Trim().Length > 0
            && string.Equals(p.Text.Trim(), key, StringComparison.OrdinalIgnoreCase))?.Description ?? "";
    }

    /// <summary>
    /// The long text as the clerk starts from it: P2Plus's lines with the blank lines it has before and after the text,
    /// because the print shows them (they set the spacing); the clerk removes what should not print.
    /// </summary>
    public static string PrintedText(PrintedPosition p)
        => p.ReferenceLines.Count > 0 ? string.Join("\n", p.ReferenceLines.Select(l => l.Text)) : p.Reference;

    /// <summary>The line layout that goes with <see cref="DescriptionFrom"/>.</summary>
    public static List<DescriptionLine> LayoutFrom(ReworkDraft? earlier, string text)
    {
        string key = text.Trim();
        if (earlier is null || key.Length == 0) return [];
        return earlier.Positions.FirstOrDefault(p => p.Description.Trim().Length > 0
            && string.Equals(p.Text.Trim(), key, StringComparison.OrdinalIgnoreCase))?.DescriptionLayout.ToList() ?? [];
    }

    /// <summary>
    /// What is wrong with the positions the editor sends: a P2Plus position must exist in P2Plus with that number,
    /// numbers are unique, texts stay within <see cref="MaxDescription"/>. Empty when the draft can be saved.
    /// </summary>
    public static List<EditorMessage> CheckPositions(ReworkDraft draft, InvoiceView printed)
    {
        var problems = new List<EditorMessage>();
        var known = printed.Positions.Select(p => p.Position).ToHashSet();
        foreach (var p in draft.Positions)
        {
            if (p.Source is not (FromP2Plus or FromOrder or Manual))
                problems.Add(new("positionSource", $"Position {p.Position}: unknown source '{p.Source}'.", ("position", $"{p.Position}"), ("source", p.Source)));
            else if (p.Source == FromP2Plus && !known.Contains(p.Position))
                problems.Add(new("positionNotInP2Plus", $"Position {p.Position} is not on invoice {printed.InvoiceNo} in P2Plus.", ("position", $"{p.Position}"), ("number", printed.InvoiceNo)));
            if (p.Rule == "R1" && p.Included)
                problems.Add(new("deductionAsPosition", $"Position {p.Position} deducts an earlier invoice and cannot be a position on the invoice.", ("position", $"{p.Position}")));
            if (p.Description.Length > MaxDescription)
                problems.Add(new("positionTooLong", $"Position {p.Position}: the text is longer than {MaxDescription} characters.", ("position", $"{p.Position}"), ("max", $"{MaxDescription}")));
        }
        foreach (var twice in draft.Positions.GroupBy(p => p.Position).Where(g => g.Count() > 1))
            problems.Add(new("positionTwice", $"Position number {twice.Key} is used twice.", ("position", $"{twice.Key}")));
        return problems;
    }

    public static bool IsDeduction(PrintedPosition p)
        => string.Equals(p.ArticleNo, P2PlusInvoiceMapper.DeductionArticle, StringComparison.OrdinalIgnoreCase);

    /// <summary>A deduction line's TEXT starts with the deducted invoice number ("M-2025-AR-10001 1 3000000.0").</summary>
    public static string ReferencedInvoiceNo(PrintedPosition p)
    {
        string text = p.Reference.Trim();
        int space = text.IndexOf(' ');
        return space < 0 ? text : text[..space];
    }

    public static string TitleFor(InvoiceView printed) => printed.Kind switch
    {
        "correction" => "Rechnungskorrektur",
        _ when printed.Positions.Any(IsDeduction) => "Schlussrechnung",
        "prepayment" => "Anzahlungsrechnung",
        _ => "Rechnung",
    };

    /// <summary>Amounts in messages read as on the invoice: 1.302.736,71.</summary>
    private static readonly System.Globalization.CultureInfo InvoiceCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
