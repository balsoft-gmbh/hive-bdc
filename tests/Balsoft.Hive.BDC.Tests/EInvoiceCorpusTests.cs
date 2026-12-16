using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.EInvoice;
using Balsoft.Hive.EInvoice;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The release corpus (design 2026-12-06-standard-checks-like-portinvoice.md): every parity fixture and every export in
/// Corpus (cases the parity version did not support) the pre-flight lets through, written as XRechnung XML and as ZUGFeRD
/// PDF into HIVE_BDC_CORPUS. tools/validate/validate.sh then runs KoSIT and Mustang on the folder; a release needs all of
/// them accepted.
/// </summary>
public sealed class EInvoiceCorpusTests
{
    public static string? Folder => Environment.GetEnvironmentVariable("HIVE_BDC_CORPUS") is { Length: > 0 } f ? f : null;

    private sealed class CorpusFactAttribute : FactAttribute
    {
        public CorpusFactAttribute()
        {
            if (Folder is null) Skip = "Set HIVE_BDC_CORPUS to a folder to write the release corpus.";
        }
    }

    private static readonly string[] FixtureFolders =
        [Path.Combine(AppContext.BaseDirectory, "Parity", "Fixtures"), Path.Combine(AppContext.BaseDirectory, "Corpus")];

    /// <summary>The files the product would write for one AX export: none for a profile whose pre-flight has errors.</summary>
    public static IReadOnlyList<string> Write(string fixture, string folder)
    {
        var written = new List<string>();
        var doc = AxDocument.Parse(File.ReadAllText(FixtureFolders.Select(f => Path.Combine(f, fixture + ".json")).First(File.Exists)));
        var invoice = InvoiceMapper.Map(doc, _ => { });
        ErpTotalsCheck.Verify(invoice, doc);
        string carrier = Path.Combine(folder, fixture + ".carrier.pdf");
        File.WriteAllBytes(carrier, TestPdf.Build(TestPdf.ImagePage(600, 600, text: false, 72)));
        try
        {
            if (EInvoiceGenerator.Preflight(invoice, InvoiceProfile.XRechnung, _ => { }).IsValid)
            {
                string xml = Path.Combine(folder, $"ax-{fixture}_xrechnung.xml");
                EInvoiceGenerator.WriteXRechnung(invoice, xml);
                written.Add(xml);
            }
            if (EInvoiceGenerator.Preflight(invoice, InvoiceProfile.EN16931, _ => { }).IsValid)
            {
                string pdf = Path.Combine(folder, $"ax-{fixture}_zugferd.pdf");
                EInvoiceGenerator.WriteZugferd(invoice, InvoiceProfile.EN16931, carrier, pdf, _ => { });
                written.Add(pdf);
            }
        }
        finally { File.Delete(carrier); }
        return written;
    }

    [Fact]
    public void EveryCleanFixtureBecomesBothFormatsAndRefusedOnesNone()
    {
        string folder = Path.Combine(Path.GetTempPath(), "hivebdc-corpus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Equal(2, Write("01-plain", folder).Count);
            Assert.DoesNotContain(Write("14-no-iban-no-reference", folder), f => f.EndsWith(".xml", StringComparison.Ordinal));
            Assert.All(Directory.GetFiles(folder), f => Assert.False(f.EndsWith(".carrier.pdf", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(folder, true); }
    }

    [CorpusFact]
    public void WritesTheReleaseCorpus()
    {
        Directory.CreateDirectory(Folder!);
        int files = FixtureFolders.SelectMany(d => Directory.GetFiles(d, "*.json")).Sum(f => Write(Path.GetFileNameWithoutExtension(f), Folder!).Count);
        Assert.True(files >= 30, $"only {files} corpus files");
    }
}
