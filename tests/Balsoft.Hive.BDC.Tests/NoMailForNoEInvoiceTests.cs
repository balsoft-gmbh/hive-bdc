using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Connectors;
using Balsoft.Hive.BDC.Delivery;
using Balsoft.Hive.BDC.Documents;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.Licensing;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The company option not to mail documents the ERP marks NoEInvoice: nobody gets a mail, every other destination does.</summary>
[Collection("global secret vault")]
public sealed class NoMailForNoEInvoiceTests : IDisposable
{
    private const string ByOption = "Not mailed: the ERP marks this document as No e-invoice, and this company does not mail those.";
    private const string NoRecipient = "Not mailed: the document names no recipient.";

    private static readonly LicenseResult License = new()
    {
        State = LicenseState.Valid,
        Info = new LicenseInfo { Features = new() { "einvoice", "documents" } },
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "hivebdc-nomail-" + Guid.NewGuid());
    private readonly MemoryETagBlob _blob = new();
    private readonly LocalStatusServer _api;

    private sealed class Monitor(BDCOptions value) : IOptionsMonitor<BDCOptions>
    {
        public BDCOptions CurrentValue => value;
        public BDCOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<BDCOptions, string?> listener) => null;
    }

    public NoMailForNoEInvoiceTests()
    {
        Directory.CreateDirectory(_root);
        _blob.Put(Start);
        _api = new LocalStatusServer(new Monitor(new BDCOptions()), new TableStateStore(new MemoryTableRows(), NullLogger.Instance),
            NullLogger<LocalStatusServer>.Instance, null, "9.9.9", Path.Combine(_root, "unused.json"), _root,
            new BlobSettingsDocument(_blob), new BlobLicenseStore(new MemoryETagBlob()),
            new InstanceTenant(() => throw new InvalidOperationException("no identity in tests")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ── what the mail step decides ────────────────────────────────────────────

    // No test reaches Graph: a Live document without recipient stops right after the option, with its own reason,
    // so the reason tells whether the option decided.
    private static string? Decide(bool option, string eInvoiceType, string environment = "Live", string recipient = "")
    {
        var mail = new MailOptions { Enabled = true, From = "rechnung@balsoft.example" };
        var type = new DocumentTypeOptions { Id = "SalesInvoice", Handler = DocumentHandlerKind.EInvoice };
        var route = new DocumentRoute
        {
            DataAreaId = "1000", NoMailForNoEInvoice = option,
            MailCc = { "cc@contoso.example" }, MailBcc = { "bcc@contoso.example" },
        };
        string json = $$"""{ "documentType": "SalesInvoice", "eInvoiceType": "{{eInvoiceType}}", "environment": "{{environment}}", "recipientEmail": "{{recipient}}" }""";
        using var document = JsonDocument.Parse(json);
        var result = new MailDocumentTarget(mail, new MailSender(mail, "tenant")).Deliver(new DeliveryContext(route, type,
            new TargetOptions { Kind = TargetKinds.Mail }, AxDocument.Parse(json), document.RootElement, "1", "RE-1",
            null!, null, "test", _ => { }, NullLogger.Instance));
        Assert.True(result.Skipped);
        return result.Summary;
    }

    [Theory]
    [InlineData("NoEInvoice")]
    [InlineData(" noeinvoice ")]
    public void WithTheOptionANoEInvoiceDocumentIsMailedToNobody(string eInvoiceType)
    {
        Assert.Equal(ByOption, Decide(true, eInvoiceType, recipient: "kunde@muster.example"));
        // A test system without test recipients would be an error; the option comes first.
        Assert.Equal(ByOption, Decide(true, eInvoiceType, environment: "Test", recipient: "kunde@muster.example"));
        Assert.Equal(ByOption, Decide(true, eInvoiceType));
    }

    [Theory]
    [InlineData(true, "XRechnung")]
    [InlineData(true, "ZUGFeRD")]
    [InlineData(true, "")]
    [InlineData(false, "NoEInvoice")]
    public void EveryOtherDocumentTakesTheMailStepAsBefore(bool option, string eInvoiceType)
        => Assert.Equal(NoRecipient, Decide(option, eInvoiceType));

    [Fact]
    public void ThePdfIsStillDeliveredAndOnlyTheCompanyWithTheOptionSkipsTheMail()
    {
        string folder = Path.Combine(_root, "in");
        Directory.CreateDirectory(folder);
        var ledger = ExportLedger.CreateIfMissing(NullLogger.Instance, Path.Combine(_root, "hive.db"));
        var processor = new DocumentProcessor(NullLogger.Instance, new DocumentTypeRegistry(Path.Combine(_root, "settings.json"), NullLogger.Instance), ledger);
        var options = new BDCOptions { Mail = new MailOptions { Enabled = true, From = "rechnung@balsoft.example" } };
        options.DocumentTypes.Add(new DocumentTypeOptions
        {
            Id = "SalesInvoice", Handler = DocumentHandlerKind.EInvoice, Mail = true,
            Companies =
            {
                new DocumentRoute { DataAreaId = "1000", Input = folder, Output = Path.Combine(_root, "out1"), NoMailForNoEInvoice = true },
                new DocumentRoute { DataAreaId = "2000", Input = folder, Output = Path.Combine(_root, "out2") },
            },
        });
        options.Normalize();
        byte[] pdf = TestPdf.Build(TestPdf.ImagePage(1200, 1200, 144));
        foreach (var (id, company) in new[] { ("11", "1000"), ("22", "2000") })
        {
            File.WriteAllText(Path.Combine(folder, id + "_1.json"),
                $$"""{ "documentType": "SalesInvoice", "dataAreaId": "{{company}}", "documentNumber": "{{id}}", "eInvoiceType": "NoEInvoice", "environment": "Live" }""");
            File.WriteAllBytes(Path.Combine(folder, id + "_1.pdf"), pdf);
        }

        var result = processor.ScanOnce(options, License, null, new MailSender(options.Mail, "tenant"));

        Assert.Equal((2, 0), (result.Processed, result.Errors));
        Assert.Equal(pdf, File.ReadAllBytes(Path.Combine(_root, "out1", "11.pdf")));
        Assert.Equal(pdf, File.ReadAllBytes(Path.Combine(_root, "out2", "22.pdf")));
        Assert.Equal(ByOption, Assert.Single(ledger.Events("11", 100), e => e.Step == EventSteps.Skipped).Message);
        Assert.Equal(NoRecipient, Assert.Single(ledger.Events("22", 100), e => e.Step == EventSteps.Skipped).Message);
        Assert.Single(ledger.Events("11", 100), e => e.Step == EventSteps.Done);
    }

    // ── settings and the local API ────────────────────────────────────────────

    [Fact]
    public void TheSettingsFileWritesTheOptionOnlyWhenItIsOnAndOldFilesReadOff()
    {
        Assert.True(SettingsFile.RouteNode(new DocumentRoute { DataAreaId = "1000", NoMailForNoEInvoice = true })["NoMailForNoEInvoice"]!.GetValue<bool>());
        Assert.False(SettingsFile.RouteNode(new DocumentRoute { DataAreaId = "1000" }).ContainsKey("NoMailForNoEInvoice"));
        Assert.False(JsonSerializer.Deserialize<DocumentRoute>("""{ "DataAreaId": "1000", "MailBcc": [ "a@contoso.example" ] }""")!.NoMailForNoEInvoice);
    }

    private const string Start = """
        { "HiveBDC": {
          "PollSeconds": 30,
          "DocumentTypes": [ { "Id": "SalesInvoice", "DisplayName": "Sales invoice", "Party": "Customer", "Handler": "EInvoice",
            "Enabled": true, "Mail": true, "Companies": [
              { "DataAreaId": "1000", "Input": "/home/in/1000", "Output": "/home/out/1000", "NoMailForNoEInvoice": true },
              { "DataAreaId": "2000", "Input": "/home/in/2000", "Output": "/home/out/2000" } ] } ]
        } }
        """;

    private async Task<JsonObject> Get()
    {
        var call = new ApiCall("GET", "/config", new Dictionary<string, string>(), "");
        await _api.Route(call);
        Assert.Equal(200, call.Status);
        return JsonNode.Parse(Encoding.UTF8.GetString(call.Answer))!.AsObject();
    }

    private async Task Post(JsonObject config)
    {
        var body = (JsonObject)config.DeepClone();
        body["baseVersion"] = body["version"]?.GetValue<string>();
        var call = new ApiCall("POST", "/config", new Dictionary<string, string>(), body.ToJsonString()) { User = "admin@balsoft.example" };
        await _api.Route(call);
        Assert.True(call.Status == 200, Encoding.UTF8.GetString(call.Answer));
    }

    private bool[] Stored() => JsonNode.Parse(_blob.Text!)!["HiveBDC"]!["DocumentTypes"]![0]!["Companies"]!.AsArray()
        .Select(c => c!["NoMailForNoEInvoice"]?.GetValue<bool>() ?? false).ToArray();

    [Fact]
    public async Task EachCompanyKeepsItsOwnChoiceThroughGetAndSave()
    {
        var config = await Get();
        var companies = config["documentTypes"]![0]!["companies"]!.AsArray();
        Assert.Equal(new[] { true, false }, companies.Select(c => c!["noMailForNoEInvoice"]!.GetValue<bool>()));

        companies[0]!["noMailForNoEInvoice"] = false;
        companies[1]!["noMailForNoEInvoice"] = true;
        await Post(config);

        Assert.Equal(new[] { false, true }, Stored());
    }

    [Fact]
    public async Task ADashboardThatDoesNotSendTheOptionKeepsTheStoredOne()
    {
        var config = await Get();
        foreach (var company in config["documentTypes"]![0]!["companies"]!.AsArray()) company!.AsObject().Remove("noMailForNoEInvoice");

        await Post(config);

        Assert.Equal(new[] { true, false }, Stored());
    }
}
