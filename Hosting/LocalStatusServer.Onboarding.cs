using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Extensions.Logging;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The wizard's own sources (design 2026-12-08-onboarding-wizard.md): the invoice database as a connection, a folder on
/// this machine, and the Entra sign-in the console host saves through <see cref="SaveSignIn"/>.
/// </summary>
public sealed partial class LocalStatusServer
{
    internal Func<string, string?, string> ProtectSecret { get; set; } = SecretProtector.Protect;
    internal Func<string, string> UnprotectSecret { get; set; } = SecretProtector.Unprotect;
    internal Func<string, CancellationToken, Task<DatabaseCheck>> DatabaseProbe { get; set; } = DatabaseConnection.ProbeAsync;

    private sealed class DatabaseDto
    {
        public string? Server { get; set; }
        public string? Database { get; set; }
        public string? UserName { get; set; }
        public string? Password { get; set; }
        public bool? TrustServerCertificate { get; set; }
    }

    private sealed class FolderDto
    {
        public string? Path { get; set; }
    }

    /// <summary>The database connection as typed; a blank password takes the stored one.</summary>
    private ConnectionOptions DatabaseDraft(DatabaseDto dto, out bool passwordTyped)
    {
        passwordTyped = !string.IsNullOrEmpty(dto.Password);
        var draft = new ConnectionOptions
        {
            Id = DatabaseConnection.Id,
            Kind = ConnectionKinds.SqlServer,
            Secret = passwordTyped ? dto.Password! : StoredDatabaseSecret(),
            Settings =
            {
                ["Server"] = dto.Server?.Trim() ?? "",
                ["Database"] = dto.Database?.Trim() ?? "",
                ["UserName"] = dto.UserName?.Trim() ?? "",
                ["TrustServerCertificate"] = dto.TrustServerCertificate == true ? "true" : "false",
            },
        };
        draft.Normalize();
        return draft;
    }

    /// <summary>The stored password of the database connection: the settings as written, else the running settings.</summary>
    private string StoredDatabaseSecret()
    {
        JsonObject? section = null;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { /* unreadable: the running settings answer */ }
        var written = (section?["Connections"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals((string?)c["Id"], DatabaseConnection.Id, StringComparison.OrdinalIgnoreCase));
        if ((string?)written?["Secret"] is { Length: > 0 } fromFile) return fromFile;
        return _optsMonitor.CurrentValue.Connections.FirstOrDefault(c =>
            c.Kind == ConnectionKinds.SqlServer && string.Equals(c.Id, DatabaseConnection.Id, StringComparison.OrdinalIgnoreCase))?.Secret ?? "";
    }

    private bool TryRead<T>(ApiCall call, out T dto) where T : new()
    {
        try { dto = JsonSerializer.Deserialize<T>(call.Body, JsonOpts) ?? new T(); return true; }
        catch (JsonException) { dto = new T(); Respond(call, 400, new { ok = false, code = "invalidJson", message = "The request is not valid JSON." }); return false; }
    }

    // POST /setup/check-database: opens the database read-only, counts the invoices; the password never comes back.
    private async Task PostCheckDatabase(ApiCall call)
    {
        if (!TryRead(call, out DatabaseDto dto)) return;
        var draft = DatabaseDraft(dto, out bool typed);
        if (draft.Problems() is { Count: > 0 } problems)
        {
            Respond(call, 200, new { ok = false, code = "dbIncomplete", message = string.Join(" ", problems), invoices = 0, canWrite = false, certificate = false });
            return;
        }
        var unprotect = typed ? (Func<string, string>)(s => s) : UnprotectSecret;
        var result = await DatabaseProbe(DatabaseConnection.ConnectionString(draft, unprotect), CancellationToken.None);
        _log.LogInformation("Set-up: database check of {Server}/{Database} by {User}: {Code}.", ForLog(draft.Setting("Server")),
            ForLog(draft.Setting("Database")), ForLog(call.User ?? ""), result.Code);
        Respond(call, 200, new { ok = result.Ok, code = result.Code, invoices = result.Invoices, canWrite = result.CanWrite, certificate = result.Certificate });
    }

    // POST /setup/database: stores the connection with its password protected and names it for the invoices.
    private void PostDatabase(ApiCall call)
    {
        if (!TryRead(call, out DatabaseDto dto)) return;
        var draft = DatabaseDraft(dto, out bool typed);
        if (draft.Problems() is { Count: > 0 } problems)
        {
            Respond(call, 400, new { ok = false, code = "dbIncomplete", message = string.Join(" ", problems) });
            return;
        }
        string secret = typed ? ProtectSecret(draft.Secret, "connection-" + DatabaseConnection.Id) : draft.Secret;
        bool written;
        try
        {
            written = _settings.Update(section =>
            {
                var list = section["Connections"] as JsonArray ?? new JsonArray();
                section["Connections"] = list;
                var entry = list.OfType<JsonObject>().FirstOrDefault(c => string.Equals((string?)c["Id"], DatabaseConnection.Id, StringComparison.OrdinalIgnoreCase));
                if (entry is null) list.Add(entry = new JsonObject());
                entry["Id"] = DatabaseConnection.Id;
                entry["Kind"] = ConnectionKinds.SqlServer;
                var settings = new JsonObject();
                foreach (var (key, value) in draft.Settings) settings[key] = value;
                entry["Settings"] = settings;
                entry["Secret"] = secret;
                var p2plus = section["P2Plus"] as JsonObject ?? new JsonObject();
                section["P2Plus"] = p2plus;
                p2plus["Connection"] = DatabaseConnection.Id;
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Respond(call, 500, new { ok = false, code = "settingsWrite", message = $"The settings could not be written ({_settings.Where}): {ex.Message}" });
            return;
        }
        _log.LogInformation("Set-up: {User} saved the invoice database {Server}/{Database} (password {Password}).", ForLog(call.User ?? ""),
            ForLog(draft.Setting("Server")), ForLog(draft.Setting("Database")), typed ? "changed" : "unchanged");
        Respond(call, 200, new { ok = written, code = "dbSaved" });
    }

    // POST /setup/check-folder: the service account reads and writes the folder; the newest files show what arrives.
    private void PostCheckFolder(ApiCall call)
    {
        if (!TryRead(call, out FolderDto dto)) return;
        string path = dto.Path?.Trim() ?? "";
        string account = OperatingSystem.IsWindows() ? $"{Environment.UserDomainName}\\{Environment.UserName}" : Environment.UserName;
        object Answer(bool ok, string code, object? files = null) => new { ok, code, account, path, files = files ?? Array.Empty<object>() };
        if (SettingsPaths.Azure)
        {
            Respond(call, 200, Answer(false, "folderAzure"));
            return;
        }
        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            Respond(call, 200, Answer(false, "folderPath"));
            return;
        }
        if (!Directory.Exists(path))
        {
            Respond(call, 200, Answer(false, "folderMissing"));
            return;
        }
        object[] newest;
        try
        {
            newest = new DirectoryInfo(path).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).Take(5)
                .Select(f => (object)new { name = f.Name, size = f.Length, modified = f.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") }).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Respond(call, 200, Answer(false, "folderRead"));
            return;
        }
        string probe = Path.Combine(path, $".hivebdc-check-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "Hive BDC checks that it may write here.");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Respond(call, 200, Answer(false, "folderWrite", newest));
            return;
        }
        Respond(call, 200, Answer(true, "folderOk", newest));
    }

    /// <summary>The Entra sign-in as stored (HiveBDC:P2Plus:SignIn); empty values when none.</summary>
    internal (string TenantId, string ClientId) ReadSignIn()
    {
        JsonObject? section;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { section = null; }
        var signIn = section?["P2Plus"]?["SignIn"];
        return ((string?)signIn?["TenantId"] ?? "", (string?)signIn?["ClientId"] ?? "");
    }

    /// <summary>Writes the Entra sign-in into the settings; every other setting stays.</summary>
    internal void SaveSignIn(string tenantId, string clientId, string user)
    {
        _settings.Update(section =>
        {
            var p2plus = section["P2Plus"] as JsonObject ?? new JsonObject();
            section["P2Plus"] = p2plus;
            var signIn = p2plus["SignIn"] as JsonObject ?? new JsonObject();
            p2plus["SignIn"] = signIn;
            signIn["TenantId"] = tenantId;
            signIn["ClientId"] = clientId;
            return true;
        });
        _log.LogInformation("Set-up: {User} saved the Entra sign-in (tenant {Tenant}, app {Client}).", ForLog(user), tenantId, clientId);
    }

    /// <summary>HiveBDC:Console:Address and CertificateThumbprint as stored; empty when the console is local only.</summary>
    internal (string Address, string Thumbprint) ReadConsoleNetwork()
    {
        JsonObject? section;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { section = null; }
        var console = section?["Console"];
        return ((string?)console?["Address"] ?? "", (string?)console?["CertificateThumbprint"] ?? "");
    }

    /// <summary>Writes the console's network address and certificate; the service takes them at its next start.</summary>
    internal void SaveConsoleNetwork(string address, string thumbprint, string user)
    {
        _settings.Update(section =>
        {
            var console = section["Console"] as JsonObject ?? new JsonObject();
            section["Console"] = console;
            console["Enabled"] = true;
            console["Address"] = address;
            console["CertificateThumbprint"] = thumbprint;
            return true;
        });
        _log.LogInformation("Set-up: {User} set the console address {Address} with certificate {Thumbprint}.", ForLog(user), ForLog(address), ForLog(thumbprint));
    }

    /// <summary>HiveBDC:P2Plus:Roles as stored: Windows accounts per role value.</summary>
    internal Dictionary<string, List<string>> ReadLocalRoles()
    {
        JsonObject? section;
        try { section = _settings.ReadSection(); }
        catch (InvalidOperationException) { section = null; }
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (section?["P2Plus"]?["Roles"] is JsonObject roles)
            foreach (var (role, list) in roles)
                result[role] = (list as JsonArray ?? []).Select(x => (string?)x ?? "").Where(x => x.Trim().Length > 0).ToList();
        return result;
    }

    /// <summary>Writes HiveBDC:P2Plus:Roles; every other setting stays.</summary>
    internal void SaveLocalRoles(Dictionary<string, List<string>> roles)
    {
        _settings.Update(section =>
        {
            var p2plus = section["P2Plus"] as JsonObject ?? new JsonObject();
            section["P2Plus"] = p2plus;
            var node = new JsonObject();
            foreach (var (role, list) in roles) node[role] = new JsonArray(list.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            p2plus["Roles"] = node;
            return true;
        });
    }

    /// <summary>What GET /config tells the wizard about the invoices: the saved database, the sign-in, the companies.</summary>
    private static object P2PlusView(JsonObject? stored)
    {
        var p2plus = stored?["P2Plus"] as JsonObject;
        var companies = (p2plus?["Companies"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        static bool Reads(JsonObject c) => c["Connectors"] is JsonArray connectors
            ? connectors.Any(x => string.Equals((string?)x, "p2plus", StringComparison.OrdinalIgnoreCase))
            : (c["Match"] as JsonArray)?.Count > 0;
        var signIn = p2plus?["SignIn"];
        return new
        {
            connection = (string?)p2plus?["Connection"] ?? "",
            signIn = ((string?)signIn?["TenantId"] ?? "").Trim().Length > 0 && ((string?)signIn?["ClientId"] ?? "").Trim().Length > 0,
            companies = companies.Count,
            readingCompanies = companies.Count(Reads),
        };
    }
}
