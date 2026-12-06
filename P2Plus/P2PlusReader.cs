using System.Data;
using Microsoft.Data.SqlClient;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>Settings section HiveBDC:P2Plus.</summary>
public sealed class P2PlusOptions
{
    /// <summary>Environment variable that overrides <see cref="ConnectionString"/>, so the secret stays out of the settings file.</summary>
    public const string ConnectionVariable = "HIVEBDC_P2PLUS_CONNECTION";

    public bool Enabled { get; set; }
    public string ConnectionString { get; set; } = "";
    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// The issuing company per plant (AOWERK), by EN 16931 term: BT-27 name, BT-35 street, BT-38 postcode, BT-37 city,
    /// BT-40 country, BT-31 VAT ID, BT-32 tax number, BT-84 IBAN, BT-86 BIC, optionally BT-41 to BT-43. P2Plus does not
    /// hold them; its Word template prints them in the letterhead.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> Sellers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A folder of earlier printed invoices as PDF, named {invoice}.pdf or {invoice}.{version}.pdf; empty for none.</summary>
    public string ReferenceFolder { get; set; } = "";

    /// <summary>The plant's own entry, else the entry "*" (one company for every plant); null when neither exists.</summary>
    public IReadOnlyDictionary<string, string>? SellerFor(string plant)
        => (Sellers.TryGetValue(plant.Trim(), out var own) && own.Count > 0 ? own
            : Sellers.TryGetValue("*", out var all) && all.Count > 0 ? all : null) is { } seller
            ? new Dictionary<string, string>(seller, StringComparer.OrdinalIgnoreCase) : null;

    public string EffectiveConnection()
        => Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } fromEnv ? fromEnv : ConnectionString;
}

/// <summary>The P2Plus database could not be reached or answered with an error; the message is safe to show.</summary>
public sealed class P2PlusUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IP2PlusSource
{
    Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct);

    /// <summary>The invoice with everything the mapper needs, or null when P2Plus has no invoice with that number.</summary>
    Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct);

    Task PingAsync(CancellationToken ct);
}

/// <summary>
/// Reads invoices from the P2Plus SQL Server database. Read only: SELECT statements with parameters, connection opened
/// with ApplicationIntent=ReadOnly. Every statement is written for SQL Server 2014 (compatibility level 100).
/// </summary>
public sealed class P2PlusReader(P2PlusOptions options) : IP2PlusSource
{
    internal const string SearchSql = """
        SELECT TOP (@top) R.RECHNUNG, R.AOWERK, R.AOZIELGRP, R.AOPRODGRP, R.ART, R.DATUM, R.PROJEKT, R.BRUTTO,
               A.FIRMA1, A.FIRMA2
        FROM dbo.RECHNUNG R
        LEFT JOIN dbo.ADRESSE A ON A.ADRESSE = COALESCE(NULLIF(LTRIM(RTRIM(R.RECHNUNGADR)), ''), R.ADRESSE)
        WHERE @text = '' OR R.RECHNUNG LIKE @like OR R.PROJEKT LIKE @like OR R.AUFTRAG LIKE @like OR A.FIRMA1 LIKE @like OR A.FIRMA2 LIKE @like
        ORDER BY R.DATUM DESC, R.RECHNUNG DESC
        """;

    internal const string InvoiceSql = "SELECT * FROM dbo.RECHNUNG WHERE RECHNUNG = @key";
    internal const string PositionsSql = "SELECT * FROM dbo.RECHNUNGPOS WHERE RECHNUNG = @key ORDER BY POSITION";
    internal const string OrderSql = "SELECT * FROM dbo.AUFTRAG WHERE AUFTRAG = @key";
    internal const string AddressSql = "SELECT * FROM dbo.ADRESSE WHERE ADRESSE = @key";
    internal const string CompanySql = "SELECT * FROM dbo.FIRMA WHERE FIRMA = @key";
    internal const string RepresentativeSql = "SELECT * FROM dbo.VERTRETER WHERE VERTRETER = @key";
    internal const string StaffSql = "SELECT * FROM dbo.PERSONAL WHERE PERSONAL = @key";
    internal const string ProjectSql = "SELECT * FROM dbo.PROJEKT WHERE PROJEKT = @key";
    internal const string SerialsSql = "SELECT SERIENNR, STATUS FROM dbo.SNK WHERE AUFTRAG = @key";
    internal const string OrderPositionsSql = "SELECT * FROM dbo.AUFTRAGPOS WHERE AUFTRAG = @key ORDER BY POSITION";

    internal static IEnumerable<string> Statements => [SearchSql, InvoiceSql, PositionsSql, OrderSql, AddressSql, CompanySql,
        RepresentativeSql, StaffSql, ProjectSql, SerialsSql, OrderPositionsSql];

    public async Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        await using var conn = await OpenAsync(ct);
        await using var cmd = Command(conn, SearchSql);
        cmd.Parameters.AddWithValue("@top", Math.Clamp(top, 1, 200));
        Text(cmd, "@text", text);
        Text(cmd, "@like", "%" + EscapeLike(text) + "%");
        var hits = new List<InvoiceSummary>();
        foreach (var r in await RowsAsync(cmd, ct))
            hits.Add(new InvoiceSummary(r.Text("RECHNUNG"), P2PlusInvoiceMapper.NumberPrinted(r),
                P2PlusInvoiceMapper.KindOf(r.Text("ART")), r.Date("DATUM"), P2PlusInvoiceMapper.BuyerName(r), r.Text("PROJEKT"), r.Amount("BRUTTO")));
        return hits;
    }

    public async Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var invoice = await OneAsync(conn, InvoiceSql, invoiceNo.Trim(), ct);
        if (invoice is null) return null;

        var positions = await ManyAsync(conn, PositionsSql, invoice.Text("RECHNUNG"), ct);
        var billTo = await OneAsync(conn, AddressSql, P2PlusInvoiceMapper.BillToNo(invoice), ct);
        var company = await OneAsync(conn, CompanySql, billTo?.Text("FIRMA") is { Length: > 0 } f ? f : invoice.Text("FIRMA"), ct);
        var representative = await OneAsync(conn, RepresentativeSql, invoice.Text("VERTRETER"), ct);
        var staff = await OneAsync(conn, StaffSql, invoice.Text("PERSONAL"), ct);

        var referenced = new Dictionary<string, P2PlusRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in positions.Where(p => string.Equals(p.Text("ARTIKEL"), P2PlusInvoiceMapper.DeductionArticle, StringComparison.OrdinalIgnoreCase)))
        {
            string number = p.Text("TEXT").Split(' ')[0];
            if (number.Length == 0 || referenced.ContainsKey(number)) continue;
            if (await OneAsync(conn, InvoiceSql, number, ct) is { } earlier) referenced[number] = earlier;
        }

        string original = invoice.Text("AOURRECHNUNG");
        var corrected = original.Length > 0 ? await OneAsync(conn, InvoiceSql, original, ct) : null;

        return new P2PlusInvoiceRecord
        {
            Invoice = invoice,
            CorrectedInvoice = corrected,
            Positions = positions,
            Order = await OneAsync(conn, OrderSql, invoice.Text("AUFTRAG"), ct),
            BillTo = billTo,
            Company = company,
            Representative = representative,
            RepresentativeAddress = await OneAsync(conn, AddressSql, representative?.Text("ADRESSE") ?? "", ct),
            ContactAddress = await OneAsync(conn, AddressSql, staff?.Text("ADRESSE") ?? "", ct),
            Project = await OneAsync(conn, ProjectSql, invoice.Text("PROJEKT"), ct),
            SerialNumbers = await ManyAsync(conn, SerialsSql, invoice.Text("AUFTRAG"), ct),
            OrderPositions = await ManyAsync(conn, OrderPositionsSql, invoice.Text("AUFTRAG"), ct),
            ReferencedInvoices = referenced,
        };
    }

    public async Task PingAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
    }

    internal static string ReadOnlyConnection(string connection)
        => new SqlConnectionStringBuilder(connection) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString;

    internal static string EscapeLike(string text)
        => text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        string connection = options.EffectiveConnection();
        if (string.IsNullOrWhiteSpace(connection))
            throw new P2PlusUnavailableException("No P2Plus connection is set (HiveBDC:P2Plus:ConnectionString or " + P2PlusOptions.ConnectionVariable + ").");
        SqlConnection conn;
        try { conn = new SqlConnection(ReadOnlyConnection(connection)); }
        catch (ArgumentException ex) { throw new P2PlusUnavailableException("The P2Plus connection setting is not valid.", ex); }
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            await conn.DisposeAsync();
            throw new P2PlusUnavailableException("The P2Plus database is not reachable.", ex);
        }
    }

    private SqlCommand Command(SqlConnection conn, string sql)
        => new(sql, conn) { CommandTimeout = Math.Max(5, options.CommandTimeoutSeconds) };

    private async Task<P2PlusRow?> OneAsync(SqlConnection conn, string sql, string key, CancellationToken ct)
        => key.Length == 0 ? null : (await ManyAsync(conn, sql, key, ct)).FirstOrDefault();

    private async Task<List<P2PlusRow>> ManyAsync(SqlConnection conn, string sql, string key, CancellationToken ct)
    {
        if (key.Length == 0) return [];
        await using var cmd = Command(conn, sql);
        Text(cmd, "@key", key);
        return await RowsAsync(cmd, ct);
    }

    /// <summary>P2Plus keys are char columns: a varchar parameter keeps the index usable (nvarchar would convert the column).</summary>
    private static void Text(SqlCommand cmd, string name, string value)
        => cmd.Parameters.Add(name, SqlDbType.VarChar, Math.Max(1, Math.Min(value.Length, 8000))).Value = value;

    private static async Task<List<P2PlusRow>> RowsAsync(SqlCommand cmd, CancellationToken ct)
    {
        var rows = new List<P2PlusRow>();
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var values = new List<KeyValuePair<string, object?>>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                    values.Add(new(reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i)));
                rows.Add(new P2PlusRow(values));
            }
        }
        catch (SqlException ex)
        {
            throw new P2PlusUnavailableException("The P2Plus database answered with an error.", ex);
        }
        return rows;
    }
}
