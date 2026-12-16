using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>The files an issue keeps: the print, and the e-invoices that passed their check (notes say why one is missing).</summary>
public sealed record IssuedFiles(byte[] Pdf, byte[]? Zugferd, byte[]? XRechnung, string Notes);

/// <summary>One kept version of an issued invoice.</summary>
public sealed record IssuedVersion(int Issue, string At, string By, string Reason, string Number, bool Zugferd,
    [property: System.Text.Json.Serialization.JsonPropertyName("xrechnung")] bool XRechnung, string Notes);

/// <summary>An invoice of the file the company already has; <paramref name="Different"/> when the file now says something else.</summary>
public sealed record ImportExisting(OwnInvoice Invoice, bool Different);

public sealed record ImportSaved(List<OwnInvoice> Created, List<ImportExisting> Existing);

/// <summary>One dropped Excel file and how many invoices still come from it.</summary>
public sealed record ExcelUpload(long Id, string Company, string Profile, string Name, string At, string By, int Drafts, int Issued);

public enum OwnOutcome { Done, Missing, Conflict, Issued, NotIssued, RangeFull, Taken }

/// <summary>
/// The invoices made in Hive BDC, in the editor's drafts file: own_invoices (the current state), own_versions (every
/// issued version with its files, never changed; a missing XRechnung can be added) and number_counters (the last number per company and period).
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
        NumbersPerCompany(conn);
        Execute(conn, """
            CREATE TABLE IF NOT EXISTS own_invoices (
                id TEXT NOT NULL PRIMARY KEY,
                company TEXT NOT NULL COLLATE NOCASE,
                number TEXT NULL COLLATE NOCASE,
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
            CREATE UNIQUE INDEX IF NOT EXISTS own_invoices_company_number ON own_invoices (company, number);
            CREATE TABLE IF NOT EXISTS import_files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                company TEXT NOT NULL COLLATE NOCASE,
                profile TEXT NOT NULL,
                name TEXT NOT NULL,
                content BLOB NOT NULL,
                at TEXT NOT NULL,
                by TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS buyer_vat_ids (
                company TEXT NOT NULL COLLATE NOCASE,
                customer_no TEXT NOT NULL COLLATE NOCASE,
                vat_id TEXT NOT NULL,
                PRIMARY KEY (company, customer_no));
            """);
        ImportHistory.EnsureTable(conn);
    }

    /// <summary>
    /// Up to 1.16 a number was unique in the whole installation; two companies can use the same one. SQLite cannot drop a
    /// column constraint, so the table is copied, in one transaction: on any error the old table stays as it was.
    /// </summary>
    private static void NumbersPerCompany(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'own_invoices'";
            if (read.ExecuteScalar() is not string sql || !sql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)) return;
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE own_invoices_next (
                id TEXT NOT NULL PRIMARY KEY,
                company TEXT NOT NULL COLLATE NOCASE,
                number TEXT NULL COLLATE NOCASE,
                status TEXT NOT NULL,
                version INTEGER NOT NULL,
                body TEXT NOT NULL,
                saved_at TEXT NOT NULL);
            INSERT INTO own_invoices_next (id, company, number, status, version, body, saved_at)
                SELECT id, company, number, status, version, body, saved_at FROM own_invoices;
            DROP TABLE own_invoices;
            ALTER TABLE own_invoices_next RENAME TO own_invoices;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private string Now() => _clock.GetUtcNow().ToString("O");

    public OwnInvoice Create(OwnInvoice invoice, string user)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        Insert(conn, tx, invoice, user);
        tx.Commit();
        return invoice;
    }

    private void Insert(SqliteConnection conn, SqliteTransaction tx, OwnInvoice invoice, string user)
    {
        invoice.Id = "NEW-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        invoice.Status = OwnInvoice.Drafted;
        invoice.Number = "";
        invoice.Issue = 0;
        invoice.Version = 1;
        invoice.Shape = OwnInvoice.CurrentShape;
        invoice.CreatedBy = user;
        invoice.CreatedAt = Now();
        invoice.ModifiedBy = invoice.CreatedBy;
        invoice.ModifiedAt = invoice.CreatedAt;
        invoice.Draft.InvoiceNo = invoice.Id;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO own_invoices (id, company, number, status, version, body, saved_at) VALUES ($id, $company, NULL, $status, 1, $body, $at)";
        cmd.Parameters.AddWithValue("$id", invoice.Id);
        cmd.Parameters.AddWithValue("$company", invoice.Company);
        cmd.Parameters.AddWithValue("$status", invoice.Status);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(invoice, DraftStore.Json));
        cmd.Parameters.AddWithValue("$at", invoice.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Saves the invoices of one Excel file and the file itself, all or nothing. A number the company already has is not
    /// made again: its draft is replaced only when <paramref name="replace"/> names it, an issued invoice never.
    /// <paramref name="errors"/> and <paramref name="skipped"/> count the rows without an invoice, for the import history.
    /// </summary>
    public ImportSaved Import(string company, string profile, string fileName, byte[] file, IReadOnlyList<OwnInvoice> invoices,
        IReadOnlySet<string> replace, string user, int errors = 0, int skipped = 0)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var known = OfCompany(conn, tx, company);
        var created = new List<OwnInvoice>();
        var existing = new List<ImportExisting>();
        long fileId = 0;
        foreach (var invoice in invoices)
        {
            var stored = known.FirstOrDefault(k => string.Equals(k.IsIssued ? k.Number : k.AssignedNumber, invoice.AssignedNumber, StringComparison.OrdinalIgnoreCase));
            if (stored is not null && (stored.IsIssued || !replace.Contains(invoice.AssignedNumber)))
            {
                existing.Add(new ImportExisting(stored, Differs(stored, invoice)));
                continue;
            }
            if (fileId == 0) fileId = KeepFile(conn, tx, company, profile, fileName, file, user);
            invoice.Import!.FileId = fileId;
            invoice.Import.FileName = fileName;
            if (stored is null) Insert(conn, tx, invoice, user);
            else
            {
                var origin = invoice.Import;
                invoice.Draft.Attachments = stored.Draft.Attachments;
                Keep(invoice, stored);
                invoice.Import = origin;
                invoice.Version = stored.Version + 1;
                Write(conn, tx, invoice, number: null, user, Now());
            }
            created.Add(invoice);
        }
        ImportHistory.Add(conn, tx, new ImportEntry(ImportHistory.Excel, fileName, profile, company, Now(), user,
            fileId == 0 ? null : fileId, created.Count, existing.Count, errors, skipped));
        tx.Commit();
        return new ImportSaved(created, existing);
    }

    private static bool Differs(OwnInvoice a, OwnInvoice b)
        => a.Draft.Totals.RemainingNet != b.Draft.Totals.RemainingNet || a.Draft.Totals.RemainingGross != b.Draft.Totals.RemainingGross
           || a.Draft.Date != b.Draft.Date || a.CustomerNo != b.CustomerNo || a.Buyer.Name != b.Buyer.Name || a.Buyer.Street != b.Buyer.Street
           || a.Buyer.Postcode != b.Buyer.Postcode || a.Buyer.City != b.Buyer.City
           || !a.Draft.Positions.Select(p => p.Text).SequenceEqual(b.Draft.Positions.Select(p => p.Text));

    private static List<OwnInvoice> OfCompany(SqliteConnection conn, SqliteTransaction tx, string company)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body, version, saved_at FROM own_invoices WHERE company = $company";
        cmd.Parameters.AddWithValue("$company", company);
        using var reader = cmd.ExecuteReader();
        var list = new List<OwnInvoice>();
        while (reader.Read())
            if (Parse(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)) is { } invoice) list.Add(invoice);
        return list;
    }

    /// <summary>The dropped Excel files, newest first, with the invoices that still come from each; a replaced draft counts for its newer file.</summary>
    public List<ExcelUpload> Uploads()
    {
        var made = All().Where(o => o.Import is not null).ToLookup(o => o.Import!.FileId);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, company, profile, name, at, by FROM import_files ORDER BY id DESC";
        using var reader = cmd.ExecuteReader();
        var list = new List<ExcelUpload>();
        while (reader.Read())
        {
            long id = reader.GetInt64(0);
            list.Add(new ExcelUpload(id, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                made[id].Count(o => !o.IsIssued), made[id].Count(o => o.IsIssued)));
        }
        return list;
    }

    /// <summary>A dropped Excel file as it was uploaded.</summary>
    public (string Company, string Name, byte[] Content)? UploadedFile(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT company, name, content FROM import_files WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), (byte[])reader.GetValue(2)) : null;
    }

    private long KeepFile(SqliteConnection conn, SqliteTransaction tx, string company, string profile, string name, byte[] content, string user)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO import_files (company, profile, name, content, at, by) VALUES ($company, $profile, $name, $content, $at, $by) RETURNING id";
        cmd.Parameters.AddWithValue("$company", company);
        cmd.Parameters.AddWithValue("$profile", profile);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.Parameters.AddWithValue("$at", Now());
        cmd.Parameters.AddWithValue("$by", user);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>The VAT ID a clerk entered earlier for this customer of the company; "" when none is kept.</summary>
    public string BuyerVatId(string company, string customerNo)
    {
        if (customerNo.Trim().Length == 0) return "";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT vat_id FROM buyer_vat_ids WHERE company = $company AND customer_no = $customer";
        cmd.Parameters.AddWithValue("$company", company);
        cmd.Parameters.AddWithValue("$customer", customerNo.Trim());
        return cmd.ExecuteScalar() as string ?? "";
    }

    private static void KeepBuyerVatId(SqliteConnection conn, SqliteTransaction tx, OwnInvoice invoice)
    {
        if (invoice.CustomerNo.Trim().Length == 0 || invoice.Draft.BuyerVatId.Trim().Length == 0) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO buyer_vat_ids (company, customer_no, vat_id) VALUES ($company, $customer, $vat)
            ON CONFLICT(company, customer_no) DO UPDATE SET vat_id = $vat
            """;
        cmd.Parameters.AddWithValue("$company", invoice.Company);
        cmd.Parameters.AddWithValue("$customer", invoice.CustomerNo.Trim());
        cmd.Parameters.AddWithValue("$vat", invoice.Draft.BuyerVatId.Trim());
        cmd.ExecuteNonQuery();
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
        cmd.CommandText = "SELECT body, version, saved_at FROM own_invoices ORDER BY saved_at DESC";
        using var reader = cmd.ExecuteReader();
        var list = new List<OwnInvoice>();
        while (reader.Read())
            if (Parse(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)) is { } invoice) list.Add(invoice);
        return list;
    }

    /// <summary>Saves a draft when <paramref name="expectedVersion"/> is the stored one; an issued invoice is not saved here.</summary>
    public (OwnOutcome Outcome, long Version) Save(OwnInvoice invoice, long expectedVersion, string user)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var stored = Read(conn, tx, invoice.Id);
        if (stored is null) return (OwnOutcome.Missing, 0);
        if (stored.IsIssued) return (OwnOutcome.Issued, stored.Version);
        if (stored.Version != expectedVersion) return (OwnOutcome.Conflict, stored.Version);
        Keep(invoice, stored);
        invoice.Version = stored.Version + 1;
        Write(conn, tx, invoice, number: null, user, Now());
        KeepBuyerVatId(conn, tx, invoice);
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
    /// Starts an issue: takes the write lock, checks the version and takes the invoice's assigned number or else the next
    /// number of the period that no other invoice of the company has or is assigned. Nothing is kept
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
            var taken = OfCompany(conn, tx, companyCode).Where(o => !string.Equals(o.Id, stored.Id, StringComparison.Ordinal))
                .Select(o => o.IsIssued ? o.Number : o.AssignedNumber).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string assigned = stored.AssignedNumber.Trim();
            if (assigned.Length > 0 && taken.Contains(assigned)) return Fail(OwnOutcome.Taken, stored.Version);
            long? counter = assigned.Length > 0 ? NumberRange.CounterOf(pattern, date, assigned) : null;
            if (assigned.Length > 0 && counter is null)
            {
                var outside = new IssueTicket(this, conn, tx, stored, assigned);
                conn = null!;
                tx = null;
                return (OwnOutcome.Done, outside, stored.Version);
            }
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
            string number = assigned;
            long next = Math.Max(last, counter ?? 0);
            if (assigned.Length == 0)
            {
                do
                {
                    if (++next > NumberRange.Last(pattern)) return Fail(OwnOutcome.RangeFull, stored.Version);
                    number = NumberRange.Format(pattern, date, next);
                } while (taken.Contains(number));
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
        Write(conn, tx, invoice, invoice.Number, user, at);
        AddVersion(conn, tx, invoice, files, at, user, reason);
        tx.Commit();
        return (OwnOutcome.Done, invoice.Version);
    }

    /// <summary>
    /// Adds the XRechnung to the current version, which has none. The files of the issue stay as they are; the history says
    /// who typed which term.
    /// </summary>
    public OwnOutcome AddXRechnung(OwnInvoice invoice, long expectedVersion, byte[] xml, Dictionary<string, string> added, string user)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var stored = Read(conn, tx, invoice.Id);
        if (stored is null) return OwnOutcome.Missing;
        if (!stored.IsIssued) return OwnOutcome.NotIssued;
        if (stored.Version != expectedVersion) return OwnOutcome.Conflict;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE own_versions SET xrechnung = $xrechnung, notes = '' WHERE id = $id AND issue = $issue AND xrechnung IS NULL";
            cmd.Parameters.AddWithValue("$xrechnung", xml);
            cmd.Parameters.AddWithValue("$id", stored.Id);
            cmd.Parameters.AddWithValue("$issue", stored.Issue);
            if (cmd.ExecuteNonQuery() != 1) return OwnOutcome.Conflict;
        }
        Keep(invoice, stored);
        invoice.Version = stored.Version + 1;
        string at = Now();
        invoice.Changes = [.. stored.Changes, new OwnChange { Issue = stored.Issue, By = user, At = at, Added = added }];
        Write(conn, tx, invoice, stored.Number, user, at);
        tx.Commit();
        return OwnOutcome.Done;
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
        Write(conn, tx, issued, number, user, at);
        AddVersion(conn, tx, issued, files, at, user, "");
        KeepBuyerVatId(conn, tx, issued);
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
        invoice.AssignedNumber = stored.AssignedNumber;
        invoice.Import = stored.Import;
        invoice.Shape = OwnInvoice.CurrentShape;
        invoice.Draft.InvoiceNo = stored.Id;
    }

    private static void Write(SqliteConnection conn, SqliteTransaction tx, OwnInvoice invoice, string? number, string user, string at)
    {
        invoice.ModifiedBy = user;
        invoice.ModifiedAt = at;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE own_invoices SET number = $number, status = $status, version = $version, body = $body, saved_at = $at WHERE id = $id";
        cmd.Parameters.AddWithValue("$number", (object?)number ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", invoice.Status);
        cmd.Parameters.AddWithValue("$version", invoice.Version);
        cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(invoice, DraftStore.Json));
        cmd.Parameters.AddWithValue("$at", at);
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
        cmd.CommandText = "SELECT body, version, saved_at FROM own_invoices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Parse(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    private static OwnInvoice? Parse(string body, long version, string savedAt = "")
    {
        try
        {
            if (JsonSerializer.Deserialize<OwnInvoice>(body, DraftStore.Json) is not { Shape: OwnInvoice.CurrentShape } invoice) return null;
            if (version > 0) invoice.Version = version;
            if (invoice.ModifiedAt.Length == 0) (invoice.ModifiedBy, invoice.ModifiedAt) = LastChange(invoice, savedAt);
            return invoice;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The last change of an invoice saved before the change was kept. Of a saved draft only the time is known.</summary>
    private static (string By, string At) LastChange(OwnInvoice invoice, string savedAt)
    {
        if (invoice.Changes.LastOrDefault() is { } change) return (change.By, change.At);
        if (invoice.IsIssued) return (invoice.IssuedBy, invoice.IssuedAt);
        return savedAt.Length == 0 || savedAt == invoice.CreatedAt ? (invoice.CreatedBy, invoice.CreatedAt) : ("", savedAt);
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