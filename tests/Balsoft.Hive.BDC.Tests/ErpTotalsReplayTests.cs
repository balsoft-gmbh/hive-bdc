using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.EInvoice;
using Xunit;
using Xunit.Abstractions;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Runs real ERP exports kept outside the repository through the mapper and the total check, before a customer gets a
/// version that stops on a difference. HIVE_BDC_TOTALS_REPLAY lists the folders (separated like PATH), and
/// HIVE_BDC_TOTALS_STOPPED the document numbers that are expected to stop.
/// </summary>
public class ErpTotalsReplayTests
{
    private static string[] Listed(string variable, char separator)
        => (Environment.GetEnvironmentVariable(variable) ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed class TotalsReplayFactAttribute : FactAttribute
    {
        public TotalsReplayFactAttribute()
        {
            if (Listed("HIVE_BDC_TOTALS_REPLAY", Path.PathSeparator).Length == 0)
                Skip = "Set HIVE_BDC_TOTALS_REPLAY to folders of real ERP invoice JSON files to replay them.";
        }
    }

    private readonly ITestOutputHelper _output;

    public ErpTotalsReplayTests(ITestOutputHelper output) => _output = output;

    [TotalsReplayFact]
    public void RealExportsEqualTheErpExceptTheExpectedOnes()
    {
        var stopped = new List<string>();
        int files = 0, vatTaken = 0;
        foreach (string file in Listed("HIVE_BDC_TOTALS_REPLAY", Path.PathSeparator).SelectMany(d => Directory.GetFiles(d, "*.json")).OrderBy(f => f, StringComparer.Ordinal))
        {
            files++;
            var data = AxDocument.Parse(File.ReadAllText(file));
            var invoice = InvoiceMapper.Map(data);
            vatTaken += invoice.StatedVatAmounts.Count;
            if (Record.Exception(() => ErpTotalsCheck.Verify(invoice, data)) is not { } ex) continue;
            stopped.Add(data.ResolveNumber(Path.GetFileNameWithoutExtension(file)));
            _output.WriteLine($"{stopped[^1]}: {ex.Message}");
        }
        _output.WriteLine($"{files} files, {vatTaken} with the ERP's VAT, {stopped.Count} stopped");
        Assert.NotEqual(0, files);
        Assert.Equal(Listed("HIVE_BDC_TOTALS_STOPPED", ',').Order(StringComparer.Ordinal), stopped.Order(StringComparer.Ordinal));
    }
}