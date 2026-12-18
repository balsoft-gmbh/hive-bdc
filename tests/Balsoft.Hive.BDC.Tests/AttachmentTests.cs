using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Balsoft.Hive.EInvoice.Pdf;
using Microsoft.Data.Sqlite;
using Xunit;
using static Balsoft.Hive.BDC.Tests.P2PlusOwnInvoiceTests;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// Files attached to an invoice and sent in its e-invoices as BG-24 (design 2026-12-16 p2plus-print-total-attachments).
/// The numbers in the comments are the design's failure cases. Data is fictitious.
/// </summary>
public sealed class AttachmentTests : IDisposable
{
    private const string No = "M-2026-AR-00042";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-files-" + Guid.NewGuid());
    private readonly MovingClock _clock = new();

    public AttachmentTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private string Db => Path.Combine(_dir, "drafts.db");

    /// <summary>P2Plus with one invoice, found by its number only.</summary>
    private sealed class OneInvoice : IP2PlusSource
    {
        private readonly FakeSource _fake = new();

        public Task<IReadOnlyList<InvoiceSummary>> SearchAsync(string text, int top, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<InvoiceSummary>>(No.Contains(text, StringComparison.OrdinalIgnoreCase)
                ? [new InvoiceSummary(No, "11MB0042", "invoice", new DateOnly(2026, 1, 1), "Other", "", 1m)] : []);

        public Task<P2PlusInvoiceRecord?> LoadAsync(string invoiceNo, CancellationToken ct) => _fake.LoadAsync(invoiceNo, ct);
        public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private EditorApi Api(Dictionary<string, List<string>>? roles = null)
    {
        var store = new CompanyStore(Path.Combine(_dir, "editor.settings.json"));
        var company = Company();
        company.Match = ["*"];
        store.Save([company]);
        return new EditorApi(new OneInvoice(), new DraftStore(Db), () => true,
            new P2PlusOptions { Roles = roles ?? new(StringComparer.OrdinalIgnoreCase) }, store, _clock, new OwnInvoiceStore(Db, _clock));
    }

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nfile");
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2];
    private static readonly byte[] Zip = [0x50, 0x4B, 3, 4, 9, 9];
    private static readonly byte[] Csv = Encoding.UTF8.GetBytes("a;b\n1;2\n");

    private static string Of(string no = No) => "no=" + no;

    private static async Task<ApiCall> Upload(EditorApi api, string owner, string name, byte[] content, string with = "", string user = "clerk",
        IReadOnlyCollection<string>? roles = null)
    {
        var query = $"{owner}&name={Uri.EscapeDataString(name)}&with={with}".Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.OrdinalIgnoreCase);
        var call = new ApiCall("POST", "/invoices/attachments", query, "") { RawBody = content, User = user, Roles = roles };
        Assert.True(await api.TryRoute(call, CancellationToken.None));
        return call;
    }

    private static async Task<JsonObject> Uploaded(EditorApi api, string owner, string name, byte[] content, string with = "")
    {
        var call = await Upload(api, owner, name, content, with);
        Assert.True(call.Status == 200, Encoding.UTF8.GetString(call.Answer));
        return Json(call).AsObject();
    }

    private static string FileId(JsonNode file) => file["id"]!.GetValue<string>();

    private static string Code(ApiCall call) => Json(call)["code"]?.GetValue<string>() ?? Json(call)["messages"]![0]!["code"]!.GetValue<string>();

    private static Task<ApiCall> Download(EditorApi api, string owner, string id, string user = "clerk")
        => Call(api, "GET", "/invoices/attachments", $"{owner}&file={id}", user: user);

    /// <summary>The P2Plus draft with everything an e-invoice needs and the given files.</summary>
    private static async Task<JsonObject> Draft(EditorApi api, params JsonObject[] files)
    {
        var draft = Json(await Call(api, "GET", "/p2plus/invoice", Of()))["draft"]!.DeepClone().AsObject();
        draft["buyerReference"] = "991-1";
        draft["buyerEInvoiceAddress"] = "invoice@example.test";
        draft["dueDate"] = "2026-05-15";
        draft["contact"] = new JsonObject { ["name"] = "Eva Muster", ["phone"] = "+49 1234 5678", ["email"] = "eva@example.test" };
        draft["attachments"] = new JsonArray(files.Select(f => (JsonNode)f.DeepClone()).ToArray());
        return draft;
    }

    private static Task<ApiCall> Save(EditorApi api, JsonObject draft) => Call(api, "PUT", "/p2plus/draft", Of(), draft.ToJsonString());

    private static async Task<JsonObject> Saved(EditorApi api, JsonObject draft)
    {
        var call = await Save(api, draft);
        Assert.True(call.Status == 200, Encoding.UTF8.GetString(call.Answer));
        return Json(call).AsObject();
    }

    private int Stored()
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM attachments";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static List<XElement> Documents(byte[] xml)
        => XDocument.Parse(Encoding.UTF8.GetString(xml)).Descendants().Where(e => e.Name.LocalName == "AdditionalReferencedDocument"
            && e.Elements().Any(x => x.Name.LocalName == "AttachmentBinaryObject")).ToList();

    private static string Child(XElement e, string name) => e.Elements().First(x => x.Name.LocalName == name).Value;

    [Fact]
    public async Task EveryAllowedTypeIsInTheXRechnungAndInTheZugferd()
    {
        var api = Api();
        (string Name, byte[] Content, string Mime)[] kinds =
        [
            ("Aufmaß 1.pdf", Pdf, "application/pdf"), ("b.PNG", Png, "image/png"), ("c.jpg", Jpeg, "image/jpeg"), ("d.jpeg", Jpeg, "image/jpeg"),
            ("e.csv", Csv, "text/csv"), ("f.xlsx", Zip, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
            ("g.ods", Zip, "application/vnd.oasis.opendocument.spreadsheet"),
        ];
        var files = new List<JsonObject>();
        foreach (var k in kinds) files.Add(await Uploaded(api, Of(), k.Name, k.Content));
        files[0]["description"] = "Aufmaß Halle 1";
        await Saved(api, await Draft(api, [.. files]));

        foreach (string format in new[] { "xrechnung", "zugferd" })
        {
            var call = await Call(api, "GET", "/p2plus/einvoice", Of() + "&format=" + format);
            Assert.True(call.Status == 200, Encoding.UTF8.GetString(call.Answer));
            var documents = Documents(format == "zugferd" ? HybridPdf.ExtractXml(call.Answer)! : call.Answer);
            Assert.Equal(kinds.Length, documents.Count);
            foreach (var (kind, document) in kinds.Zip(documents))
            {
                var binary = document.Elements().First(x => x.Name.LocalName == "AttachmentBinaryObject");
                Assert.Equal((kind.Name, kind.Mime), (binary.Attribute("filename")!.Value, binary.Attribute("mimeCode")!.Value));
                Assert.Equal(kind.Content, Convert.FromBase64String(binary.Value));
                Assert.Equal(Path.GetFileNameWithoutExtension(kind.Name), Child(document, "IssuerAssignedID"));
            }
            Assert.Equal("Aufmaß Halle 1", Child(documents[0], "Name"));
        }
        var check = Json(await Call(api, "GET", "/p2plus/check", Of()));
        Assert.True(check["xrechnung"]!["ok"]!.GetValue<bool>());
        Assert.True(check["zugferd"]!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ADraftSavedBeforeThereWereFilesOpensAndExports() // 1
    {
        var api = Api();
        var draft = await Draft(api);
        draft.Remove("attachments");
        draft.Remove("eInvoiceFormat");
        await Saved(api, draft);
        var opened = Json(await Call(api, "GET", "/p2plus/invoice", Of()))["draft"]!;
        Assert.Empty(opened["attachments"]!.AsArray());
        Assert.Equal("", opened["eInvoiceFormat"]!.GetValue<string>());
        Assert.Equal(200, (await Call(api, "GET", "/p2plus/einvoice", Of() + "&format=xrechnung")).Status);
    }

    public static TheoryData<string, byte[], string> Refused => new()
    {
        { "plan.docx", Zip, "attachmentType" },
        { "plan", Pdf, "attachmentType" },
        { ".pdf", Pdf, "attachmentType" },
        { "plan.pdf", Png, "attachmentContent" },
        { "plan.png", Jpeg, "attachmentContent" },
        { "plan.jpg", Png, "attachmentContent" },
        { "plan.xlsx", Csv, "attachmentContent" },
        { "plan.csv", [65, 0, 66], "attachmentContent" },
        { "plan.pdf", [], "attachmentEmpty" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task AFileTheEInvoiceCannotCarryIsRefusedAndNotStored(string name, byte[] content, string code) // 5
    {
        var api = Api();
        var call = await Upload(api, Of(), name, content);
        Assert.Equal((400, code), (call.Status, Code(call)));
        Assert.Equal(0, Stored());
    }

    [Fact]
    public async Task TheFilesOfAnInvoiceStayWithinTheLimitTogether() // 5
    {
        var api = Api();
        byte[] Big(int size)
        {
            var bytes = new byte[size];
            Pdf.CopyTo(bytes, 0);
            return bytes;
        }
        var over = await Upload(api, Of(), "a.pdf", Big(AttachmentStore.MaxBytes + 1));
        Assert.Equal((413, "attachmentsTooLarge"), (over.Status, Code(over)));
        var first = await Uploaded(api, Of(), "a.pdf", Big(AttachmentStore.MaxBytes - 100));
        var second = await Upload(api, Of(), "b.pdf", Big(101), with: FileId(first));
        Assert.Equal((413, "attachmentsTooLarge"), (second.Status, Code(second)));
        Assert.Equal(1, Stored());
        await Uploaded(api, Of(), "b.pdf", Big(100), with: FileId(first));

        var third = await Uploaded(api, Of(), "c.pdf", Big(101));
        var save = await Save(api, await Draft(api, first, third));
        Assert.Equal((400, "attachmentsTooLarge"), (save.Status, Code(save)));
    }

    [Fact]
    public async Task ASecondFileWithTheSameNameGetsANumber() // 6
    {
        var api = Api();
        var first = await Uploaded(api, Of(), "Plan.pdf", Pdf);
        var second = await Uploaded(api, Of(), "plan.PDF", Pdf, with: FileId(first));
        var third = await Uploaded(api, Of(), "plan.pdf", Pdf, with: FileId(first) + "," + FileId(second));
        Assert.Equal(["Plan.pdf", "plan (2).PDF", "plan (3).pdf"], new[] { first, second, third }.Select(f => f["name"]!.GetValue<string>()));
        await Saved(api, await Draft(api, first, second, third));
        Assert.Equal(200, (await Call(api, "GET", "/p2plus/einvoice", Of() + "&format=xrechnung")).Status);

        var same = await Uploaded(api, Of(), "PLAN.pdf", Pdf);
        var save = await Save(api, await Draft(api, first, same));
        Assert.Equal((400, "attachmentTwice"), (save.Status, Code(save)));
    }

    [Fact]
    public async Task NameTypeAndSizeComeFromTheStoreNotFromTheRequest()
    {
        var api = Api();
        var file = await Uploaded(api, Of(), @"C:\Temp\Ein/Plan*.pdf", Pdf);
        Assert.Equal("Plan_.pdf", file["name"]!.GetValue<string>());
        file["name"] = "other.exe";
        file["size"] = 1;
        file["type"] = "text/html";
        var saved = (await Saved(api, await Draft(api, file)))["attachments"]![0]!;
        Assert.Equal(("Plan_.pdf", Pdf.Length, "application/pdf"),
            (saved["name"]!.GetValue<string>(), saved["size"]!.GetValue<int>(), saved["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AFileOfAnotherInvoiceOrAMissingOneStopsTheSaveWithItsName() // 7
    {
        var api = Api();
        var foreign = await Uploaded(api, Of("M-2026-AR-00043"), "other.pdf", Pdf);
        var save = await Save(api, await Draft(api, foreign));
        Assert.Equal((400, "attachmentGone"), (save.Status, Code(save)));
        Assert.Contains("other.pdf", Encoding.UTF8.GetString(save.Answer));
        Assert.Equal(404, (await Download(api, Of(), FileId(foreign))).Status);

        var own = await Ready(api);
        var gone = await Uploaded(api, "id=" + Id(own), "gone.pdf", Pdf);
        Empty();
        own["draft"]!["attachments"] = new JsonArray(gone.DeepClone());
        var issue = await Call(api, "POST", "/invoices/own/issue", "id=" + Id(own), own.ToJsonString());
        Assert.Equal((400, "attachmentGone"), (issue.Status, Code(issue)));
        Assert.Equal("draft", Json(await Call(api, "GET", "/invoices/own", "id=" + Id(own)))["invoice"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task NoEInvoiceLeavesWithoutItsFile() // 7
    {
        var api = Api();
        await Saved(api, await Draft(api, await Uploaded(api, Of(), "a.pdf", Pdf)));
        Empty();
        foreach (string format in new[] { "xrechnung", "zugferd" })
        {
            var call = await Call(api, "GET", "/p2plus/einvoice", Of() + "&format=" + format);
            Assert.Equal(422, call.Status);
            Assert.Contains("a.pdf", Encoding.UTF8.GetString(call.Answer));
        }
        Assert.False(Json(await Call(api, "GET", "/p2plus/check", Of()))["xrechnung"]!["ok"]!.GetValue<bool>());
        Assert.Equal(200, (await Call(api, "GET", "/p2plus/pdf", Of())).Status);
    }

    private void Empty()
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM attachments";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task AFileNoSavedDraftNamesGoesAfterADay() // 8
    {
        var api = Api();
        var kept = await Uploaded(api, Of(), "kept.pdf", Pdf);
        var removed = await Uploaded(api, Of(), "removed.pdf", Pdf, with: FileId(kept));
        var unsaved = await Uploaded(api, Of(), "unsaved.pdf", Pdf);
        var draft = await Saved(api, await Draft(api, kept, removed));

        _clock.Now += TimeSpan.FromHours(25);
        await Uploaded(api, Of("M-2026-AR-00043"), "any.pdf", Pdf);
        Assert.Equal(404, (await Download(api, Of(), FileId(unsaved))).Status);
        Assert.Equal(200, (await Download(api, Of(), FileId(kept))).Status);

        draft["attachments"] = new JsonArray(draft["attachments"]![0]!.DeepClone());
        await Saved(api, draft);
        await Uploaded(api, Of("M-2026-AR-00043"), "any.pdf", Pdf);
        Assert.Equal(200, (await Download(api, Of(), FileId(removed))).Status);   // another window may still show it
        _clock.Now += TimeSpan.FromHours(25);
        await Uploaded(api, Of("M-2026-AR-00043"), "any.pdf", Pdf);
        Assert.Equal(404, (await Download(api, Of(), FileId(removed))).Status);
        Assert.Equal(200, (await Download(api, Of(), FileId(kept))).Status);
    }

    [Fact]
    public async Task ARefusedSecondWindowLosesNoFileOfTheFirst() // 8
    {
        var api = Api();
        var mine = await Uploaded(api, Of(), "mine.pdf", Pdf);
        var theirs = await Uploaded(api, Of(), "theirs.pdf", Pdf);
        var first = await Draft(api, mine);
        var second = await Draft(api, theirs);
        await Saved(api, first);
        Assert.Equal(409, (await Save(api, second)).Status);
        _clock.Now += TimeSpan.FromHours(25);
        await Uploaded(api, Of("M-2026-AR-00043"), "any.pdf", Pdf);
        var file = await Download(api, Of(), FileId(mine));
        Assert.Equal((200, "application/pdf", "mine.pdf", false), (file.Status, file.ContentType, file.FileName, file.Inline));
        Assert.Equal(Pdf, file.Answer);
    }

    [Fact]
    public async Task ADeletedDraftTakesItsFilesAlong() // 9
    {
        var api = Api();
        var file = await Uploaded(api, Of(), "a.pdf", Pdf);
        await Saved(api, await Draft(api, file));
        Assert.Equal(200, (await Call(api, "DELETE", "/p2plus/draft", Of())).Status);
        Assert.Equal(404, (await Download(api, Of(), FileId(file))).Status);

        var own = await Ready(api);
        var ownFile = await Uploaded(api, "id=" + Id(own), "b.pdf", Pdf);
        Assert.Equal(200, (await Call(api, "DELETE", "/invoices/own", "id=" + Id(own))).Status);
        Assert.Equal(404, (await Download(api, "id=" + Id(own), FileId(ownFile))).Status);
        Assert.Equal(0, Stored());
    }

    [Fact]
    public async Task AnXRechnungAddedAfterTheIssueCarriesTheSameFiles()
    {
        var api = Api();
        var own = await Ready(api);
        string owner = "id=" + Id(own);
        own["draft"]!["attachments"] = new JsonArray(await Uploaded(api, owner, "a.pdf", Pdf));
        own["draft"]!["dueDate"] = "2026-12-30";
        var issued = await Call(api, "POST", "/invoices/own/issue", owner, own.ToJsonString());
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        var fields = new Dictionary<string, string> { ["BT-10"] = "991-1", ["BT-49"] = "invoice@example.test" };
        var added = await Call(api, "POST", "/invoices/own/xrechnung", owner, new { version = Json(issued)["invoice"]!["version"]!.GetValue<long>(), fields });
        Assert.True(added.Status == 200, Encoding.UTF8.GetString(added.Answer));
        string Files(byte[] xml) => string.Join("|", Documents(xml).Select(d => d.ToString()));
        var zugferd = await Call(api, "GET", "/invoices/own/file", owner + "&v=1&format=zugferd");
        var xrechnung = await Call(api, "GET", "/invoices/own/file", owner + "&v=1&format=xrechnung");
        Assert.Single(Documents(xrechnung.Answer));
        Assert.Equal(Files(HybridPdf.ExtractXml(zugferd.Answer)!), Files(xrechnung.Answer));
    }

    [Fact]
    public async Task AnIssuedInvoiceKeepsItsFilesAlsoWhenAChangeDropsThem() // 9
    {
        var api = Api(new(StringComparer.OrdinalIgnoreCase) { [EditorRoles.EditIssued] = ["boss"] });
        var own = await Ready(api);
        string owner = "id=" + Id(own);
        var file = await Uploaded(api, owner, "a.pdf", Pdf);
        own["draft"]!["attachments"] = new JsonArray(file.DeepClone());
        own["draft"]!["buyerReference"] = "991-1";
        own["draft"]!["buyerEInvoiceAddress"] = "invoice@example.test";
        own["draft"]!["dueDate"] = "2026-12-30";
        var issued = await Call(api, "POST", "/invoices/own/issue", owner, own.ToJsonString());
        Assert.True(issued.Status == 200, Encoding.UTF8.GetString(issued.Answer));
        Assert.Single(Documents((await Call(api, "GET", "/invoices/own/file", owner + "&v=1&format=xrechnung")).Answer));

        Assert.Equal(403, (await Upload(api, owner, "b.pdf", Pdf)).Status);
        Assert.Equal(200, (await Upload(api, owner, "b.pdf", Pdf, user: "boss")).Status);
        Assert.Equal(405, (await Call(api, "DELETE", "/invoices/own", owner)).Status);

        var invoice = Json(issued)["invoice"]!.DeepClone();
        invoice["draft"]!["attachments"] = new JsonArray();
        var change = await Call(api, "PUT", "/invoices/own/issued", owner, new JsonObject { ["invoice"] = invoice, ["reason"] = "wrong file" }.ToJsonString(), "boss");
        Assert.True(change.Status == 200, Encoding.UTF8.GetString(change.Answer));
        Assert.Empty(Documents((await Call(api, "GET", "/invoices/own/file", owner + "&v=2&format=xrechnung")).Answer));
        _clock.Now += TimeSpan.FromHours(25);
        await Uploaded(api, Of(), "any.pdf", Pdf);
        Assert.Equal(200, (await Download(api, owner, FileId(file))).Status);
    }

    [Fact]
    public async Task AReaderDownloadsButDoesNotUpload() // 10
    {
        var api = Api();
        var file = await Uploaded(api, Of(), "a.pdf", Pdf);
        Assert.Equal(403, (await Upload(api, Of(), "b.pdf", Pdf, roles: [EditorRoles.Read])).Status);
        var call = await Call(api, "GET", "/invoices/attachments", Of() + "&file=" + FileId(file), roles: [EditorRoles.Read]);
        Assert.Equal(200, call.Status);
    }

    private static async Task<JsonArray> Listed(EditorApi api, string q = "", string more = "")
    {
        var call = await Call(api, "GET", "/invoices", "q=" + Uri.EscapeDataString(q) + more);
        Assert.True(call.Status == 200, Encoding.UTF8.GetString(call.Answer));
        return Json(call).AsArray();
    }

    private static string[] Names(JsonNode row) => row["attachments"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    [Fact]
    public async Task OnlyPdfAndPicturesAreShownAndEverythingElseIsADownload()
    {
        var api = Api();
        foreach (var (name, content, shown) in new[] { ("a.pdf", Pdf, true), ("b.png", Png, true), ("c.jpg", Jpeg, true), ("d.csv", Csv, false), ("e.xlsx", Zip, false), ("f.ods", Zip, false) })
        {
            string file = Of() + "&file=" + FileId(await Uploaded(api, Of(), name, content));
            var show = await Call(api, "GET", "/invoices/attachments", file + "&show=1");
            Assert.Equal((200, shown), (show.Status, show.Inline));
            Assert.Equal(content, show.Answer);
            Assert.False((await Call(api, "GET", "/invoices/attachments", file)).Inline);
            Assert.Equal(404, (await Call(api, "GET", "/invoices/attachments", "no=M-2026-AR-00043&show=1&file=" + file.Split('=')[^1])).Status);
        }
    }

    [Fact]
    public async Task TheListNamesTheSavedFilesOfBothKindsOfInvoices()
    {
        var api = Api();
        var own = await Ready(api);
        string owner = "id=" + Id(own);
        JsonNode Own(JsonArray rows) => rows.Single(r => r!["id"]!.GetValue<string>() == Id(own))!;
        JsonNode P2Plus(JsonArray rows) => rows.Single(r => r!["invoiceNo"]!.GetValue<string>() == No)!;

        var plan = await Uploaded(api, owner, "Plan.pdf", Pdf);
        var timesheet = await Uploaded(api, Of(), "Timesheet.pdf", Pdf);
        var before = await Listed(api);
        Assert.Empty(Names(Own(before))); // uploaded, not saved
        Assert.Empty(Names(P2Plus(before)));

        own["draft"]!["attachments"] = new JsonArray(plan);
        var saved = await Call(api, "PUT", "/invoices/own", owner, own.ToJsonString());
        Assert.True(saved.Status == 200, Encoding.UTF8.GetString(saved.Answer));
        var draft = await Saved(api, await Draft(api, timesheet));
        var after = await Listed(api);
        Assert.Equal(["Plan.pdf"], Names(Own(after)));
        Assert.Equal(["Timesheet.pdf"], Names(P2Plus(after)));

        draft["attachments"] = new JsonArray();
        await Saved(api, draft);
        Assert.Empty(Names(P2Plus(await Listed(api))));
    }

    [Fact]
    public async Task TheSearchFindsAFileNameAndEveryInvoiceWithAFile()
    {
        var api = Api();
        var own = await Ready(api);
        string owner = "id=" + Id(own);
        Assert.Empty(await Listed(api, "Anlage"));

        own["draft"]!["attachments"] = new JsonArray(await Uploaded(api, owner, "Plan.pdf", Pdf));
        await Call(api, "PUT", "/invoices/own", owner, own.ToJsonString());
        await Saved(api, await Draft(api, await Uploaded(api, Of(), "Timesheet.pdf", Pdf)));
        foreach (string word in new[] { "Anlage", "anlagen", "Anhang", "Attachment", "att" }) Assert.Equal(2, (await Listed(api, word)).Count);
        Assert.Equal(Id(own), Assert.Single(await Listed(api, "plan.p"))!["id"]!.GetValue<string>());
        Assert.Equal(No, Assert.Single(await Listed(api, "timesheet"))!["invoiceNo"]!.GetValue<string>());
        Assert.DoesNotContain(await Listed(api, "at"), r => Names(r!).Length > 0 && r!["source"]!.GetValue<string>() == "hive");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"attachments\":null}")]
    public async Task AStoredDraftWithoutReadableFilesDoesNotStopTheList(string body)
    {
        var api = Api();
        await Saved(api, await Draft(api));
        using (var conn = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE p2plus_drafts SET body = $body";
            cmd.Parameters.AddWithValue("$body", body);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        Assert.Contains(await Listed(api), r => r!["invoiceNo"]!.GetValue<string>() == No && Names(r).Length == 0);
    }

    [Fact]
    public async Task AnUploadNamesItsInvoice()
    {
        var api = Api();
        Assert.Equal(400, (await Upload(api, "no=", "a.pdf", Pdf)).Status);
        Assert.Equal(404, (await Upload(api, "id=NEW-none", "a.pdf", Pdf)).Status);
        Assert.Equal(0, Stored());
    }

    [Fact]
    public async Task ACopyTakesTheFormatButNoFiles()
    {
        var api = Api();
        var draft = await Draft(api, await Uploaded(api, Of(), "a.pdf", Pdf));
        draft["eInvoiceFormat"] = "xrechnung";
        await Saved(api, draft);
        var copy = Json(await Call(api, "POST", "/invoices/own", body: new { company = "MB", copyNo = No }))["invoice"]!["draft"]!;
        Assert.Empty(copy["attachments"]!.AsArray());
        Assert.Equal("xrechnung", copy["eInvoiceFormat"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnExcelRowThatReplacesADraftKeepsItsFiles()
    {
        var api = Api();
        var store = new OwnInvoiceStore(Db, _clock);
        OwnInvoice Row() => new() { Company = "MB", AssignedNumber = "B1", Import = new ImportOrigin(), Draft = new ReworkDraft { Positions = [new DraftPosition { Position = 1, Text = "x" }] } };
        var first = Assert.Single(store.Import("MB", "Excel", "a.xlsx", Zip, [Row()], new HashSet<string>(), "clerk").Created);
        var file = await Uploaded(api, "id=" + first.Id, "a.pdf", Pdf);
        var own = Json(await Call(api, "GET", "/invoices/own", "id=" + first.Id))["invoice"]!;
        own["draft"]!["attachments"] = new JsonArray(file.DeepClone());
        Assert.Equal(200, (await Call(api, "PUT", "/invoices/own", "id=" + first.Id, own.ToJsonString())).Status);

        store.Import("MB", "Excel", "a.xlsx", Zip, [Row()], new HashSet<string> { "B1" }, "clerk");
        Assert.Equal(FileId(file), Assert.Single(store.Load(first.Id)!.Draft.Attachments).Id);
    }
}