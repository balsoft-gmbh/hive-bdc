namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// The companies one person sees, in the settings file under HiveBDC:P2Plus:CompanyAccess by the person's key. A person
/// without an entry sees every company; an entry whose companies no longer exist shows none.
/// </summary>
public sealed class CompanyAccess
{
    /// <summary>The name on the Users and roles page for a person without a role of their own; it decides nothing.</summary>
    public string Name { get; set; } = "";

    public List<string> Companies { get; set; } = [];

    public static string EntraKey(string tenantId, string objectId) => EntraPrefix(tenantId) + objectId.Trim().ToLowerInvariant();

    public static string EntraPrefix(string tenantId) => $"entra:{tenantId.Trim().ToLowerInvariant()}:";

    public const string AccountPrefix = "windows:";

    public static string ForWindowsAccount(string account) => AccountPrefix + EditorRoles.Bare(account).ToLowerInvariant();
}

/// <summary>What one caller sees: every company with the invoices no company claims, or the named companies only.</summary>
public sealed class CompanyScope
{
    private readonly HashSet<string>? _codes;

    private CompanyScope(IEnumerable<string>? codes)
        => _codes = codes?.Select(c => c.Trim()).Where(c => c.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static readonly CompanyScope Everything = new(null);

    public static readonly CompanyScope Nothing = new([]);

    public bool All => _codes is null;

    /// <summary>The same companies by code and by name: a document of the ERP names its company either way.</summary>
    public CompanyScope OrName(IEnumerable<P2PlusCompany> companies)
        => _codes is null ? this : new(companies.Where(c => Has(c.Code)).SelectMany(c => new[] { c.Code, c.Name }));

    public bool Has(string company) => _codes is null || _codes.Contains(company.Trim());

    /// <summary>A caller without a key sees nothing while anybody is limited: it could be the limited person.</summary>
    public static CompanyScope For(IReadOnlyDictionary<string, CompanyAccess> access, string? person)
    {
        if (access.Count == 0) return Everything;
        if (string.IsNullOrWhiteSpace(person)) return Nothing;
        return access.TryGetValue(person, out var own) ? new(own.Companies ?? []) : Everything;
    }
}