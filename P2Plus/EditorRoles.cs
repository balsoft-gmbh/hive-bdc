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
            bool Has(string r) => signedInRoles.Contains(r, StringComparer.OrdinalIgnoreCase);
            // Every invoice role reads; Write is needed for the rest of the work on drafts.
            return role == Read ? All.Any(Has) : Has(role);
        }
        if (role == Read) return true;
        var names = local is not null && local.TryGetValue(role, out var list)
            ? list.Select(n => n.Trim()).Where(n => n.Length > 0).ToList()
            : [];
        if (names.Count == 0) return role != EditIssued;
        string who = Bare(user ?? "");
        return who.Length > 0 && names.Any(n => string.Equals(Bare(n), who, StringComparison.OrdinalIgnoreCase));
    }

    private static string Bare(string name)
    {
        int slash = name.LastIndexOf('\\');
        return (slash < 0 ? name : name[(slash + 1)..]).Trim();
    }
}