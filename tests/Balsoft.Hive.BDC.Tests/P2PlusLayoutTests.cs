using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Documents.Word;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The P2Plus print in the customer's letterhead (design 2026-12-06 p2plus-print-layout-1to1): template fill, print
/// data, companies, the Layout page's changes and the renderer gap it needed. Letterhead and data are fictitious.
/// </summary>
public sealed class P2PlusLayoutTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-layout-" + Guid.NewGuid());

    public P2PlusLayoutTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static Paragraph P(params string[] runs) => new(runs.Select(r => new Run(new Text(r) { Space = SpaceProcessingModeValues.Preserve })));

    private static TableRow Row(params OpenXmlElement[][] cells)
        => new(cells.Select(c =>
        {
            var cell = new TableCell(new TableCellProperties(new TableCellWidth { Width = "2000", Type = TableWidthUnitValues.Dxa }));
            cell.Append(c.Length == 0 ? [new Paragraph()] : c);
            return cell;
        }));

    private static TableRow Marker(string marker) => Row([P(marker)], [new Paragraph()], [new Paragraph()]);

    /// <summary>A letterhead: number and logo in the header, recipient and title, a position table, deduction and payment blocks, a footer.</summary>
    private static byte[] Letterhead(Action<Body>? extra = null, bool floatingShape = false)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var header = main.AddNewPart<HeaderPart>();
            var image = header.AddImagePart(ImagePartType.Png);
            using (var data = new MemoryStream(Png)) image.FeedData(data);
            string rel = header.GetIdOfPart(image);
            header.Header = new Header(P("Rechnung Nr. ", "{{Num", "ber}}"), new Paragraph(new Run(Inline(rel))));
            var footer = main.AddNewPart<FooterPart>();
            footer.Footer = new Footer(P("Muster Bau GmbH, Musterweg 1, 12345 Musterstadt"),
                new Paragraph(new Run(new Text("Musterbank")), new Run(new Break(), new Text("IBAN DE00 1234")), new Run(new TabChar(), new Text("BIC MUSTDEXX"))),
                new Paragraph(new Run(new Text("Seite ") { Space = SpaceProcessingModeValues.Preserve }),
                    new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }), new Run(new FieldCode(" PAGE ")),
                    new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }), new Run(new Text("7")),
                    new Run(new FieldChar { FieldCharType = FieldCharValues.End })));

            var table = new Table(new TableProperties(new TableWidth { Width = "6000", Type = TableWidthUnitValues.Dxa }),
                new TableGrid(new GridColumn { Width = "2000" }, new GridColumn { Width = "2000" }, new GridColumn { Width = "2000" }),
                Row([P("Pos.")], [P("Text")], [P("Netto")]),
                Marker("{{#Positions}}"),
                Row([P("{{Position.No}}")], [P("{{Position.Title}}"), P("{{Position.Description:paragraphs}}")], [P("{{Position.Net}}")]),
                Marker("{{?Positions.NotLast}}"),
                Row([P("separator")], [], []),
                Marker("{{/Positions.NotLast}}"),
                Marker("{{/Positions}}"));
            var body = new Body(
                P("{{Recipient}}"),
                P("{{Title:spaced}}"),
                table,
                P("{{?Deductions}}"), P("Restzahlung {{RemainingGross}} EUR"), P("{{/Deductions}}"),
                P("{{^Deductions}}"), P("Keine Abzüge"), P("{{/Deductions}}"),
                P("{{?DueDate}}"), P("Zahlung:\tbis zum {{DueDate}}"), P("{{/DueDate}}"));
            if (floatingShape) body.Append(new Paragraph(new Run(Floating(rel))));
            extra?.Invoke(body);
            body.Append(new SectionProperties(new HeaderReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(header) },
                new FooterReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(footer) },
                new PageSize { Width = 11906U, Height = 16838U },
                new PageMargin { Top = 1417, Bottom = 1134, Left = 1417, Right = 1417, Header = 708, Footer = 708, Gutter = 0U }));
            main.Document = new Document(body);
        }
        return ms.ToArray();
    }

    private const string DrawingNs = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" "
        + "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" "
        + "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" "
        + "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" "
        + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

    private static string Graphic(string rel) => "<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">"
        + $"<pic:pic><pic:nvPicPr><pic:cNvPr id=\"1\" name=\"logo\"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed=\"{rel}\"/></pic:blipFill>"
        + "<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"635000\" cy=\"317500\"/></a:xfrm><a:prstGeom prst=\"rect\"/></pic:spPr></pic:pic></a:graphicData></a:graphic>";

    private static Drawing Inline(string rel) => new($"<w:drawing {DrawingNs}><wp:inline><wp:extent cx=\"635000\" cy=\"317500\"/><wp:docPr id=\"1\" name=\"logo\"/>"
        + Graphic(rel) + "</wp:inline></w:drawing>");

    private static Drawing Floating(string rel) => new($"<w:drawing {DrawingNs}><wp:anchor><wp:extent cx=\"635000\" cy=\"317500\"/><wp:docPr id=\"2\" name=\"badge\"/>"
        + Graphic(rel) + "</wp:anchor></w:drawing>");

    private static InvoiceView Printed(string number = "17X00042", string plant = "1") => new()
    {
        InvoiceNo = "M-2026-AR-00042", NumberPrinted = number, Plant = plant, Kind = "invoice", Date = new DateOnly(2026, 4, 14),
        PostingDate = new DateOnly(2026, 3, 31), ProjectNo = "P-1", CustomerNo = "K-1", DebtorNo = "30001", Gross = 1785m,
        Recipient = ["Example GmbH", "Weg 1", "12345 Stadt"], OnSite = new ContactView("Erika Muster", "0123", "e@example.com"),
        Contact = new ContactView("Office", "0456", "o@example.com"),
    };

    private static ReworkDraft Draft(int positions = 2, bool deductions = true)
    {
        var d = new ReworkDraft
        {
            InvoiceNo = "M-2026-AR-00042", Title = "Schlussrechnung", Date = new DateOnly(2026, 4, 14), PostingDate = new DateOnly(2026, 3, 31),
            DueDate = new DateOnly(2026, 5, 15), Recipient = ["Example GmbH", "Weg 1", "12345 Stadt"], Initials = "abc",
        };
        for (int i = 1; i <= positions; i++)
            d.Positions.Add(new DraftPosition { Position = i * 5, Text = $"Item {i}", Quantity = 1, UnitPrice = 1000m, Total = 1000m, VatRate = 19m, Vat = 190m });
        if (deductions)
            d.Deductions.Add(new DeductionBlock
            {
                InvoiceNo = "M-2025-AR-00001", NumberPrinted = "17X00001", Kind = "prepayment", Date = new DateOnly(2025, 2, 10),
                Net = 500m, Vat = 95m, Gross = 595m, Payments = [new PaymentEntry { Date = new DateOnly(2025, 2, 24), Amount = 595m }],
            });
        return d;
    }

    private static List<string> Texts(byte[] docx, string part = "body")
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(docx), false);
        OpenXmlElement root = part switch
        {
            "header" => doc.MainDocumentPart!.HeaderParts.First().Header!,
            "footer" => doc.MainDocumentPart!.FooterParts.First().Footer!,
            _ => doc.MainDocumentPart!.Document!.Body!,
        };
        return root.Descendants<Paragraph>().Select(p => string.Concat(p.Descendants().Select(e => e switch
        {
            Text t => t.Text,
            TabChar => "\t",
            Break => "\n",
            _ => "",
        }))).ToList();
    }

    private static List<string> PageText(byte[] pdfDocx)
    {
        var pages = new List<string>();
        using var ms = new MemoryStream(pdfDocx);
        DocxPdfRenderer.Render(ms, "test", null, pages);
        return pages;
    }

    // ── template fill ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FieldsAreFilledInBodyHeaderAndFooterAlsoWhenWordSplitThem()
    {
        var filled = LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(Draft(), Printed(), null));
        Assert.Empty(filled.Problems);
        Assert.Contains("Rechnung Nr. 17X00042", Texts(filled.Docx, "header"));
        Assert.Contains("Muster Bau GmbH, Musterweg 1, 12345 Musterstadt", Texts(filled.Docx, "footer"));
        var body = Texts(filled.Docx);
        Assert.Contains("Example GmbH\nWeg 1\n12345 Stadt", body);   // line breaks inside one paragraph
        Assert.Contains("S C H L U S S R E C H N U N G", body);
        Assert.Contains("Zahlung:\tbis zum 15.05.2026", body);
        Assert.DoesNotContain(body, t => t.Contains("{{"));
    }

    [Fact]
    public void ARepeatBlockPrintsOneCopyPerItemAndTheSeparatorOnlyBetweenThem()
    {
        var filled = LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(Draft(positions: 3), Printed(), null));
        var body = Texts(filled.Docx);
        Assert.Equal(["1.0", "2.0", "3.0"], body.Where(t => t.EndsWith(".0")));   // renumbered from 5, 10, 15
        Assert.Equal(2, body.Count(t => t == "separator"));
        Assert.Equal(3, body.Count(t => t == "1.000,00"));
    }

    [Fact]
    public void OptionalBlocksFollowTheirValue()
    {
        var with = Texts(LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(Draft(), Printed(), null)).Docx);
        Assert.Contains("Restzahlung 1.785,00 EUR", with);   // 2.000,00 net + 380,00 VAT - 595,00
        Assert.DoesNotContain("Keine Abzüge", with);
        var draft = Draft(deductions: false);
        draft.DueDate = null;
        var without = Texts(LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(draft, Printed(), null)).Docx);
        Assert.DoesNotContain(without, t => t.StartsWith("Restzahlung"));
        Assert.Contains("Keine Abzüge", without);
        Assert.DoesNotContain(without, t => t.StartsWith("Zahlung:"));
    }

    [Fact]
    public void AParagraphsFieldPrintsOneParagraphPerLineWithTheLineFormat()
    {
        var draft = Draft(positions: 1);
        draft.Positions[0].Description = "\n2 - geschossig\nLänge:\t42,78 m";
        draft.Positions[0].DescriptionLayout =
        [
            new("", "center", []), new("2 - geschossig", "center", []), new("Länge:\t42,78 m", "", [new LineTab(2667, "left"), new LineTab(4935, "right")]),
        ];
        var filled = LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(draft, Printed(), null));
        using var doc = WordprocessingDocument.Open(new MemoryStream(filled.Docx), false);
        var paragraphs = doc.MainDocumentPart!.Document!.Body!.Descendants<Paragraph>().ToList();
        var centered = paragraphs.Single(p => LayoutTemplate.TextOf(p) == "2 - geschossig");
        Assert.Equal(JustificationValues.Center, centered.ParagraphProperties?.Justification?.Val?.Value);
        var tabbed = paragraphs.Single(p => LayoutTemplate.TextOf(p) == "Länge:42,78 m");
        Assert.Single(tabbed.Descendants<TabChar>());
        Assert.Equal([2667, 4935], tabbed.ParagraphProperties!.Tabs!.Elements<TabStop>().Select(t => t.Position!.Value));
        int title = paragraphs.FindIndex(p => LayoutTemplate.TextOf(p) == "Item 1");
        Assert.Equal("", LayoutTemplate.TextOf(paragraphs[title + 1]));   // the blank first line is kept
    }

    [Fact]
    public void AnEditedLineKeepsTheFormatOfTheLineItReplaces()
    {
        var layout = new List<DescriptionLine>
        {
            new("Länge:\t42,78 m", "", [new LineTab(2667, "left")]), new("Breite:\t18,16 m", "", [new LineTab(2667, "left")]), new("Ende", "center", []),
        };
        var lines = InvoiceLayout.PrintLines("Länge:\t43,00 m\nBreite:\t18,16 m\nneu\nEnde", layout);
        Assert.Equal(["left", "left", "", "center"], lines.Select(l => l.Tabs.Count > 0 ? "left" : l.Align));
        Assert.Equal("Länge:\t43,00 m", lines[0].Text);
        Assert.Empty(InvoiceLayout.PrintLines("  \n ", layout));
    }

    [Fact]
    public void UnknownPlaceholdersAreWarnedAndPrintEmpty()
    {
        var template = Letterhead(body => body.Append(P("Vertrag {{PlotNo}} {{Title:shout}}"), P("{{?Bonus}}"), P("Bonus"), P("{{/Bonus}}")));
        var filled = LayoutTemplate.Fill(template, InvoiceLayout.Data(Draft(), Printed(), null));
        Assert.Empty(filled.Problems);
        Assert.Contains(filled.Warnings, w => w.Contains("{{PlotNo}}"));
        Assert.Contains(filled.Warnings, w => w.Contains("shout"));
        Assert.Contains(filled.Warnings, w => w.Contains("{{?Bonus}}"));
        var body = Texts(filled.Docx);
        Assert.Contains("Vertrag  Schlussrechnung", body);
        Assert.DoesNotContain("Bonus", body);
    }

    [Fact]
    public void ABlockWithoutItsEndIsAProblem()
    {
        var filled = LayoutTemplate.Fill(Letterhead(body => body.Append(P("{{#Positions}}"), P("x"))), InvoiceLayout.Data(Draft(), Printed(), null));
        Assert.Contains(filled.Problems, p => p.Contains("without {{/Positions}}"));
    }

    [Fact]
    public void ATemplateThatIsNoWordFileIsAProblemNotACrash()
    {
        var filled = LayoutTemplate.Fill(Encoding.ASCII.GetBytes("not a docx"), new LayoutScope());
        Assert.Single(filled.Problems);
        Assert.Empty(filled.Docx);
    }

    [Fact]
    public void FieldsCarryTheDeductionBlocksAndTotals()
    {
        var draft = Draft();
        draft.Positions.Add(new DraftPosition { Position = 99, Text = "Strom", Total = 100m, VatRate = 7m, Vat = 7m });
        draft.Positions.Add(new DraftPosition { Position = 98, Text = "Anzahlung", Total = -500m, VatRate = 19m, Included = false });
        var d = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal("2.100,00", d.Fields["Net"]);
        Assert.Equal(["19,0", "7,0"], d.Lists["VatRates"].Select(r => r.Fields["VatRate.Rate"]));
        Assert.Equal(["19", "7"], d.Lists["VatRates"].Select(r => r.Fields["VatRate.RateShort"]));
        Assert.Equal("387,00", d.Fields["Vat"]);   // 380,00 + 7,00, VAT on the total per rate
        Assert.Equal("1.892,00", d.Fields["RemainingGross"]);
        var block = Assert.Single(d.Lists["Deductions"]);
        Assert.Equal("1", block.Fields["Deduction.Ordinal"]);
        Assert.Equal("Anzahlungsrechnung", block.Fields["Deduction.Kind"]);
        Assert.Equal("24.02.2025", block.Fields["Deduction.PaymentDate"]);
        Assert.Equal("19", block.Fields["Deduction.VatRate"]);
        Assert.Equal("14.04.2026/abc", d.Fields["InvoiceDateInitials"]);
        Assert.Equal("Erika Muster", d.Fields["OnSiteName"]);   // a draft from before editable contacts prints P2Plus's
    }

    [Fact]
    public void TheHeaderReferencesAreLayoutFieldsAndEmptyWhenNotTyped()
    {
        var draft = Draft();
        string[] names = ["ContractNo", "TenderNo", "CustomerOrderNo", "PeriodStart", "PeriodEnd", "CustomerContactName", "CustomerContactPhone", "CustomerContactEmail"];
        var empty = InvoiceLayout.Data(draft, Printed(), null);
        Assert.All(names, n => Assert.Equal("", empty.Fields[n]));
        draft.ContractNo = " V-1 ";
        draft.TenderNo = "T-2";
        draft.CustomerOrderNo = "A-3";
        draft.PeriodStart = new DateOnly(2026, 1, 1);
        draft.PeriodEnd = new DateOnly(2026, 3, 31);
        draft.CustomerContact = new DraftContact { Name = "Petra Kunde", Phone = "0789", Email = "p@example.com" };
        var d = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal(["V-1", "T-2", "A-3", "01.01.2026", "31.03.2026", "Petra Kunde", "0789", "p@example.com"], names.Select(n => d.Fields[n]));
    }

    [Fact]
    public void TheSumOfTheDeductionsIsTheSameOnThePrintInTheTotalsAndInTheEInvoice()
    {
        var draft = Draft();
        draft.Deductions.Add(new DeductionBlock { InvoiceNo = "M-2025-AR-00002", Kind = "prepayment", Net = 100.10m, Vat = 19.02m, Gross = 119.12m });
        draft.Deductions.Add(new DeductionBlock { InvoiceNo = "M-2025-AR-00003", Kind = "prepayment", Net = 900m, Vat = 171m, Gross = 1071m, Included = false });
        ReworkEngine.Recalculate(draft, 0m);
        var d = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal(["600,10", "114,02", "714,12", "19"], new[] { "PaidNet", "PaidVat", "PaidGross", "PaidVatRate" }.Select(n => d.Fields[n]));
        Assert.Equal(714.12m, draft.Totals.DeductionsGross);
        Assert.Equal("714,12", EInvoiceExport.Content(draft, Printed(), null, EInvoiceExport.XRechnung).Fields["BT-113"]);
        Assert.Equal("1.665,88", d.Fields["RemainingGross"]);
    }

    [Fact]
    public void TheSumOfDeductionsWithDifferentRatesNamesNoRateAndWithoutDeductionsIsEmpty()
    {
        var draft = Draft();
        draft.Deductions.Add(new DeductionBlock { InvoiceNo = "M-2025-AR-00002", Net = 100m, Vat = 7m, Gross = 107m });
        var mixed = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal(("102,00", ""), (mixed.Fields["PaidVat"], mixed.Fields["PaidVatRate"]));
        var none = InvoiceLayout.Data(Draft(deductions: false), Printed(), null);
        Assert.All(new[] { "PaidNet", "PaidVat", "PaidGross", "PaidVatRate" }, n => Assert.Equal("", none.Fields[n]));
    }

    private static List<(string Text, bool Bold)> RunsOf(byte[] docx, string containing)
    {
        using var ms = new MemoryStream(docx);
        using var doc = WordprocessingDocument.Open(ms, false);
        var p = doc.MainDocumentPart!.Document!.Body!.Elements<Paragraph>().Single(x => x.InnerText.Contains(containing, StringComparison.Ordinal));
        return p.Elements<Run>().Select(r => (string.Concat(r.ChildElements.Select(e => e switch { Text t => t.Text, Break => "\n", _ => "" })), r.RunProperties?.Bold is not null))
            .Where(r => r.Item1.Length > 0).ToList();
    }

    private static byte[] WithRemark() => Letterhead(b => b.Append(P("{{?Remark}}"),
        new Paragraph(new Run(new RunProperties(new FontSize { Val = "22" }), new Text("{{Remark:rich}}"))), P("{{/Remark}}")));

    [Fact]
    public void ARemarkPrintsItsLinesAndTheMarkedWordsBold()
    {
        var draft = Draft();
        draft.Remark = "Davon war **1.369,88 EUR brutto** gemäß Rechnung 1\r\nbis **21.10.2026** fällig.\n\nRest folgt.\n";
        var filled = LayoutTemplate.Fill(WithRemark(), InvoiceLayout.Data(draft, Printed(), null));
        Assert.Empty(filled.Problems);
        Assert.Equal([("Davon war ", false), ("1.369,88 EUR brutto", true), (" gemäß Rechnung 1\nbis ", false), ("21.10.2026", true), (" fällig.\n\nRest folgt.", false)],
            RunsOf(filled.Docx, "Davon war"));
    }

    [Theory]
    [InlineData("2 ** 3 und **offen", "2 ** 3 und **offen", false)]      // no pair: as typed
    [InlineData("**alles\nfett**", "alles\nfett", true)]
    public void ASingleMarkPrintsAsTypedAndAPairMayRunOverALine(string remark, string printed, bool bold)
    {
        var draft = Draft();
        draft.Remark = remark;
        var filled = LayoutTemplate.Fill(WithRemark(), InvoiceLayout.Data(draft, Printed(), null));
        Assert.Equal([(printed, bold)], RunsOf(filled.Docx, printed.Split('\n')[0]));
        Assert.Equal(printed, LayoutTemplate.Plain(remark));
    }

    [Fact]
    public void AnOpenMarkDoesNotSwallowTheNextPairAndLongTextStaysFast()
    {
        Assert.Equal("**offen und fett", LayoutTemplate.Plain("**offen und **fett**"));
        string open = string.Concat(Enumerable.Repeat("**a ", 100_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(open, LayoutTemplate.Plain(open));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public void AsterisksInAPositionTextPrintAsBefore()
    {
        var draft = Draft();
        draft.Positions[0].Description = "**2 - geschossig**";
        Assert.Contains("**2 - geschossig**", string.Join("\n", Texts(LayoutTemplate.Fill(WithRemark(), InvoiceLayout.Data(draft, Printed(), null)).Docx)));
    }

    [Theory]
    [InlineData("", "15.05.2026")]
    [InlineData("Der Rest ist bis zum 15.05.2026 fällig.", "")]
    [InlineData("Der Rest ist bis zum **15.5.26** fällig.", "")]
    [InlineData("Davon war ein Teil zum 15.04.2026 fällig.", "15.05.2026")]
    [InlineData("Auftrag 115.05.2026", "15.05.2026")]
    [InlineData("\u0661\u0665.05.2026", "15.05.2026")]    // digits of another script are no date here
    public void ThePaymentLineGoesWhenTheRemarkNamesTheDueDate(string remark, string printed)
    {
        var draft = Draft();
        draft.Remark = remark;
        var d = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal(printed, d.Fields["DueDateUnlessRemark"]);
        Assert.Equal("15.05.2026", d.Fields["DueDate"]);
        Assert.Equal("2026-05-15", EInvoiceExport.Content(draft, Printed(), null, EInvoiceExport.XRechnung).Fields["BT-9"]);
    }

    [Fact]
    public void TheRemarkEndsTheNoteOfTheEInvoiceWithoutMarks()
    {
        var draft = Draft();
        string before = EInvoiceExport.Content(draft, Printed(), null, EInvoiceExport.XRechnung).Fields["BT-22"];
        draft.Remark = "  \n ";
        Assert.Equal(before, EInvoiceExport.Content(draft, Printed(), null, EInvoiceExport.XRechnung).Fields["BT-22"]);
        draft.Remark = "Der Rest ist bis zum **15.05.2026** fällig.\n";
        Assert.Equal(before + "\n\nDer Rest ist bis zum 15.05.2026 fällig.", EInvoiceExport.Content(draft, Printed(), null, EInvoiceExport.XRechnung).Fields["BT-22"]);
    }

    [Fact]
    public void ALetterheadWithoutTheRemarkSaysSo()
    {
        var company = new P2PlusCompany();
        var draft = Draft();
        Assert.DoesNotContain(InvoiceLayout.Pdf(Letterhead(), draft, Printed(), company).Warnings, w => w.Contains("Remark", StringComparison.Ordinal));
        draft.Remark = "Hinweis";
        Assert.Contains(InvoiceLayout.Pdf(Letterhead(), draft, Printed(), company).Warnings, w => w.Contains("{{Remark", StringComparison.Ordinal));
        Assert.DoesNotContain(InvoiceLayout.Pdf(WithRemark(), draft, Printed(), company).Warnings, w => w.Contains("Remark", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("invoice@example.test", "p@example.com", "invoice@example.test")]
    [InlineData(" ", "p@example.com", "p@example.com")]
    [InlineData("", "", "")]
    public void TheEInvoiceGoesToItsAddressOrElseToTheCustomersContact(string address, string contact, string printed)
    {
        var draft = Draft();
        draft.BuyerEInvoiceAddress = address;
        draft.CustomerContact = new DraftContact { Email = contact };
        draft.BuyerReference = " 991-1 ";
        var d = InvoiceLayout.Data(draft, Printed(), null);
        Assert.Equal((printed, "991-1"), (d.Fields["EInvoiceTo"], d.Fields["BuyerReference"]));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("xrechnung", "XRechnung")]
    [InlineData("zugferd", "ZUGFeRD")]
    [InlineData("other", "")]
    public void TheChosenEInvoiceFormatIsALayoutField(string chosen, string printed)
    {
        var draft = Draft();
        draft.EInvoiceFormat = chosen;
        Assert.Equal(printed, InvoiceLayout.Data(draft, Printed(), null).Fields["EInvoiceFormat"]);
    }

    // ── print ───────────────────────────────────────────────────────────────────────────────────

    private static P2PlusCompany Company(string layout = "", params string[] match) => new()
    {
        Code = "MB", Name = "Muster Bau GmbH", Match = match.Length == 0 ? ["*"] : match.ToList(), Layout = layout,
        Seller = new(StringComparer.OrdinalIgnoreCase) { ["BT-27"] = "Muster Bau GmbH" },
    };

    [Fact]
    public void TheLetterheadPrintsAsPdfWithTheInvoice()
    {
        var result = InvoiceLayout.Pdf(Letterhead(), Draft(), Printed(), Company());
        Assert.True(result.Ok, string.Join("\n", result.Problems));
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(result.File!, 0, 4));
        var pages = PageText(LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(Draft(), Printed(), null)).Docx);
        Assert.Contains("Rechnung Nr. 17X00042", pages[0]);
        Assert.Contains("Restzahlung 1.785,00 EUR", pages[0]);
    }

    [Theory]
    [InlineData(240, "Stück", 12.5, 3000, "240 Stück x 12,50 EUR")]
    [InlineData(1250, "Stück", 2, 2500, "1.250 Stück x 2,00 EUR")]
    [InlineData(12.5, "m²", 10, 125, "12,5 m² x 10,00 EUR")]
    [InlineData(3, "Stück", 33.33, 100, "3 Stück x 33,3333 EUR")]
    [InlineData(-240, "Stück", 12.5, -3000, "-240 Stück x 12,50 EUR")]
    [InlineData(2, "", 50, 100, "2 x 50,00 EUR")]
    [InlineData(1, "Stück", 100, 100, null)]
    [InlineData(-1, "Stück", 100, -100, null)]
    [InlineData(0.5, "Std", 100, 50, null)]
    [InlineData(0, "", 0, 0, null)]
    public void QuantityAndUnitPricePrintOnlyForMoreThanOne(double quantity, string unit, double price, double total, string? printed)
    {
        var draft = Draft(positions: 1, deductions: false);
        draft.Positions.Single().Quantity = (decimal)quantity;
        draft.Positions.Single().Unit = unit;
        draft.Positions.Single().UnitPrice = (decimal)price;
        draft.Positions.Single().Total = (decimal)total;
        var template = Letterhead(b => b.Append(P("{{#Positions}}"), P("{{?Position.QuantityText}}"),
            P("{{Position.QuantityText}} x {{Position.UnitPriceExact}} EUR"), P("{{/Position.QuantityText}}"), P("{{/Positions}}")));
        var filled = LayoutTemplate.Fill(template, InvoiceLayout.Data(draft, Printed(), null));
        Assert.Empty(filled.Problems);
        Assert.DoesNotContain(filled.Warnings, w => w.Contains("Position."));
        var lines = Texts(filled.Docx).Where(l => l.Contains(" x ")).ToList();
        Assert.Equal(printed is null ? [] : [printed], lines);
    }

    [Fact]
    public void WhatTheRendererCannotDrawStopsThePrint()
    {
        var result = InvoiceLayout.Pdf(Letterhead(floatingShape: true), Draft(), Printed(), Company());
        Assert.False(result.Ok);
        Assert.Contains(result.Problems, p => p.StartsWith("The PDF cannot draw"));
    }

    [Fact]
    public void ARequiredValueMissingStopsThePrint()
    {
        var draft = Draft();
        draft.Date = null;
        var result = InvoiceLayout.Pdf(Letterhead(), draft, Printed(), Company());
        Assert.False(result.Ok);
        Assert.Contains("The invoice date is missing.", result.Problems);
    }

    [Fact]
    public void ALongInvoiceBreaksOverPagesWithEveryPosition()
    {
        var pages = PageText(LayoutTemplate.Fill(Letterhead(), InvoiceLayout.Data(Draft(positions: 80), Printed(), null)).Docx);
        Assert.True(pages.Count >= 3);
        Assert.All(pages, p => Assert.Contains("Rechnung Nr. 17X00042", p));   // the header on every page
        string all = string.Concat(pages);
        Assert.All(Enumerable.Range(1, 80), i => Assert.Contains($"{i}.0Item {i}", all));
    }

    [Fact]
    public void ADraftSavedBeforeTheLayoutStillPrints()
    {
        string json = """{"invoiceNo":"M-2026-AR-00042","title":"Rechnung","date":"2026-04-14","recipient":["Example GmbH"],"positions":[{"position":1,"text":"Item","total":10,"vatRate":19,"vat":1.9,"description":"Zeile"}],"deductions":[]}""";
        var old = JsonSerializer.Deserialize<ReworkDraft>(json, DraftStore.Json)!;
        Assert.Null(old.OnSite);
        Assert.Empty(old.Positions[0].DescriptionLayout);
        var result = InvoiceLayout.Pdf(Letterhead(), old, Printed(), Company());
        Assert.True(result.Ok, string.Join("\n", result.Problems));
    }

    [Fact]
    public void ALongTextFromWordXmlKeepsAlignmentTabsAndBlankLines()
    {
        const string xml = """
            <?xml version="1.0" standalone="yes"?>
            <w:wordDocument xmlns:w="http://schemas.microsoft.com/office/word/2003/wordml"><w:body>
            <w:p><w:pPr><w:jc w:val="center"/></w:pPr></w:p>
            <w:p><w:pPr><w:jc w:val="center"/></w:pPr><w:r><w:t>2 - geschossig</w:t></w:r></w:p>
            <w:p><w:pPr><w:tabs><w:tab w:val="left" w:pos="2667"/><w:tab w:val="right" w:pos="4935"/></w:tabs></w:pPr><w:r><w:t>Länge:</w:t></w:r><w:r><w:tab/><w:t>42,78 m</w:t></w:r></w:p>
            <w:p/><w:p/>
            </w:body></w:wordDocument>
            """;
        var lines = P2PlusInvoiceMapper.LongTextLines(xml);
        Assert.Equal(["", "2 - geschossig", "Länge:\t42,78 m", ""], lines.Select(l => l.Text));
        Assert.Equal("center", lines[1].Align);
        Assert.Equal([new LineTab(2667, "left"), new LineTab(4935, "right")], lines[2].Tabs);
        var position = new PrintedPosition(1, "Haus", 1, "Stk", 1, 1, 19, 0.19m, "A", P2PlusInvoiceMapper.LongText(xml)) { ReferenceLines = lines };
        Assert.Equal("\n2 - geschossig\nLänge:\t42,78 m\n", ReworkEngine.PrintedText(position));
    }

    // ── companies ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TwoCompaniesClaimingTheSameInvoicesAreRefused()
    {
        var a = Company("", "17X");
        var b = Company("", "17");
        b.Code = "OTHER";
        b.Name = "Other GmbH";
        Assert.Contains(P2PlusCompanies.Validate([a, b]), p => p.Code == "companiesClaimSame" && p.Args["a"] == "Muster Bau GmbH" && p.Args["b"] == "Other GmbH");
        var byPlant = Company("", "plant:1");
        byPlant.Code = "PLANT";
        byPlant.Name = "Plant GmbH";
        var match = P2PlusCompanies.For([a, byPlant], "17X00042", "1");
        Assert.Null(match.Company);
        Assert.Contains("Muster Bau GmbH and Plant GmbH", match.Problem);
    }

    [Fact]
    public void AnInvoiceGoesToItsPrefixFirstAndToTheCatchAllLast()
    {
        var specific = Company("", "17X");
        var all = Company("", "*");
        all.Code = "ALL";
        Assert.Equal("MB", P2PlusCompanies.For([all, specific], "17X00042", "1").Company!.Code);
        Assert.Equal("ALL", P2PlusCompanies.For([all, specific], "12C00042", "1").Company!.Code);
        var none = P2PlusCompanies.For([specific], "12C00042", "1");
        Assert.Null(none.Company);
        Assert.Contains("No company", none.Problem);
    }

    [Fact]
    public void OldSettingsWithSellersBecomeCompanies()
    {
        var options = new P2PlusOptions();
        options.Sellers["*"] = new() { ["BT-27"] = "Muster Bau GmbH" };
        options.Sellers["12"] = new() { ["BT-27"] = "Werk 12 GmbH" };
        var companies = P2PlusCompanies.Effective(options);
        Assert.Equal(["*"], companies.Single(c => c.Name == "Muster Bau GmbH").Match);
        Assert.Equal(["plant:12"], companies.Single(c => c.Name == "Werk 12 GmbH").Match);
        Assert.Empty(P2PlusCompanies.Validate(companies));
    }

    [Fact]
    public void ACompanyWithoutSellerOrLayoutCannotPrint()
    {
        var noSeller = Company("letterhead.docx");
        noSeller.Seller.Clear();
        var noLayout = Company();
        noLayout.Code = "NL";
        var problems = P2PlusCompanies.PrintProblems(noSeller, [noSeller, noLayout], _dir);
        Assert.Contains(problems, p => p.Code == "companyNoSeller" && p.Text.Contains("no seller name"));
        Assert.Contains(problems, p => p.Code == "companyLayoutMissing" && p.Args["path"].Contains("letterhead.docx"));   // the file does not exist
        Assert.Contains(P2PlusCompanies.PrintProblems(noLayout, [noSeller, noLayout], _dir), p => p.Code == "companyNoLayout" && p.Text.Contains("has no layout"));
        Assert.Empty(P2PlusCompanies.PrintProblems(noLayout, [noLayout], _dir));   // nobody has a letterhead: the generic layout
    }

    [Fact]
    public void TheCompanyStoreKeepsEveryOtherSetting()
    {
        string file = Path.Combine(_dir, "editor.settings.json");
        File.WriteAllText(file, """{"HiveBDC":{"License":{"File":"x.lic"},"P2Plus":{"ReferenceFolder":"ref"}}}""");
        var store = new CompanyStore(file);
        store.Save([Company("layout/mb.docx")]);
        var root = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.Equal("x.lic", root["HiveBDC"]!["License"]!["File"]!.GetValue<string>());
        Assert.Equal("ref", root["HiveBDC"]!["P2Plus"]!["ReferenceFolder"]!.GetValue<string>());
        Assert.Equal("layout/mb.docx", Assert.Single(store.Load()).Layout);
    }

    // ── API ─────────────────────────────────────────────────────────────────────────────────────

    private sealed class Source(InvoiceSummary hit, string number) : IP2PlusSource
    {
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<InvoiceSummary>>([hit]);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => Task.FromResult<P2PlusInvoiceRecord?>(
            new P2PlusInvoiceRecord
            {
                Invoice = P2PlusRow.Of(("RECHNUNG", invoiceNo), ("AOWERK", number[..2]), ("AOZIELGRP", number[2..3]), ("AOPRODGRP", ""),
                    ("ART", "R"), ("DATUM", new DateTime(2026, 4, 14)), ("BRUTTO", 119m), ("ADRESSE", "K1")),
                Positions = [P2PlusRow.Of(("POSITION", 1), ("NAME", "Item"), ("MENGE", 1m), ("VKME", "Stk"), ("STKERLOES", 100m), ("ERLOES", 100m),
                    ("UST", 19m), ("USTPREIS", 19m), ("ARTIKEL", "A"), ("TEXT", ""))],
                BillTo = P2PlusRow.Of(("ADRESSE", "K1"), ("FIRMA1", "Example GmbH"), ("STRASSE", "Weg 1"), ("PLZ", "12345"), ("ORT", "Stadt"), ("LAND", "D")),
            });

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.Zero));

    private EditorApi Api(List<P2PlusCompany>? companies, string number = "17X00042")
    {
        string settings = Path.Combine(_dir, "editor.settings.json");
        var store = new CompanyStore(settings);
        if (companies is not null) store.Save(companies);
        var hit = new InvoiceSummary("M-2026-AR-00042", number, "invoice", null, "Example GmbH", "P-1", 119m) { Plant = number[..2] };
        return new EditorApi(new Source(hit, number), new DraftStore(Path.Combine(_dir, "drafts.db")), () => true, new P2PlusOptions(), store,
            _clock);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static async Task<ApiCall> Call(EditorApi api, string method, string path, string query = "", string body = "", byte[]? raw = null)
    {
        var q = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall(method, path, q, body) { RawBody = raw ?? Encoding.UTF8.GetBytes(body) };
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return call;
    }

    private string WriteLetterhead()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "layout"));
        File.WriteAllBytes(Path.Combine(_dir, "layout", "mb.docx"), Letterhead());
        return "layout/mb.docx";
    }

    private static string DraftJson() => JsonSerializer.Serialize(Draft(positions: 1, deductions: false), DraftStore.Json);

    [Fact]
    public async Task ThePreviewIsTheUnsavedDraftInTheCompanyLetterhead()
    {
        var api = Api([Company(WriteLetterhead())]);
        var call = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042", DraftJson());
        Assert.Equal(200, call.Status);
        Assert.Equal("application/pdf", call.ContentType);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(call.Answer, 0, 4));
        var invoice = JsonNode.Parse((await Call(api, "GET", "/p2plus/invoice", "no=M-2026-AR-00042")).Answer)!;
        Assert.Equal("MB", invoice["company"]!["code"]!.GetValue<string>());
    }

    private static string PageContent(byte[] pdf)
    {
        using var ms = new MemoryStream(pdf);
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(ms, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        return Encoding.Latin1.GetString(document.Pages[0].Contents.CreateSingleContent().Stream.UnfilteredValue);
    }

    [Theory]
    [InlineData("xrechnung")]
    [InlineData("")]
    public async Task AZugferdFileSaysZugferdWhateverTheDraftSays(string chosen)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "layout"));
        File.WriteAllBytes(Path.Combine(_dir, "layout", "mb.docx"), Letterhead(body => body.Append(P("E-Rechnung als {{EInvoiceFormat}}"))));
        var company = Company("layout/mb.docx");
        foreach (var (term, value) in new[] { ("BT-35", "Musterweg 1"), ("BT-38", "12345"), ("BT-37", "Musterstadt"), ("BT-40", "DE"),
            ("BT-31", "DE123456789"), ("BT-84", "DE89370400440532013000") })
            company.Seller[term] = value;
        var api = Api([company]);
        var draft = Draft(positions: 1, deductions: false);
        draft.BuyerEInvoiceAddress = "invoice@example.test";
        draft.Positions[0].Position = 1;
        async Task<string> Preview(string format)
        {
            draft.EInvoiceFormat = format;
            var call = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042", JsonSerializer.Serialize(draft, DraftStore.Json));
            Assert.Equal(200, call.Status);
            return PageContent(call.Answer);
        }
        string zugferd = await Preview("zugferd"), asChosen = await Preview(chosen);
        Assert.NotEqual(zugferd, asChosen);

        var saved = await Call(api, "PUT", "/p2plus/draft", "no=M-2026-AR-00042", JsonSerializer.Serialize(draft, DraftStore.Json));
        Assert.True(saved.Status == 200, Encoding.UTF8.GetString(saved.Answer));
        var file = await Call(api, "GET", "/p2plus/einvoice", "no=M-2026-AR-00042&format=zugferd");
        Assert.True(file.Status == 200, Encoding.UTF8.GetString(file.Answer));
        Assert.Equal(zugferd, PageContent(file.Answer));
        Assert.Equal(asChosen, PageContent((await Call(api, "GET", "/p2plus/pdf", "no=M-2026-AR-00042")).Answer));
    }

    [Fact]
    public async Task AMissingLetterheadStopsThePrintWithItsPath()
    {
        var api = Api([Company("layout/gone.docx")]);
        var call = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042", DraftJson());
        Assert.Equal(422, call.Status);
        Assert.Contains("gone.docx", Encoding.UTF8.GetString(call.Answer));
    }

    [Fact]
    public async Task AnUnassignedInvoiceIsListedAsSuchAndCannotPrint()
    {
        var api = Api([Company(WriteLetterhead(), "12C")]);
        var list = JsonNode.Parse((await Call(api, "GET", "/invoices", "company=")).Answer)!.AsArray();
        Assert.Equal("", Assert.Single(list)!["company"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse((await Call(api, "GET", "/invoices", "company=MB")).Answer)!.AsArray());
        var preview = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042", DraftJson());
        Assert.Equal(422, preview.Status);
        Assert.Contains("No company", Encoding.UTF8.GetString(preview.Answer));
    }

    [Fact]
    public async Task WithoutCompaniesTheGenericLayoutPrintsAsBefore()
    {
        var api = Api(null);
        var call = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042", DraftJson());
        Assert.Equal(200, call.Status);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(call.Answer, 0, 4));
    }

    [Fact]
    public async Task OverlappingCompaniesAreNotSaved()
    {
        var api = Api([Company()]);
        var other = Company();
        other.Code = "OTHER";
        string body = JsonSerializer.Serialize(new[] { Company(), other }, DraftStore.Json);
        var call = await Call(api, "PUT", "/invoices/companies", "", body);
        Assert.Equal(400, call.Status);
        Assert.Single(new CompanyStore(Path.Combine(_dir, "editor.settings.json")).Load());
    }

    [Fact]
    public async Task TheLogoIsReplacedWithABackupAndAWrongFileIsRefused()
    {
        var api = Api([Company(WriteLetterhead())]);
        var info = JsonNode.Parse((await Call(api, "GET", "/invoices/layout", "company=MB")).Answer)!;
        string id = info["images"]![0]!["id"]!.GetValue<string>();
        Assert.Contains(info["texts"]!.AsArray(), t => t!["text"]!.GetValue<string>().StartsWith("Muster Bau GmbH"));
        string path = Path.Combine(_dir, "layout", "mb.docx");
        byte[] before = File.ReadAllBytes(path);

        var refused = await Call(api, "PUT", "/invoices/layout/image", $"company=MB&id={id}", raw: Encoding.ASCII.GetBytes("GIF89a not allowed"));
        Assert.Equal(400, refused.Status);
        Assert.Equal(before, File.ReadAllBytes(path));

        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0];
        var replaced = await Call(api, "PUT", "/invoices/layout/image", $"company=MB&id={id}", raw: jpeg);
        Assert.Equal(200, replaced.Status);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "layout", "mb.20261206-140000.bak.docx")));
        Assert.Equal(jpeg, LayoutFile.Image(File.ReadAllBytes(path), id, out var type));
        Assert.Equal("image/jpeg", type);
    }

    [Fact]
    public async Task FixedTextsChangeButPlaceholdersCannotBeTypedIn()
    {
        var api = Api([Company(WriteLetterhead())]);
        var info = JsonNode.Parse((await Call(api, "GET", "/invoices/layout", "company=MB")).Answer)!;
        string id = info["texts"]!.AsArray().First(t => t!["text"]!.GetValue<string>().StartsWith("Muster Bau GmbH"))!["id"]!.GetValue<string>();
        var bad = await Call(api, "PUT", "/invoices/layout/texts", "company=MB", JsonSerializer.Serialize(new Dictionary<string, string> { [id] = "{{Number}}" }));
        Assert.Equal(400, bad.Status);
        var ok = await Call(api, "PUT", "/invoices/layout/texts", "company=MB", JsonSerializer.Serialize(new Dictionary<string, string> { [id] = "Muster Bau GmbH, Neuer Weg 2" }));
        Assert.Equal(200, ok.Status);
        Assert.Contains("Muster Bau GmbH, Neuer Weg 2", Texts(File.ReadAllBytes(Path.Combine(_dir, "layout", "mb.docx")), "footer"));
    }

    [Fact]
    public async Task AnUploadedLayoutMustBeAWordFileTheRendererDraws()
    {
        var api = Api([Company(WriteLetterhead())]);
        Assert.Equal(400, (await Call(api, "PUT", "/invoices/layout/file", "company=MB", raw: Encoding.ASCII.GetBytes("plain text"))).Status);
        Assert.Equal(400, (await Call(api, "PUT", "/invoices/layout/file", "company=MB", raw: Letterhead(floatingShape: true))).Status);
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/layout/file", "company=MB", raw: Letterhead())).Status);
    }

    [Fact]
    public async Task AnUploadIntoAFolderTheServiceMayNotWriteSaysWhichFolder()
    {
        var api = Api([Company(WriteLetterhead())]);
        string folder = Path.Combine(_dir, "layout");
        byte[] before = File.ReadAllBytes(Path.Combine(folder, "mb.docx"));
        using (FolderWithoutNewFiles(folder))
        {
            var answer = await Call(api, "PUT", "/invoices/layout/file", "company=MB", raw: Letterhead());
            Assert.Equal(409, answer.Status);
            var body = JsonNode.Parse(answer.Answer)!;
            Assert.Equal("layoutFolderNotWritable", (string?)body["code"]);
            Assert.Contains(folder, (string?)body["error"]);
        }
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(folder, "mb.docx")));
        Assert.Equal(["mb.docx"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    /// <summary>Takes the right to create files in <paramref name="folder"/> from this process until disposed.</summary>
    private static IDisposable FolderWithoutNewFiles(string folder)
        => OperatingSystem.IsWindows() ? DenyCreateFiles(folder) : ReadAndListOnly(folder);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IDisposable DenyCreateFiles(string folder)
    {
        var info = new DirectoryInfo(folder);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(me,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        return new Undo(() =>
        {
            var back = info.GetAccessControl();
            back.RemoveAccessRule(deny);
            info.SetAccessControl(back);
        });
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static IDisposable ReadAndListOnly(string folder)
    {
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Undo(() => File.SetUnixFileMode(folder, mode));
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    // ── renderer ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ALineHoldingOnlyABreakTakesTheBreaksFontNotTheParagraphMarks()
    {
        var small = DocxModel.DefaultRun with { Font = "Arial", Size = 6 };
        var mark = DocxModel.DefaultRun with { Font = "Arial", Size = 20 };
        Galley Lay(TextStyle? breakStyle)
        {
            var p = new ParaBlock { Props = new ParaProps { Mark = mark } };
            p.Inlines.Add(new BreakInline(false, breakStyle));
            p.Inlines.Add(new TextInline("Kreissparkasse", small));
            return new DocxLayout(36).Layout([p], 0, 300);
        }
        var word = Lay(small).Content.OfType<TextItem>().Single();
        var before = Lay(null).Content.OfType<TextItem>().Single();
        var layout = new DocxLayout(36);
        var (a6, d6) = DocxLayout.Metrics(layout.Font(small));
        Assert.Equal(2 * (a6 + d6) - d6, word.Baseline, 3);   // two 6 pt lines
        Assert.True(before.Baseline > word.Baseline + 5);      // the old way: a 20 pt first line
    }

    [Fact]
    public async Task AFixedTextIsOnePieceOfALineSoBreaksTabsAndPageNumbersStay()
    {
        var api = Api([Company(WriteLetterhead())]);
        var texts = JsonNode.Parse((await Call(api, "GET", "/invoices/layout", "company=MB")).Answer)!["texts"]!.AsArray()
            .ToDictionary(t => t!["text"]!.GetValue<string>(), t => t!["id"]!.GetValue<string>());
        Assert.Contains("Musterbank", texts.Keys);
        Assert.Contains("IBAN DE00 1234", texts.Keys);
        Assert.Contains("BIC MUSTDEXX", texts.Keys);
        Assert.Contains("Seite ", texts.Keys);
        Assert.DoesNotContain("7", texts.Keys);   // the page number is a field result
        Assert.DoesNotContain(texts.Keys, t => t.Contains("{{"));
        var tab = await Call(api, "PUT", "/invoices/layout/texts", "company=MB", JsonSerializer.Serialize(new Dictionary<string, string> { [texts["Musterbank"]] = "A\tB" }));
        Assert.Equal(400, tab.Status);
        var ok = await Call(api, "PUT", "/invoices/layout/texts", "company=MB",
            JsonSerializer.Serialize(new Dictionary<string, string> { [texts["IBAN DE00 1234"]] = "IBAN DE99 9999" }));
        Assert.Equal(200, ok.Status);
        var footer = Texts(File.ReadAllBytes(Path.Combine(_dir, "layout", "mb.docx")), "footer");
        Assert.Contains("Musterbank\nIBAN DE99 9999\tBIC MUSTDEXX", footer);
        Assert.Contains("Seite 7", footer);
    }

    [Fact]
    public async Task AKeptPreviewIsLoadedByItsIdUntilItExpires()
    {
        var api = Api([Company(WriteLetterhead())]);
        var kept = await Call(api, "POST", "/p2plus/preview", "no=M-2026-AR-00042&keep=1", DraftJson());
        Assert.Equal(200, kept.Status);
        string id = JsonNode.Parse(kept.Answer)!["id"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{32}$", id);

        var pdf = await Call(api, "GET", "/invoices/preview", $"id={id}");
        Assert.Equal(200, pdf.Status);
        Assert.Equal("application/pdf", pdf.ContentType);
        Assert.True(pdf.Inline);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf.Answer, 0, 4));

        Assert.Equal(404, (await Call(api, "GET", "/invoices/preview", "id=0123456789abcdef0123456789abcdef")).Status);
        _clock.Now += TimeSpan.FromMinutes(16);
        Assert.Equal(404, (await Call(api, "GET", "/invoices/preview", $"id={id}")).Status);
    }

    private sealed class ExactSource(InvoiceSummary hit) : IP2PlusSource
    {
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<InvoiceSummary>>(text == hit.InvoiceNo ? [hit] : []);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => Task.FromResult<P2PlusInvoiceRecord?>(null);

        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task SavedListsTheInvoicesWithASavedDraft()
    {
        var hit = new InvoiceSummary("M-2026-AR-00042", "17X00042", "invoice", new DateOnly(2026, 4, 14), "Example GmbH", "P-1", 119m) { Plant = "17" };
        var store = new DraftStore(Path.Combine(_dir, "saved.db"));
        var api = new EditorApi(new ExactSource(hit), store, () => true);
        Assert.Empty(JsonNode.Parse((await Call(api, "GET", "/invoices", "q=saved")).Answer)!.AsArray());
        store.Save(Draft(positions: 1, deductions: false), 0, "clerk");
        var list = JsonNode.Parse((await Call(api, "GET", "/invoices", "q=Sav")).Answer)!.AsArray();
        var row = Assert.Single(list)!;
        Assert.Equal("17X00042", row["numberPrinted"]!.GetValue<string>());
        Assert.True(row["hasDraft"]!.GetValue<bool>());
    }
    [Theory] // design 2026-12-08 review fixes, case 1
    [InlineData("layout/Muster.docx", true)]
    [InlineData("Muster.docx", true)]
    [InlineData("C:\\Windows\\win.ini", false)]
    [InlineData("/etc/passwd.docx", false)]
    [InlineData("../outside.docx", false)]
    [InlineData("layout/../../outside.docx", false)]
    [InlineData("layout/Muster.txt", false)]
    public void ALayoutIsADocxInsideTheSettingsFolder(string layout, bool allowed)
    {
        string folder = Path.Combine(Path.GetTempPath(), "hivebdc-layout-" + Guid.NewGuid().ToString("N"));
        var company = new P2PlusCompany { Code = "MB", Name = "Muster Bau GmbH", Layout = layout };
        Assert.Equal(allowed, !P2PlusCompanies.Validate([company]).Any(p => p.Code == "companyLayoutPath"));
        string path = P2PlusCompanies.LayoutPath(company, folder);
        if (allowed) Assert.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, path);
        else Assert.Equal("", path);
    }

    [Theory] // design 2026-12-08 review fixes, case 2
    [InlineData("image/png", true)]
    [InlineData("image/jpeg", true)]
    [InlineData("IMAGE/GIF", true)]
    [InlineData("text/html", false)]
    [InlineData("image/svg+xml", false)]
    [InlineData("application/octet-stream", false)]
    public void OnlyPlainPictureTypesAreServedFromALayout(string type, bool served) => Assert.Equal(served, LayoutFile.ServableImage(type));
}