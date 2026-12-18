using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>A role of a person or group; <see cref="Groups"/> names the groups it comes through, empty when it is assigned directly.</summary>
public sealed record HeldRole(string Role, IReadOnlyList<string> Groups);

/// <summary>A person or group with app roles of Hive BDC; <see cref="MembersUnread"/>: Entra did not show who is in this group.</summary>
public sealed record RolePerson(string Id, string Name, string Mail, IReadOnlyList<HeldRole> Roles, bool Group = false, bool MembersUnread = false);

public sealed record DirectoryPerson(string Id, string Name, string Mail);

/// <summary>Entra refused the call: the signed-in account may not read the directory.</summary>
public sealed class DirectoryRefusedException(string message) : Exception(message);

/// <summary>Who has which app role of the Hive BDC app registration; read only, the roles are changed in Entra.</summary>
public interface IRoleDirectory
{
    Task<IReadOnlyList<RolePerson>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<DirectoryPerson>> SearchAsync(string text, CancellationToken ct);
}

/// <summary>
/// The role directory through Microsoft Graph with the signed-in Administrator's own delegated token: the app's service
/// principal, its appRoleAssignedTo list, the direct members of the groups in it, and a user search. Nothing is stored; the token lives with the session.
/// </summary>
public sealed class GraphRoleDirectory(HttpClient http, string token, string clientId) : IRoleDirectory
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private (string Id, Dictionary<string, string> RoleIds)? _app;

    private async Task<JsonObject> Read(string path, CancellationToken ct, bool search = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path.StartsWith(Graph, StringComparison.Ordinal) ? path : Graph + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (search) request.Headers.Add("ConsistencyLevel", "eventual");
        using var response = await http.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new DirectoryRefusedException("Microsoft Entra refused to show the roles: your account may not read the directory.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Microsoft Graph answered {(int)response.StatusCode}.");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    /// <summary>Every entry of a list, over all its pages.</summary>
    private async Task<List<JsonObject>> ReadAll(string path, CancellationToken ct)
    {
        var all = new List<JsonObject>();
        for (string? next = path; next is not null;)
        {
            var page = await Read(next, ct);
            all.AddRange((page["value"] as JsonArray ?? []).OfType<JsonObject>());
            next = (string?)page["@odata.nextLink"];
            // The token goes to Microsoft Graph only.
            if (next is not null && !next.StartsWith(Graph + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("Microsoft Graph named a next page elsewhere.");
        }
        return all;
    }

    private async Task<(string Id, Dictionary<string, string> RoleIds)> App(CancellationToken ct)
    {
        if (_app is { } known) return known;
        var sp = await Read($"/servicePrincipals(appId='{Uri.EscapeDataString(clientId)}')?$select=id,appRoles", ct);
        var roles = (sp["appRoles"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(r => (string?)r["value"] is { Length: > 0 })
            .ToDictionary(r => (string)r["value"]!, r => (string)r["id"]!, StringComparer.OrdinalIgnoreCase);
        _app = ((string)sp["id"]!, roles);
        return _app.Value;
    }

    public async Task<IReadOnlyList<RolePerson>> ListAsync(CancellationToken ct)
    {
        var (id, roleIds) = await App(ct);
        var byId = roleIds.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        var assigned = (await ReadAll($"/servicePrincipals/{id}/appRoleAssignedTo?$top=999", ct))
            .Where(a => byId.ContainsKey((string?)a["appRoleId"] ?? "") && (string?)a["principalType"] is "User" or "Group")
            .GroupBy(a => (string?)a["principalId"] ?? "")
            .Select(g => (Id: g.Key, Name: (string?)g.First()["principalDisplayName"] ?? "", Group: (string?)g.First()["principalType"] == "Group",
                Roles: g.Select(a => byId[(string)a["appRoleId"]!]).Distinct().ToList()))
            .ToList();

        var groups = new List<RolePerson>();
        var persons = new Dictionary<string, (string Name, string Mail, Dictionary<string, List<string>> Roles)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in assigned.Where(p => !p.Group))
            persons[p.Id] = (p.Name, "", p.Roles.ToDictionary(r => r, _ => new List<string>()));
        foreach (var group in assigned.Where(p => p.Group))
        {
            // Entra gives an app role to the direct members only, never to a group inside the group.
            List<JsonObject> members = [];
            bool unread = false;
            try { members = await ReadAll($"/groups/{Uri.EscapeDataString(group.Id)}/members?$select=id,displayName,mail,userPrincipalName&$top=999", ct); }
            catch (Exception ex) when (ex is DirectoryRefusedException or InvalidOperationException) { unread = true; }
            groups.Add(new RolePerson(group.Id, group.Name, "", group.Roles.Select(r => new HeldRole(r, [])).ToList(), Group: true, MembersUnread: unread));
            foreach (var member in members.Where(m => (string?)m["@odata.type"] == "#microsoft.graph.user" && (string?)m["id"] is { Length: > 0 }))
            {
                string key = (string)member["id"]!;
                string mail = (string?)member["mail"] ?? (string?)member["userPrincipalName"] ?? "";
                var held = persons.TryGetValue(key, out var known) ? known.Roles : [];
                persons[key] = ((string?)member["displayName"] ?? (known.Name is { Length: > 0 } name ? name : key), mail, held);
                foreach (string role in group.Roles)
                {
                    if (!held.TryGetValue(role, out var through)) held[role] = [group.Name];
                    else if (through.Count > 0) through.Add(group.Name); // an empty list is a role of their own
                }
            }
        }
        return persons.Select(p => new RolePerson(p.Key, p.Value.Name, p.Value.Mail, p.Value.Roles.Select(r => new HeldRole(r.Key, r.Value)).ToList()))
            .Concat(groups)
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<DirectoryPerson>> SearchAsync(string text, CancellationToken ct)
    {
        string clean = text.Replace("\"", "").Trim();
        if (clean.Length < 2) return [];
        string search = Uri.EscapeDataString($"\"displayName:{clean}\" OR \"mail:{clean}\"");
        var answer = await Read($"/users?$search={search}&$select=id,displayName,mail,userPrincipalName&$top=10", ct, search: true);
        return (answer["value"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(u => new DirectoryPerson((string)u["id"]!, (string?)u["displayName"] ?? "", (string?)u["mail"] ?? (string?)u["userPrincipalName"] ?? ""))
            .ToList();
    }
}