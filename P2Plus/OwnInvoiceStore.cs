using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>The files an issue keeps: the print, and the e-invoices that passed their check (notes say why one is missing).</summary>
public sealed record IssuedFiles(byte[] Pdf, byte[]? Zugferd, byte[]? XRechnung, string Notes);

/// <summary>One kept version of an issued invoice.</summary>
public sealed record IssuedVersion(int Issue, string At, string By, string Reason, string Number, bool Zugferd,
    [property: System.Text.Json.Serialization.JsonPropertyName("xrechnung")] bool XRechnung, string Notes);

public enum OwnOutcome { Done, Missing, Conflict, Issued, NotIssued, RangeFull, Taken }

/// <summary>
/// The invoices made in Hive BDC, in the editor's drafts file: own_invoices (the current state), own_versions (every
/// issued version with its files, never changed) and number_counters (the last number per company and period).
/// Issuing runs in one write transaction (BEGIN IMMEDIATE), so two issues never take the same number and a failed issue
/// takes none.
/// </summary>
public sealed class OwnInvoiceStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    public OwnInvoiceStore(string dbPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, DefaultTimeout = 60 }.ToString();
        using var conn = Open();
        Execute(conn, """
            CREATE TABLE IF NOT EXISTS own_invoices (
                id TEXT NOT NULL PRIMARY KEY,
                company TEXT NOT NULL COLLATE NOCASE,
                number TEXT NULL COLLATE NOCASE UNIQUE,
                status TEXT NOT NULL,
                version INTEGER NOT NULL,
                body TEXT NOT NULL,
                saved_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS own_versions (
                id TEXT NOT NULL,
                issue INTEGER NOT NULL,
                number TEXT NOT NULL,
                body TEXT NOT NULL,
                pdf BLOB NOT NULL,
                zugferd BLOB NULL,
                xrechnung BLOB NULL,
                notes TEXT NOT NULL,
                at TEXT NOT NULL,
                by TEXT NOT NULL,
                reason TEXT NOT NULL,
                PRIMARY KEY (id, issue));
            CREATE TABLE IF NOT EXISTS number_counters (
                company TEXT NOT NULL COLLATE NOCASE,
                period TEXT NOT NULL,
                last INTEGER NOT NULL,
                PRIMARY KEY (company, period));
            """);
    }

    private string Now() => _clock.GetUtcNow().ToString("O");

    public OwnInvoice Create(OwnInvoice invoice, string user)
    {
        invoice.Id = "NEW-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        invoice.Status = OwnInvoice.Drafted;
        invoice.Number = "";
        invoice.Issue = 0;
        invoice.Version = 1;
        invoice.Shape = OwnInvoice.CurrentShape;
        invoice.CreatedBy = user;
        invoice.CreatedAt = Now();
        invoice.Draft.InvoiceNo = invoice.Id;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO own_invoices (id, company, number, status, version, body, saved_at) VALUES ($id, $company, NULL, $status, 1, $body, $at)";
        cmd.Parameters.AddWithValue("$id", invoice.Id);
        cmd.Parameters.AddWithValue("$company", invoice.Company);
        cmd.Parameters.AddWithValue("$status", invoice.Status);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(invoice, DraftStore.Json));
        cmd.Parameters.AddWithValue("$at", invoice.CreatedAt);
        cmd.ExecuteNonQuery();
        return invoice;
    }

    public OwnInvoice? Load(string id)
    {
        using var conn = Open();
        return Read(conn, null, id);
    }

    public List<OwnInvoice> All()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT body, version FROM own_invoices ORDER BY saved_at DESC";
        using var reader = cmd.ExecuteReader();
        var list = new List<OwnInvoice>();
        while (reader.Read())
            if (Parse(reader.GetString(0), reader.GetInt64(1)) is { } invoice) list.Add(invoice);
        return list;
    }

    /// <summary>Saves a draft when <paramref name="expectedVersion"/> is the stored one; an issued invoice is not saved here.</summary>
    public (OwnOutcome Outcome, long Version) Save(OwnInvoice invoice, long expectedVersion)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var stored = Read(conn, tx, invoice.Id);
        if (stored is null) return (OwnOutcome.Missing, 0);
        if (stored.IsIssued) return (OwnOutcome.Issued, stored.Version);
        if (stored.Version != expectedVersion) return (OwnOutcome.Conflict, stored.Version);
        Keep(invoice, stored);
        invoice.Version = stored.Version + 1;
        Write(conn, tx, invoice, number: null);
        tx.Commit();
        return (OwnOutcome.Done, invoice.Version);
    }

    public OwnOutcome Delete(string id)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var stored = Read(conn, tx, id);
        if (stored is null) return OwnOutcome.Missing;
        if (stored.IsIssued) return OwnOutcome.Issued;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM own_invoices WHERE id = $id AND status = $status";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$status", OwnInvoice.Drafted);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return OwnOutcome.Done;
    }

    /// <summary>
    /// Starts an issue: takes the write lock, checks the version and takes the next number of the period. Nothing is kept
    /// until <see cref="IssueTicket.Complete"/>; disposing the ticket without it gives the number back.
    /// </summary>
    public (OwnOutcome Outcome, IssueTicket? Ticket, long Version) BeginIssue(string id, long expectedVersion, string companyCode, string pattern, DateOnly date)
    {
        var conn = Open();
        SqliteTransaction? tx = null;
        try
        {
            tx = conn.BeginTransaction();
            var stored = Read(conn, tx, id);
            if (stored is null) return Fail(OwnOutcome.Missing, 0);
            if (stored.IsIssued) return Fail(OwnOutcome.Issued, stored.Version);
            if (stored.Version != expectedVersion) return Fail(OwnOutcome.Conflict, stored.Version);
            string period = NumberRange.Period(pattern, date);
            long last;
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT last FROM number_counters WHERE company = $company AND period = $period";
                read.Parameters.AddWithValue("$company", companyCode);
                read.Parameters.AddWithValue("$period", period);
                last = read.ExecuteScalar() is long l ? l : 0;
            }
            long next = last + 1;
            if (next > NumberRange.Last(pattern)) return Fail(OwnOutcome.RangeFull, stored.Version);
            string number = NumberRange.Format(pattern, date, next);
            using (var taken = conn.CreateCommand())
            {
                taken.Transaction = tx;
                taken.CommandText = "SELECT COUNT(*) FROM own_invoices WHERE number = $number";
                taken.Parameters.AddWithValue("$number", number);
                if ((long)taken.ExecuteScalar()! > 0) return Fail(OwnOutcome.Taken, stored.Version);
            }
            using (var write = conn.CreateCommand())
            {
                write.Transaction = tx;
                write.CommandText = """
                    INSERT INTO number_counters (company, period, last) VALUES ($company, $period, $last)
                    ON CONFLICT(company, period) DO UPDATE SET last = $last
                    """;
                write.Parameters.AddWithValue("$company", companyCode);
                write.Parameters.AddWithValue("$period", period);
                write.Parameters.AddWithValue("$last", next);
                write.ExecuteNonQuery();
            }
            var ticket = new IssueTicket(this, conn, tx, stored, number);
            conn = null!;
            tx = null;
            return (OwnOutcome.Done, ticket, stored.Version);
        }
        finally
        {
            tx?.Dispose();
            conn?.Dispose();
        }

        static (OwnOutcome, IssueTicket?, long) Fail(OwnOutcome outcome, long version) => (outcome, null, version);
    }

    /// <summary>A change to an issued invoice by someone with the role: a new kept version with its files and reason.</summary>
    public (OwnOutcome Outcome, long Version) SaveChange(OwnInvoice invoice, long expectedVersion, IssuedFiles files, string user, string reason)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var stored = Read(conn, tx, invoice.Id);
        if (stored is null) return (OwnOutcome.Missing, 0);
        if (!stored.IsIssued) return (OwnOutcome.NotIssued, stored.Version);
        if (stored.Version != expectedVersion) return (OwnOutcome.Conflict, stored.Version);
        Keep(invoice, stored);
        invoice.Number = stored.Number;
        invoice.Status = OwnInvoice.Issued;
        invoice.IssuedBy = stored.IssuedBy;
        invoice.IssuedAt = stored.IssuedAt;
        invoice.Issue = stored.Issue + 1;
        invoice.Version = stored.Version + 1;
        string at = Now();
        invoice.Changes = [.. stored.Changes, new OwnChange { Issue = invoice.Issue, By = user, At = at, Reason = reason }];
        Write(conn, tx, invoice, invoice.Number);
        AddVersion(conn, tx, invoice, files, at, user, reason);
        tx.Commit();
        return (OwnOutcome.Done, invoice.Version);
    }

    public List<IssuedVersion> Versions(string id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT issue, at, by, reason, number, zugferd IS NOT NULL, xrechnung IS NOT NULL, notes FROM own_versions WHERE id = $id ORDER BY issue";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        var list = new List<IssuedVersion>();
        while (reader.Read())
            list.Add(new IssuedVersion(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetBoolean(5), reader.GetBoolean(6), reader.GetString(7)));
        return list;
    }

    public OwnInvoice? Version(string id, int issue)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT body FROM own_versions WHERE id = $id AND issue = $issue";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$issue", issue);
        return cmd.ExecuteScalar() is string body ? Parse(body, 0) : null;
    }

    /// <summary>A kept file: format pdf, zugferd or xrechnung; null when the version or that file does not exist.</summary>
    public byte[]? File(string id, int issue, string format)
    {
        string column = format switch { "pdf" => "pdf", "zugferd" => "zugferd", "xrechnung" => "xrechnung", _ => "" };
        if (column.Length == 0) return null;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {column} FROM own_versions WHERE id = $id AND issue = $issue";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$issue", issue);
        return cmd.ExecuteScalar() as byte[];
    }

    internal void Complete(SqliteConnection conn, SqliteTransaction tx, OwnInvoice stored, OwnInvoice issued, string number, IssuedFiles files, string user)
    {
        Keep(issued, stored);
        string at = Now();
        issued.Number = number;
        issued.Status = OwnInvoice.Issued;
        issued.Issue = 1;
        issued.IssuedBy = user;
        issued.IssuedAt = at;
        issued.Changes = [];
        issued.Version = stored.Version + 1;
        Write(conn, tx, issued, number);
        AddVersion(conn, tx, issued, files, at, user, "");
        tx.Commit();
    }

    /// <summary>What the client cannot change: identity, company, creation and the issue state.</summary>
    private static void Keep(OwnInvoice invoice, OwnInvoice stored)
    {
        invoice.Id = stored.Id;
        invoice.Company = stored.Company;
        invoice.CreatedBy = stored.CreatedBy;
        invoice.CreatedAt = stored.CreatedAt;
        invoice.Number = stored.Number;
        invoice.Status = stored.Status;
        invoice.Issue = stored.Issue;
        invoice.IssuedBy = stored.IssuedBy;
        invoice.IssuedAt = stored.IssuedAt;
        invoice.Changes = stored.Changes;
        invoice.Shape = OwnInvoice.CurrentShape;
        invoice.Draft.InvoiceNo = stored.Id;
    }

    private void Write(SqliteConnection conn, SqliteTransaction tx, OwnInvoice invoice, string? number)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE own_invoices SET number = $number, status = $status, version = $version, body = $body, saved_at = $at WHERE id = $id";
        cmd.Parameters.AddWithValue("$number", (object?)number ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", invoice.Status);
        cmd.Parameters.AddWithValue("$version", invoice.Version);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(invoice, DraftStore.Json));
        cmd.Parameters.AddWithValue("$at", Now());
        cmd.Parameters.AddWithValue("$id", invoice.Id);
        cmd.ExecuteNonQuery();
    }

    private static void AddVersion(SqliteConnection conn, SqliteTransaction tx, OwnInvoice invoice, IssuedFiles files, string at, string user, string reason)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO own_versions (id, issue, number, body, pdf, zugferd, xrechnung, notes, at, by, reason)
            VALUES ($id, $issue, $number, $body, $pdf, $zugferd, $xrechnung, $notes, $at, $by, $reason)
            """;
        cmd.Parameters.AddWithValue("$id", invoice.Id);
        cmd.Parameters.AddWithValue("$issue", invoice.Issue);
        cmd.Parameters.AddWithValue("$number", invoice.Number);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(invoice, DraftStore.Json));
        cmd.Parameters.AddWithValue("$pdf", files.Pdf);
        cmd.Parameters.AddWithValue("$zugferd", (object?)files.Zugferd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$xrechnung", (object?)files.XRechnung ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$notes", files.Notes);
        cmd.Parameters.AddWithValue("$at", at);
        cmd.Parameters.AddWithValue("$by", user);
        cmd.Parameters.AddWithValue("$reason", reason);
        cmd.ExecuteNonQuery();
    }

    private static OwnInvoice? Read(SqliteConnection conn, SqliteTransaction? tx, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body, version FROM own_invoices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Parse(reader.GetString(0), reader.GetInt64(1)) : null;
    }

    private static OwnInvoice? Parse(string body, long version)
    {
        try
        {
            if (JsonSerializer.Deserialize<OwnInvoice>(body, DraftStore.Json) is not { Shape: OwnInvoice.CurrentShape } invoice) return null;
            if (version > 0) invoice.Version = version;
            return invoice;
        }
        catch (JsonException)
        {
            return null;
        }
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

/// <summary>An issue in progress: holds the write lock and the number taken for it until it is completed or disposed.</summary>
public sealed class IssueTicket : IDisposable
{
    private readonly OwnInvoiceStore _store;
    private readonly SqliteConnection _conn;
    private readonly SqliteTransaction _tx;
    private readonly OwnInvoice _stored;
    private bool _done;

    internal IssueTicket(OwnInvoiceStore store, SqliteConnection conn, SqliteTransaction tx, OwnInvoice stored, string number)
    {
        _store = store;
        _conn = conn;
        _tx = tx;
        _stored = stored;
        Number = number;
    }

    public string Number { get; }

    public void Complete(OwnInvoice issued, IssuedFiles files, string user)
    {
        if (_done) throw new InvalidOperationException("The issue is already finished.");
        _store.Complete(_conn, _tx, _stored, issued, Number, files, user);
        _done = true;
    }

    public void Dispose()
    {
        _tx.Dispose();
        _conn.Dispose();
    }
}