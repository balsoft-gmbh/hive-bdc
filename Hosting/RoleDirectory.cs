using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>A person or group with app roles of Hive BDC; <see cref="Assignments"/> pairs each role value with its assignment.</summary>
public sealed record RolePerson(string Id, string Name, string Mail, IReadOnlyList<(string Role, string Assignment)> Assignments, bool Group = false);

public sealed record DirectoryPerson(string Id, string Name, string Mail);

/// <summary>Entra refused the call: the signed-in Administrator lacks the directory rights, so IT assigns the roles.</summary>
public sealed class DirectoryRefusedException(string message) : Exception(message);

/// <summary>Who has which app role of the Hive BDC app registration, and the changes to it.</summary>
public interface IRoleDirectory
{
    Task<IReadOnlyList<RolePerson>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<DirectoryPerson>> SearchAsync(string text, CancellationToken ct);
    Task AddAsync(string principalId, string role, CancellationToken ct);
    Task RemoveAsync(string assignmentId, CancellationToken ct);
}

/// <summary>
/// The role directory through Microsoft Graph with the signed-in Administrator's own delegated token: the app's service
/// principal, its appRoleAssignedTo list, and a user search. Nothing is stored; the token lives with the session.
/// </summary>
public sealed class GraphRoleDirectory(HttpClient http, string token, string clientId) : IRoleDirectory
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private (string Id, Dictionary<string, string> RoleIds)? _app;

    private async Task<JsonObject> Send(HttpMethod method, string path, JsonObject? body, CancellationToken ct, bool search = false)
    {
        using var request = new HttpRequestMessage(method, Graph + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (search) request.Headers.Add("ConsistencyLevel", "eventual");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new DirectoryRefusedException("Microsoft Entra refused the change: your account lacks the directory rights. IT assigns the roles.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Microsoft Graph answered {(int)response.StatusCode}.");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    private async Task<(string Id, Dictionary<string, string> RoleIds)> App(CancellationToken ct)
    {
        if (_app is { } known) return known;
        var sp = await Send(HttpMethod.Get, $"/servicePrincipals(appId='{Uri.EscapeDataString(clientId)}')?$select=id,appRoles", null, ct);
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
        var answer = await Send(HttpMethod.Get, $"/servicePrincipals/{id}/appRoleAssignedTo?$top=999", null, ct);
        return (answer["value"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(a => byId.ContainsKey((string?)a["appRoleId"] ?? ""))
            .GroupBy(a => (string?)a["principalId"] ?? "")
            .Select(g => new RolePerson(g.Key, (string?)g.First()["principalDisplayName"] ?? "", "",
                g.Select(a => (byId[(string)a["appRoleId"]!], (string)a["id"]!)).ToList(),
                Group: (string?)g.First()["principalType"] == "Group"))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<DirectoryPerson>> SearchAsync(string text, CancellationToken ct)
    {
        string clean = text.Replace("\"", "").Trim();
        if (clean.Length < 2) return [];
        string search = Uri.EscapeDataString($"\"displayName:{clean}\" OR \"mail:{clean}\"");
        var answer = await Send(HttpMethod.Get, $"/users?$search={search}&$select=id,displayName,mail,userPrincipalName&$top=10", null, ct, search: true);
        return (answer["value"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(u => new DirectoryPerson((string)u["id"]!, (string?)u["displayName"] ?? "", (string?)u["mail"] ?? (string?)u["userPrincipalName"] ?? ""))
            .ToList();
    }

    public async Task AddAsync(string principalId, string role, CancellationToken ct)
    {
        var (id, roleIds) = await App(ct);
        if (!roleIds.TryGetValue(role, out var roleId))
            throw new InvalidOperationException($"The app registration has no app role {role}. IT adds it first.");
        await Send(HttpMethod.Post, $"/servicePrincipals/{id}/appRoleAssignedTo",
            new JsonObject { ["principalId"] = principalId, ["resourceId"] = id, ["appRoleId"] = roleId }, ct);
    }

    public async Task RemoveAsync(string assignmentId, CancellationToken ct)
    {
        var (id, _) = await App(ct);
        await Send(HttpMethod.Delete, $"/servicePrincipals/{id}/appRoleAssignedTo/{Uri.EscapeDataString(assignmentId)}", null, ct);
    }
}