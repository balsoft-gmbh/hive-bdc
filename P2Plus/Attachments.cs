using Balsoft.Hive.BDC.EInvoice;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A file attached to an invoice (BG-24) as the draft lists it; the content is in the <see cref="AttachmentStore"/>.</summary>
public sealed class DraftAttachment
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>The MIME type (BT-125-1).</summary>
    public string Type { get; set; } = "";
    public long Size { get; set; }

    /// <summary>BT-123, typed by the clerk.</summary>
    public string Description { get; set; } = "";
}

public sealed record AttachedFile(DraftAttachment File, byte[] Content);

/// <summary>
/// The files attached to invoices, in the editor's drafts file. An upload belongs to one invoice and counts as kept once a
/// saved draft names it; what no saved draft names is removed after <see cref="Unsaved"/>. Name, type and size always come
/// from here, never from the draft a client sends.
/// </summary>
public sealed class AttachmentStore
{
    /// <summary>All files of one invoice together: public portals take 15 MB per mail, and the XML carries a file a third larger.</summary>
    public const int MaxBytes = InvoiceMapper.MaxAttachmentBytes;
    public const int MaxDescription = 200;
    public static readonly TimeSpan Unsaved = TimeSpan.FromDays(1);

    private const int MaxName = 120;
    private const string At = "yyyy-MM-ddTHH:mm:ssZ";
    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    public AttachmentStore(string dbPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, DefaultTimeout = 60 }.ToString();
        using var conn = Open();
        Run(conn, null, """
            CREATE TABLE IF NOT EXISTS attachments (
                id TEXT NOT NULL PRIMARY KEY,
                owner TEXT NOT NULL COLLATE NOCASE,
                name TEXT NOT NULL,
                type TEXT NOT NULL,
                size INTEGER NOT NULL,
                content BLOB NOT NULL,
                kept INTEGER NOT NULL,
                at TEXT NOT NULL,
                by TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS attachments_owner ON attachments (owner);
            """);
    }

    public static string OwnerOfP2Plus(string invoiceNo) => "p2plus:" + invoiceNo.Trim();

    public static string OwnerOfOwn(string id) => "own:" + id.Trim();

    /// <summary>Stores a file beside the ones the draft already names; refused with the reason when the e-invoice cannot carry it.</summary>
    public (DraftAttachment? File, EditorMessage? Problem) Add(string owner, string fileName, byte[] content, IReadOnlyCollection<string> with, string user)
    {
        string name = CleanName(fileName);
        string? type = Path.GetFileNameWithoutExtension(name).Trim().Length == 0 ? null : InvoiceMapper.AttachmentType(name);
        if (type is null)
            return (null, new("attachmentType", $"{name} cannot be attached: an e-invoice takes PDF, PNG, JPEG, CSV, XLSX and ODS files.", ("name", name)));
        if (content.Length == 0) return (null, new("attachmentEmpty", $"{name} is empty.", ("name", name)));
        if (!Fits(type, content)) return (null, new("attachmentContent", $"{name} is not what its name says; save it again in that format.", ("name", name)));

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        Run(conn, tx, "DELETE FROM attachments WHERE kept = 0 AND at < $before", ("$before", Stamp(_clock.GetUtcNow() - Unsaved)));
        var beside = Of(conn, tx, owner).Where(f => with.Contains(f.Id)).ToList();
        if (beside.Sum(f => f.Size) + content.Length > MaxBytes) return (null, TooLarge());
        var file = new DraftAttachment
        {
            Id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            Name = Unique(name, beside), Type = type, Size = content.Length,
        };
        Run(conn, tx, "INSERT INTO attachments (id, owner, name, type, size, content, kept, at, by) VALUES ($id, $owner, $name, $type, $size, $content, 0, $at, $by)",
            ("$id", file.Id), ("$owner", owner), ("$name", file.Name), ("$type", file.Type), ("$size", file.Size), ("$content", content),
            ("$at", Stamp(_clock.GetUtcNow())), ("$by", user));
        tx.Commit();
        return (file, null);
    }

    public static EditorMessage TooLarge()
        => new("attachmentsTooLarge", $"The files of an invoice may have {MaxBytes / 1024 / 1024} MB together.", ("max", $"{MaxBytes / 1024 / 1024}"));

    /// <summary>
    /// Puts the stored name, type and size into the draft and names what stops a save: a file that is gone or belongs to
    /// another invoice, a name used twice, too much together.
    /// </summary>
    public List<EditorMessage> Check(string owner, ReworkDraft draft)
    {
        var problems = new List<EditorMessage>();
        if (draft.Attachments.Count == 0) return problems;
        using var conn = Open();
        var stored = Of(conn, null, owner).ToDictionary(f => f.Id);
        var files = new List<DraftAttachment>();
        foreach (var asked in draft.Attachments)
        {
            if (!stored.Remove(asked.Id, out var file)) problems.Add(Gone(asked.Name));
            else
            {
                string text = asked.Description.Trim();
                file.Description = text.Length > MaxDescription ? text[..MaxDescription] : text;
                files.Add(file);
            }
        }
        foreach (var twice in files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add(new("attachmentTwice", $"Two attached files are named {twice.Key}; remove one and add it again.", ("name", twice.Key)));
        if (files.Sum(f => f.Size) > MaxBytes) problems.Add(TooLarge());
        if (problems.Count == 0) draft.Attachments = files;
        return problems;
    }

    /// <summary>Marks the draft's files as kept. Called before the draft is saved, so a saved draft never names a file that can expire.</summary>
    public void Keep(string owner, ReworkDraft draft)
    {
        if (draft.Attachments.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var file in draft.Attachments)
            Run(conn, tx, "UPDATE attachments SET kept = 1 WHERE id = $id AND owner = $owner", ("$id", file.Id), ("$owner", owner));
        tx.Commit();
    }

    /// <summary>After a save: the files the saved draft no longer names expire like unsaved ones.</summary>
    public void Release(string owner, ReworkDraft saved)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var named = saved.Attachments.Select(f => f.Id).ToHashSet();
        foreach (var file in Of(conn, tx, owner).Where(f => !named.Contains(f.Id)))
            Run(conn, tx, "UPDATE attachments SET kept = 0, at = $at WHERE id = $id AND kept = 1", ("$id", file.Id), ("$at", Stamp(_clock.GetUtcNow())));
        tx.Commit();
    }

    /// <summary>The draft's files with their content, in its order; one that is gone is left out and stops the e-invoice.</summary>
    public List<AttachedFile> Load(string owner, ReworkDraft draft)
    {
        var files = new List<AttachedFile>();
        foreach (var asked in draft.Attachments)
        {
            if (Read(owner, asked.Id) is not { } found) continue;
            found.File.Description = asked.Description;
            files.Add(found);
        }
        return files;
    }

    public AttachedFile? Read(string owner, string id)
    {
        using var conn = Open();
        using var cmd = Command(conn, null, "SELECT id, name, type, size, content FROM attachments WHERE id = $id AND owner = $owner", ("$id", id), ("$owner", owner));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new AttachedFile(Row(reader), reader.GetFieldValue<byte[]>(4)) : null;
    }

    /// <summary>The draft is deleted: its files go with it.</summary>
    public void Drop(string owner)
    {
        using var conn = Open();
        Run(conn, null, "DELETE FROM attachments WHERE owner = $owner", ("$owner", owner));
    }

    private static EditorMessage Gone(string name)
        => new("attachmentGone", $"The attached file {name} is no longer there; remove it and add it again.", ("name", name));

    /// <summary>The file name without a folder and without characters Windows or XML does not take.</summary>
    private static string CleanName(string fileName)
    {
        string name = fileName.Replace('\\', '/').Split('/')[^1];
        name = new string(name.Where(c => !char.IsControl(c)).Select(c => "<>:\"|?*".Contains(c) ? '_' : c).ToArray()).Trim();
        string extension = Path.GetExtension(name);
        return name.Length <= MaxName ? name : name[..Math.Max(0, MaxName - extension.Length)].TrimEnd() + extension;
    }

    private static string Unique(string name, List<DraftAttachment> beside)
    {
        string stem = Path.GetFileNameWithoutExtension(name), extension = Path.GetExtension(name), unique = name;
        for (int n = 2; beside.Any(f => string.Equals(f.Name, unique, StringComparison.OrdinalIgnoreCase)); n++) unique = $"{stem} ({n}){extension}";
        return unique;
    }

    /// <summary>Only the first bytes: the receiver's reader would otherwise get a file that does not open under its type.</summary>
    private static bool Fits(string type, byte[] content) => type switch
    {
        "application/pdf" => content.AsSpan(0, Math.Min(content.Length, 1024)).IndexOf("%PDF-"u8) >= 0,
        "image/png" => content.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/jpeg" => content.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "text/csv" => !content.AsSpan().Contains((byte)0),
        _ => content.AsSpan().StartsWith("PK\x03\x04"u8),
    };

    private static List<DraftAttachment> Of(SqliteConnection conn, SqliteTransaction? tx, string owner)
    {
        using var cmd = Command(conn, tx, "SELECT id, name, type, size FROM attachments WHERE owner = $owner", ("$owner", owner));
        using var reader = cmd.ExecuteReader();
        var list = new List<DraftAttachment>();
        while (reader.Read()) list.Add(Row(reader));
        return list;
    }

    private static DraftAttachment Row(SqliteDataReader reader)
        => new() { Id = reader.GetString(0), Name = reader.GetString(1), Type = reader.GetString(2), Size = reader.GetInt64(3) };

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString(At, System.Globalization.CultureInfo.InvariantCulture);

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static SqliteCommand Command(SqliteConnection conn, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void Run(SqliteConnection conn, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        using var cmd = Command(conn, tx, sql, values);
        cmd.ExecuteNonQuery();
    }
}