using System.Globalization;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.Documents.Word;
using Balsoft.Hive.BDC.EInvoice;
using Balsoft.Hive.EInvoice;
using Balsoft.Hive.EInvoice.Pdf;
using Balsoft.Hive.EInvoice.Reading;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>What a reworked invoice turns into: the PDF, or an e-invoice with the checks that came up.</summary>
public sealed record ExportResult(byte[]? File, string FileName, string ContentType, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    public bool Ok => File is not null;
}

/// <summary>
/// The saved rework as Hive BDC's own Word invoice: the template is filled with the rework's values, drawn by the Word
/// renderer, and read back by the Word input's reader, so the PDF, ZUGFeRD and XRechnung pass exactly the checks the
/// service applies to a Word file (totals to the cent, BT-115 = BT-112 minus BT-113). Included positions are the
/// lines; included deduction blocks are the paid amount BT-113 and are listed in the note.
/// </summary>
public static partial class EInvoiceExport
{
    public const string Zugferd = "zugferd";
    public const string XRechnung = "xrechnung";

    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>A seller term the e-invoice needs, the rule that asks for it and the term that may stand in for it.</summary>
    public sealed record SellerNeed(string Term, string Rule, bool XRechnungOnly, string? Instead = null);

    /// <summary>
    /// The seller terms a plant needs: name (BR-06), country (BR-09), the VAT ID where the VAT categories ask for it (BR-IC-02,
    /// BR-G-02; BR-S-02 and its kin take the tax number too) or where no register number names the seller (BR-CO-26);
    /// XRechnung adds city (BR-DE-3), post code (BR-DE-4) and the IBAN its payment instructions are written from (BR-DE-1).
    /// BT-41 to BT-43 fall back to the contact on the draft, else the clerk P2Plus names.
    /// </summary>
    public static List<SellerNeed> SellerNeeds(IReadOnlyDictionary<string, string>? seller, IReadOnlySet<string> categories)
    {
        bool Has(string term) => seller is not null && seller.TryGetValue(term, out var v) && v.Trim().Length > 0;
        var needs = new List<SellerNeed> { new("BT-27", "BR-06", false), new("BT-40", "BR-09", false) };
        string? vatOrTax = categories.FirstOrDefault(c => c is "S" or "Z" or "E" or "AE");
        if (categories.Contains("K") || categories.Contains("G")) needs.Add(new("BT-31", categories.Contains("K") ? "BR-IC-02" : "BR-G-02", false));
        else if (vatOrTax is not null && !Has("BT-32")) needs.Add(new("BT-31", $"BR-{vatOrTax}-02", false, "BT-32"));
        else if (!Has("BT-30")) needs.Add(new("BT-31", "BR-CO-26", false, "BT-30"));
        needs.Add(new("BT-37", "BR-DE-3", true));
        needs.Add(new("BT-38", "BR-DE-4", true));
        needs.Add(new("BT-84", "BR-DE-1", true));
        return needs;
    }

    /// <summary>The VAT categories the lines get (BT-151): S above 0 %, the draft's category at 0 % (E without one).</summary>
    public static HashSet<string> Categories(ReworkDraft draft)
    {
        var included = draft.Positions.Where(p => p.Included).ToList();
        var categories = new HashSet<string>();
        if (included.Any(p => p.VatRate != 0m)) categories.Add("S");
        if (included.Any(p => p.VatRate == 0m)) categories.Add(draft.VatCategory.Trim().ToUpperInvariant() is { Length: > 0 } c ? c : "E");
        return categories;
    }

    public static WordInvoiceContent Content(ReworkDraft draft, InvoiceView printed, IReadOnlyDictionary<string, string>? seller, string format)
    {
        var c = new WordInvoiceContent();
        void Set(string tag, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) c.Fields[tag] = value.Trim();
        }

        var included = draft.Positions.Where(p => p.Included).ToList();
        var deductions = draft.Deductions.Where(d => d.Included).ToList();

        Set("BT-1", printed.NumberPrinted.Length > 0 ? printed.NumberPrinted : printed.InvoiceNo);
        Set("BT-2", Iso(draft.Date));
        Set("BT-3", TypeCode(printed, deductions.Count > 0));
        Set("BT-5", "EUR");
        Set("BT-9", Iso(draft.DueDate));
        Set("BT-20", draft.PaymentTerms);
        Set("BT-10", draft.BuyerReference);
        Set("BT-11", printed.ProjectNo);
        Set("BT-25", printed.CorrectedInvoiceNo);
        if (printed.CorrectedInvoiceNo.Length > 0) Set("BT-26", Iso(printed.CorrectedInvoiceDate));
        Set("BT-12", draft.ContractNo);
        Set("BT-13", OrderDate().Replace(draft.YourOrder, ""));
        Set("BT-17", draft.TenderNo);
        Set("BT-72", Iso(draft.AcceptanceDate));
        Set("BT-73", Iso(draft.PeriodStart));
        Set("BT-74", Iso(draft.PeriodEnd));
        Set("BT-56", draft.CustomerContact?.Name);
        Set("BT-57", draft.CustomerContact?.Phone);
        Set("BT-58", draft.CustomerContact?.Email);
        Set("BT-49", draft.BuyerEInvoiceAddress);
        Set(WordInvoiceReader.FormatTag, format == Zugferd ? Zugferd : XRechnung);

        var a = printed.BuyerAddress;
        var nameLines = draft.Recipient.Select(l => l.Trim()).Where(l => l.Length > 0).Take(a.NameLines).ToList();
        Set("BT-44", nameLines.Count > 0 ? string.Join(" ", nameLines) : a.Name);
        Set("BT-50", a.Street);
        Set("BT-53", a.Postcode);
        Set("BT-52", a.City);
        Set("BT-55", a.Country);
        Set("BT-48", draft.BuyerVatId);

        if (seller is not null)
            foreach (var (term, value) in seller)
                Set(term, value);
        else
            Set("BT-27", $"Verkäuferdaten fehlen (Werk {printed.Plant})");
        if (!c.Fields.ContainsKey("BT-41")) Set("BT-41", draft.Contact?.Name ?? printed.Contact.Name);
        if (!c.Fields.ContainsKey("BT-42")) Set("BT-42", draft.Contact?.Phone ?? printed.Contact.Phone);
        if (!c.Fields.ContainsKey("BT-43")) Set("BT-43", draft.Contact?.Email ?? printed.Contact.Email);

        Set("BT-22", Note(draft, deductions));
        if (draft.VatCategory.Trim().Length > 0 && included.Any(p => p.VatRate == 0m))
            Set("BT-120", InvoiceImport.PrintedVatNotes(draft, "").Vat);

        var byRate = new Dictionary<decimal, decimal>();
        foreach (var p in included)
        {
            decimal price = UnitPriceFor(p);
            var line = new Dictionary<string, string>
            {
                ["BT-126"] = p.Position.ToString(CultureInfo.InvariantCulture),
                ["BT-153"] = p.Text.Length > 0 ? p.Text : "Position " + p.Position,
                ["BT-129"] = Amount(p.Quantity),
                ["BT-130"] = UnitCode(p.Unit),
                ["BT-146"] = price.ToString("#,##0.00######", German),
                ["BT-152"] = Amount(p.VatRate),
                ["BT-131"] = Amount(p.Total),
                ["BT-154"] = p.Description.Trim(),
            };
            if (p.VatRate == 0m && draft.VatCategory.Trim().Length > 0) line["BT-151"] = draft.VatCategory.Trim().ToUpperInvariant();
            c.Lines.Add(line);
            byRate[p.VatRate] = byRate.GetValueOrDefault(p.VatRate) + p.Total;
        }
        decimal net = byRate.Values.Sum();
        decimal vat = byRate.Sum(kv => Round(kv.Value * kv.Key / 100m));
        decimal gross = net + vat;
        Set("BT-119", Amount(byRate.Count == 0 ? 19m : byRate.OrderByDescending(kv => Math.Abs(kv.Value)).First().Key));
        Set("BT-109", Amount(net));
        Set("BT-110", Amount(vat));
        Set("BT-112", Amount(gross));
        if (deductions.Count > 0)
        {
            decimal paid = deductions.Sum(d => d.Net + d.Vat);
            Set("BT-113", Amount(paid));
            Set("BT-115", Amount(gross - paid));
        }
        return c;
    }

    /// <summary>The document as Hive BDC's Word invoice (.docx bytes).</summary>
    public static byte[] Docx(WordInvoiceContent content)
    {
        using var ms = new MemoryStream();
        WordTemplateBuilder.Write(ms, content);
        return ms.ToArray();
    }

    public static ExportResult Pdf(ReworkDraft draft, InvoiceView printed, IReadOnlyDictionary<string, string>? seller)
    {
        var warnings = new List<string>();
        if (seller is null) warnings.Add(MissingSeller(printed));
        byte[] docx = Docx(Content(draft, printed, seller, Zugferd));
        var rendered = Render(docx, printed);
        var problems = rendered.Unsupported.Select(u => "The PDF cannot draw: " + u).ToList();
        warnings.AddRange(rendered.MissingFonts.Select(f => $"Font {f} is not installed; {SystemFontResolver.FallbackFamily} is used."));
        return problems.Count > 0
            ? new ExportResult(null, "", "", problems, warnings)
            : new ExportResult(rendered.Pdf, FileStem(printed) + ".pdf", "application/pdf", problems, warnings);
    }

    /// <summary>ZUGFeRD (PDF with the XML inside) or XRechnung (XML). Refused, with the reasons, when a check fails.</summary>
    /// <param name="carrier">The PDF the ZUGFeRD XML goes into (the company's letterhead); null: Hive BDC's own layout.</param>
    /// <param name="files">The draft's attached files; without the content of each one nothing is made.</param>
    public static ExportResult EInvoice(ReworkDraft draft, InvoiceView printed, IReadOnlyDictionary<string, string>? seller, string format,
        bool produce = true, Func<ExportResult>? carrier = null, IReadOnlyList<AttachedFile>? files = null)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        if (format is not (Zugferd or XRechnung))
            return new ExportResult(null, "", "", [$"Unknown format '{format}': zugferd or xrechnung."], warnings);
        if (seller is null) problems.Add(MissingSeller(printed));
        if (draft.PeriodStart is { } start && draft.PeriodEnd is { } end && end < start)
            problems.Add($"The service period ends on {end.ToString("dd.MM.yyyy", German)} (BT-74), before it starts on {start.ToString("dd.MM.yyyy", German)} (BT-73).");
        foreach (var need in SellerNeeds(seller, Categories(draft)).Where(n => seller is not null && (!n.XRechnungOnly || format == XRechnung)
            && (!seller.TryGetValue(n.Term, out var v) || v.Trim().Length == 0)))
            problems.Add($"Seller data of plant {printed.Plant}: {need.Term}{(need.Instead is { } i ? " or " + i : "")} is missing in the settings ({need.Rule}).");

        foreach (var missing in draft.Attachments.Where(a => files is null || files.All(f => f.File.Id != a.Id)))
            problems.Add($"The attached file {missing.Name} is missing (BT-125).");

        byte[] docx = Docx(Content(draft, printed, seller, format));
        WordInvoice read;
        using (var ms = new MemoryStream(docx)) read = WordInvoiceReader.Read(ms);
        problems.AddRange(read.Problems);
        if (problems.Count > 0) return new ExportResult(null, "", "", problems, warnings);

        var data = AxDocument.Parse(read.Json.ToJsonString());
        var invoice = InvoiceMapper.Map(data, warnings.Add, issueDateAsDeliveryDate: false);
        foreach (var (file, content) in files ?? [])
            invoice.SupportingDocuments.Add(new SupportingDocument
            {
                Reference = Path.GetFileNameWithoutExtension(file.Name), Description = file.Description.Length > 0 ? file.Description : null,
                Content = content, MimeCode = file.Type, FileName = file.Name,
            });
        var profile = EInvoiceGenerator.ProfileFor(data);
        var check = EInvoiceGenerator.Preflight(invoice, profile, warnings.Add);
        if (!check.IsValid)
            return new ExportResult(null, "", "", ["The e-invoice check failed; see the warnings."], warnings);
        try { ErpTotalsCheck.Verify(invoice, data); }
        catch (InvalidOperationException ex) { return new ExportResult(null, "", "", [ex.Message], warnings); }

        string stem = FileStem(printed);
        if (!produce) return new ExportResult([], stem, "", problems, warnings);
        if (format == XRechnung)
            return new ExportResult(EInvoiceGenerator.BuildCiiXml(invoice, profile), stem + ".xml", "application/xml", problems, warnings);

        byte[] carrierPdf;
        if (carrier is not null)
        {
            var printedPdf = carrier();
            warnings.AddRange(printedPdf.Warnings);
            if (printedPdf.File is null) return new ExportResult(null, "", "", printedPdf.Problems, warnings);
            carrierPdf = printedPdf.File;
        }
        else
        {
            var rendered = Render(docx, printed);
            if (rendered.Unsupported.Count > 0)
                return new ExportResult(null, "", "", rendered.Unsupported.Select(u => "The PDF cannot draw: " + u).ToList(), warnings);
            carrierPdf = rendered.Pdf;
        }
        string folder = Path.Combine(Path.GetTempPath(), "hivebdc-p2plus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string carrierFile = Path.Combine(folder, "carrier.pdf");
            string output = Path.Combine(folder, "zugferd.pdf");
            File.WriteAllBytes(carrierFile, carrierPdf);
            EInvoiceGenerator.WriteZugferd(invoice, profile, carrierFile, output, warnings.Add);
            return new ExportResult(File.ReadAllBytes(output), stem + ".pdf", "application/pdf", problems, warnings);
        }
        catch (InvalidOperationException ex)
        {
            return new ExportResult(null, "", "", [ex.Message], warnings);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The e-invoice inside an issued ZUGFeRD file; null when there is none.</summary>
    public static Invoice? Issued(byte[]? zugferd)
        => zugferd is { Length: > 0 } && HybridPdf.ExtractXml(zugferd) is { } xml ? CiiReader.Read(xml).Invoice : null;

    /// <summary>The terms XRechnung needs and the issued invoice lacks, in the order of the page.</summary>
    public static List<string> XRechnungNeeds(Invoice invoice)
    {
        var needs = new List<string>();
        if (string.IsNullOrWhiteSpace(invoice.BuyerReference)) needs.Add("BT-10");
        if (string.IsNullOrWhiteSpace(invoice.Seller.Contact?.Phone)) needs.Add("BT-42");
        if (string.IsNullOrWhiteSpace(invoice.Seller.Contact?.Email)) needs.Add("BT-43");
        if (!IsEInvoiceAddress(invoice.Buyer.ElectronicAddress?.Value)) needs.Add("BT-49");
        return needs;
    }

    /// <summary>
    /// The XRechnung of an issued invoice (<see cref="Issued"/>): its own content plus the terms it lacks, so a company
    /// changed since the issue does not get into it.
    /// </summary>
    public static ExportResult XRechnungOf(Invoice invoice, IReadOnlyDictionary<string, string> terms)
    {
        invoice.BusinessProcess = InvoiceMapper.BusinessProcess;
        if (terms.TryGetValue("BT-10", out var reference)) invoice.BuyerReference = reference;
        if (terms.TryGetValue("BT-49", out var address)) invoice.Buyer.ElectronicAddress = InvoiceMapper.BuyerElectronicAddress(address);
        if (terms.ContainsKey("BT-42") || terms.ContainsKey("BT-43"))
        {
            var contact = invoice.Seller.Contact ??= new Contact { Name = invoice.Seller.Name };
            if (terms.TryGetValue("BT-42", out var phone)) contact.Phone = phone;
            if (terms.TryGetValue("BT-43", out var email))
            {
                contact.Email = email;
                // As the mapper does: the contact's mail address is the seller's e-invoice address (BT-34).
                invoice.Seller.ElectronicAddress ??= new SchemedIdentifier(email, ElectronicAddressScheme.Email);
            }
        }
        var check = EInvoiceGenerator.Preflight(invoice, InvoiceProfile.XRechnung, _ => { });
        return check.IsValid
            ? new ExportResult(EInvoiceGenerator.BuildCiiXml(invoice, InvoiceProfile.XRechnung), "", "application/xml", [], [])
            : new ExportResult(null, "", "", check.Errors.Select(e => e.ToString()).ToList(), []);
    }

    /// <summary>BT-49 as XRechnung takes it: a mail address or a Leitweg-ID.</summary>
    public static bool IsEInvoiceAddress(string? value)
        => InvoiceMapper.BuyerElectronicAddress(value) is { } address && (address.Scheme != ElectronicAddressScheme.Email || MailAddress().IsMatch(address.Value));

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+$")]
    private static partial Regex MailAddress();

    /// <summary>
    /// 384 for a correction, 877 (final construction invoice) when earlier invoices are deducted, 875 (partial
    /// construction invoice) for a prepayment, else 380.
    /// </summary>
    public static string TypeCode(InvoiceView printed, bool deducts) => printed.Kind switch
    {
        "correction" => "384",
        _ when deducts => "877",
        "prepayment" => "875",
        _ => "380",
    };

    /// <summary>P2Plus sales units as UN/ECE codes: Stück is H87, no unit is a lump sum (LS), anything else C62.</summary>
    public static string UnitCode(string unit) => unit.Trim().ToLowerInvariant() switch
    {
        "" or "pauschal" or "psch" or "psch." or "pausch." => "LS",
        "stück" or "stk" or "stk." or "st" or "st." => "H87",
        "m²" or "m2" or "qm" => "MTK",
        "m" or "lfm" => "MTR",
        "std" or "std." or "h" => "HUR",
        "kg" => "KGM",
        _ => "C62",
    };

    /// <summary>
    /// The unit price the line is written with: the stored one when quantity times it gives the line amount, else the
    /// line amount divided by the quantity (P2Plus can store a price that no longer fits an edited amount).
    /// </summary>
    public static decimal UnitPriceFor(DraftPosition p)
    {
        if (Round(p.Quantity * p.UnitPrice) == p.Total || p.Quantity == 0m) return p.UnitPrice;
        decimal derived = Math.Round(p.Total / p.Quantity, 4, MidpointRounding.AwayFromZero);
        return Round(p.Quantity * derived) == p.Total ? derived : p.UnitPrice;
    }

    public static string FileStem(InvoiceView printed)
        => new string((printed.NumberPrinted.Length > 0 ? printed.NumberPrinted : printed.InvoiceNo)
            .Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_').ToArray());

    [GeneratedRegex(@"(^|\s)vom \d{2}\.\d{2}\.\d{4}\s*$")]
    private static partial Regex OrderDate();

    private static string Note(ReworkDraft draft, List<DeductionBlock> deductions)
    {
        var lines = draft.Subject.Where(s => s.Trim().Length > 0).ToList();
        if (draft.CustomerOrderNo.Trim().Length > 0) lines.Add("Auftragsnummer: " + draft.CustomerOrderNo.Trim());
        if (deductions.Count > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add("Abzüglich bereits berechneter Leistungen:");
            foreach (var d in deductions)
            {
                string date = d.Date is { } dt ? " vom " + dt.ToString("dd.MM.yyyy", German) : "";
                lines.Add($"{d.NumberPrinted.DefaultIfEmpty(d.InvoiceNo)}{date}: netto {Amount(d.Net)} EUR, USt {Amount(d.Vat)} EUR, brutto {Amount(d.Net + d.Vat)} EUR");
                foreach (var pay in d.Payments.Where(x => (x.Amount ?? 0m) != 0m))
                    lines.Add($"   bezahlt{(pay.Date is { } pd ? " am " + pd.ToString("dd.MM.yyyy", German) : "")}: {Amount(pay.Amount ?? 0m)} EUR");
            }
        }
        string remark = LayoutTemplate.Plain(draft.Remark.Replace("\r\n", "\n")).Trim();
        if (remark.Length > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(remark);
        }
        return string.Join("\n", lines);
    }

    /// <summary>Drawn without the template's placeholders ("TT.MM.JJJJ", "BT-154 Beschreibung"): an empty field prints empty.</summary>
    private static WordRenderResult Render(byte[] docx, InvoiceView printed)
    {
        using var ms = new MemoryStream();
        ms.Write(docx);
        ClearPlaceholders(ms);
        ms.Position = 0;
        return DocxPdfRenderer.Render(ms, printed.NumberPrinted);
    }

    /// <summary>Empties every run styled as placeholder text; the reader and the e-invoice keep using the unchanged document.</summary>
    internal static void ClearPlaceholders(Stream docx)
    {
        using var doc = WordprocessingDocument.Open(docx, true);
        var parts = new List<OpenXmlPart> { doc.MainDocumentPart! };
        parts.AddRange(doc.MainDocumentPart!.HeaderParts);
        parts.AddRange(doc.MainDocumentPart.FooterParts);
        foreach (var part in parts)
        {
            // An empty block field (BT-154 under a line) would leave a blank paragraph; a table cell keeps one paragraph.
            foreach (var block in part.RootElement!.Descendants<SdtBlock>()
                .Where(b => b.SdtProperties?.GetFirstChild<ShowingPlaceholder>() is not null).ToList())
            {
                if (block.Parent is TableCell cell && cell.ChildElements.Count(e => e is Paragraph or SdtBlock or Table) == 1)
                    continue;
                block.Remove();
            }
            foreach (var run in part.RootElement!.Descendants<Run>()
                .Where(r => r.RunProperties?.RunStyle?.Val?.Value == "PlaceholderText").ToList())
                foreach (var text in run.Elements<Text>()) text.Text = "";
        }
    }

    private static string MissingSeller(InvoiceView printed)
        => $"No seller data for plant {printed.Plant} (settings HiveBDC:P2Plus:Sellers:{printed.Plant}).";

    private static string Amount(decimal value) => value.ToString("#,##0.00##", German);

    private static string? Iso(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string DefaultIfEmpty(this string value, string fallback) => value.Length > 0 ? value : fallback;
}