using System.Globalization;
using Balsoft.Hive.BDC.Documents.Word;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>One EN 16931 term of a draft as the console shows it.</summary>
/// <param name="Level">always, xrechnung (mandatory there only) or optional, for this draft.</param>
/// <param name="Rule">The rule that makes it mandatory; empty for an optional term.</param>
/// <param name="Value">What the e-invoice gets: dates as yyyy-MM-dd, amounts with a decimal point.</param>
/// <param name="Source">invoice, companies, calculated or fixed.</param>
/// <param name="AtIssue">True for the number of a draft that gets it when it is issued.</param>
public sealed record InvoiceTerm(string Term, string Level, string Rule, string Value, string Source, bool AtIssue = false)
{
    public bool Filled => Value.Length > 0;
}

/// <summary>
/// The EN 16931 terms of a draft with their values, taken from <see cref="EInvoiceExport.Content"/>, and which of them are
/// mandatory: by EN 16931 (BR), by XRechnung (BR-DE, PEPPOL) or because Hive BDC does not export or issue without them (HIVE).
/// </summary>
public static class InvoiceTerms
{
    public const string Always = "always";
    public const string XRechnung = "xrechnung";
    public const string Optional = "optional";

    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
    private static readonly HashSet<string> Amounts = ["BT-109", "BT-110", "BT-112", "BT-113", "BT-115"];
    private static readonly string[] SellerTerms = ["BT-27", "BT-35", "BT-38", "BT-37", "BT-40", "BT-31", "BT-32", "BT-30", "BT-33", "BT-84", "BT-86"];
    private static readonly string[] Lines = ["BT-126", "BT-153", "BT-129", "BT-130", "BT-146", "BT-131", "BT-152", "BT-154"];

    /// <summary>Tags of the export that are no term of their own: the format and the header rate, which the lines carry.</summary>
    internal static readonly HashSet<string> Internal = [WordInvoiceReader.FormatTag, "BT-119"];

    /// <summary>The terms as the page marks them: once XRechnung is the chosen format, what only XRechnung needs is mandatory.</summary>
    public static IEnumerable<InvoiceTerm> Shown(ReworkDraft draft, InvoiceView printed, IReadOnlyDictionary<string, string>? seller, OwnInvoice? own = null)
        => Of(draft, printed, seller, own).Select(t => t.Level == XRechnung && draft.EInvoiceFormat == EInvoiceExport.XRechnung ? t with { Level = Always } : t);

    /// <param name="own">The invoice when it was made in Hive BDC: its issue asks for more than the export does.</param>
    public static IReadOnlyList<InvoiceTerm> Of(ReworkDraft draft, InvoiceView printed, IReadOnlyDictionary<string, string>? seller, OwnInvoice? own = null)
    {
        var content = EInvoiceExport.Content(draft, printed, seller, EInvoiceExport.XRechnung);
        string Value(string term) => content.Fields.TryGetValue(term, out var v) ? v : "";
        var terms = new List<InvoiceTerm>();
        void Add(string term, string level, string rule, string source = "invoice", string? value = null)
            => terms.Add(new(term, level, level == Optional ? "" : rule, value ?? (Amounts.Contains(term) ? Invariant(Value(term)) : Value(term)), source));

        bool zeroRate = draft.Positions.Any(p => p.Included && p.VatRate == 0m);
        string category = zeroRate ? draft.VatCategory.Trim().ToUpperInvariant() : "";
        bool due = content.Fields.ContainsKey("BT-9"), payBy = due || content.Fields.ContainsKey("BT-20");
        bool owed = Number(Value(content.Fields.ContainsKey("BT-115") ? "BT-115" : "BT-112")) > 0m;

        if (own is { IsIssued: false })
            terms.Add(new("BT-1", Always, "BR-02", own.AssignedNumber.Trim(), "invoice", AtIssue: own.AssignedNumber.Trim().Length == 0));
        else Add("BT-1", Always, "BR-02");
        Add("BT-2", Always, "BR-03");
        Add("BT-3", Always, "BR-04", "calculated");
        Add("BT-5", Always, "BR-05", "fixed");
        Add("BT-9", owed && (due || !payBy) ? Always : Optional, "BR-CO-25");
        Add("BT-10", XRechnung, "BR-DE-15");
        Add("BT-11", Optional, "");
        Add("BT-12", Optional, "");
        Add("BT-13", Optional, "");
        Add("BT-17", Optional, "");
        Add("BT-20", owed && payBy && !due ? Always : Optional, "BR-CO-25");
        Add("BT-22", Optional, "");
        Add("BT-25", Optional, "");
        Add("BT-26", Optional, "");

        var categories = EInvoiceExport.Categories(draft);
        var needs = EInvoiceExport.SellerNeeds(seller, categories).ToDictionary(n => n.Term);
        foreach (var term in SellerTerms)
            Add(term, needs.TryGetValue(term, out var need) ? need.XRechnungOnly ? XRechnung : Always : Optional, need?.Rule ?? "",
                "companies", seller is null ? "" : null);
        // The mapper names the company where the contact has no name.
        Add("BT-41", XRechnung, "BR-DE-5", value: Value("BT-41").Length > 0 || seller is null ? null : Value("BT-27"));
        Add("BT-42", XRechnung, "BR-DE-6");
        Add("BT-43", XRechnung, "BR-DE-7");

        Add("BT-44", Always, "BR-07");
        Add("BT-48", category is "AE" or "K" ? Always : Optional, category == "K" ? "BR-IC-02" : "BR-AE-02");
        Add("BT-49", XRechnung, "PEPPOL-EN16931-R010");
        Add("BT-50", Optional, "");
        Add("BT-52", XRechnung, "BR-DE-8");
        Add("BT-53", XRechnung, "BR-DE-9");
        // The mapper writes DE for an empty country; an invoice made here is not issued without one.
        Add("BT-55", Always, "BR-11", value: own is null && Value("BT-55").Length == 0 ? "DE" : null);
        Add("BT-56", Optional, "");
        Add("BT-57", Optional, "");
        Add("BT-58", Optional, "");
        bool period = Value("BT-73").Length > 0 || Value("BT-74").Length > 0;
        Add("BT-72", categories.Contains("K") && !period ? Always : Optional, "BR-IC-11");
        Add("BT-73", Optional, "");
        Add("BT-74", Optional, "");
        // Without a delivery date the mapper names the buyer as deliver-to party, so the CII delivery element is not empty.
        Add("BT-70", Optional, "", "calculated", Value("BT-72").Length == 0 ? Value("BT-44") : "");

        Add("BT-109", Always, "BR-13", "calculated");
        Add("BT-110", Always, "BR-CO-14", "calculated");
        Add("BT-112", Always, "BR-14", "calculated");
        Add("BT-113", Optional, "", "calculated");
        Add("BT-115", Always, "BR-15", "calculated", Invariant(Value(content.Fields.ContainsKey("BT-115") ? "BT-115" : "BT-112")));

        Add("BT-122", Optional, "", value: Joined(draft.Attachments.Select(f => Path.GetFileNameWithoutExtension(f.Name))));
        Add("BT-123", Optional, "", value: Joined(draft.Attachments.Select(f => f.Description)));
        Add("BT-125", Optional, "", value: Joined(draft.Attachments.Select(f => f.Name)));

        // Without a note the mapper writes the standard reason of the category.
        Add("BT-120", zeroRate ? Always : Optional, "BR-E-10", value: zeroRate && Value("BT-120").Length == 0 ? "standard" : null);
        foreach (var term in Lines)
            Add(term, term == "BT-154" ? Optional : Always, term switch
            {
                "BT-126" => "BR-21", "BT-129" => "BR-22", "BT-130" => "BR-23", "BT-131" => "BR-24", "BT-153" => "BR-25", "BT-146" => "BR-26", _ => "BR-S-05",
            }, value: content.Lines.FirstOrDefault() is { } line && line.TryGetValue(term, out var text) ? text : "");
        bool mustChoose = own?.Import is not null && zeroRate && category.Length == 0;
        Add("BT-151", Always, mustChoose ? "HIVE" : "BR-CO-04",
            value: mustChoose || content.Lines.Count == 0 ? "" : category.Length > 0 ? category : zeroRate ? "E" : "S");
        return terms;
    }

    private static string Joined(IEnumerable<string> values) => string.Join(", ", values.Where(v => v.Length > 0));

    private static decimal Number(string german) => german.Length == 0 ? 0m : decimal.Parse(german, NumberStyles.Number, German);

    private static string Invariant(string german) => german.Length == 0 ? "" : Number(german).ToString(CultureInfo.InvariantCulture);
}