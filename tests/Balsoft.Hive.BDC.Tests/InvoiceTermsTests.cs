using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The BT fields of a draft (design 2026-12-15-show-bt-fields): the list and the export may never disagree.</summary>
public sealed class InvoiceTermsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-terms-" + Guid.NewGuid());

    public InvoiceTermsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static Dictionary<string, string> Seller() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["BT-27"] = "Muster GmbH", ["BT-35"] = "Musterweg 1", ["BT-38"] = "12345", ["BT-37"] = "Musterstadt", ["BT-40"] = "DE",
        ["BT-31"] = "DE123456788", ["BT-30"] = "HRB 1", ["BT-84"] = "DE02120300000000202051", ["BT-86"] = "BYLADEM1001",
    };

    private static OwnInvoice Invoice()
    {
        var invoice = new OwnInvoice
        {
            Id = "NEW-1", Company = "MB", Number = "R-1", Status = OwnInvoice.Issued, Kind = "invoice",
            Buyer = new OwnBuyer { Name = "Example GmbH", Street = "Weg 1", Postcode = "54321", City = "Stadt", Country = "DE", NameLines = 1 },
            Draft = new ReworkDraft
            {
                Date = new DateOnly(2026, 12, 2), DueDate = new DateOnly(2026, 12, 30), Recipient = ["Example GmbH"],
                BuyerReference = "991-1", BuyerEInvoiceAddress = "invoice@example.test",
                Contact = new DraftContact { Name = "Eva Muster", Phone = "+49 1234 5678", Email = "eva@example.test" },
                Positions = [new DraftPosition { Position = 1, Text = "Leistung", Quantity = 1, Unit = "Stk", UnitPrice = 100m, Total = 100m, VatRate = 19m, Included = true }],
            },
        };
        OwnInvoice.Recalculate(invoice.Draft);
        return invoice;
    }

    private static Dictionary<string, InvoiceTerm> Terms(OwnInvoice i, Dictionary<string, string>? seller, bool own = false)
        => InvoiceTerms.Of(i.Draft, i.View(), seller, own ? i : null).ToDictionary(t => t.Term);

    private static bool Exports(OwnInvoice i, Dictionary<string, string>? seller, string format)
        => EInvoiceExport.EInvoice(i.Draft, i.View(), seller, format, produce: false).Ok;

    private static bool Missing(InvoiceTerm t, string level) => t.Level == level && !t.Filled;

    [Fact]
    public void ACompleteInvoiceExportsAndHasNoMandatoryGap()
    {
        var invoice = Invoice();
        Assert.True(Exports(invoice, Seller(), EInvoiceExport.Zugferd));
        Assert.True(Exports(invoice, Seller(), EInvoiceExport.XRechnung));
        Assert.DoesNotContain(Terms(invoice, Seller()).Values, t => t.Level != InvoiceTerms.Optional && !t.Filled);
    }

    public static TheoryData<string> Clearable => new("BT-2", "BT-10", "BT-27", "BT-31", "BT-35", "BT-37", "BT-38", "BT-40", "BT-42",
        "BT-43", "BT-44", "BT-48", "BT-49", "BT-52", "BT-53", "BT-84", "BT-153");

    /// <summary>Each term emptied in turn: refused by both formats is "always", by XRechnung alone "xrechnung".</summary>
    [Theory]
    [MemberData(nameof(Clearable))]
    public void WhatTheExportRefusesIsMandatoryInTheList(string term)
    {
        var invoice = Invoice();
        var seller = Seller();
        var d = invoice.Draft;
        switch (term)
        {
            case "BT-2": d.Date = null; break;
            case "BT-10": d.BuyerReference = ""; break;
            case "BT-42": d.Contact!.Phone = ""; break;
            case "BT-43": d.Contact!.Email = ""; break;
            case "BT-44": invoice.Buyer.Name = ""; d.Recipient = []; break;
            case "BT-48": d.Positions[0].VatRate = 0m; d.VatCategory = "AE"; d.BuyerVatId = ""; OwnInvoice.Recalculate(d); break;
            case "BT-49": d.BuyerEInvoiceAddress = ""; break;
            case "BT-52": invoice.Buyer.City = ""; break;
            case "BT-53": invoice.Buyer.Postcode = ""; break;
            case "BT-153": d.Positions.Clear(); OwnInvoice.Recalculate(d); break;
            default: seller.Remove(term); break;
        }
        bool zugferd = Exports(invoice, seller, EInvoiceExport.Zugferd), xrechnung = Exports(invoice, seller, EInvoiceExport.XRechnung);
        var listed = Terms(invoice, seller)[term];
        Assert.False(xrechnung);
        Assert.True(Missing(listed, zugferd ? InvoiceTerms.XRechnung : InvoiceTerms.Always), $"{listed} but ZUGFeRD exports: {zugferd}");
        Assert.NotEmpty(listed.Rule);
    }

    /// <summary>Once XRechnung is the chosen format, what it needs is mandatory and no longer "only for XRechnung".</summary>
    [Theory]
    [InlineData("", InvoiceTerms.XRechnung)]
    [InlineData(EInvoiceExport.Zugferd, InvoiceTerms.XRechnung)]
    [InlineData(EInvoiceExport.XRechnung, InvoiceTerms.Always)]
    public void ChoosingXRechnungMakesItsTermsMandatory(string format, string level)
    {
        var invoice = Invoice();
        invoice.Draft.EInvoiceFormat = format;
        invoice.Draft.BuyerReference = invoice.Draft.BuyerEInvoiceAddress = "";
        foreach (bool own in new[] { true, false })
        {
            var terms = InvoiceTerms.Shown(invoice.Draft, invoice.View(), Seller(), own ? invoice : null).ToDictionary(t => t.Term);
            foreach (string term in new[] { "BT-10", "BT-49" })
            {
                Assert.True(Missing(terms[term], level), $"{terms[term]}");
                Assert.NotEmpty(terms[term].Rule);
            }
            Assert.All(["BT-41", "BT-42", "BT-43"], term => Assert.Equal((level, true), (terms[term].Level, terms[term].Filled)));
            Assert.Equal(InvoiceTerms.Optional, terms["BT-11"].Level);
            Assert.Equal(format != EInvoiceExport.XRechnung, terms.Values.Any(t => t.Level == InvoiceTerms.XRechnung));
        }
    }

    [Fact]
    public void EveryTagTheExportWritesIsInTheList()
    {
        var invoice = Invoice();
        invoice.Kind = "correction";
        invoice.CorrectedNumber = "R-0";
        invoice.CorrectedDate = new DateOnly(2026, 11, 1);
        invoice.ProjectNo = "P-1";
        var d = invoice.Draft;
        d.PaymentTerms = "Sofort";
        d.PeriodStart = new DateOnly(2026, 11, 1);
        d.PeriodEnd = new DateOnly(2026, 11, 30);
        d.AcceptanceDate = new DateOnly(2026, 11, 28);
        d.ContractNo = "V-1";
        d.TenderNo = "T-1";
        d.CustomerContact = new DraftContact { Name = "Petra Kunde", Phone = "+49 222 1", Email = "petra@example.test" };
        d.YourOrder = "O-1";
        d.Subject = ["Betreff"];
        d.BuyerVatId = "DE123456788";
        d.VatCategory = "AE";
        d.Positions[0].VatRate = 0m;
        d.Positions[0].Description = "Langtext";
        d.Deductions = [new DeductionBlock { InvoiceNo = "A-1", Net = 10m, Included = true }];
        var seller = Seller();
        seller["BT-32"] = "12/345/67890";
        seller["BT-33"] = "Amtsgericht Musterstadt HRB 1";

        var content = EInvoiceExport.Content(d, invoice.View(), seller, EInvoiceExport.XRechnung);
        var terms = InvoiceTerms.Of(d, invoice.View(), seller).ToDictionary(t => t.Term);
        foreach (var tag in content.Fields.Keys.Concat(content.Lines.SelectMany(l => l.Keys)).Where(t => !InvoiceTerms.Internal.Contains(t)))
            Assert.True(terms.TryGetValue(tag, out var t) && t.Filled, tag);
        Assert.Equal(("2026-11-01", "2026-11-30"), (terms["BT-73"].Value, terms["BT-74"].Value));
        Assert.Equal(("V-1", "T-1", "Petra Kunde"), (terms["BT-12"].Value, terms["BT-17"].Value, terms["BT-56"].Value));
        Assert.Equal("2026-11-28", terms["BT-72"].Value);
        Assert.Equal(("10", "90"), (terms["BT-113"].Value.Replace(".00", ""), terms["BT-115"].Value.Replace(".00", "")));
    }

    [Fact]
    public void TheAttachedFilesAreInTheList()
    {
        var invoice = Invoice();
        var none = Terms(invoice, Seller());
        Assert.All(new[] { "BT-122", "BT-123", "BT-125" }, t => Assert.False(none[t].Filled));
        invoice.Draft.Attachments = [new DraftAttachment { Id = "1", Name = "Plan 1.pdf", Description = "Halle" }, new DraftAttachment { Id = "2", Name = "b.csv" }];
        var terms = Terms(invoice, Seller());
        Assert.Equal(("Plan 1, b", "Halle", "Plan 1.pdf, b.csv"), (terms["BT-122"].Value, terms["BT-123"].Value, terms["BT-125"].Value));
    }

    [Fact]
    public void WithoutADeliveryDateTheListAndTheXmlHaveTheInvoiceDate()
    {
        var invoice = Invoice();
        var xml = Encoding.UTF8.GetString(EInvoiceExport.EInvoice(invoice.Draft, invoice.View(), Seller(), EInvoiceExport.XRechnung).File!);
        Assert.Matches(@"(?s)<ram:ActualDeliverySupplyChainEvent>.*>20261202<.*</ram:ActualDeliverySupplyChainEvent>", xml);
        Assert.Equal("2026-12-02", Terms(invoice, Seller())["BT-72"].Value);
    }

    [Fact]
    public void ThePaymentNeedsADueDateOrTerms()
    {
        var invoice = Invoice();
        invoice.Draft.DueDate = null;
        Assert.True(Missing(Terms(invoice, Seller())["BT-9"], InvoiceTerms.Always));
        invoice.Draft.PaymentTerms = "Sofort rein netto";
        var terms = Terms(invoice, Seller());
        Assert.Equal((InvoiceTerms.Optional, InvoiceTerms.Always), (terms["BT-9"].Level, terms["BT-20"].Level));
    }

    [Fact]
    public void AnOwnDraftNeedsTheFullAddressAndGetsItsNumberAtIssue()
    {
        var invoice = Invoice();
        invoice.Status = "draft";
        invoice.Number = "";
        invoice.Buyer.Street = "";
        var terms = Terms(invoice, Seller(), own: true);
        Assert.True(terms["BT-1"].AtIssue);
        Assert.True(Missing(terms["BT-50"], InvoiceTerms.Always));
        Assert.Equal(InvoiceTerms.Optional, Terms(invoice, Seller())["BT-50"].Level);
        invoice.AssignedNumber = "R-0009";
        Assert.Equal(("R-0009", false), (Terms(invoice, Seller(), own: true)["BT-1"].Value, Terms(invoice, Seller(), own: true)["BT-1"].AtIssue));
    }

    [Fact]
    public void AnImportedZeroRateNeedsItsReasonATypedOneIsExempt()
    {
        var invoice = Invoice();
        invoice.Draft.Positions[0].VatRate = 0m;
        Assert.Equal("E", Terms(invoice, Seller(), own: true)["BT-151"].Value);
        invoice.Import = new ImportOrigin();
        Assert.True(Missing(Terms(invoice, Seller(), own: true)["BT-151"], InvoiceTerms.Always));
    }

    [Fact]
    public void WithoutSellerDataTheSellerIsMissingNotTheExportsErrorText()
        => Assert.True(Missing(Terms(Invoice(), null)["BT-27"], InvoiceTerms.Always));

    /// <summary>The PDF prints the contact of the draft; the e-invoice names the same one.</summary>
    [Fact]
    public void AnEditedContactReachesTheEInvoice()
    {
        var invoice = Invoice();
        var printed = invoice.View();
        invoice.Draft.Contact = new DraftContact { Name = "Neu Name", Phone = "+49 99 1234", Email = "neu@example.test" };
        var xml = Encoding.UTF8.GetString(EInvoiceExport.EInvoice(invoice.Draft, printed, Seller(), EInvoiceExport.XRechnung).File!);
        foreach (var part in new[] { "Neu Name", "+49 99 1234", "neu@example.test" }) Assert.Contains(part, xml);
        Assert.DoesNotContain("Eva Muster", xml);
    }

    [Fact]
    public async Task TheRouteReadsTheDraftInTheRequestAndSavesNothing()
    {
        string db = Path.Combine(_dir, "drafts.db");
        var companies = new CompanyStore(Path.Combine(_dir, "editor.settings.json"));
        companies.Save([new P2PlusCompany { Code = "MB", Name = "MB GmbH", Match = [], Connectors = [], NumberPattern = "R-{nnnn}", Seller = Seller() }]);
        var api = new EditorApi(new NoSource(), new DraftStore(db), () => true, new P2PlusOptions(), companies, TimeProvider.System, new OwnInvoiceStore(db, TimeProvider.System));
        async Task<(int Status, JsonNode Body)> Call(string method, string path, string id, string body, params string[] roles)
        {
            var call = new ApiCall(method, path, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["id"] = id }, body)
                { RawBody = Encoding.UTF8.GetBytes(body), User = "clerk", Roles = roles };
            Assert.True(await api.TryRoute(call, CancellationToken.None));
            return (call.Status, JsonNode.Parse(Encoding.UTF8.GetString(call.Answer))!);
        }

        var created = (await Call("POST", "/invoices/own", "", JsonSerializer.Serialize(new { company = "MB", kind = "invoice" }), EditorRoles.Write)).Body["invoice"]!;
        string id = created["id"]!.GetValue<string>();
        created["buyer"]!["name"] = "Typed, not saved";
        var answer = await Call("POST", "/invoices/own/terms", id, created.ToJsonString(), EditorRoles.Read);
        Assert.Equal(200, answer.Status);
        var buyer = answer.Body["terms"]!.AsArray().Single(t => t!["term"]!.GetValue<string>() == "BT-44")!;
        Assert.Equal(("Typed, not saved", true), (buyer["value"]!.GetValue<string>(), buyer["filled"]!.GetValue<bool>()));
        Assert.Equal("", (await Call("GET", "/invoices/own", id, "", EditorRoles.Read)).Body["invoice"]!["buyer"]!["name"]!.GetValue<string>());
        Assert.Equal(404, (await Call("POST", "/invoices/own/terms", "NEW-none", created.ToJsonString(), EditorRoles.Read)).Status);
        Assert.Equal(403, (await Call("POST", "/invoices/own/terms", id, created.ToJsonString())).Status);
    }

    /// <summary>The template's fictitious seller must never fill a gap of a real invoice.</summary>
    [Fact]
    public void SampleDataNeverReachesAnEInvoice()
    {
        var invoice = Invoice();
        invoice.Draft.Contact = new DraftContact();
        var seller = Seller();
        seller.Remove("BT-86");
        var content = EInvoiceExport.Content(invoice.Draft, invoice.View(), seller, EInvoiceExport.Zugferd);
        using var docx = new MemoryStream(EInvoiceExport.Docx(content));
        var read = Documents.Word.WordInvoiceReader.Read(docx);
        foreach (var tag in new[] { "BT-32", "BT-41", "BT-42", "BT-43", "BT-86" })
            Assert.DoesNotContain(read.Fields, f => f.Tag == tag && f.Value.Length > 0);
        Assert.True(Exports(invoice, seller, EInvoiceExport.Zugferd));
        Assert.False(Exports(invoice, seller, EInvoiceExport.XRechnung));
    }

    [Fact]
    public void WhatTheMapperFillsInIsShownAsWritten()
    {
        var invoice = Invoice();
        invoice.Draft.Contact!.Name = "";
        invoice.Buyer.Country = "";
        var xml = Encoding.UTF8.GetString(EInvoiceExport.EInvoice(invoice.Draft, invoice.View(), Seller(), EInvoiceExport.XRechnung).File!);
        Assert.Contains("<ram:PersonName>Muster GmbH</ram:PersonName>", xml);
        var terms = Terms(invoice, Seller());
        Assert.Equal(("Muster GmbH", "DE"), (terms["BT-41"].Value, terms["BT-55"].Value));
        Assert.True(Missing(Terms(invoice, Seller(), own: true)["BT-55"], InvoiceTerms.Always));
    }

    private sealed class NoSource : IP2PlusSource
    {
        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct) => Task.FromResult<IReadOnlyList<InvoiceSummary>>([]);
        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => Task.FromResult<P2PlusInvoiceRecord?>(null);
        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }
}