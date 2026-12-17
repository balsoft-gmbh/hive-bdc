using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A contact block of the printed invoice.</summary>
public sealed record ContactView(string Name, string Phone, string Email);

/// <summary>The bill-to address as fields, for the e-invoice (the printed recipient lines stay as they are).</summary>
public sealed record AddressView(string Name, string Street, string Postcode, string City, string Country)
{
    /// <summary>How many recipient lines the name fills (FIRMA1 and FIRMA2), so BT-44 takes the clerk's version of them.</summary>
    public int NameLines { get; init; } = 1;
}

/// <summary>One position as P2Plus prints it.</summary>
public sealed record PrintedPosition(
    int Position, string Text, decimal Quantity, string Unit, decimal UnitPrice, decimal Total, decimal VatRate,
    decimal Vat, string ArticleNo, string Reference)
{
    /// <summary>The long text line by line with each line's alignment and tab stops, blank lines kept (for the print).</summary>
    public IReadOnlyList<DescriptionLine> ReferenceLines { get; init; } = [];

    /// <summary>The order position an invoice position comes from (RECHNUNGPOS.AUFTRAGPOS); 0 when none.</summary>
    public int OrderPosition { get; init; }
}

/// <summary>A printed line of a long text: its text (tabs kept), alignment (left, center, right, both) and tab stops in twips.</summary>
public sealed record DescriptionLine(string Text, string Align, IReadOnlyList<LineTab> Tabs);

/// <summary>The invoice as the P2Plus Word export prints it, before any rework.</summary>
public sealed class InvoiceView
{
    public required string InvoiceNo { get; init; }
    public string NumberPrinted { get; init; } = "";

    /// <summary>The plant (AOWERK) that issues the invoice; the seller data of the e-invoice is configured per plant.</summary>
    public string Plant { get; init; } = "";

    /// <summary>prepayment (ART A), invoice (ART R) or correction (ART G); the raw code otherwise.</summary>
    public string Kind { get; init; } = "";
    public DateOnly? Date { get; init; }

    /// <summary>When P2Plus got the invoice, as <see cref="P2PlusRow.Moment"/> writes it; "" for an invoice made in Hive BDC.</summary>
    public string CreatedAt { get; init; } = "";
    public DateOnly? PostingDate { get; init; }

    /// <summary>When P2Plus says payment is due (VALUTADATUM); null on a credit note, which asks for no payment.</summary>
    public DateOnly? ValueDate { get; init; }
    public string ProjectNo { get; init; } = "";
    public string CustomerNo { get; init; } = "";
    public string OrderNo { get; init; } = "";
    public string YourOrder { get; init; } = "";
    public string SerialRange { get; init; } = "";
    public string YourReference { get; init; } = "";

    /// <summary>Null where P2Plus prints its placeholder 01.01.0001.</summary>
    public DateOnly? DeliveryDate { get; init; }

    /// <summary>Null where P2Plus prints its placeholder 01.01.0001.</summary>
    public DateOnly? AcceptanceDate { get; init; }
    public string DebtorNo { get; init; } = "";
    public decimal Net { get; init; }
    public decimal Vat { get; init; }
    public decimal Gross { get; init; }
    public IReadOnlyList<string> Subject { get; init; } = [];
    public IReadOnlyList<string> Recipient { get; init; } = [];
    public AddressView BuyerAddress { get; init; } = new("", "", "", "", "");
    public ContactView OnSite { get; init; } = new("", "", "");
    public ContactView Contact { get; init; } = new("", "", "");
    public IReadOnlyList<PrintedPosition> Positions { get; init; } = [];

    /// <summary>The printed number of the invoice this one corrects (AOURRECHNUNG), for BT-25; empty when none.</summary>
    public string CorrectedInvoiceNo { get; init; } = "";

    /// <summary>The date of the corrected invoice, for BT-26; null when P2Plus does not have that invoice.</summary>
    public DateOnly? CorrectedInvoiceDate { get; init; }

    /// <summary>The P2Plus order key (AUFTRAG) the invoice belongs to; empty when it has none.</summary>
    public string OrderKey { get; init; } = "";

    /// <summary>The order's positions (AUFTRAGPOS) in the same shape, offered as positions to add.</summary>
    public IReadOnlyList<PrintedPosition> OrderPositions { get; init; } = [];
}

/// <summary>
/// P2Plus rows to the printed invoice. The rules were proven against 43 printed invoices (every header field and 515
/// position values identical); each one is the shortest rule that reproduces the print.
/// </summary>
public static partial class P2PlusInvoiceMapper
{
    /// <summary>Article number of the lines that deduct an earlier prepayment invoice.</summary>
    public const string DeductionArticle = "ANZUST";

    public static InvoiceView Map(P2PlusInvoiceRecord record)
    {
        var r = record.Invoice;
        var billTo = record.BillTo;
        string representative = record.Representative?.Text("NAME") ?? "";
        int comma = representative.IndexOf(',');
        string onSiteName = comma < 0 ? representative
            : $"{representative[(comma + 1)..].Trim()} {representative[..comma].Trim()}".Trim();

        return new InvoiceView
        {
            InvoiceNo = r.Text("RECHNUNG"),
            NumberPrinted = NumberPrinted(r),
            CreatedAt = r.Moment("INSDATE"),
            CorrectedInvoiceNo = CorrectedNumber(r, record.CorrectedInvoice),
            CorrectedInvoiceDate = record.CorrectedInvoice?.Date("DATUM"),
            Plant = r.Text("AOWERK"),
            Kind = KindOf(r.Text("ART")),
            Date = r.Date("DATUM"),
            PostingDate = r.Date("BUCHUNGSPERIODE"),
            ValueDate = KindOf(r.Text("ART")) == "correction" ? null : r.Date("VALUTADATUM"),
            ProjectNo = r.Text("PROJEKT"),
            CustomerNo = BillToNo(r),
            OrderNo = record.Order is { } o
                ? $"{o.Text("AOWERK")}-{o.Text("AOZIELGRP")}{o.Text("AOPRODGRP")}-{o.Text("AUFTRAG")}" : "",
            YourOrder = YourOrder(r),
            SerialRange = SerialRange(record.SerialNumbers),
            YourReference = r.Text("IHRTEXT"),
            DeliveryDate = r.Date("TERMIN"),
            AcceptanceDate = AcceptanceDate(record.Project, r),
            DebtorNo = record.Company?.Text("DEBITORKONTO") ?? "",
            Net = r.Amount("NETTOERLOES"),
            Vat = r.Amount("USTPREIS"),
            Gross = r.Amount("BRUTTO"),
            Subject = r.RawText("AOBETREFF").Split('\n').Select(P2PlusRow.Collapse).Where(x => x.Length > 0).ToList(),
            Recipient = AddressLines(billTo),
            BuyerAddress = billTo is null ? new("", "", "", "", "") : BuyerAddress(billTo),
            OnSite = new ContactView(onSiteName, record.RepresentativeAddress?.Text("TELEFON") ?? "",
                record.RepresentativeAddress?.Text("EMAIL") ?? ""),
            Contact = new ContactView(record.ContactAddress?.Text("NAME") ?? "", record.ContactAddress?.Text("TELEFON") ?? "",
                record.ContactAddress?.Text("EMAIL") ?? ""),
            Positions = Positions(record.Positions),
            OrderKey = r.Text("AUFTRAG"),
            OrderPositions = Positions(record.OrderPositions),
        };
    }

    /// <summary>RECHNUNGPOS and AUFTRAGPOS share these columns. TEXT keeps its line breaks (a long text or a deduction reference).</summary>
    public static List<PrintedPosition> Positions(IEnumerable<P2PlusRow> rows) => rows
        .Select(p => new PrintedPosition(
            (int)p.Amount("POSITION"), p.Text("NAME"), p.Amount("MENGE"), p.Text("VKME"), p.Amount("STKERLOES"),
            p.Amount("ERLOES"), p.Amount("UST"), p.Amount("USTPREIS"), p.Text("ARTIKEL"), LongText(p.RawText("TEXT")))
            { ReferenceLines = LongTextLines(p.RawText("TEXT")), OrderPosition = (int)p.Amount("AUFTRAGPOS") })
        .OrderBy(p => p.Position)
        .ToList();

    /// <summary>
    /// The position's long text as plain lines. P2Plus stores it either as text or as a Word 2003 XML document
    /// (w:wordDocument); of that only the paragraphs' text, tabs and line breaks are kept. Line ends trimmed, leading
    /// and trailing blank lines dropped.
    /// </summary>
    public static string LongText(string raw)
    {
        string text = raw.TrimStart().StartsWith("<?xml", StringComparison.Ordinal) || raw.TrimStart().StartsWith("<w:wordDocument", StringComparison.Ordinal)
            ? WordXmlText(raw) : raw;
        return string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd()))
            .Trim('\n', ' ');
    }

    private static readonly XNamespace Word2003 = "http://schemas.microsoft.com/office/word/2003/wordml";

    /// <summary>
    /// The long text as printed lines: from a Word 2003 XML document each paragraph keeps its alignment and tab stops
    /// (a line break inside a paragraph starts a line with the same format); plain text has no format. Line ends are
    /// trimmed, blank lines kept, so the print shows the spacing P2Plus has.
    /// </summary>
    public static List<DescriptionLine> LongTextLines(string raw)
    {
        string trimmed = raw.TrimStart();
        bool word = trimmed.StartsWith("<?xml", StringComparison.Ordinal) || trimmed.StartsWith("<w:wordDocument", StringComparison.Ordinal);
        if (!word)
        {
            string plain = raw.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n', ' ');
            return plain.Length == 0 ? [] : plain.Split('\n').Select(l => new DescriptionLine(l.TrimEnd(), "", [])).ToList();
        }
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(raw), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return LongText(raw).Split('\n').Select(l => new DescriptionLine(l, "", [])).ToList();
        }
        var body = doc.Root?.Element(Word2003 + "body") ?? doc.Root;
        var lines = new List<DescriptionLine>();
        if (body is null) return lines;
        foreach (var paragraph in body.Descendants(Word2003 + "p"))
        {
            var pPr = paragraph.Element(Word2003 + "pPr");
            string align = pPr?.Element(Word2003 + "jc")?.Attribute(Word2003 + "val")?.Value switch
            {
                "center" => "center",
                "right" => "right",
                "both" or "distribute" => "both",
                _ => "",
            };
            var tabs = pPr?.Element(Word2003 + "tabs")?.Elements(Word2003 + "tab")
                .Select(t => (Val: t.Attribute(Word2003 + "val")?.Value ?? "left", Pos: int.TryParse(t.Attribute(Word2003 + "pos")?.Value, out int pos) ? pos : -1))
                .Where(t => t.Pos >= 0 && t.Val != "clear")
                .Select(t => new LineTab(t.Pos, t.Val is "right" or "center" or "decimal" ? t.Val : "left"))
                .ToList() ?? [];
            var line = new System.Text.StringBuilder();
            foreach (var e in paragraph.Descendants())
            {
                if (e.Name == Word2003 + "t") line.Append(e.Value);
                else if (e.Name == Word2003 + "tab" && e.Parent?.Name == Word2003 + "r") line.Append('\t');
                else if (e.Name == Word2003 + "br")
                {
                    lines.Add(new DescriptionLine(line.ToString().TrimEnd(), align, tabs));
                    line.Clear();
                }
            }
            lines.Add(new DescriptionLine(line.ToString().TrimEnd(), align, tabs));
        }
        while (lines.Count > 0 && lines[^1].Text.Length == 0 && lines.Count > 1 && lines[^2].Text.Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.All(l => l.Text.Trim().Length == 0) ? [] : lines;
    }

    private static string WordXmlText(string xml)
    {
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return Tags().Replace(xml, " ");
        }
        var body = doc.Root?.Element(Word2003 + "body") ?? doc.Root;
        if (body is null) return "";
        var lines = new List<string>();
        foreach (var paragraph in body.Descendants(Word2003 + "p"))
        {
            var line = new System.Text.StringBuilder();
            foreach (var e in paragraph.Descendants())
            {
                if (e.Name == Word2003 + "t") line.Append(e.Value);
                else if (e.Name == Word2003 + "tab" && e.Parent?.Name == Word2003 + "r") line.Append('\t');
                else if (e.Name == Word2003 + "br") line.Append('\n');
            }
            lines.Add(line.ToString());
        }
        return string.Join("\n", lines);
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    /// <summary>P2Plus country marks ("D", "A", "CH") as ISO 3166 codes; a two-letter code stays, an empty one is Germany.</summary>
    public static string CountryCode(string land) => land.ToUpperInvariant() switch
    {
        "" or "D" or "DE" or "DEU" => "DE",
        "A" or "AUT" => "AT",
        "L" or "LUX" => "LU",
        "B" or "BEL" => "BE",
        "F" or "FRA" => "FR",
        "I" or "ITA" => "IT",
        "NL" or "NLD" => "NL",
        "CH" or "CHE" => "CH",
        "DK" or "DNK" => "DK",
        "PL" or "POL" => "PL",
        { Length: 2 } two => two,
        var other => other,
    };

    /// <summary>The address number the invoice goes to: the billing address, else the customer address.</summary>
    public static string BillToNo(P2PlusRow invoice)
    {
        string billTo = invoice.Text("RECHNUNGADR");
        return billTo.Length > 0 ? billTo : invoice.Text("ADRESSE");
    }

    /// <summary>Plant, target group and product group, then the last five digits (AR) or the type letter and four digits.</summary>
    public static string NumberPrinted(P2PlusRow invoice)
    {
        string prefix = invoice.Text("AOWERK") + invoice.Text("AOZIELGRP") + invoice.Text("AOPRODGRP");
        string[] seg = invoice.Text("RECHNUNG").Split('-');
        if (seg.Length < 4 || seg[2].Length == 0) return prefix + invoice.Text("RECHNUNG");
        string tail = seg[2] == "AR" ? Last(seg[3], 5) : seg[2][0] + Last(seg[3], 4);
        return prefix + tail;
    }

    public static string KindOf(string art) => art switch
    {
        "A" => "prepayment",
        "R" => "invoice",
        "G" => "correction",
        _ => art,
    };

    public static string YourOrder(P2PlusRow invoice)
    {
        string order = invoice.Text("IHREBESTELLUNG");
        if (invoice.Date("BESTELLDATUM") is { } ordered)
            order = (order + " vom " + Dmy(ordered)).Trim();
        return order;
    }

    /// <summary>The serial numbers of the order that are not cancelled (status 4): one number, or "first - last (count)".</summary>
    public static string SerialRange(IEnumerable<P2PlusRow> serials)
    {
        var numbers = serials.Where(s => s.Text("STATUS") != "4").Select(s => s.Text("SERIENNR"))
            .Where(s => s.Length > 0).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (numbers.Count == 0) return "";
        return numbers[0] == numbers[^1] ? numbers[0] : $"{numbers[0]} - {numbers[^1]} ({numbers.Count})";
    }

    /// <summary>
    /// The actual acceptance date when it is set and not after the invoice date, else the Liefertermin (TERMIN) by the same
    /// rule; otherwise none (P2Plus prints 01.01.0001). A later date is a plan, not a delivery (BT-72 is the actual one).
    /// </summary>
    public static DateOnly? AcceptanceDate(P2PlusRow? project, P2PlusRow invoice)
    {
        var invoiced = invoice.Date("DATUM");
        DateOnly? Done(DateOnly? day) => day is { } d && invoiced is { } i && d <= i ? d : null;
        return Done(project?.Date("AO_ISTABNAHME")) ?? Done(invoice.Date("TERMIN"));
    }

    private static string CorrectedNumber(P2PlusRow invoice, P2PlusRow? corrected)
    {
        if (corrected is null) return invoice.Text("AOURRECHNUNG");
        string printed = NumberPrinted(corrected);
        return printed.Length > 0 ? printed : corrected.Text("RECHNUNG");
    }

    /// <summary>The buyer's name: P2Plus keeps it in FIRMA1 and FIRMA2 (FIRMA2 is sometimes a department).</summary>
    public static string BuyerName(P2PlusRow a) => string.Join(" ", NameParts(a));

    private static List<string> NameParts(P2PlusRow a) => new[] { a.Text("FIRMA1"), a.Text("FIRMA2") }.Where(n => n.Length > 0).ToList();

    public static AddressView BuyerAddress(P2PlusRow a)
        => new(BuyerName(a), a.Text("STRASSE"), a.Text("PLZ"), a.Text("ORT"), CountryCode(a.Text("LAND")))
        {
            NameLines = Math.Max(1, NameParts(a).Count),
        };

    public static IReadOnlyList<string> AddressLines(P2PlusRow? a)
    {
        if (a is null) return [];
        var lines = new List<string> { a.Text("FIRMA1"), a.Text("FIRMA2") };
        string salutation = a.Text("ANREDE");
        if (salutation is "Herr" or "Frau")
            lines.Add(Join(salutation, a.Text("VORNAME"), a.Text("NACHNAME")));
        lines.Add(a.Text("FIRMA3"));
        lines.Add(a.Text("STRASSE"));
        lines.Add(a.Text("AOINDZONE"));
        lines.Add(Join(a.Text("LAND"), a.Text("PLZ"), a.Text("ORT")));
        return lines.Where(l => l.Length > 0).ToList();
    }

    public static string Dmy(DateOnly date) => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static string Join(params string[] parts) => string.Join(" ", parts.Where(p => p.Length > 0));

    private static string Last(string s, int n) => s.Length <= n ? s : s[^n..];
}