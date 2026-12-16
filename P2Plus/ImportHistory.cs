using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// One import: a dropped Excel file (taken or refused) or a P2Plus invoice saved here for the first time. Company is null
/// while it is not known, "" when no company claims the invoice; the counts are null when they were not kept. Reason says
/// why a file was refused, or what is not exact about an entry made later.
/// </summary>
public sealed record ImportEntry(string Source, string Subject, string Profile, string? Company, string At, string By,
    long? FileId = null, int? Created = null, int? Existing = null, int? Errors = null, int? Skipped = null, EditorMessage? Reason = null, long Id = 0);

/// <summary>
/// What came in and by whom, in the drafts file (table imports). The stores write their entry in the transaction of the
/// import itself, so an entry without its import, or the other way round, cannot be. ERP documents have their own history
/// (<see cref="Storage.IStateStore"/>).
/// </summary>
public sealed class ImportHistory
{
    public const string Excel = "excel";
    public const string P2Plus = "p2plus";

    /// <summary>The reason of an entry made later for an invoice that had been saved more than once.</summary>
    public const string LastSave = "importLastSave";

    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    /// <summary>Opens the file after both stores made their tables, and catches up with what has no entry yet.</summary>
    public ImportHistory(string dbPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var conn = Open();
        EnsureTable(conn);
        CatchUp(conn);
    }

    internal static void EnsureTable(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS imports (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source TEXT NOT NULL,
                subject TEXT NOT NULL COLLATE NOCASE,
                profile TEXT NOT NULL,
                company TEXT NULL COLLATE NOCASE,
                at TEXT NOT NULL,
                by TEXT NOT NULL,
                file_id INTEGER NULL,
                created INTEGER NULL,
                existing INTEGER NULL,
                errors INTEGER NULL,
                skipped INTEGER NULL,
                reason TEXT NULL);
            CREATE INDEX IF NOT EXISTS imports_at ON imports (at);
            CREATE INDEX IF NOT EXISTS imports_file ON imports (file_id);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Uploads and reworks from before this table, or written by an older version since: one entry each, with only what
    /// the file still knows.
    /// </summary>
    private static void CatchUp(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO imports (source, subject, profile, company, at, by, file_id)
                SELECT $excel, f.name, f.profile, f.company, f.at, f.by, f.id FROM import_files f
                WHERE NOT EXISTS (SELECT 1 FROM imports i WHERE i.file_id = f.id) ORDER BY f.id;
            INSERT INTO imports (source, subject, profile, company, at, by, reason)
                SELECT $p2plus, d.invoice_no, '', NULL, d.saved_at, CASE WHEN d.saved_by_version = d.version THEN d.saved_by ELSE '' END,
                    CASE WHEN d.version > 1 THEN $lastSave END FROM p2plus_drafts d
                WHERE NOT EXISTS (SELECT 1 FROM imports i WHERE i.source = $p2plus AND i.subject = d.invoice_no) ORDER BY d.saved_at;
            """;
        cmd.Parameters.AddWithValue("$excel", Excel);
        cmd.Parameters.AddWithValue("$p2plus", P2Plus);
        cmd.Parameters.AddWithValue("$lastSave", JsonSerializer.Serialize(
            new EditorMessage(LastSave, "Saved before this history was kept: time and user are those of the last save."), DraftStore.Json));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    internal static void Add(SqliteConnection conn, SqliteTransaction? tx, ImportEntry entry)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO imports (source, subject, profile, company, at, by, file_id, created, existing, errors, skipped, reason)
            VALUES ($source, $subject, $profile, $company, $at, $by, $file, $created, $existing, $errors, $skipped, $reason)
            """;
        cmd.Parameters.AddWithValue("$source", entry.Source);
        cmd.Parameters.AddWithValue("$subject", entry.Subject);
        cmd.Parameters.AddWithValue("$profile", entry.Profile);
        cmd.Parameters.AddWithValue("$company", (object?)entry.Company ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", entry.At);
        cmd.Parameters.AddWithValue("$by", entry.By);
        cmd.Parameters.AddWithValue("$file", (object?)entry.FileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", (object?)entry.Created ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$existing", (object?)entry.Existing ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$errors", (object?)entry.Errors ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$skipped", (object?)entry.Skipped ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$reason", entry.Reason is null ? DBNull.Value : JsonSerializer.Serialize(entry.Reason, DraftStore.Json));
        cmd.ExecuteNonQuery();
    }

    /// <summary>A refused Excel file. A file that cannot be written now loses its entry, never the answer to the user.</summary>
    public void Refused(string company, string profile, string fileName, string user, EditorMessage reason)
    {
        try
        {
            using var conn = Open();
            Add(conn, null, new ImportEntry(Excel, fileName, profile, company, _clock.GetUtcNow().ToString("O"), user, Reason: reason));
        }
        catch (SqliteException) { }
    }

    /// <summary>Every import, newest first, read as far as the caller asks.</summary>
    public IEnumerable<ImportEntry> Newest()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT source, subject, profile, company, at, by, file_id, created, existing, errors, skipped, reason, id FROM imports ORDER BY at DESC, id DESC
            """;
        using var reader = cmd.ExecuteReader();
        int? Number(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
        while (reader.Read())
            yield return new ImportEntry(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt64(6), Number(7), Number(8), Number(9), Number(10),
                reader.IsDBNull(11) ? null : JsonSerializer.Deserialize<EditorMessage>(reader.GetString(11), DraftStore.Json), reader.GetInt64(12));
    }

    /// <summary>The P2Plus invoices whose company is not known yet, newest first.</summary>
    public List<string> WithoutCompany(int top)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT subject FROM imports WHERE source = $p2plus AND company IS NULL GROUP BY subject ORDER BY MAX(at) DESC LIMIT $top";
        cmd.Parameters.AddWithValue("$p2plus", P2Plus);
        cmd.Parameters.AddWithValue("$top", top);
        using var reader = cmd.ExecuteReader();
        var list = new List<string>();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    public void SetCompany(string invoiceNo, string company)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE imports SET company = $company WHERE source = $p2plus AND subject = $no AND company IS NULL";
        cmd.Parameters.AddWithValue("$company", company);
        cmd.Parameters.AddWithValue("$p2plus", P2Plus);
        cmd.Parameters.AddWithValue("$no", invoiceNo);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }
}