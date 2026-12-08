using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The console settings of one user (design 2026-12-06-user-settings.md): language, time zone, date and number format,
/// theme and start page. A setting left out (null) takes its default in the console: the browser's language, Europe/Berlin,
/// the format of the language, the system theme, the first menu page.
/// </summary>
public sealed record UserSettings(
    [property: JsonPropertyName("language")] string? Language = null,
    [property: JsonPropertyName("timeZone")] string? TimeZone = null,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("theme")] string? Theme = null,
    [property: JsonPropertyName("startPage")] string? StartPage = null,
    [property: JsonPropertyName("startCompany")] string? StartCompany = null)
{
    public static readonly string[] Languages = ["en", "de"];
    public static readonly string[] Formats = ["de", "en", "iso"];
    public static readonly string[] Themes = ["light", "dark", "system"];
    public static readonly string[] StartPages =
        ["/", "/invoices/", "/history/", "/outbound/", "/inbound-flows/", "/connections/", "/invoices/companies/", "/invoices/layout/", "/service/"];

    internal static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The settings as sent, or the code and arguments of the first value that is not allowed (failure case 1).</summary>
    public static (UserSettings? Settings, string? Code, Dictionary<string, string>? Args) Parse(string body)
    {
        UserSettings? s;
        try
        {
            s = JsonSerializer.Deserialize<UserSettings>(body);
        }
        catch (JsonException)
        {
            return (null, "settingsBody", []);
        }
        if (s is null) return (null, "settingsBody", []);
        s = s with
        {
            Language = Clean(s.Language), TimeZone = Clean(s.TimeZone), Format = Clean(s.Format), Theme = Clean(s.Theme),
            StartPage = Clean(s.StartPage), StartCompany = Clean(s.StartCompany),
        };
        if (s.Language is { } l && !Languages.Contains(l)) return (null, "settingsLanguage", new() { ["value"] = l });
        if (s.TimeZone is { } z && !KnownZone(z)) return (null, "settingsTimeZone", new() { ["value"] = z });
        if (s.Format is { } f && !Formats.Contains(f)) return (null, "settingsFormat", new() { ["value"] = f });
        if (s.Theme is { } t && !Themes.Contains(t)) return (null, "settingsTheme", new() { ["value"] = t });
        if (s.StartPage is { } p && !StartPages.Contains(p)) return (null, "settingsStartPage", new() { ["value"] = p });
        if (s.StartCompany is { Length: > 40 } c) return (null, "settingsStartCompany", new() { ["value"] = c[..40] });
        return (s, null, null);
    }

    /// <summary>An IANA name the machine knows (Europe/Berlin, America/New_York), not a Windows name or an offset.</summary>
    public static bool KnownZone(string zone)
        => zone.Contains('/') && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info) && info.HasIanaId;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Where each user's settings are kept: one record per user key, the whole record replaced on a save (case 5).</summary>
public interface IUserSettingsStore
{
    /// <summary>The stored settings, or null when the user has none or they cannot be read (case 4: the defaults then).</summary>
    UserSettings? Get(string user);

    void Put(string user, UserSettings settings);
}

/// <summary>The settings in a SQLite file next to the ledger (the Windows service and the editor runner).</summary>
public sealed class SqliteUserSettingsStore : IUserSettingsStore
{
    private readonly string _connectionString;
    private readonly Action<string>? _warn;

    public SqliteUserSettingsStore(string dbPath, Action<string>? warn = null)
    {
        _warn = warn;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS user_settings (
                user_key TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                body TEXT NOT NULL,
                changed_at TEXT NOT NULL)
            """;
        cmd.ExecuteNonQuery();
    }

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ExportLedger.DefaultDbPath)!, "user-settings.db");

    public UserSettings? Get(string user)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT body FROM user_settings WHERE user_key = $key";
            cmd.Parameters.AddWithValue("$key", user);
            return cmd.ExecuteScalar() is string body ? Read(body, user) : null;
        }
        catch (SqliteException ex)
        {
            _warn?.Invoke($"The settings of {user} cannot be read: {ex.Message}");
            return null;
        }
    }

    public void Put(string user, UserSettings settings)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO user_settings (user_key, body, changed_at) VALUES ($key, $body, $at)
            ON CONFLICT(user_key) DO UPDATE SET body = excluded.body, changed_at = excluded.changed_at
            """;
        cmd.Parameters.AddWithValue("$key", user);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(settings, UserSettings.Json));
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private UserSettings? Read(string body, string user)
    {
        try
        {
            return JsonSerializer.Deserialize<UserSettings>(body);
        }
        catch (JsonException)
        {
            _warn?.Invoke($"The stored settings of {user} are broken; the defaults are used.");
            return null;
        }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }
}

/// <summary>The settings in Table Storage (an Azure instance): one row per user, keyed by a hash of the user.</summary>
public sealed class TableUserSettingsStore : IUserSettingsStore
{
    private const string Partition = "user";
    private readonly ITableRows _rows;
    private readonly string _table;
    private readonly Action<string>? _warn;

    public TableUserSettingsStore(ITableRows rows, string prefix = "", Action<string>? warn = null)
    {
        _rows = rows;
        _table = prefix + "UserSettings";
        _warn = warn;
    }

    private bool _ensured;

    /// <summary>The table is made on the first save, so storage that is down at start never stops the instance (case 4).</summary>
    private void Ensure()
    {
        if (_ensured) return;
        _rows.Ensure(_table);
        _ensured = true;
    }

    public UserSettings? Get(string user)
    {
        try
        {
            var body = _rows.Get(_table, Partition, Key(user))?.Text("Body");
            return body is null ? null : JsonSerializer.Deserialize<UserSettings>(body);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"The settings of {user} cannot be read: {ex.Message}");
            return null;
        }
    }

    public void Put(string user, UserSettings settings)
    {
        Ensure();
        _rows.Upsert(_table, new StateRow(Partition, Key(user), new Dictionary<string, object?>
        {
            ["Body"] = JsonSerializer.Serialize(settings, UserSettings.Json),
            ["ChangedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        }));
    }

    /// <summary>A row key holds no / \ # ?, so the user becomes its SHA-256.</summary>
    internal static string Key(string user) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.ToLowerInvariant())));
}