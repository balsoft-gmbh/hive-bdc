namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// What a user may do in the invoice editor. The values are the app roles of the Hive BDC Entra app registration: with
/// Entra sign-in (HiveBDC:P2Plus:SignIn) the token's roles decide and nothing else. Without sign-in the editor knows
/// only the Windows account Hive BDC itself runs as, not the person calling; HiveBDC:P2Plus:Roles then lists that
/// account per role ("user" or "DOMAIN\user", the part after the backslash is compared, case ignored), an empty or
/// missing list lets everyone, except <see cref="EditIssued"/>, which nobody has until someone is named. Under the
/// Windows service every caller gets the service account's roles, so the local mode cannot tell people apart: use
/// Entra sign-in when more than one person works with the invoices.
/// </summary>
public static class EditorRoles
{
    public const string Read = "Invoices.Read";
    public const string Write = "Invoices.Write";
    public const string Issue = "Invoices.Issue";
    public const string EditIssued = "Invoices.EditIssued";
    public const string ManageCompanies = "Companies.Manage";

    public static readonly string[] All = [Read, Write, Issue, EditIssued, ManageCompanies];

    /// <param name="signedInRoles">The token's roles when signed in with Entra; null in the local mode.</param>
    /// <param name="local">HiveBDC:P2Plus:Roles: users per role value, for the local mode.</param>
    public static bool Allows(string role, string? user, IReadOnlyCollection<string>? signedInRoles, IReadOnlyDictionary<string, List<string>>? local)
    {
        if (signedInRoles is not null)
        {
            var expanded = AppRoles.Expand(signedInRoles);
            bool Has(string r) => expanded.Contains(r, StringComparer.OrdinalIgnoreCase);
            // Every invoice role reads; Write is needed for the rest of the work on drafts.
            return role == Read ? All.Any(Has) : Has(role);
        }
        if (role == Read) return true;
        if (local is not null && Bundled(role, user, local)) return true;
        var names = local is not null && local.TryGetValue(role, out var list)
            ? list.Select(n => n.Trim()).Where(n => n.Length > 0).ToList()
            : [];
        if (names.Count == 0) return role != EditIssued;
        string who = Bare(user ?? "");
        return who.Length > 0 && names.Any(n => string.Equals(Bare(n), who, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The caller has the role Administrator, which sees every company: by the token, or by name in the local lists.</summary>
    public static bool Administers(string? user, IReadOnlyCollection<string>? signedInRoles, IReadOnlyDictionary<string, List<string>>? local)
    {
        if (signedInRoles is not null) return signedInRoles.Any(r => string.Equals(r.Trim(), AppRoles.Administrator, StringComparison.OrdinalIgnoreCase));
        string who = Bare(user ?? "");
        return who.Length > 0 && local is not null && local.TryGetValue(AppRoles.Administrator, out var names)
            && names.Any(n => string.Equals(Bare(n), who, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Local mode: the person is listed under a business role whose bundle has the permission.</summary>
    private static bool Bundled(string role, string? user, IReadOnlyDictionary<string, List<string>> local)
    {
        string who = Bare(user ?? "");
        if (who.Length == 0) return false;
        return local.Any(kv => AppRoles.IsBusiness(kv.Key)
            && kv.Value.Any(n => string.Equals(Bare(n.Trim()), who, StringComparison.OrdinalIgnoreCase))
            && AppRoles.Expand([kv.Key]).Contains(role, StringComparer.OrdinalIgnoreCase));
    }

    internal static string Bare(string name)
    {
        int slash = name.LastIndexOf('\\');
        return (slash < 0 ? name : name[(slash + 1)..]).Trim();
    }
}

/// <summary>
/// The four app roles a company assigns (Ertugrul 2026-12-08): each a bundle of the permission values the checks use.
/// A token with the permission values themselves keeps working.
/// </summary>
public static class AppRoles
{
    public const string Administrator = "Administrator";
    public const string FinanceManager = "FinanceManager";
    public const string FinanceUser = "FinanceUser";
    public const string Viewer = "Viewer";

    /// <summary>What IT creates in the app registration: value and display name.</summary>
    public static readonly (string Value, string DisplayName, string Description)[] ForIt =
    [
        (Administrator, "Administrator", "Everything: connections, sign-in, companies, letterheads, number ranges, service, users and roles, and all invoice rights."),
        (FinanceManager, "Finance manager", "Makes, issues and changes issued invoices (with a reason), and retries documents."),
        (FinanceUser, "Finance user", "Makes and saves drafts and reworks and downloads what exists; does not issue."),
        (Viewer, "Viewer", "Reads invoices, PDFs, history and status."),
    ];

    private static readonly Dictionary<string, string[]> Bundles = new(StringComparer.OrdinalIgnoreCase)
    {
        [Administrator] = ["Administrator", "Operator", "Viewer", EditorRoles.Read, EditorRoles.Write, EditorRoles.Issue, EditorRoles.EditIssued, EditorRoles.ManageCompanies],
        [FinanceManager] = ["Operator", "Viewer", EditorRoles.Read, EditorRoles.Write, EditorRoles.Issue, EditorRoles.EditIssued],
        [FinanceUser] = ["Viewer", EditorRoles.Read, EditorRoles.Write],
        [Viewer] = ["Viewer", EditorRoles.Read],
    };

    public static bool IsBusiness(string role) => Bundles.ContainsKey(role.Trim());

    /// <summary>The roles with every business role's permissions added; other values stay as they are.</summary>
    public static IReadOnlyList<string> Expand(IEnumerable<string> roles)
    {
        var result = new List<string>();
        void Add(string r)
        {
            if (!result.Contains(r, StringComparer.OrdinalIgnoreCase)) result.Add(r);
        }
        foreach (var role in roles)
        {
            Add(role);
            if (Bundles.TryGetValue(role.Trim(), out var bundle)) foreach (var p in bundle) Add(p);
        }
        return result;
    }
}