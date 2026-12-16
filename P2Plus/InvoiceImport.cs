using System.Globalization;
using System.Text.RegularExpressions;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// How one monthly Excel file of a company becomes invoices: which file it is, which column holds which value, and the
/// fixed texts. One row is one invoice, as in a Word mail merge.
/// </summary>
public sealed class ImportProfile
{
    public string Name { get; set; } = "";

    /// <summary>File name with * as wildcard ("*Umlage*"); empty fits every name. It separates files with the same headings.</summary>
    public string FileName { get; set; } = "";

    /// <summary>The sheet's name; empty: the first sheet.</summary>
    public string Sheet { get; set; } = "";

    /// <summary>Value name (<see cref="InvoiceImport.Values"/>) to column heading.</summary>
    public Dictionary<string, string> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Title { get; set; } = "Rechnung";

    /// <summary>The position text; {Month} is the row's month.</summary>
    public string Text { get; set; } = "";
    public string Initials { get; set; } = "";
    public DraftContact? Contact { get; set; }

    /// <summary>Payment is due this many days after the invoice date (BT-9); 0: at once, null: no due date.</summary>
    public int? DueDays { get; set; }

    /// <summary>The payment terms as printed ({{PaymentTerms}} in the letterhead) and as the e-invoice says them (BT-20).</summary>
    public string PaymentTerms { get; set; } = "";

    /// <summary>The row's month is the service period (BT-73, BT-74).</summary>
    public bool MonthIsPeriod { get; set; }

    /// <summary>This invoice type's own letterhead (.docx below the settings folder); empty: the company's.</summary>
    public string Layout { get; set; } = "";
}

/// <summary>Where an imported invoice comes from. The service keeps it; a client cannot change it.</summary>
public sealed class ImportOrigin
{
    public string Profile { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileId { get; set; }
    public int Row { get; set; }

    /// <summary>What the import noticed on this row and the clerk should look at.</summary>
    public List<EditorMessage> Warnings { get; set; } = [];
}

/// <summary>A row that became no invoice: skipped on purpose, or an error.</summary>
public sealed record ImportRow(int Row, string Number, string Buyer, EditorMessage Reason);

/// <summary>What a file gives before anything is saved. <see cref="Refused"/> stops the whole file.</summary>
public sealed record ImportResult(List<OwnInvoice> Invoices, List<ImportRow> Skipped, List<ImportRow> Errors, EditorMessage? Refused);

/// <summary>Reads the rows of a monthly Excel file into invoice drafts. Nothing is saved here.</summary>
public static partial class InvoiceImport
{
    public const string ReverseCharge = "AE";
    private const string ReverseChargeText = "Steuerschuldnerschaft des Leistungsempfängers";

    /// <summary>The values a profile can map, and whether a file must have them.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Values = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
    {
        ["Buyer"] = true, ["Street"] = true, ["Postcode"] = true, ["City"] = true, ["CustomerNo"] = true,
        ["NumberStart"] = false, ["Number"] = true, ["Date"] = true, ["Month"] = false,
        ["VatRate"] = true, ["Net"] = true, ["Vat"] = false,
        ["VatNote"] = false, ["BuyerVatNote"] = false, ["SellerVatNote"] = false,
    };

    /// <summary>
    /// The VAT lines of the print. Reverse charge always has all three: what the file does not say comes from the draft,
    /// so a VAT ID typed by the clerk is on the page and not only in the e-invoice.
    /// </summary>
    public static (string Vat, string Buyer, string Seller) PrintedVatNotes(ReworkDraft draft, string sellerVatId)
    {
        if (!IsReverseCharge(draft)) return (draft.VatNote, draft.BuyerVatNote, draft.SellerVatNote);
        return (Or(draft.VatNote, ReverseChargeText), Or(draft.BuyerVatNote, Line("Ihre", draft.BuyerVatId)), Or(draft.SellerVatNote, Line("Unsere", sellerVatId)));

        static string Or(string text, string otherwise) => text.Trim().Length > 0 ? text : otherwise;
        static string Line(string whose, string vatId) => vatId.Trim().Length > 0 ? $"{whose} USt-Id-Nr. {vatId.Trim()}" : "";
    }

    internal static bool IsReverseCharge(ReworkDraft draft)
        => string.Equals(draft.VatCategory.Trim(), ReverseCharge, StringComparison.OrdinalIgnoreCase) && draft.Positions.Any(p => p.Included && p.VatRate == 0m);

    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    private static readonly Dictionary<string, string> Countries = new(StringComparer.Ordinal)
    {
        ["D"] = "DE", ["DE"] = "DE", ["F"] = "FR", ["FR"] = "FR", ["L"] = "LU", ["LU"] = "LU", ["CH"] = "CH", ["A"] = "AT", ["AT"] = "AT",
        ["B"] = "BE", ["BE"] = "BE", ["NL"] = "NL", ["I"] = "IT", ["IT"] = "IT", ["PL"] = "PL", ["CZ"] = "CZ", ["DK"] = "DK", ["E"] = "ES", ["ES"] = "ES",
    };

    [GeneratedRegex(@"^([A-Z]{1,2})\s*-\s*(.+)$")]
    private static partial Regex PostcodePrefix();

    [GeneratedRegex(@"(?:^|[\s.:])([A-Z]{2}[ \-]?[0-9A-Z][0-9A-Z .\-]{5,20})$")]
    private static partial Regex VatIdAtEnd();

    /// <summary>What makes a profile unusable: no name, an unknown value, a required value without a column.</summary>
    public static string? Problem(ImportProfile profile)
    {
        if (profile.Name.Trim().Length == 0) return "an import has no name";
        if (profile.Columns.Keys.FirstOrDefault(k => !Values.ContainsKey(k)) is { } unknown) return $"import {profile.Name} maps the unknown value {unknown}";
        if (Values.FirstOrDefault(v => v.Value && Column(profile, v.Key).Length == 0).Key is { } missing) return $"import {profile.Name} has no column for {missing}";
        if (profile.DueDays is < 0 or > 3650) return $"import {profile.Name} has {profile.DueDays} days until payment";
        return null;
    }

    /// <summary>The profiles whose file name and headings fit the file.</summary>
    public static List<ImportProfile> Fitting(IEnumerable<ImportProfile> profiles, string fileName, byte[] file)
        => profiles.Where(p => NameFits(p.FileName, fileName) && HeadingsFit(p, file)).ToList();

    private static bool HeadingsFit(ImportProfile profile, byte[] file)
    {
        try
        {
            return Headings(profile, ExcelSheet.Read(file, profile.Sheet)).Missing.Count == 0;
        }
        catch (ExcelFileException ex) when (ex.Code == "excelNoSheet")
        {
            return false;
        }
    }

    internal static bool NameFits(string pattern, string fileName)
        => pattern.Trim().Length == 0
           || Regex.IsMatch(fileName.Normalize(), "^" + Regex.Escape(pattern.Trim().Normalize()).Replace("\\*", ".*") + "$",
               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    /// <param name="knownVatId">The buyer's VAT ID kept from earlier, by customer number; "" when none is known.</param>
    public static ImportResult Read(ImportProfile profile, P2PlusCompany company, byte[] file, Func<string, string> knownVatId)
    {
        var result = new ImportResult([], [], [], null);
        var sheet = ExcelSheet.Read(file, profile.Sheet);
        var (header, columns, missing) = Headings(profile, sheet);
        if (missing.Count > 0)
            return result with { Refused = new("importColumns", $"The file has no column {string.Join(", ", missing)}; nothing was imported.", ("columns", string.Join(", ", missing))) };

        string ownVatId = Compact(company.Seller.GetValueOrDefault("BT-31") ?? "");
        foreach (int row in sheet.Rows.Where(r => r > header))
        {
            ExcelCell Cell(string value) => columns.TryGetValue(value, out var column) ? sheet.Cell(row, column) : ExcelCell.Empty;
            // Helper rows below the table (current month, totals) have neither a customer number nor an address.
            if (Cell("CustomerNo").IsEmpty && Cell("Street").IsEmpty) continue;

            string buyer = OneLine(Cell("Buyer").Text);
            string suffix = NumberText(Cell("Number"));
            string number = suffix.Length == 0 ? "" : Cell("NumberStart").Text.Trim() + suffix;
            void Error(string code, string text, params (string, string)[] args) => result.Errors.Add(new ImportRow(row, number, buyer, new EditorMessage(code, text, args)));

            if (Values.Keys.FirstOrDefault(v => Cell(v).IsError) is { } broken)
            {
                string heading = Column(profile, broken);
                Error("importCellError", $"The cell {heading} holds an Excel error ({Cell(broken).Text}).", ("column", heading), ("value", Cell(broken).Text));
                continue;
            }
            if (Amount(Cell("Net")) is not { } net)
            {
                if (Cell("Net").IsEmpty) result.Skipped.Add(new ImportRow(row, number, buyer, new("importNoAmount", "No amount.")));
                else Error("importAmount", $"The amount {Cell("Net").Text} cannot be read.", ("value", Cell("Net").Text));
                continue;
            }
            net = Round(net);
            if (net == 0m)
            {
                result.Skipped.Add(new ImportRow(row, number, buyer, new("importNoAmount", "No amount.")));
                continue;
            }
            if (number.Length == 0)
            {
                Error("importNoNumber", $"The row has the amount {net.ToString("N2", German)} but no invoice number.", ("amount", net.ToString("N2", German)));
                continue;
            }
            if (net < 0m)
            {
                Error("importNegative", "The amount is negative; make a correction invoice instead.");
                continue;
            }
            if (Date(Cell("Date")) is not { } date)
            {
                Error("importDate", $"The date {Cell("Date").Text} cannot be read.", ("value", Cell("Date").Text));
                continue;
            }
            if (Amount(Cell("VatRate")) is not { } rate || rate < 0m || rate >= 100m)
            {
                Error("importVatRate", $"The VAT rate {Cell("VatRate").Text} cannot be read.", ("value", Cell("VatRate").Text));
                continue;
            }
            if (rate is > 0m and < 1m) rate *= 100m; // a cell formatted as percent

            string sellerVatId = VatId(Cell("SellerVatNote").Text);
            if (ownVatId.Length > 0 && sellerVatId.Length > 0 && sellerVatId != ownVatId)
                return new ImportResult([], [], [], new("importOtherCompany",
                    $"The file belongs to another company: row {row} names the seller VAT ID {sellerVatId}, {company.Name} has {ownVatId}. Nothing was imported.",
                    ("row", $"{row}"), ("found", sellerVatId), ("company", company.Name), ("expected", ownVatId)));

            result.Invoices.Add(Invoice(profile, company, row, number, buyer, net, rate, date, Cell, knownVatId));
        }

        foreach (var twice in result.Invoices.GroupBy(i => i.AssignedNumber, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            foreach (var invoice in twice)
            {
                result.Invoices.Remove(invoice);
                result.Errors.Add(new ImportRow(invoice.Import!.Row, invoice.AssignedNumber, invoice.Buyer.Name,
                    new("importTwice", $"The number {twice.Key} is in the file more than once.", ("number", twice.Key))));
            }
        result.Errors.Sort((a, b) => a.Row.CompareTo(b.Row));
        return result;
    }

    private static OwnInvoice Invoice(ImportProfile profile, P2PlusCompany company, int row, string number, string buyer, decimal net, decimal rate,
        DateOnly date, Func<string, ExcelCell> cell, Func<string, string> knownVatId)
    {
        var warnings = new List<EditorMessage>();
        string street = OneLine(cell("Street").Text), city = OneLine(cell("City").Text), customerNo = cell("CustomerNo").Text.Trim();
        var (printedPostcode, postcode, country) = Postcode(cell("Postcode"));
        if (country.Length == 0)
            warnings.Add(new("importCountry", $"The country is not clear from the postcode {printedPostcode}; enter it.", ("postcode", printedPostcode)));

        string vatNote = OneLine(cell("VatNote").Text), buyerVatNote = OneLine(cell("BuyerVatNote").Text);
        string category = rate == 0m && vatNote.Contains(ReverseChargeText, StringComparison.OrdinalIgnoreCase) ? ReverseCharge : "";
        string vatId = VatId(buyerVatNote);
        if (vatId.Length == 0) vatId = knownVatId(customerNo);
        if (rate == 0m && category.Length == 0)
            warnings.Add(new("vatCategoryMissing", "The VAT is 0 %, but the reason is missing; choose it before issuing."));
        if (category == ReverseCharge && vatId.Length == 0)
            warnings.Add(new("buyerVatIdMissing", "Reverse charge needs the buyer's VAT ID; enter it before issuing."));

        string month = Month(cell("Month"), date);
        DateOnly? from = profile.MonthIsPeriod && DateOnly.TryParseExact(month, "MMMM yyyy", German, DateTimeStyles.None, out var first) ? first : null;
        if (profile.MonthIsPeriod && from is null)
            warnings.Add(new("importPeriod", $"The month {month} cannot be read; enter the service period.", ("value", month)));

        decimal vat = Round(net * rate / 100m);
        if (Amount(cell("Vat")) is { } stated && Round(stated) != vat)
            warnings.Add(new("importVatDiffers", $"The Excel has {Round(stated).ToString("N2", German)} VAT, calculated is {vat.ToString("N2", German)}; the calculated VAT is used.",
                ("excel", Round(stated).ToString("N2", German)), ("calculated", vat.ToString("N2", German))));

        var invoice = new OwnInvoice
        {
            Company = company.Code,
            AssignedNumber = number,
            CustomerNo = customerNo,
            Buyer = new OwnBuyer { Name = buyer, Street = street, Postcode = postcode, City = city, Country = country, NameLines = 1 },
            Import = new ImportOrigin { Profile = profile.Name, Row = row, Warnings = warnings },
            Draft = new ReworkDraft
            {
                Title = profile.Title,
                Date = date,
                DueDate = profile.DueDays is { } days ? date.AddDays(days) : null,
                Initials = profile.Initials,
                Contact = profile.Contact is { } c ? new DraftContact { Name = c.Name, Phone = c.Phone, Email = c.Email } : null,
                Recipient = [buyer, street, $"{printedPostcode} {city}".Trim()],
                VatCategory = category,
                BuyerVatId = vatId,
                VatNote = vatNote,
                BuyerVatNote = buyerVatNote,
                SellerVatNote = OneLine(cell("SellerVatNote").Text),
                PaymentTerms = profile.PaymentTerms.Trim(),
                PeriodStart = from,
                PeriodEnd = from?.AddMonths(1).AddDays(-1),
                Positions =
                [
                    new DraftPosition
                    {
                        Position = 1, Text = profile.Text.Replace("{Month}", month, StringComparison.Ordinal).Trim(),
                        Quantity = 1m, UnitPrice = net, VatRate = rate, Source = ReworkEngine.Manual,
                    },
                ],
            },
        };
        OwnInvoice.Recalculate(invoice.Draft);
        return invoice;
    }

    /// <summary>The heading row (one of the first ten) with the column of each mapped value, and the required headings it lacks.</summary>
    private static (int Row, Dictionary<string, string> Columns, List<string> Missing) Headings(ImportProfile profile, ExcelSheet sheet)
    {
        (int Row, Dictionary<string, string> Columns, List<string> Missing)? best = null;
        foreach (int row in sheet.Rows.TakeWhile(r => r <= 10))
        {
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (value, _) in Values)
            {
                string heading = Column(profile, value);
                if (heading.Length == 0) continue;
                var hit = sheet.Row(row).FirstOrDefault(c => string.Equals(OneLine(c.Value.Text), OneLine(heading), StringComparison.OrdinalIgnoreCase));
                if (hit.Key is not null) found[value] = hit.Key;
            }
            // A mapped optional column must be there too: without it a VAT note would be lost silently.
            var missing = Values.Keys.Where(v => Column(profile, v).Length > 0 && !found.ContainsKey(v)).Select(v => OneLine(Column(profile, v))).ToList();
            if (best is null || missing.Count < best.Value.Missing.Count) best = (row, found, missing);
        }
        return best ?? (0, [], Values.Keys.Select(v => OneLine(Column(profile, v))).Where(h => h.Length > 0).ToList());
    }

    private static string Column(ImportProfile profile, string value)
        => profile.Columns.FirstOrDefault(c => string.Equals(c.Key, value, StringComparison.OrdinalIgnoreCase)).Value?.Trim() ?? "";

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The running number; Excel drops the leading zero of a number cell, so 3 is 03.</summary>
    private static string NumberText(ExcelCell cell)
        => cell.Number is { } n && n == Math.Floor(n) ? n.ToString("00", CultureInfo.InvariantCulture) : cell.Text.Trim();

    private static decimal? Amount(ExcelCell cell)
        => cell.Number ?? (decimal.TryParse(cell.Text.Replace("€", "").Replace("EUR", "").Trim(), NumberStyles.Number, German, out var amount) ? amount : null);

    private static DateOnly? Date(ExcelCell cell)
    {
        if (cell.Number is { } serial) return serial is > 1 and < 2958466 ? DateOnly.FromDateTime(DateTime.FromOADate((double)serial)) : null;
        return DateOnly.TryParseExact(cell.Text, ["dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    private static string Month(ExcelCell cell, DateOnly invoiceDate)
        => cell.IsEmpty ? invoiceDate.ToString("MMMM yyyy", German) : cell.Number is not null && Date(cell) is { } date ? date.ToString("MMMM yyyy", German) : OneLine(cell.Text);

    /// <summary>The postcode as printed, without its country prefix, and the country ("" when the file does not say).</summary>
    private static (string Printed, string Postcode, string Country) Postcode(ExcelCell cell)
    {
        // Excel drops the leading zero of a German postcode stored as a number (1640 is 01640).
        string text = cell.Number is { } n && n is >= 1000 and < 10000 && n == Math.Floor(n) ? n.ToString("00000", CultureInfo.InvariantCulture) : cell.Text.Trim();
        if (PostcodePrefix().Match(text) is { Success: true } m)
            return (text, m.Groups[2].Value.Trim(), Countries.GetValueOrDefault(m.Groups[1].Value, ""));
        return (text, text, text.Length == 5 && text.All(char.IsAsciiDigit) ? "DE" : "");
    }

    /// <summary>The VAT ID at the end of a printed note ("Ihre Ust-Id-Nr. FR 934 435 021 66"), without spaces.</summary>
    internal static string VatId(string note)
        => VatIdAtEnd().Match(OneLine(note)) is { Success: true } m && Compact(m.Groups[1].Value) is { Length: >= 8 } id ? id : "";

    internal static string Compact(string text) => new(text.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}