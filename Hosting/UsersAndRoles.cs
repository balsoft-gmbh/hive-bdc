using System.Text.Json;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Extensions.Logging;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// Users and roles, for the console page and the dashboard page alike: without sign-in the Windows accounts per role in
/// HiveBDC:P2Plus:Roles, with sign-in the app role assignments in Entra, read through Microsoft Graph with the caller's own
/// token and changed in Entra only; in both the companies a person sees (HiveBDC:P2Plus:CompanyAccess). Each method answers with a status and a body.
/// </summary>
public sealed class UsersAndRoles(LocalStatusServer instance, Func<EditorApi?> invoices, ILogger log)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static string[] Roles => AppRoles.ForIt.Select(r => r.Value).ToArray();

    private sealed class RoleDto
    {
        public string? Account { get; set; }
        public string? Role { get; set; }
    }

    private sealed class CompaniesDto
    {
        public string? PrincipalId { get; set; }
        public string? Account { get; set; }
        public string? Name { get; set; }

        /// <summary>True: every company. Said on its own, so a request without a list never opens them all.</summary>
        public bool All { get; set; }
        public List<string>? Companies { get; set; }
    }

    private static T Read<T>(string body) where T : new()
    {
        try { return JsonSerializer.Deserialize<T>(body, Json) ?? new T(); }
        catch (JsonException) { return new T(); }
    }

    /// <summary>The companies the page can assign; null when there are none or the invoices are not licensed.</summary>
    public IEnumerable<object>? AssignableCompanies()
        => invoices() is { Licensed: true } api && api.Assignable() is { Count: > 0 } list ? list.Select(c => new { code = c.Code, name = c.Name, color = c.Color }) : null;

    /// <summary>The companies of one person that still exist, or null for every company.</summary>
    private static List<string>? CompaniesOf(IReadOnlyDictionary<string, CompanyAccess> access, IReadOnlyList<P2PlusCompany> known, string key)
        => access.TryGetValue(key, out var own)
            ? known.Select(c => c.Code).Where(c => (own.Companies ?? []).Contains(c, StringComparer.OrdinalIgnoreCase)).ToList() : null;

    /// <summary>PUT companies: which companies a person sees. With <paramref name="tenantId"/> the person is an Entra object id, else a Windows account.</summary>
    public (int Status, object Body) SaveCompanies(string body, string? tenantId, string by)
    {
        var dto = Read<CompaniesDto>(body);
        string? key = tenantId is not null
            ? Guid.TryParse(dto.PrincipalId, out var id) ? CompanyAccess.EntraKey(tenantId, id.ToString()) : null
            : dto.Account?.Trim() is { Length: > 0 } account ? CompanyAccess.ForWindowsAccount(account) : null;
        if (AssignableCompanies() is null || key is null || dto.All == (dto.Companies is not null))
            return (400, new { ok = false, code = "companiesUnreadable", error = "Name the person and their companies." });
        string name = (dto.Name ?? dto.Account ?? "").Trim();
        try
        {
            if (!invoices()!.Assign(key, name.Length > 200 ? name[..200] : name, dto.All ? null : dto.Companies))
                return (400, new { ok = false, code = "companyUnknown", error = "One of the companies no longer exists. Reload the page." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            log.LogError(ex, "Users and roles: the companies of a person could not be saved.");
            return (500, new { ok = false, code = "settingsNotSaved", error = "The settings file could not be changed: " + ex.Message });
        }
        log.LogInformation("Users and roles: {User} set the companies of {Person} to {Companies}.", LocalStatusServer.ForLog(by), LocalStatusServer.ForLog(key),
            dto.All ? "all" : LocalStatusServer.ForLog(string.Join(", ", dto.Companies!)));
        return (200, new { ok = true });
    }

    /// <summary>Without sign-in: the Windows accounts per role in the settings, and their companies.</summary>
    public object LocalList(bool canEdit, bool dashboardOnly)
    {
        var lists = instance.ReadLocalRoles();
        var api = invoices();
        var access = api?.Access() ?? new Dictionary<string, CompanyAccess>();
        var known = api?.Assignable() ?? [];
        var named = lists.SelectMany(kv => kv.Value.Select(a => (Account: a, Role: kv.Key)))
            .GroupBy(x => x.Account, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Account: g.Key, Roles: g.Select(x => x.Role).ToList())).ToList();
        var others = access.Where(a => a.Key.StartsWith(CompanyAccess.AccountPrefix, StringComparison.OrdinalIgnoreCase)
                && !named.Any(n => string.Equals(CompanyAccess.ForWindowsAccount(n.Account), a.Key, StringComparison.OrdinalIgnoreCase)))
            .Select(a => (Account: a.Value.Name.Length > 0 ? a.Value.Name : a.Key[CompanyAccess.AccountPrefix.Length..], Roles: new List<string>()));
        var people = named.Concat(others).Select(p => new
        {
            id = p.Account, name = p.Account, mail = "", group = false, companies = CompaniesOf(access, known, CompanyAccess.ForWindowsAccount(p.Account)),
            roles = p.Roles.Select(r => new { role = r, groups = Array.Empty<string>() }),
        });
        return new { mode = "local", needsConsent = false, canEdit, dashboardOnly, roles = Roles, companies = AssignableCompanies(), people };
    }

    /// <summary>Without sign-in: adds (POST) or removes (DELETE) a Windows account in a role's list, applied to the invoices at once.</summary>
    public (int Status, object Body) LocalRole(string method, string body, string? queryAccount, string? queryRole)
    {
        string account, role;
        if (method == "POST")
        {
            var dto = Read<RoleDto>(body);
            (account, role) = (dto.Account?.Trim() ?? "", dto.Role ?? "");
        }
        else (account, role) = (queryAccount?.Trim() ?? "", queryRole ?? "");
        if (account.Length == 0 || !Roles.Contains(role, StringComparer.Ordinal)) return (400, new { ok = false, code = "roleUnknown" });
        var lists = instance.ReadLocalRoles();
        var list = lists.TryGetValue(role, out var l) ? l : lists[role] = [];
        list.RemoveAll(a => string.Equals(a, account, StringComparison.OrdinalIgnoreCase));
        if (method == "POST") list.Add(account);
        instance.SaveLocalRoles(lists);
        invoices()?.UseLocalRoles(lists);
        log.LogInformation("Users and roles: {Change} {Account} as {Role} in the settings.", method == "POST" ? "added" : "removed", LocalStatusServer.ForLog(account), role);
        return (200, new { ok = true });
    }

    /// <summary>With sign-in the roles belong to Entra: the answer to every attempt to change one here.</summary>
    public static object RolesInEntra()
    {
        const string text = "Roles are managed in Microsoft Entra and cannot be changed here.";
        return new { ok = false, code = "rolesInEntra", error = text, message = text };
    }

    /// <summary>With sign-in: everyone with a role of the app, and the people whose companies are set without a role of their own.</summary>
    public async Task<object> EntraList(IRoleDirectory directory, string tenantId, CancellationToken ct)
    {
        var people = await directory.ListAsync(ct);
        string prefix = CompanyAccess.EntraPrefix(tenantId);
        var api = invoices();
        var access = api?.Access() ?? new Dictionary<string, CompanyAccess>();
        var known = api?.Assignable() ?? [];
        // Companies given to someone who has no role, or whose group Entra did not show.
        var others = access.Where(a => a.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !people.Any(p => string.Equals(p.Id, a.Key[prefix.Length..], StringComparison.OrdinalIgnoreCase)))
            .Select(a => new RolePerson(a.Key[prefix.Length..], a.Value.Name.Length > 0 ? a.Value.Name : a.Key[prefix.Length..], "", []));
        return new
        {
            mode = "entra", needsConsent = false, canEdit = false, roles = Roles, companies = AssignableCompanies(),
            people = people.Concat(others).Select(p => new
            {
                id = p.Id, name = p.Name, mail = p.Mail, group = p.Group, membersUnread = p.MembersUnread, companies = CompaniesOf(access, known, prefix + p.Id),
                roles = p.Roles.Select(r => new { role = r.Role, groups = r.Groups }),
            }),
        };
    }

    public static async Task<object> EntraSearch(IRoleDirectory directory, string text, CancellationToken ct)
        => (await directory.SearchAsync(text, ct)).Select(p => new { id = p.Id, name = p.Name, mail = p.Mail });
}