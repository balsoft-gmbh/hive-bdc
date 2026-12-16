using System.Globalization;
using System.Text.RegularExpressions;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// One row of a P2Plus table as the reader returns it. Column names are P2Plus's own (a foreign wire format), so they are
/// only spelled out where a row is read: in <see cref="P2PlusReader"/> and <see cref="P2PlusInvoiceMapper"/>.
/// </summary>
public sealed partial class P2PlusRow
{
    private readonly Dictionary<string, object?> _values;

    public P2PlusRow(IEnumerable<KeyValuePair<string, object?>> values)
        => _values = new Dictionary<string, object?>(values, StringComparer.OrdinalIgnoreCase);

    public static P2PlusRow Of(params (string Column, object? Value)[] values)
        => new(values.Select(v => new KeyValuePair<string, object?>(v.Column, v.Value)));

    public object? this[string column] => _values.TryGetValue(column, out var value) ? value : null;

    /// <summary>The value as text with runs of white space collapsed and the ends trimmed (char columns come padded).</summary>
    public string Text(string column) => Collapse(RawText(column));

    /// <summary>The value as text without collapsing, for multi-line columns.</summary>
    public string RawText(string column) => this[column] switch
    {
        null or DBNull => "",
        string s => s,
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        var v => v.ToString() ?? "",
    };

    public DateOnly? Date(string column) => this[column] switch
    {
        DateTime d => DateOnly.FromDateTime(d),
        DateOnly d => d,
        string s when DateOnly.TryParseExact(s.Length >= 10 ? s[..10] : s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) => d,
        _ => null,
    };

    /// <summary>
    /// When something happened, for the console: "2026-12-16" for a date without a time, else with the offset of Berlin,
    /// whose local time P2Plus stores; "" without a value.
    /// </summary>
    public string Moment(string column)
    {
        if (this[column] is not DateTime d) return Date(column)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        return d.TimeOfDay == TimeSpan.Zero
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), Berlin.Zone.GetUtcOffset(d)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    public decimal Amount(string column) => this[column] switch
    {
        decimal m => m,
        double d => (decimal)d,
        float f => (decimal)f,
        int i => i,
        long l => l,
        short s => s,
        string s when decimal.TryParse(s.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var m) => m,
        _ => 0m,
    };

    public static string Collapse(string? text) => WhiteSpace().Replace(text ?? "", " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}

/// <summary>Everything one invoice needs from P2Plus, read in one go by <see cref="IP2PlusSource.LoadAsync"/>.</summary>
public sealed class P2PlusInvoiceRecord
{
    public required P2PlusRow Invoice { get; init; }
    public IReadOnlyList<P2PlusRow> Positions { get; init; } = [];
    public P2PlusRow? Order { get; init; }
    public P2PlusRow? BillTo { get; init; }
    public P2PlusRow? Company { get; init; }
    public P2PlusRow? Representative { get; init; }
    public P2PlusRow? RepresentativeAddress { get; init; }
    public P2PlusRow? ContactAddress { get; init; }
    public P2PlusRow? Project { get; init; }
    public IReadOnlyList<P2PlusRow> SerialNumbers { get; init; } = [];

    /// <summary>The positions of the invoice's order (AUFTRAGPOS), offered to the clerk as positions to add.</summary>
    public IReadOnlyList<P2PlusRow> OrderPositions { get; init; } = [];

    /// <summary>The invoice this one corrects (AOURRECHNUNG); null when it has none or P2Plus does not have it.</summary>
    public P2PlusRow? CorrectedInvoice { get; init; }

    /// <summary>The invoices that deduction lines of this invoice name, by invoice number (case-insensitive).</summary>
    public IReadOnlyDictionary<string, P2PlusRow> ReferencedInvoices { get; init; }
        = new Dictionary<string, P2PlusRow>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One hit of the invoice search.</summary>
public sealed record InvoiceSummary(
    string InvoiceNo, string NumberPrinted, string Kind, DateOnly? Date, string Customer, string ProjectNo, decimal Gross)
{
    /// <summary>The issuing plant (AOWERK), which with the printed number decides the company.</summary>
    public string Plant { get; init; } = "";

    /// <summary>When P2Plus got the invoice (INSDATE), as <see cref="P2PlusRow.Moment"/> writes it.</summary>
    public string CreatedAt { get; init; } = "";
}

/// <summary>The time zone of the companies and of the times P2Plus stores.</summary>
internal static class Berlin
{
    public static readonly TimeZoneInfo Zone = Find();

    private static TimeZoneInfo Find()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
    }
}

/// <summary>A P2Plus customer offered as the buyer of an invoice made in Hive BDC.</summary>
public sealed record CustomerHit(string CustomerNo, string Name, IReadOnlyList<string> Recipient, AddressView Address);