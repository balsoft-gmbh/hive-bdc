using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Balsoft.Hive.BDC.Configuration;

/// <summary>
/// The one place that reads and rewrites appsettings.json on disk. Used by the loopback
/// /config endpoint (dashboard saves) and by <see cref="DocumentTypeRegistry"/> (a newly
/// discovered document type is appended). Reads and writes go through one lock. A write puts a
/// temp file with the target's access rules (the service SID's grant) next to the target and
/// renames it over the target, so other readers never see a half-written or missing file.
/// An account that may change the file but not create one in its folder (any service account
/// but LocalSystem under Program Files) rewrites it in place after a backup in its own profile.
/// </summary>
public static class SettingsFile
{
    public const string Section = "HiveBDC";

    /// <summary>Pre-2.0 section name (Hive eInvoice); read as a fallback and migrated on the first write.</summary>
    public const string LegacySection = "HiveDocFlow";

    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Test seams of <see cref="AtomicWrite(string, JsonObject, WriteSeams)"/>; null takes the real one.</summary>
    internal sealed record WriteSeams(Func<string, FileStream>? CreateTemp = null, string? BackupFolder = null, TimeSpan? ReplaceFor = null);

    /// <summary>
    /// Where an in-place rewrite keeps the previous content: the service account's own %LOCALAPPDATA%\HiveBDC\settings-backup,
    /// where only that account, SYSTEM and administrators may create anything (in ProgramData every user may, and a folder
    /// planted there would redirect the write). Null when Windows gives the account no profile folder.
    /// </summary>
    public static string? BackupFolderFor(string localAppData)
        => Path.IsPathFullyQualified(localAppData) ? Path.Combine(localAppData, "HiveBDC", "settings-backup") : null;

    /// <summary>
    /// The file's text, or null when there is none. Checked and read under the write lock, so a reader never meets the moment a
    /// write swaps the file (Windows may report no file then); shares the file with any other reader or writer.
    /// </summary>
    public static string? ReadText(string path)
    {
        lock (Gate)
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    /// <summary>Parse the current file (tolerant of // comments), or null if absent/unreadable.</summary>
    public static JsonObject? ReadRoot(string path)
    {
        try
        {
            if (ReadText(path) is not { } text) return null;
            var o = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            return JsonNode.Parse(text, null, o) as JsonObject;
        }
        catch { return null; }
    }

    /// <summary>The product section of <paramref name="root"/>, falling back to the legacy one.</summary>
    public static JsonObject? SectionOf(JsonObject? root)
        => (root?[Section] ?? root?[LegacySection]) as JsonObject;

    /// <summary>Write a temp file next to the target, then move-replace it. Callers hold no lock; this does.</summary>
    public static void AtomicWrite(string path, JsonObject root) => AtomicWrite(path, root, new WriteSeams());

    internal static void AtomicWrite(string path, JsonObject root, WriteSeams seams)
    {
        lock (Gate)
        {
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            byte[] bytes = Encoding.UTF8.GetBytes(root.ToJsonString(Indented));
            string tmp = Path.Combine(dir, $".appsettings.{Guid.NewGuid():N}.tmp");
            FileStream stream;
            try
            {
                stream = (seams.CreateTemp ?? CreateTemp)(tmp);
            }
            catch (UnauthorizedAccessException) when (File.Exists(path))
            {
                RewriteInPlace(path, bytes, seams.BackupFolder ?? BackupFolderFor(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
                return;
            }
            try
            {
                using (stream)
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                MoveOver(tmp, path, seams.ReplaceFor ?? TimeSpan.FromSeconds(2));
            }
            catch
            {
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    private static FileStream CreateTemp(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    /// <summary>
    /// The temp file takes the target's own access rules first, so Setup's grant to the service SID stays, then
    /// <see cref="FileSwap.MoveOver"/> renames it over the target.
    /// </summary>
    private static void MoveOver(string tmp, string path, TimeSpan wait)
    {
        if (OperatingSystem.IsWindows() && File.Exists(path)) KeepAccessRules(path, tmp);
        FileSwap.MoveOver(tmp, path, wait);
    }

    /// <summary>The target's explicit rules and inheritance on the temp file; the inherited rules come from the same folder.</summary>
    [SupportedOSPlatform("windows")]
    private static void KeepAccessRules(string from, string to)
    {
        var source = new FileInfo(from).GetAccessControl(AccessControlSections.Access);
        var copy = new FileSecurity();
        copy.SetAccessRuleProtection(source.AreAccessRulesProtected, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in source.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            copy.AddAccessRule(rule);
        new FileInfo(to).SetAccessControl(copy);
    }

    private static void RewriteInPlace(string path, byte[] bytes, string? backupFolder)
    {
        FileStream target;
        try
        {
            target = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException($"The service account may neither create a file next to {path} nor change it. Setup grants NT SERVICE\\HiveBDC Modify on it: run Setup again or grant that by hand.", ex);
        }
        using (target)
        {
            if (backupFolder is null || !Path.IsPathFullyQualified(backupFolder))
                throw new IOException($"The service account has no profile folder for the copy it keeps of {path} before a change, so nothing was written.");
            var previous = new MemoryStream();
            target.CopyTo(previous);
            Directory.CreateDirectory(backupFolder);
            File.WriteAllBytes(Path.Combine(backupFolder, Path.GetFileName(path)), previous.ToArray());
            target.Position = 0;
            target.SetLength(0);
            target.Write(bytes);
            target.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Read-modify-write under the lock: <paramref name="mutate"/> receives the product
    /// section (created when absent) and returns whether anything changed; only then is the
    /// file rewritten. The legacy section, when that is what exists, is renamed on the way.
    /// </summary>
    public static bool Update(string path, Func<JsonObject, bool> mutate)
    {
        lock (Gate)
        {
            var root = ReadRoot(path);
            if (root is null && File.Exists(path))
                throw new InvalidOperationException($"{path} could not be read as JSON, so it was not changed.");
            root ??= new JsonObject();
            if (!mutate(ProductSection(root))) return false;
            AtomicWrite(path, root);
            return true;
        }
    }

    /// <summary>Settings text as JSON (// comments and trailing commas allowed); throws when it is not a JSON object.</summary>
    public static JsonObject Parse(string text)
    {
        var o = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        return JsonNode.Parse(text, null, o) as JsonObject ?? throw new JsonException("The settings are not a JSON object.");
    }

    /// <summary>The product section of <paramref name="root"/>, created when absent; a legacy section is renamed on the way.</summary>
    public static JsonObject ProductSection(JsonObject root)
    {
        var section = SectionOf(root);
        if (section is null)
        {
            section = new JsonObject();
            root[Section] = section;
        }
        else if (root[Section] is null)
        {
            root.Remove(LegacySection);
            root[Section] = section;
        }
        return section;
    }


    /// <summary>Serialize one document type the way the dashboard writes it, so both writers produce the same shape.</summary>
    public static JsonObject DocumentTypeNode(DocumentTypeOptions t)
    {
        var companies = new JsonArray();
        foreach (var r in t.Companies) companies.Add(RouteNode(r));
        var node = new JsonObject
        {
            ["Id"] = t.Id,
            ["DisplayName"] = t.DisplayName,
            ["Party"] = t.Party.ToString(),
            ["Handler"] = t.Handler.ToString(),
            ["Enabled"] = t.Enabled,
            ["Mail"] = t.Mail,
            ["Discovered"] = t.Discovered,
            ["Companies"] = companies,
        };
        // Written only when on, so a file that never used it keeps the shape earlier versions wrote.
        if (t.CompressPdf) node["CompressPdf"] = true;
        return node;
    }

    /// <summary>One company entry of a document type (folders + SharePoint target).</summary>
    public static JsonObject RouteNode(DocumentRoute r)
    {
        var fields = new JsonObject();
        foreach (var (k, v) in r.SharePoint.Fields) fields[k] = v ?? "";
        var node = new JsonObject
        {
            ["DataAreaId"] = r.DataAreaId,
            ["Input"] = r.Input,
            ["InputFormat"] = r.InputFormat,
            ["Output"] = r.Output,
            ["SharePoint"] = new JsonObject
            {
                ["Enabled"] = r.SharePoint.Enabled,
                ["SiteUrl"] = r.SharePoint.SiteUrl,
                ["Library"] = r.SharePoint.Library,
                ["Folder"] = r.SharePoint.Folder,
                ["Fields"] = fields,
            },
        };
        // Written only once a company has its own switch; without it the entry follows the type, as before.
        if (r.Enabled is { } enabled) node["Enabled"] = enabled;
        if (r.Mail is { } mail) node["Mail"] = mail;
        if (r.CompressPdf is { } compress) node["CompressPdf"] = compress;
        if (r.MailCc.Count > 0) node["MailCc"] = new JsonArray(r.MailCc.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        if (r.MailBcc.Count > 0) node["MailBcc"] = new JsonArray(r.MailBcc.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        if (r.NoMailForNoEInvoice) node["NoMailForNoEInvoice"] = true;
        if (r.Source is not null)
        {
            var sourceSettings = new JsonObject();
            foreach (var (k, v) in r.Source.Settings) sourceSettings[k] = v ?? "";
            node["Source"] = new JsonObject { ["Kind"] = r.Source.Kind, ["Connection"] = r.Source.Connection, ["Settings"] = sourceSettings };
        }
        // Written only when there is one, so an entry without further targets keeps the shape
        // every earlier version wrote and reads.
        if (r.Targets.Count > 0)
        {
            var targets = new JsonArray();
            foreach (var t in r.Targets) targets.Add(TargetNode(t));
            node["Targets"] = targets;
        }
        return node;
    }

    /// <summary>
    /// The further targets the settings file holds for one company entry (type, company, input
    /// folder), read from the product section as it is on disk. Empty when there are none.
    /// </summary>
    public static List<TargetOptions> StoredTargets(JsonObject? section, string typeId, string dataAreaId, string input)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static string Folder(string p) => p.Trim().TrimEnd('\\', '/');

        var result = new List<TargetOptions>();
        if (section?["DocumentTypes"] is not JsonArray types) return result;
        var type = types.OfType<JsonObject>().FirstOrDefault(t => DocumentTypeCatalog.SameId(Text(t["Id"]), typeId));
        var entry = (type?["Companies"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c =>
            string.Equals(Text(c["DataAreaId"]).Trim(), dataAreaId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Folder(Text(c["Input"])), Folder(input), StringComparison.OrdinalIgnoreCase));
        if (entry?["Targets"] is not JsonArray targets) return result;

        foreach (var node in targets.OfType<JsonObject>())
        {
            var target = new TargetOptions
            {
                Kind = Text(node["Kind"]),
                Connection = Text(node["Connection"]),
                Enabled = node["Enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var on) || on,
            };
            if (node["Settings"] is JsonObject settings)
                foreach (var (k, v) in settings) target.Settings[k] = Text(v);
            if (node["Fields"] is JsonObject fields)
                foreach (var (k, v) in fields) target.Fields[k] = Text(v);
            target.Normalize();
            if (target.Kind.Length > 0) result.Add(target);
        }
        return result;
    }

    /// <summary>The stored Source of one company entry, for a save from a dashboard that does not send it.</summary>
    /// <summary>The type's stored Compress PDF switch, for a save from a dashboard that does not send it (before 1.12.0).</summary>
    public static bool StoredCompressPdf(JsonObject? section, string typeId)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        if (section?["DocumentTypes"] is not JsonArray types) return false;
        var type = types.OfType<JsonObject>().FirstOrDefault(t => DocumentTypeCatalog.SameId(Text(t["Id"]), typeId));
        return type?["CompressPdf"] is JsonValue v && v.TryGetValue<bool>(out bool on) && on;
    }

    /// <summary>A company entry's stored Compress PDF switch (null = follows the type), matched like <see cref="StoredTargets"/>.</summary>
    public static bool? StoredRouteCompressPdf(JsonObject? section, string typeId, string dataAreaId, string input)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static string Folder(string p) => p.Trim().TrimEnd('\\', '/');
        if (section?["DocumentTypes"] is not JsonArray types) return null;
        var type = types.OfType<JsonObject>().FirstOrDefault(t => DocumentTypeCatalog.SameId(Text(t["Id"]), typeId));
        var entry = (type?["Companies"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c =>
            string.Equals(Text(c["DataAreaId"]).Trim(), dataAreaId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Folder(Text(c["Input"])), Folder(input), StringComparison.OrdinalIgnoreCase));
        return entry?["CompressPdf"] is JsonValue v && v.TryGetValue<bool>(out bool on) ? on : null;
    }

    /// <summary>A company entry's stored Cc addresses, for a save from a dashboard that does not send them (before 1.13.0).</summary>
    public static List<string> StoredRouteMailCc(JsonObject? section, string typeId, string dataAreaId, string input)
        => StoredRouteAddresses(section, typeId, dataAreaId, input, "MailCc");

    /// <summary>A company entry's stored Bcc addresses, for a save from a dashboard that does not send them (before 1.14.0).</summary>
    public static List<string> StoredRouteMailBcc(JsonObject? section, string typeId, string dataAreaId, string input)
        => StoredRouteAddresses(section, typeId, dataAreaId, input, "MailBcc");

    /// <summary>A company entry's stored "no mail for No e-invoice" option, for a save from a dashboard that does not send it (before 1.19.0).</summary>
    public static bool StoredRouteNoMailForNoEInvoice(JsonObject? section, string typeId, string dataAreaId, string input)
        => StoredRouteEntry(section, typeId, dataAreaId, input)?["NoMailForNoEInvoice"] is JsonValue v && v.TryGetValue<bool>(out bool on) && on;

    private static List<string> StoredRouteAddresses(JsonObject? section, string typeId, string dataAreaId, string input, string key)
    {
        if (StoredRouteEntry(section, typeId, dataAreaId, input)?[key] is not JsonArray list) return new List<string>();
        return MailAddresses.Clean(list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")).ToList();
    }

    /// <summary>The stored company entry of a type, matched by company and input folder like <see cref="StoredTargets"/>.</summary>
    private static JsonObject? StoredRouteEntry(JsonObject? section, string typeId, string dataAreaId, string input)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static string Folder(string p) => p.Trim().TrimEnd('\\', '/');
        if (section?["DocumentTypes"] is not JsonArray types) return null;
        var type = types.OfType<JsonObject>().FirstOrDefault(t => DocumentTypeCatalog.SameId(Text(t["Id"]), typeId));
        return (type?["Companies"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c =>
            string.Equals(Text(c["DataAreaId"]).Trim(), dataAreaId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Folder(Text(c["Input"])), Folder(input), StringComparison.OrdinalIgnoreCase));
    }

    public static SourceOptions? StoredSource(JsonObject? section, string typeId, string dataAreaId, string input)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static string Folder(string p) => p.Trim().TrimEnd('\\', '/');
        if (section?["DocumentTypes"] is not JsonArray types) return null;
        var type = types.OfType<JsonObject>().FirstOrDefault(t => DocumentTypeCatalog.SameId(Text(t["Id"]), typeId));
        var entry = (type?["Companies"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c =>
            string.Equals(Text(c["DataAreaId"]).Trim(), dataAreaId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Folder(Text(c["Input"])), Folder(input), StringComparison.OrdinalIgnoreCase));
        if (entry?["Source"] is not JsonObject node) return null;
        var source = new SourceOptions { Kind = Text(node["Kind"]), Connection = Text(node["Connection"]) };
        if (node["Settings"] is JsonObject settings)
            foreach (var (k, v) in settings) source.Settings[k] = Text(v);
        source.Normalize();
        return source.Kind.Length == 0 ? null : source;
    }

    public static JsonObject TargetNode(TargetOptions t)
    {
        var settings = new JsonObject();
        foreach (var (k, v) in t.Settings) settings[k] = v ?? "";
        var fields = new JsonObject();
        foreach (var (k, v) in t.Fields) fields[k] = v ?? "";
        return new JsonObject
        {
            ["Kind"] = t.Kind,
            ["Connection"] = t.Connection,
            ["Enabled"] = t.Enabled,
            ["Settings"] = settings,
            ["Fields"] = fields,
        };
    }
}


/// <summary>Where the service's settings live and how a change is written back: a file locally, a blob in Azure.</summary>
public interface ISettingsDocument
{
    /// <summary>For log lines: the file path or the blob address.</summary>
    string Where { get; }

    /// <summary>Read-modify-write of the product section; false when <c>mutate</c> changed nothing, so nothing was written.</summary>
    bool Update(Func<JsonObject, bool> mutate);

    /// <summary>The product section as stored, or null when there are no settings yet; throws when they cannot be read.</summary>
    JsonObject? ReadSection();
}

/// <summary>appsettings.json next to the service, written atomically (<see cref="SettingsFile"/>).</summary>
public sealed class FileSettingsDocument(string path) : ISettingsDocument
{
    public string Where => path;

    public bool Update(Func<JsonObject, bool> mutate) => SettingsFile.Update(path, mutate);

    public JsonObject? ReadSection()
    {
        var root = SettingsFile.ReadRoot(path);
        if (root is null && File.Exists(path))
            throw new InvalidOperationException($"{path} could not be read as JSON, so it was not overwritten. Fix or restore the file, then save again.");
        return SettingsFile.SectionOf(root);
    }
}