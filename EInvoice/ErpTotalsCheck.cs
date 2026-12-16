using System.Text;
using System.Text.Json;
using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.EInvoice;

namespace Balsoft.Hive.BDC.EInvoice;

/// <summary>The totals the ERP posted, as its JSON states them. A key that is missing, empty or not a number is null.</summary>
public sealed record ErpTotals(decimal? Gross, decimal? Vat, decimal? Net)
{
    public static ErpTotals Read(AxDocument data, Action<string>? warn = null)
        => new(Amount(data, "grossAmount", warn), Amount(data, "taxAmount", warn), Amount(data, "netAmount", warn));

    /// <summary>
    /// The totals with the sign they have in the e-invoice. A credit note carries its sign in the type code (BT-3) and has
    /// positive amounts, while AX exports it negative. An invoice keeps its sign: its total must not change from a credit
    /// to a demand.
    /// </summary>
    public ErpTotals For(InvoiceTypeCode type)
        => InvoiceMapper.KeepsTotalSign(type) || (Gross ?? Vat ?? 0m) >= 0m ? this : new(-Gross, -Vat, -Net);

    private static decimal? Amount(AxDocument data, string key, Action<string>? warn)
    {
        string wanted = InvoiceFieldAliases.Normalize(key);
        foreach (var (name, value) in data.Extra)
            if (InvoiceFieldAliases.Normalize(name) == wanted)
                return Number(value, key, warn);
        return null;
    }

    internal static decimal? Number(JsonElement value, string key, Action<string>? warn)
    {
        string? text = InvoiceFieldAliases.Text(value);
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (TolerantDecimalConverter.TryParseNumber(text, out var number)) return InvoiceCalculator.Round(number);
        warn?.Invoke($"{key} '{text.Trim()}' is not a number; the total is not compared with it.");
        return null;
    }
}

/// <summary>
/// Compares the e-invoice with the totals the ERP posted. Hive BDC calculates every total from the lines, so a total that
/// differs from <c>grossAmount</c> means a line, a charge or a sign was read differently from the PDF. Such an invoice is
/// not delivered, like a Word invoice whose printed totals do not match its lines.
/// </summary>
public static class ErpTotalsCheck
{
    /// <summary>The largest VAT difference taken as rounding. The official rule BR-CO-17 rejects 1.00.</summary>
    private const decimal MaxVatRounding = 0.50m;

    private const int MaxLinesNamed = 5;

    /// <summary>
    /// Takes the posted VAT when it is a rounding difference: at most one cent per line and document level charge, and the
    /// net total plus the posted VAT is the posted gross. The ERP states one VAT total, so with several rates the cents go
    /// to the rate with the largest VAT.
    /// </summary>
    internal static void TakePostedVat(Invoice invoice, ErpTotals erp, Action<string>? info)
    {
        if (erp.Vat is not { } posted) return;
        var totals = invoice.CalculateTotals();
        decimal difference = posted - totals.VatTotal;
        decimal limit = Math.Min(MaxVatRounding, 0.01m * (invoice.Lines.Count + invoice.AllowancesAndCharges.Count));
        if (difference == 0m || Math.Abs(difference) > limit) return;
        if (erp.Gross is { } gross && !IsGross(gross, totals.TaxExclusiveAmount + posted, invoice.RoundingAmount)) return;

        var group = totals.VatBreakdown.Where(b => b.Rate is > 0m).OrderByDescending(b => Math.Abs(b.TaxAmount)).FirstOrDefault();
        if (group is null) return;
        invoice.StatedVatAmounts.Add(new StatedVatAmount(group.Category, group.Rate, group.TaxAmount + difference));
        info?.Invoke(FormattableString.Invariant($"e-invoice VAT {posted:0.00} taken from the ERP (calculated {totals.VatTotal:0.00})"));
    }

    /// <summary>Throws when the e-invoice total (BT-112) is not the gross total the ERP posted; no <c>grossAmount</c>, no check.</summary>
    /// <exception cref="InvalidOperationException">The totals differ. The message names both and the lines that differ.</exception>
    public static void Verify(Invoice invoice, AxDocument data)
    {
        var erp = ErpTotals.Read(data).For(invoice.TypeCode);
        if (erp.Gross is not { } gross) return;
        var totals = invoice.CalculateTotals();
        if (IsGross(gross, totals.TaxInclusiveAmount, invoice.RoundingAmount)) return;

        var text = new StringBuilder();
        text.Append(FormattableString.Invariant($"Stopped: the e-invoice total {totals.TaxInclusiveAmount:0.00} (net {totals.TaxExclusiveAmount:0.00}, VAT {totals.VatTotal:0.00})"));
        text.Append(FormattableString.Invariant($" differs from the ERP total {gross:0.00}"));
        if (erp.Net is { } net && erp.Vat is { } vat) text.Append(FormattableString.Invariant($" (net {net:0.00}, VAT {vat:0.00})"));
        text.Append('.');
        if (gross < 0m && InvoiceMapper.KeepsTotalSign(invoice.TypeCode))
            text.Append(" An invoice with a negative total has to be exported as a credit note (invoiceTypeCode 381).");
        text.Append(LineDifferences(totals, data));
        text.Append(" Nothing was sent.");
        throw new InvalidOperationException(text.ToString());
    }

    private static bool IsGross(decimal gross, decimal calculated, decimal? rounding)
        => gross == calculated || (rounding is { } r && gross == calculated + r);

    private static string LineDifferences(InvoiceTotals totals, AxDocument data)
    {
        var lines = new List<string>();
        for (int i = 0; i < data.LineItems.Count && i < totals.LineNetAmounts.Count; i++)
        {
            string key = InvoiceFieldAliases.Normalize("lineNetAmount");
            var stated = data.LineItems[i].Extra.FirstOrDefault(p => InvoiceFieldAliases.Normalize(p.Key) == key);
            if (stated.Key is null || ErpTotals.Number(stated.Value, stated.Key, null) is not { } erp) continue;
            decimal calculated = totals.LineNetAmounts[i];
            if (Math.Abs(erp) != Math.Abs(calculated))
                lines.Add(FormattableString.Invariant($"line {i + 1} is {Math.Abs(calculated):0.00}, in the ERP {Math.Abs(erp):0.00}"));
        }
        if (lines.Count == 0) return "";
        string more = lines.Count > MaxLinesNamed ? $" and {lines.Count - MaxLinesNamed} more" : "";
        return $" Net amounts that differ: {string.Join("; ", lines.Take(MaxLinesNamed))}{more}.";
    }
}