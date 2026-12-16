using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// One issuing company of the P2Plus installation: its seller data for the e-invoice, its Word letterhead and the
/// invoices it issues. <see cref="Match"/> entries: a printed-number prefix ("17C"), "plant:{AOWERK}", or "*" for every
/// invoice no other company claims.
/// </summary>
public sealed class P2PlusCompany
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Match { get; set; } = [];

    /// <summary>EN 16931 seller terms: BT-27 name, BT-35 street, BT-38 postcode, BT-37 city, BT-40 country, BT-31 VAT ID, BT-32 tax number, BT-84 IBAN, BT-86 BIC.</summary>
    public Dictionary<string, string> Seller { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The company's letterhead (.docx with Hive BDC placeholders); relative to the settings file. Empty: the generic Hive BDC layout.</summary>
    public string Layout { get; set; } = "";

    /// <summary>
    /// The company's connectors: "p2plus" when its invoices also come from P2Plus (then <see cref="Match"/> says which).
    /// Null in a settings file from before connectors: the company then has P2Plus when it has match rules.
    /// </summary>
    public List<string>? Connectors { get; set; }

    /// <summary>The number range of the invoices made in Hive BDC (<see cref="NumberRange"/>); empty: the company cannot issue them.</summary>
    public string NumberPattern { get; set; } = "";

    /// <summary>The monthly Excel files that become invoices; set in the settings file. Null in a request: the stored ones stay.</summary>
    public List<ImportProfile>? Imports { get; set; }

    /// <summary>The company as this invoice prints: with the letterhead of its import when that has its own.</summary>
    public P2PlusCompany PrintingFor(OwnInvoice invoice)
    {
        string layout = Imports?.FirstOrDefault(p => string.Equals(p.Name, invoice.Import?.Profile, StringComparison.OrdinalIgnoreCase))?.Layout.Trim() ?? "";
        if (layout.Length == 0) return this;
        var copy = (P2PlusCompany)MemberwiseClone();
        copy.Layout = layout;
        return copy;
    }

    /// <summary>The company's color in the console, as #RRGGBB, the same for every user; empty: the console's own gold.</summary>
    public string Color { get; set; } = "";
}

/// <summary>Which company an invoice belongs to, or why none.</summary>
public sealed record CompanyMatch(P2PlusCompany? Company, string? Problem);

public static class P2PlusCompanies
{
    public const string Unassigned = "";
    public const string P2PlusConnector = "p2plus";

    public static bool IsColor(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, "^#[0-9A-F]{6}$");

    public static bool HasP2Plus(P2PlusCompany company)
        => company.Connectors is { } list ? list.Any(c => string.Equals(c.Trim(), P2PlusConnector, StringComparison.OrdinalIgnoreCase)) : company.Match.Count > 0;

    /// <summary>True when P2Plus invoices belong to this list at all: a company has the connector, or no company is set up (the plain P2Plus editor).</summary>
    public static bool UsesP2Plus(IReadOnlyList<P2PlusCompany> companies) => companies.Count == 0 || companies.Any(HasP2Plus);

    /// <summary>
    /// The companies of the settings; an old settings file with only <see cref="P2PlusOptions.Sellers"/> gets one company
    /// per seller entry ("*" matches every invoice, a plant entry its plant).
    /// </summary>
    public static List<P2PlusCompany> Effective(P2PlusOptions options)
    {
        if (options.Companies.Count > 0) return options.Companies;
        return options.Sellers.Where(kv => kv.Value.Count > 0).Select(kv => new P2PlusCompany
        {
            Code = kv.Key == "*" ? "DEFAULT" : "PLANT" + kv.Key.Trim(),
            Name = kv.Value.TryGetValue("BT-27", out var name) ? name : kv.Key,
            Match = [kv.Key == "*" ? "*" : "plant:" + kv.Key.Trim()],
            Connectors = [P2PlusConnector],
            Seller = new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase),
        }).ToList();
    }

    /// <summary>Problems that make the company list unusable: missing codes, a code twice, two companies claiming the same invoices.</summary>
    public static List<EditorMessage> Validate(IReadOnlyList<P2PlusCompany> companies)
    {
        var problems = new List<EditorMessage>();
        foreach (var c in companies.Where(c => c.Code.Trim().Length == 0))
            problems.Add(new("companyNoCode", $"A company has no code ({c.Name}).", ("name", c.Name)));
        foreach (var c in companies.Where(c => c.Layout.Trim().Length > 0 && !LayoutAllowed(c.Layout)))
            problems.Add(new("companyLayoutPath", $"The layout of company {c.Code} must be a .docx file inside the settings folder, given as a relative path ({c.Layout}).",
                ("company", c.Code), ("path", c.Layout)));
        foreach (var twice in companies.GroupBy(c => c.Code.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0 && g.Count() > 1))
            problems.Add(new("companyCodeTwice", $"The company code {twice.Key} is used twice.", ("code", twice.Key)));
        var claims = companies.Where(HasP2Plus).SelectMany(c => c.Match.Select(m => (Company: c, Rule: m.Trim()))).Where(x => x.Rule.Length > 0).ToList();
        for (int i = 0; i < claims.Count; i++)
            for (int j = i + 1; j < claims.Count; j++)
            {
                var (a, b) = (claims[i], claims[j]);
                if (a.Company == b.Company) continue;
                if (Overlaps(a.Rule, b.Rule))
                    problems.Add(new("companiesClaimSame", $"{a.Company.Name} ({a.Rule}) and {b.Company.Name} ({b.Rule}) claim the same invoices.",
                        ("a", a.Company.Name), ("ruleA", a.Rule), ("b", b.Company.Name), ("ruleB", b.Rule)));
            }
        foreach (var c in companies.Where(c => c.Color.Length > 0 && !IsColor(c.Color)))
            problems.Add(new("companyColorBad", $"{c.Name}: the color {c.Color} is not a color like #1F6FB2.", ("company", c.Name), ("color", c.Color)));
        foreach (var c in companies)
            if (NumberRange.Problem(c.NumberPattern) is { } bad)
                problems.Add(new("companyRangeBad", $"{c.Name}: {bad}", ("company", c.Name), ("pattern", c.NumberPattern)));
        foreach (var c in companies)
        {
            foreach (var profile in c.Imports ?? [])
                if (InvoiceImport.Problem(profile) is { } wrong)
                    problems.Add(new("companyImportBad", $"{c.Name}: {wrong}.", ("company", c.Name), ("problem", wrong)));
                else if (profile.Layout.Trim().Length > 0 && !LayoutAllowed(profile.Layout))
                    problems.Add(new("companyLayoutPath", $"The layout of company {c.Code} must be a .docx file inside the settings folder, given as a relative path ({profile.Layout}).",
                        ("company", c.Code), ("path", profile.Layout)));
            foreach (var twice in (c.Imports ?? []).GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                problems.Add(new("companyImportBad", $"{c.Name}: import {twice.Key} exists twice.", ("company", c.Name), ("problem", $"import {twice.Key} exists twice")));
        }
        return problems;
    }

    private static bool Overlaps(string a, string b)
    {
        if (a == "*" || b == "*") return a == b;
        bool plantA = a.StartsWith("plant:", StringComparison.OrdinalIgnoreCase), plantB = b.StartsWith("plant:", StringComparison.OrdinalIgnoreCase);
        if (plantA || plantB) return plantA && plantB && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The company that issues the invoice: a number prefix or plant first, "*" last; none when nothing claims it.</summary>
    public static CompanyMatch For(IReadOnlyList<P2PlusCompany> companies, string numberPrinted, string plant)
    {
        var problems = Validate(companies);
        if (problems.Count > 0) return new CompanyMatch(null, string.Join(" ", problems));
        var connected = companies.Where(HasP2Plus).ToList();
        var specific = connected.Where(c => c.Match.Any(m => Claims(m.Trim(), numberPrinted, plant))).ToList();
        if (specific.Count == 1) return new CompanyMatch(specific[0], null);
        if (specific.Count > 1)
            return new CompanyMatch(null, $"Invoice {numberPrinted} (plant {plant}) belongs to {string.Join(" and ", specific.Select(c => c.Name))}; correct the companies.");
        var fallback = connected.FirstOrDefault(c => c.Match.Any(m => m.Trim() == "*"));
        if (fallback is not null) return new CompanyMatch(fallback, null);
        return new CompanyMatch(null, $"No company is set up for invoice {numberPrinted} (plant {plant}). Assign it on the Companies page.");
    }

    private static bool Claims(string rule, string number, string plant)
    {
        if (rule.Length == 0 || rule == "*") return false;
        if (rule.StartsWith("plant:", StringComparison.OrdinalIgnoreCase))
            return string.Equals(rule[6..].Trim(), plant.Trim(), StringComparison.OrdinalIgnoreCase);
        return number.StartsWith(rule, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What stops a company's print: no seller name, a layout file that does not exist, or no layout while other
    /// companies of the installation print with one (a customer with letterheads never gets the generic layout).
    /// </summary>
    public static List<EditorMessage> PrintProblems(P2PlusCompany company, IReadOnlyList<P2PlusCompany> all, string? settingsFolder)
    {
        var problems = new List<EditorMessage>();
        if (!company.Seller.TryGetValue("BT-27", out var name) || name.Trim().Length == 0)
            problems.Add(new("companyNoSeller", $"Company {company.Code} has no seller name (BT-27).", ("company", company.Code)));
        if (company.Layout.Trim().Length == 0 && all.Any(c => c.Layout.Trim().Length > 0))
            problems.Add(new("companyNoLayout", $"Company {company.Code} has no layout; set its letterhead on the Companies page.", ("company", company.Code)));
        if (company.Layout.Trim().Length > 0 && !File.Exists(LayoutPath(company, settingsFolder)))
            problems.Add(new("companyLayoutMissing", $"The layout of company {company.Code} is missing: {LayoutPath(company, settingsFolder)}.",
                ("company", company.Code), ("path", LayoutPath(company, settingsFolder))));
        return problems;
    }

    /// <summary>
    /// The letterhead file: a .docx below the settings folder. Anything else (a rooted path, a way out with "..", another
    /// extension) gives "", so no upload, download or print reaches another file.
    /// </summary>
    public static string LayoutPath(P2PlusCompany company, string? settingsFolder)
    {
        string path = company.Layout.Trim();
        if (path.Length == 0 || settingsFolder is null || !LayoutAllowed(path)) return "";
        string root = Path.GetFullPath(settingsFolder);
        string full = Path.GetFullPath(Path.Combine(root, path));
        return full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : "";
    }

    internal static bool LayoutAllowed(string layout)
    {
        string path = layout.Trim();
        if (Path.IsPathRooted(path) || path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':')) return false;
        if (path.Split('/', '\\').Any(segment => segment == "..")) return false;
        return path.EndsWith(".docx", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Reads and writes HiveBDC:P2Plus:Companies and HiveBDC:P2Plus:CompanyAccess in the editor's settings file; every other
/// setting in the file stays as it is. Every writer of the file shares one lock and replaces it in one step.
/// </summary>
public sealed class CompanyStore(string settingsFile)
{
    public string File { get; } = Path.GetFullPath(settingsFile);
    public string Folder => Path.GetDirectoryName(File)!;

    public List<P2PlusCompany> Load()
    {
        var root = Root();
        var node = root["HiveBDC"]?["P2Plus"]?["Companies"];
        return node is null ? [] : node.Deserialize<List<P2PlusCompany>>(DraftStore.Json) ?? [];
    }

    public void Save(IReadOnlyList<P2PlusCompany> companies)
    {
        SettingsFile.Update(File, section =>
        {
            P2Plus(section)["Companies"] = JsonSerializer.SerializeToNode(companies);
            return true;
        });
    }

    /// <summary>The companies per person (<see cref="CompanyAccess"/>); empty when nobody is limited. Throws when the file or the list cannot be read.</summary>
    public IReadOnlyDictionary<string, CompanyAccess> Access()
    {
        var stored = Root()["HiveBDC"]?["P2Plus"]?["CompanyAccess"]?.Deserialize<Dictionary<string, CompanyAccess?>>(DraftStore.Json) ?? [];
        return new Dictionary<string, CompanyAccess>(stored.Select(p => KeyValuePair.Create(p.Key, p.Value ?? new CompanyAccess())), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Sets one person's companies; null: the person sees every company.</summary>
    public void SetAccess(string person, CompanyAccess? access)
    {
        SettingsFile.Update(File, section =>
        {
            var p2 = P2Plus(section);
            if (p2["CompanyAccess"] is { } node and not JsonObject)
                throw new InvalidOperationException($"HiveBDC:P2Plus:CompanyAccess in {File} is not a list of people, so it was not changed.");
            if (p2["CompanyAccess"] is not JsonObject people)
            {
                if (access is null) return false;
                people = new JsonObject();
                p2["CompanyAccess"] = people;
            }
            foreach (var key in people.Select(p => p.Key).Where(k => string.Equals(k, person, StringComparison.OrdinalIgnoreCase)).ToList()) people.Remove(key);
            if (access is not null) people[person] = JsonSerializer.SerializeToNode(access);
            if (people.Count == 0) p2.Remove("CompanyAccess");
            return true;
        });
    }

    private static JsonObject P2Plus(JsonObject section)
    {
        if (section["P2Plus"] is JsonObject p2) return p2;
        p2 = new JsonObject();
        section["P2Plus"] = p2;
        return p2;
    }

    private JsonObject Root()
    {
        if (!System.IO.File.Exists(File)) return new JsonObject();
        return JsonNode.Parse(System.IO.File.ReadAllText(File)) as JsonObject ?? new JsonObject();
    }
}