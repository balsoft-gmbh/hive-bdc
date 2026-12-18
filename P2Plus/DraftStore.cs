using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A saved draft, or the reason the stored one could not be read. SavedBy is empty when it was not kept yet.</summary>
public sealed record StoredDraft(ReworkDraft? Draft, long Version, string SavedAt, string? Problem, string SavedBy = "");

/// <summary>The outcome of a save: the new version, or a conflict with the version that is stored.</summary>
public sealed record SaveResult(bool Saved, long Version, string At = "");

/// <summary>
/// The reworked invoices, one row per invoice number, in their own SQLite file next to the export ledger. A save names
/// the version it started from; when another window saved in between, the save is refused instead of overwriting.
/// </summary>
public sealed class DraftStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    /// <summary>The SQLite file; the invoices made in Hive BDC (<see cref="OwnInvoiceStore"/>) live in it too.</summary>
    public string DbPath { get; }

    public DraftStore(string dbPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        DbPath = dbPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var conn = Open();
        Execute(conn, """
            CREATE TABLE IF NOT EXISTS p2plus_drafts (
                invoice_no TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                version INTEGER NOT NULL,
                body TEXT NOT NULL,
                saved_at TEXT NOT NULL)
            """);
        KeepWhoSaves(conn);
        ImportHistory.EnsureTable(conn);
    }

    /// <summary>
    /// Adds who saved a rework to a file from before. An older version that still writes the file leaves both columns as
    /// they are, so the name counts only for the version it was saved with.
    /// </summary>
    private static void KeepWhoSaves(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('p2plus_drafts') WHERE name = 'saved_by'";
        if ((long)cmd.ExecuteScalar()! > 0) return;
        cmd.CommandText = "ALTER TABLE p2plus_drafts ADD COLUMN saved_by TEXT NULL; ALTER TABLE p2plus_drafts ADD COLUMN saved_by_version INTEGER NULL";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private const string SavedBy = "CASE WHEN saved_by_version = version THEN saved_by ELSE '' END";

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(Storage.ExportLedger.DefaultDbPath)!, "p2plus-drafts.db");

    public StoredDraft? Load(string invoiceNo)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT version, body, saved_at, {SavedBy} FROM p2plus_drafts WHERE invoice_no = $no";
        cmd.Parameters.AddWithValue("$no", invoiceNo.Trim());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        long version = reader.GetInt64(0);
        string body = reader.GetString(1), savedAt = reader.GetString(2), savedBy = reader.GetString(3);
        try
        {
            var draft = JsonSerializer.Deserialize<ReworkDraft>(body, Json);
            if (draft is null) return new StoredDraft(null, version, savedAt, "The saved draft is empty.", savedBy);
            if (draft.Shape != ReworkDraft.CurrentShape)
                return new StoredDraft(null, version, savedAt, $"The saved draft has shape {draft.Shape}, this version reads {ReworkDraft.CurrentShape}.", savedBy);
            draft.Version = version;
            return new StoredDraft(draft, version, savedAt, null, savedBy);
        }
        catch (JsonException)
        {
            return new StoredDraft(null, version, savedAt, "The saved draft could not be read.", savedBy);
        }
    }

    /// <summary>
    /// Saves when <paramref name="expectedVersion"/> is the stored version (0 for a first save). The first save takes the
    /// invoice over from P2Plus, so it is an import; <paramref name="company"/> is for its entry, null when not known.
    /// </summary>
    public SaveResult Save(ReworkDraft draft, long expectedVersion, string user, string? company = null)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        long stored = 0;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT version FROM p2plus_drafts WHERE invoice_no = $no";
            read.Parameters.AddWithValue("$no", draft.InvoiceNo.Trim());
            if (read.ExecuteScalar() is long v) stored = v;
        }
        if (stored != expectedVersion) return new SaveResult(false, stored);

        long next = stored + 1;
        string at = _clock.GetUtcNow().ToString("O");
        draft.Version = next;
        draft.Shape = ReworkDraft.CurrentShape;
        using (var write = conn.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = """
                INSERT INTO p2plus_drafts (invoice_no, version, body, saved_at, saved_by, saved_by_version) VALUES ($no, $version, $body, $at, $by, $version)
                ON CONFLICT(invoice_no) DO UPDATE SET version = $version, body = $body, saved_at = $at, saved_by = $by, saved_by_version = $version
                """;
            write.Parameters.AddWithValue("$no", draft.InvoiceNo.Trim());
            write.Parameters.AddWithValue("$version", next);
            write.Parameters.AddWithValue("$body", JsonSerializer.Serialize(draft, Json));
            write.Parameters.AddWithValue("$at", at);
            write.Parameters.AddWithValue("$by", user);
            write.ExecuteNonQuery();
        }
        if (stored == 0) ImportHistory.Add(conn, tx, new ImportEntry(ImportHistory.P2Plus, draft.InvoiceNo.Trim(), "", company, at, user));
        tx.Commit();
        return new SaveResult(true, next, at);
    }

    /// <summary>The newest saved rework of order <paramref name="orderNo"/> other than <paramref name="exceptInvoiceNo"/>; null when none.</summary>
    public ReworkDraft? LatestForOrder(string orderNo, string exceptInvoiceNo)
    {
        if (string.IsNullOrWhiteSpace(orderNo)) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT body FROM p2plus_drafts WHERE invoice_no <> $no ORDER BY saved_at DESC";
        cmd.Parameters.AddWithValue("$no", exceptInvoiceNo.Trim());
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ReworkDraft? draft;
            try { draft = JsonSerializer.Deserialize<ReworkDraft>(reader.GetString(0), Json); }
            catch (JsonException) { continue; }
            if (draft is { Shape: ReworkDraft.CurrentShape } && string.Equals(draft.OrderNo.Trim(), orderNo.Trim(), StringComparison.OrdinalIgnoreCase))
                return draft;
        }
        return null;
    }

    public bool Delete(string invoiceNo)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM p2plus_drafts WHERE invoice_no = $no";
        cmd.Parameters.AddWithValue("$no", invoiceNo.Trim());
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>The invoices with a saved rework, who saved it last and when, and the names of its attached files.</summary>
    public IReadOnlyDictionary<string, (string By, string At, IReadOnlyList<string> Files)> Saved()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT invoice_no, {SavedBy}, saved_at,
                CASE WHEN json_valid(body) THEN (SELECT json_group_array(json_extract(value, '$.name')) FROM json_each(body, '$.attachments') WHERE type = 'object') ELSE '[]' END
            FROM p2plus_drafts
            """;
        using var reader = cmd.ExecuteReader();
        var saved = new Dictionary<string, (string, string, IReadOnlyList<string>)>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) saved[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2),
            JsonSerializer.Deserialize<List<string?>>(reader.GetString(3))!.Select(n => n ?? "").ToList());
        return saved;
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}