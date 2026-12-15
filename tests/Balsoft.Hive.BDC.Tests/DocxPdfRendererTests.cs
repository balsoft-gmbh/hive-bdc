using Balsoft.Hive.BDC.Documents.Word;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

public class DocxPdfRendererTests
{
    [Fact]
    public void FilledTemplateRendersToOnePdfPageWithoutUnsupportedElements()
    {
        var result = Render(WordTestDocuments.Build(WordTestDocuments.Filled()));
        Assert.Empty(result.Unsupported);
        Assert.Equal(1, result.Pages);
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(result.Pdf, 0, 5));
        using var pdf = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);
        Assert.Equal(595, (int)pdf.Pages[0].Width.Point);
    }

    [Fact]
    public void LongInvoiceBreaksIntoPagesWithHeaderFooterAndPageCountOnEach()
    {
        var c = WordTestDocuments.Filled();
        for (int i = 3; i <= 60; i++)
            c.Lines.Add(new() { ["BT-126"] = $"{i}.0", ["BT-153"] = $"Position {i}", ["BT-154"] = "Beschreibung\nzweite Zeile",
                ["BT-129"] = "1", ["BT-130"] = "LS", ["BT-146"] = "10,00", ["BT-152"] = "19", ["BT-131"] = "10,00" });
        var bytes = WordTestDocuments.Build(c);
        var result = Render(bytes);
        Assert.True(result.Pages >= 3, $"pages: {result.Pages}");
        using var pdf = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.Equal(result.Pages, pdf.PageCount);
        var pages = PageText(bytes);
        for (int i = 0; i < pages.Count; i++)
        {
            Assert.Contains($"Seite {i + 1} von {pages.Count}", pages[i]);   // header on every page
            Assert.Contains("DE02120300000000202051", pages[i]);              // footer on every page
        }
        Assert.Contains("Position 60", pages[^1]);
    }

    [Fact]
    public void ADoubleBorderIsTwoLinesWithOneLineWidthBetween()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            TableCell Cell(string text, params OpenXmlElement[] borders) => new(new TableCellProperties(new TableCellWidth { Width = "3000", Type = TableWidthUnitValues.Dxa },
                new TableCellBorders(borders)), new Paragraph(new Run(new Text(text))));
            doc.AddMainDocumentPart().Document = new Document(new Body(new Table(new TableGrid(new GridColumn { Width = "3000" }),
                new TableRow(Cell("Netto")), new TableRow(Cell("Summe", new BottomBorder { Val = BorderValues.Double, Size = 8, Color = "000000" })), new TableRow(Cell("Ende")))));   // 1 pt
        }
        using var pdf = PdfReader.Open(new MemoryStream(Render(ms.ToArray()).Pdf), PdfDocumentOpenMode.Import);
        // A border is "m l S"; the clip rectangle of a text has more than one l behind its m.
        var ops = PdfSharp.Pdf.Content.ContentReader.ReadContent(pdf.Pages[0]).OfType<PdfSharp.Pdf.Content.Objects.COperator>().ToList();
        var heights = ops.Where((o, i) => o.Name == "l" && i + 1 < ops.Count && ops[i + 1].Name == "S")
            .Select(o => o.Operands[1] is PdfSharp.Pdf.Content.Objects.CReal r ? r.Value : ((PdfSharp.Pdf.Content.Objects.CInteger)o.Operands[1]).Value).ToList();
        Assert.Equal(2, heights.Count);
        Assert.Equal(2, Math.Abs(heights[0] - heights[1]), 2);   // centre to centre
    }

    [Fact]
    public void PaginationCutsBetweenLinesAndKeepsUnsplittableRowsWhole()
    {
        var g = new Galley { Height = 300 };
        for (double y = 0; y < 300; y += 12) g.Keep.Add((y, y + 12));   // text lines of 12 pt
        g.Keep.Add((72, 150));                                          // a row that cannot split, starting on a line boundary
        var cuts = DocxPdfRenderer.Paginate(g, _ => 0, _ => 100);
        Assert.Equal(0, cuts[0].From);
        Assert.Equal(72, cuts[0].To);          // 84 and 96 would split the row; the row moves whole to page 2
        Assert.Equal(72, cuts[1].From);
        Assert.Equal(300, cuts[^1].To);
        Assert.All(cuts, c => Assert.DoesNotContain(g.Keep, k => k.Top < c.To - 0.01 && k.Bottom > c.To + 0.01 && c.To < 300));
    }

    // ── Header rows, unsplittable positions and column room (design 2026-12-06-p2plus-corrected-invoice-reference.md) ──

    [Fact]
    public void EveryPageThePositionsContinueOnRepeatsTheColumnHeader()
    {
        var c = WordTestDocuments.Filled();
        for (int i = 3; i <= 80; i++)
            c.Lines.Add(new() { ["BT-126"] = $"{i}", ["BT-153"] = $"Position {i}", ["BT-154"] = "Beschreibung\nzweite Zeile",
                ["BT-129"] = "1", ["BT-130"] = "LS", ["BT-146"] = "10,00", ["BT-152"] = "19", ["BT-131"] = "10,00" });
        var pages = PageText(WordTestDocuments.Build(c));
        Assert.True(pages.Count >= 3, $"pages: {pages.Count}");
        foreach (var page in pages.Where(p => p.Contains("Position ")))
            Assert.Contains("Pos.BezeichnungMengeEinheitEinzelpreisUSt %Gesamt", page);
    }

    [Fact]
    public void PagesInsideATableWithHeaderRowsLeaveRoomForTheRepeatedHeader()
    {
        var g = new Galley { Height = 400 };
        for (double y = 0; y < 400; y += 10) g.Keep.Add((y, y + 10));
        g.Repeats.Add((20, 400, 20, 40));                 // table from 20, header rows 20 to 40
        var cuts = DocxPdfRenderer.Paginate(g, _ => 0, _ => 100);
        Assert.Equal((0d, 100d), cuts[0]);
        Assert.Equal((100d, 180d), cuts[1]);              // 100 minus the 20 pt header
        Assert.Equal(DocxPdfRenderer.RepeatAt(g, 100, 100), (20d, 400d, 20d, 40d));
        Assert.Null(DocxPdfRenderer.RepeatAt(g, 30, 100));     // still inside the header itself
        Assert.Null(DocxPdfRenderer.RepeatAt(g, 100, 30));     // header taller than half the page: not repeated
    }

    private static Table HeaderTable(int rows, Func<int, OpenXmlElement[]>? cell = null, bool borders = false)
    {
        var props = new TableProperties(new TableWidth { Width = "5000", Type = TableWidthUnitValues.Dxa });
        if (borders) props.Append(new TableBorders(new TopBorder { Val = BorderValues.Single, Size = 4 }, new BottomBorder { Val = BorderValues.Single, Size = 4 },
            new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 }));
        var t = new Table(props, new TableGrid(new GridColumn { Width = "5000" }));
        t.Append(new TableRow(new TableRowProperties(new TableHeader()), new TableCell(new Paragraph(new Run(new Text("Kopf"))))));
        for (int i = 0; i < rows; i++)
            t.Append(new TableRow(new TableCell(cell?.Invoke(i) ?? new OpenXmlElement[] { new Paragraph(new Run(new Text($"Zeile {i};"))) })));
        return t;
    }

    private static Galley LayoutOf(byte[] docx)
    {
        using var wd = WordprocessingDocument.Open(new MemoryStream(docx), false);
        var model = DocxModel.Read(wd);
        return new DocxLayout(model.DefaultTab, model.CompatibilityMode).Layout(model.Body, model.MarginLeft, model.PageWidth - model.MarginLeft - model.MarginRight);
    }

    // ── Empty paragraphs at the end of the body (design 2026-12-08-trailing-empty-page.md) ──

    [Fact]
    public void EmptyParagraphsAtTheEndOfTheBodyNeverOpenAPage()
    {
        int fit = Enumerable.Range(1, 120).TakeWhile(n => PageText(Document(body => Lines(body, n))).Count == 1).Last();
        var pages = PageText(Document(body => { Lines(body, fit); for (int i = 0; i < 6; i++) body.Append(new Paragraph()); }));
        Assert.Single(pages);
        Assert.Contains($"Zeile {fit - 1}", pages[0]);
    }

    [Fact]
    public void EmptyParagraphsBeforeMoreTextStillTakeTheirRoom()
    {
        int fit = Enumerable.Range(1, 120).TakeWhile(n => PageText(Document(body => Lines(body, n))).Count == 1).Last();
        var pages = PageText(Document(body =>
        {
            Lines(body, fit);
            for (int i = 0; i < 6; i++) body.Append(new Paragraph());
            body.Append(new Paragraph(new Run(new Text("Schluss"))));
        }));
        Assert.Equal(2, pages.Count);
        Assert.Contains("Schluss", pages[1]);
    }

    [Fact]
    public void APageIsCutOnlyWhileSomethingIsLeftToDraw()
    {
        var g = new Galley { Height = 900 };
        for (double y = 0; y < 900; y += 12) g.Keep.Add((y, y + 12));
        g.Content.Add(new TextItem(0, 405, 396, 408, "Ende", new PdfSharp.Drawing.XFont("Arial", 10), PdfSharp.Drawing.XColors.Black,
            false, false, null, 20, null));
        Assert.Single(DocxPdfRenderer.Paginate(g, _ => 0, _ => 500));
        g.Content.Add(new TextItem(0, 609, 600, 612, "Mehr", new PdfSharp.Drawing.XFont("Arial", 10), PdfSharp.Drawing.XColors.Black,
            false, false, null, 20, null));
        Assert.Equal(2, DocxPdfRenderer.Paginate(g, _ => 0, _ => 500).Count);
    }

    private static void Lines(Body body, int count)
    {
        for (int i = 0; i < count; i++) body.Append(new Paragraph(new Run(new Text($"Zeile {i}"))));
    }

    [Fact]
    public void TheRepeatedHeaderCarriesNoTextOfTheFirstBodyRow()
    {
        var pages = PageText(Document(body => body.Append(HeaderTable(150))));
        Assert.True(pages.Count >= 2);
        Assert.StartsWith("Kopf", pages[1]);
        Assert.DoesNotContain("Zeile 0;", pages[1]);
        int firstOnPage2 = int.Parse(pages[1]["KopfZeile ".Length..pages[1].IndexOf(';')]);
        Assert.Contains($"Zeile {firstOnPage2 - 1};", pages[0]);   // nothing skipped, nothing doubled
    }

    [Fact]
    public void TheRepeatedHeaderKeepsItsOwnBordersOnly()
    {
        var g = LayoutOf(Document(body => body.Append(HeaderTable(150, borders: true))));
        var r = Assert.Single(g.Repeats);
        var horizontal = g.Lines.Where(l => Math.Abs(l.Top - l.Bottom) < 0.01).ToList();
        Assert.Contains(horizontal, l => Math.Abs(l.Top - r.HeaderTop) < 0.01 && DocxPdfRenderer.InBand(l, r.HeaderTop, r.HeaderBottom));
        Assert.Contains(horizontal, l => Math.Abs(l.Top - r.HeaderBottom) < 0.01 && DocxPdfRenderer.InBand(l, r.HeaderTop, r.HeaderBottom));
        Assert.False(DocxPdfRenderer.InBand(new LineItem(0, r.HeaderBottom, 0, r.HeaderBottom + 20, 1, PdfSharp.Drawing.XColors.Black, "single"),
            r.HeaderTop, r.HeaderBottom));   // a vertical border of the first body row
    }

    [Fact]
    public void AFirstRowTallerThanAPageIsStillCutBetweenLines()
    {
        var g = LayoutOf(Document(body => body.Append(HeaderTable(3, i => i == 0
            ? Enumerable.Range(0, 120).Select(n => (OpenXmlElement)new Paragraph(new Run(new Text($"Absatz {n}")))).ToArray()
            : new OpenXmlElement[] { new Paragraph(new Run(new Text($"Zeile {i};"))) }))));
        var cuts = DocxPdfRenderer.Paginate(g, _ => 0, _ => 700);
        Assert.True(cuts.Count >= 2);
        var lines = g.Content.OfType<TextItem>().ToList();
        foreach (var (_, to) in cuts.Take(cuts.Count - 1))
            Assert.DoesNotContain(lines, t => t.Top < to - 0.01 && t.Bottom > to + 0.01);
    }

    [Fact]
    public void AHeaderTallerThanHalfAPageIsNotRepeatedAndRendersWithoutError()
    {
        var bytes = Document(body =>
        {
            var t = HeaderTable(150);
            var header = t.Elements<TableRow>().First();
            header.TableRowProperties!.Append(new TableRowHeight { Val = 9000U, HeightType = HeightRuleValues.Exact });
            body.Append(t);
        });
        var result = Render(bytes);
        Assert.True(result.Pages >= 2);
        var pages = PageText(bytes);
        Assert.False(pages[1].StartsWith("Kopf"));
    }

    [Fact]
    public void HeaderRowsOfANestedTableAreNotRepeated()
    {
        var g = LayoutOf(Document(body => body.Append(new Table(
            new TableProperties(new TableWidth { Width = "6000", Type = TableWidthUnitValues.Dxa }), new TableGrid(new GridColumn { Width = "6000" }),
            new TableRow(new TableCell(HeaderTable(150), new Paragraph()))))));
        Assert.Empty(g.Repeats);
    }

    [Fact]
    public void ATableWithoutHeaderRowsRepeatsNothing()
    {
        var bytes = Document(body =>
        {
            var t = new Table(new TableProperties(new TableWidth { Width = "5000", Type = TableWidthUnitValues.Dxa }), new TableGrid(new GridColumn { Width = "5000" }));
            for (int i = 0; i < 120; i++) t.Append(new TableRow(new TableCell(new Paragraph(new Run(new Text($"Zeile {i}"))))));
            body.Append(t);
        });
        var pages = PageText(bytes);
        Assert.True(pages.Count >= 2);
        Assert.StartsWith("Zeile ", pages[1]);
        Assert.DoesNotContain("Zeile 0Zeile", pages[1]);
    }

    [Fact]
    public void TemplatePositionRowsDoNotSplitAcrossPages()
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(WordTestDocuments.Build(WordTestDocuments.Filled())), false);
        var positions = doc.MainDocumentPart!.Document.Descendants<Table>().Single(t => t.InnerText.Contains("Einzelpreis"));
        var rows = positions.Descendants<TableRow>().Where(r => r.Descendants<SdtAlias>().Any(a => a.Val == "BT-153 Bezeichnung")).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.NotNull(r.TableRowProperties?.GetFirstChild<CantSplit>()));
    }

    [Fact]
    public void AmountsInTheMillionsAndTheLongestTotalLabelStayOnOneLine()
    {
        var c = WordTestDocuments.Filled();
        c.Lines[0]["BT-146"] = "12.345.678,90";
        c.Lines[0]["BT-131"] = "12.345.678,90";
        c.Fields["BT-109"] = "10.607.228,15";
        c.Fields["BT-112"] = "12.622.601,50";
        c.Fields["BT-113"] = "10.296.718,17";
        c.Fields["BT-115"] = "2.325.883,33";
        using var wd = WordprocessingDocument.Open(new MemoryStream(WordTestDocuments.Build(c)), false);
        var model = DocxModel.Read(wd);
        var g = new DocxLayout(model.DefaultTab, model.CompatibilityMode).Layout(model.Body, model.MarginLeft, model.PageWidth - model.MarginLeft - model.MarginRight);
        var lines = g.Content.OfType<TextItem>().Select(t => t.Text.Trim()).ToList();
        Assert.Equal(2, lines.Count(t => t == "12.345.678,90"));
        Assert.Contains("10.607.228,15 EUR", lines);
        Assert.Contains("10.296.718,17 EUR", lines);
        Assert.Contains("abzüglich geleistete Zahlungen", lines);
    }

    [Fact]
    public void HardPageBreakStartsANewPage()
    {
        var g = new Galley { Height = 50 };
        g.Keep.Add((0, 12));
        g.Keep.Add((12, 24));
        g.Breaks.Add(12);
        var cuts = DocxPdfRenderer.Paginate(g, _ => 0, _ => 500);
        Assert.Equal(new[] { (0d, 12d), (12d, 50d) }, cuts);
    }

    [Fact]
    public void PageFieldsShowPageAndTotal()
    {
        var bytes = Document(body => body.Append(
            new Paragraph(new Run(new Text("Seite ") { Space = SpaceProcessingModeValues.Preserve }),
                new SimpleField(new Run(new Text("1"))) { Instruction = " PAGE " },
                new Run(new Text(" von ") { Space = SpaceProcessingModeValues.Preserve }),
                new SimpleField(new Run(new Text("1"))) { Instruction = " NUMPAGES " }),
            new Paragraph(new Run(new Break { Type = BreakValues.Page })),
            new Paragraph(new Run(new Text("zweite Seite")))));
        var pages = PageText(bytes);
        Assert.Equal(2, pages.Count);
        Assert.Contains("Seite 1 von 2", pages[0]);
        Assert.Contains("zweite Seite", pages[1]);
    }

    [Theory]
    [InlineData("textbox", "shapes or text boxes")]
    [InlineData("floating", "floating images or shapes")]
    [InlineData("list", "numbered or bulleted lists")]
    public void UnsupportedElementsAreReportedNotDrawnWrong(string kind, string expected)
    {
        var bytes = Document(body =>
        {
            switch (kind)
            {
                case "textbox":
                    body.Append(new Paragraph(new Run(new Picture(new DocumentFormat.OpenXml.Vml.Shape(
                        new DocumentFormat.OpenXml.Vml.TextBox(new TextBoxContent(new Paragraph(new Run(new Text("im Textfeld"))))))))));
                    break;
                case "floating":
                    body.Append(new Paragraph(new Run(new Drawing(new DocumentFormat.OpenXml.Drawing.Wordprocessing.Anchor()))));
                    break;
                case "list":
                    body.Append(new Paragraph(new ParagraphProperties(new NumberingProperties(new NumberingId { Val = 1 })), new Run(new Text("Punkt"))));
                    break;
            }
        });
        Assert.Contains(expected, Render(bytes).Unsupported);
        using var ms = new MemoryStream(bytes);
        Assert.Contains(expected, DocxPdfRenderer.FindUnsupported(ms));
    }

    [Fact]
    public void InlineImagesAreDrawnWithoutInterpolationForPdfA()
    {
        // 1x1 PNG; PDF/A-3 (the ZUGFeRD carrier) rejects /Interpolate true (ISO 19005-3, 6.2.8).
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var image = main.AddImagePart(ImagePartType.Png);
            using (var s = new MemoryStream(png)) image.FeedData(s);
            var shape = new DocumentFormat.OpenXml.Vml.Shape(new DocumentFormat.OpenXml.Vml.ImageData { RelationshipId = main.GetIdOfPart(image) })
                { Style = "width:20pt;height:20pt" };
            main.Document = new Document(new Body(new Paragraph(new Run(new Picture(shape)))));
        }
        var result = Render(ms.ToArray());
        Assert.Empty(result.Unsupported);
        string pdf = System.Text.Encoding.Latin1.GetString(result.Pdf);
        Assert.Contains("/Subtype/Image", pdf);
        Assert.DoesNotContain("/Interpolate true", pdf);
    }

    [Fact]
    public void MissingFontFallsBackAndIsReported()
    {
        var bytes = Document(body => body.Append(new Paragraph(new Run(
            new RunProperties(new RunFonts { Ascii = "Hive Missing Sans" }), new Text("Text")))));
        var result = Render(bytes);
        Assert.Contains("Hive Missing Sans", result.MissingFonts);
        Assert.Equal(1, result.Pages);
    }

    [Fact]
    public void GermanTextAndNumbersSurviveIntoThePdf()
    {
        var text = string.Concat(PageText(WordTestDocuments.Build(WordTestDocuments.Filled())));
        Assert.Contains("RE-2026-0042", text);
        Assert.Contains("Modulgebäude", text);
        Assert.Contains("2.975,00", text);
    }

    private static WordRenderResult Render(byte[] docx)
    {
        using var ms = new MemoryStream(docx);
        return DocxPdfRenderer.Render(ms, "test");
    }

    private static byte[] Document(Action<Body> fill)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var body = new Body();
            fill(body);
            body.Append(new SectionProperties(new PageSize { Width = 11906U, Height = 16838U },
                new PageMargin { Top = 1417, Bottom = 1134, Left = 1417, Right = 1417, Header = 708, Footer = 708, Gutter = 0U }));
            doc.AddMainDocumentPart().Document = new Document(body);
        }
        return ms.ToArray();
    }

    /// <summary>The strings the renderer drew, one entry per page.</summary>
    private static List<string> PageText(byte[] docx)
    {
        var pages = new List<string>();
        using var ms = new MemoryStream(docx);
        DocxPdfRenderer.Render(ms, "test", null, pages);
        return pages;
    }
}