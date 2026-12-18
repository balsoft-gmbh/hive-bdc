using System.Text.Json;
using Balsoft.Hive.BDC.Hosting;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// The invoice editor's API, behind the host's own access check. Invoices and companies live under /invoices; what reads
/// P2Plus lives under /p2plus and is only used for a company with the P2Plus connector:
///   GET    /invoices?q=&amp;top=&amp;company=   the list: P2Plus invoices (source p2plus) and invoices made here (source hive)
///   GET    /invoices/me              the user and what the roles let them do
///   GET    /invoices/preview?id=     a kept preview (the editor's page view loads it into its PDF frame)
///   GET    /invoices/companies       the issuing companies;  PUT saves the list (settings file)
///   GET    /invoices/layout?company= the company's letterhead: images, fixed texts, placeholders
///   GET    /invoices/layout/image?company=&amp;id=   one image;  PUT replaces it (PNG or JPEG)
///   PUT    /invoices/layout/texts?company=   changes fixed texts
///   GET    /invoices/layout/file?company=   the letterhead .docx;  PUT replaces it
///   POST   /invoices/own             makes a new invoice (empty, a copy, or a correction)
///   POST   /invoices/import?company=&amp;name=&amp;profile=&amp;replace=   an Excel file (the request body): one draft per row
///   GET    /invoices/imports?search=&amp;limit=   what came in from Excel and P2Plus, refused files too, newest first
///   GET    /invoices/own?id=         one, with its issued versions;  PUT saves the draft;  DELETE drops the draft
///   POST   /invoices/own/recalculate totals of the invoice in the request, nothing saved
///   POST   /invoices/own/preview?id=&amp;keep=1   the invoice in the request as PDF, kept like /p2plus/preview
///   POST   /invoices/own/terms?id=   the EN 16931 terms of the invoice in the request, nothing saved
///   POST   /invoices/own/issue?id=   saves and issues: takes the number, keeps the PDF and the e-invoices
///   POST   /invoices/own/xrechnung?id=   the XRechnung of an issued invoice that has none, with the terms it still needs
///   PUT    /invoices/own/issued?id=  changes an issued invoice (role Invoices.EditIssued, with a reason): a new kept version
///   GET    /invoices/own/version?id=&amp;v=   a kept version;  GET /invoices/own/file?id=&amp;v=&amp;format=pdf|zugferd|xrechnung its file
///   POST   /invoices/attachments?no=|id=&amp;name=&amp;with=   a file for an invoice (the request body), beside the files named in with
///   GET    /invoices/attachments?no=|id=&amp;file=&amp;show=   its content; show=1 displays a PDF or picture
///   GET    /p2plus/status            licence and database state ("unused" when no company has the connector)
///   GET    /p2plus/invoice?no=       printed invoice and the saved draft (or the proposed rework)
///   POST   /p2plus/recalculate?no=   totals for an edited draft, nothing saved
///   POST   /p2plus/terms?no=         the EN 16931 terms of the draft in the request, nothing saved
///   PUT    /p2plus/draft?no=         save (409 when another window saved first)
///   DELETE /p2plus/draft?no=         drop the saved draft
///   GET    /p2plus/pdf?no=           the saved rework as PDF (Hive BDC's Word invoice, drawn by its renderer)
///   GET    /p2plus/check?no=         what stops or warns for the PDF, ZUGFeRD and XRechnung
///   GET    /p2plus/einvoice?no=&amp;format=zugferd|xrechnung   the e-invoice file of the saved rework
///   GET    /p2plus/reference?no=&amp;which=   an earlier printed version from the reference folder
///   POST   /p2plus/preview?no=       the draft in the request as PDF, nothing saved; with &amp;keep=1 the PDF is
///                                    kept for a few minutes and the answer names it: { id, warnings }
///   GET    /p2plus/customers?q=&amp;company=   P2Plus customers, for the buyer of an invoice made here
/// Every route needs its role (<see cref="Needed"/>); every route but status answers 403 when the licence lacks
/// feature p2plus. Errors carry a code the console translates. P2Plus itself is only read. Every letterhead change
/// keeps the previous file as a backup.
/// </summary>
public sealed class EditorApi(IP2PlusSource source, DraftStore drafts, Func<bool> licensed, P2PlusOptions? options = null,
    CompanyStore? companies = null, TimeProvider? clock = null, OwnInvoiceStore? own = null)
{
    private readonly P2PlusOptions _options = options ?? new P2PlusOptions();

    /// <summary>The licence has the feature p2plus, which the invoices need.</summary>
    public bool Licensed => licensed();

    /// <summary>The local mode's lists after a change on the Users and roles page, without a restart.</summary>
    public void UseLocalRoles(Dictionary<string, List<string>> roles)
        => _options.Roles = new Dictionary<string, List<string>>(roles.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()), StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly OwnInvoiceStore _own = own ?? new OwnInvoiceStore(drafts.DbPath, clock);
    private readonly AttachmentStore _files = new(drafts.DbPath, clock);
    private readonly ImportHistory _imports = new(drafts.DbPath, clock);

    /// <summary>The one route that takes a body above the host's usual limit.</summary>
    internal const string AttachmentsPath = "/invoices/attachments";

    /// <summary>
    /// Previews kept for the PDF frame, newest last. A frame loads a server URL, not a blob: a blob document inherits the
    /// console's policy (object-src 'none') and Safari then shows an empty page instead of the PDF.
    /// </summary>
    private readonly List<(string Id, DateTimeOffset At, ExportResult Pdf, string Company)> _previews = [];
    private const int KeptPreviews = 20;
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    /// <summary>The companies: the settings file's list when it has one (edited on the Companies page), else the options.</summary>
    private List<P2PlusCompany> Companies()
    {
        var stored = companies?.Load();
        return stored is { Count: > 0 } ? stored : P2PlusCompanies.Effective(_options);
    }

    private string? SettingsFolder => companies?.Folder;

    /// <summary>The companies Users and roles can assign; none without a settings file to keep the assignment in.</summary>
    internal IReadOnlyList<P2PlusCompany> Assignable() => companies is null ? [] : Companies();

    internal IReadOnlyDictionary<string, CompanyAccess> Access() => companies?.Access() ?? new Dictionary<string, CompanyAccess>();

    /// <summary>Sets the companies a person sees, null for every company; false, and nothing saved, when a code is unknown.</summary>
    internal bool Assign(string person, string name, IReadOnlyCollection<string>? codes)
    {
        if (companies is null) return false;
        if (codes is null)
        {
            companies.SetAccess(person, null);
            return true;
        }
        var known = Companies().Select(c => c.Code).Where(c => codes.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        if (codes.Any(c => !known.Contains(c, StringComparer.OrdinalIgnoreCase))) return false;
        companies.SetAccess(person, new CompanyAccess { Name = name, Companies = known });
        return true;
    }

    /// <summary>The companies of the documents the caller sees on the pages of the service.</summary>
    internal CompanyScope DocumentsOf(ApiCall call) => ScopeOf(call).OrName(Companies());

    private CompanyScope ScopeOf(ApiCall call)
        => companies is null || EditorRoles.Administers(call.User, call.Roles, _options.Roles)
            ? CompanyScope.Everything : CompanyScope.For(companies.Access(), call.Person);

    /// <summary>The companies the caller sees. A letterhead or a match is still judged against the full list.</summary>
    private List<P2PlusCompany> Seen(ApiCall call) => Companies().Where(c => call.Scope!.Has(c.Code)).ToList();

    private P2PlusCompany? SeenCompany(ApiCall call, string? code)
        => Seen(call).FirstOrDefault(c => string.Equals(c.Code, (code ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>P2Plus belongs to what the caller sees. An empty list means "the plain P2Plus editor" only for a caller without a limit.</summary>
    private bool SeesP2Plus(ApiCall call) => call.Scope!.All ? P2PlusCompanies.UsesP2Plus(Companies()) : Seen(call).Any(P2PlusCompanies.HasP2Plus);

    /// <summary>The invoice made here, or null when there is none or the caller does not see its company.</summary>
    private OwnInvoice? SeenOwn(ApiCall call, string id) => _own.Load(id.Trim()) is { } invoice && call.Scope!.Has(invoice.Company) ? invoice : null;

    private string CompanyOf(InvoiceView printed)
        => P2PlusCompanies.For(Companies(), printed.NumberPrinted, printed.Plant).Company?.Code ?? P2PlusCompanies.Unassigned;

    /// <summary>The P2Plus invoice; answers 404 itself and returns null when there is none or the caller does not see its company.</summary>
    private async Task<(P2PlusInvoiceRecord Record, InvoiceView Printed)?> SeenP2Plus(ApiCall call, string no, CancellationToken ct)
    {
        if (await source.LoadAsync(no, ct) is { } record)
        {
            var printed = P2PlusInvoiceMapper.Map(record);
            if (call.Scope!.All || call.Scope.Has(CompanyOf(printed))) return (record, printed);
        }
        Fail(call, 404, "p2plusNoInvoice", $"P2Plus has no invoice {no}.", ("number", no));
        return null;
    }

    /// <summary>
    /// The number for a route that does not read P2Plus itself: as sent, or for a limited caller as P2Plus has it, once
    /// the invoice is known to be of their company. Answers itself and returns null otherwise.
    /// </summary>
    private async Task<string?> SeenNumber(ApiCall call, string no, CancellationToken ct)
        => call.Scope!.All ? no : (await SeenP2Plus(call, no, ct))?.Printed.InvoiceNo;

    public async Task<bool> TryRoute(ApiCall call, CancellationToken ct)
    {
        if (!call.Path.StartsWith("/p2plus/", StringComparison.Ordinal) && call.Path != "/invoices"
            && !call.Path.StartsWith("/invoices/", StringComparison.Ordinal)) return false;
        try
        {
            if ((call.Method, call.Path) == ("GET", "/p2plus/status"))
            {
                await Status(call, ct);
                return true;
            }
            if (!licensed())
            {
                Fail(call, 403, "licence", "The licence does not include the invoice editor (feature p2plus).");
                return true;
            }
            if (!Allowed(call, Needed(call))) return true;
            call.Scope = ScopeOf(call);
            switch ((call.Method, call.Path))
            {
                case ("GET", "/invoices"): await Search(call, ct); break;
                case ("GET", "/invoices/me"): Me(call); break;
                case ("GET", "/invoices/preview"): KeptPreview(call); break;
                case ("GET", "/invoices/companies"): ListCompanies(call); break;
                case ("PUT", "/invoices/companies"): SaveCompanies(call); break;
                case ("GET", "/invoices/layout"): LayoutInfo(call); break;
                case ("GET", "/invoices/layout/image"): LayoutImage(call); break;
                case ("PUT", "/invoices/layout/image"): ReplaceLayoutImage(call); break;
                case ("PUT", "/invoices/layout/texts"): SetLayoutTexts(call); break;
                case ("GET", "/invoices/layout/file"): LayoutDownload(call); break;
                case ("PUT", "/invoices/layout/file"): LayoutUpload(call); break;
                case ("POST", "/invoices/own"): await CreateOwn(call, ct); break;
                case ("POST", "/invoices/import"): Import(call); break;
                case ("GET", "/invoices/uploads"): Uploads(call); break;
                case ("GET", "/invoices/upload/file"): UploadedFile(call); break;
                case ("GET", "/invoices/imports"): await Imports(call, ct); break;
                case ("GET", "/invoices/own"): OwnAnswer(call, call.Query("id") ?? ""); break;
                case ("PUT", "/invoices/own"): SaveOwn(call); break;
                case ("DELETE", "/invoices/own"): DeleteOwn(call); break;
                case ("POST", "/invoices/own/recalculate"): RecalculateOwn(call); break;
                case ("POST", "/invoices/own/preview"): PreviewOwn(call); break;
                case ("POST", "/invoices/own/terms"): TermsOwn(call); break;
                case ("POST", "/invoices/own/issue"): await IssueOwn(call, ct); break;
                case ("POST", "/invoices/own/xrechnung"): AddXRechnung(call); break;
                case ("PUT", "/invoices/own/issued"): ChangeIssued(call); break;
                case ("GET", "/invoices/own/version"): OwnVersion(call); break;
                case ("GET", "/invoices/own/file"): OwnFile(call); break;
                case ("POST", AttachmentsPath): await Attach(call, ct); break;
                case ("GET", AttachmentsPath): await Attached(call, ct); break;
                case ("GET", "/p2plus/invoice"): await Invoice(call, ct); break;
                case ("POST", "/p2plus/recalculate"): await Recalculate(call, ct); break;
                case ("POST", "/p2plus/terms"): await Terms(call, ct); break;
                case ("PUT", "/p2plus/draft"): await Save(call, ct); break;
                case ("DELETE", "/p2plus/draft"): await Drop(call, ct); break;
                case ("GET", "/p2plus/pdf"): await Pdf(call, ct); break;
                case ("GET", "/p2plus/check"): await Check(call, ct); break;
                case ("GET", "/p2plus/einvoice"): await Export(call, ct); break;
                case ("GET", "/p2plus/reference"): await Reference(call, ct); break;
                case ("POST", "/p2plus/preview"): await Preview(call, ct); break;
                case ("GET", "/p2plus/customers"): await Customers(call, ct); break;
                default: Respond(call, 404, new { error = "Not found." }); break;
            }
        }
        catch (P2PlusUnavailableException ex)
        {
            Fail(call, 503, "p2plusDown", ex.Message);
        }
        return true;
    }

    private async Task Status(ApiCall call, CancellationToken ct)
    {
        bool isLicensed = licensed();
        string database = "unchecked";
        string? problem = null;
        bool uses = P2PlusCompanies.UsesP2Plus(Companies());
        if (!uses) database = "unused";
        if (isLicensed && uses)
        {
            try
            {
                await source.PingAsync(ct);
                database = "reachable";
            }
            catch (P2PlusUnavailableException ex)
            {
                database = "unreachable";
                problem = ex.Message;
            }
        }
        Respond(call, 200, new { licensed = isLicensed, database, problem });
    }

    private async Task Search(ApiCall call, CancellationToken ct)
    {
        int top = int.TryParse(call.Query("top"), out var t) ? t : 50;
        string text = (call.Query("q") ?? "").Trim();
        var list = Companies();
        string? filter = call.Query("company");
        var chosen = filter is null ? null : SeenCompany(call, filter);
        // P2Plus is asked only for a company with the connector (or Unassigned or all, while one has it).
        bool askP2Plus = SeesP2Plus(call) && (chosen is null || P2PlusCompanies.HasP2Plus(chosen));
        // ?upload= lists the invoices of one dropped Excel file, all of them; P2Plus has none.
        long? upload = call.Query("upload") is not { } id ? null : long.TryParse(id, out long parsed) ? parsed : 0;
        askP2Plus &= upload is null;
        // "P2Plus", the source tag, lists every P2Plus invoice.
        string p2plusText = string.Equals(text, "P2Plus", StringComparison.OrdinalIgnoreCase) ? "" : text;
        var hits = askP2Plus ? (await source.SearchAsync(p2plusText, top, ct)).ToList() : [];
        var saved = drafts.Saved();
        // The State column shows "Saved", the Changed column who saved, and a paperclip the files: P2Plus knows none of them.
        if (askP2Plus && text.Length >= 3)
        {
            bool state = "Saved".StartsWith(text, StringComparison.OrdinalIgnoreCase);
            foreach (var no in saved.Where(s => state || IsUser(s.Value.By, text) || FilesMatch(s.Value.Files, text)).Select(s => s.Key)
                         .Where(no => hits.All(h => !string.Equals(h.InvoiceNo, no, StringComparison.OrdinalIgnoreCase))).ToList())
                hits.AddRange((await source.SearchAsync(no, 5, ct)).Where(h => string.Equals(h.InvoiceNo, no, StringComparison.OrdinalIgnoreCase)));
            hits = hits.OrderByDescending(h => h.Date).ThenByDescending(h => h.InvoiceNo, StringComparer.Ordinal).ToList();
        }
        var rows = hits
            .Select(h => (Hit: h, Company: P2PlusCompanies.For(list, h.NumberPrinted, h.Plant).Company?.Code ?? P2PlusCompanies.Unassigned))
            .Where(x => call.Scope!.Has(x.Company) && (filter is null || string.Equals(x.Company, filter, StringComparison.OrdinalIgnoreCase)))
            .Select(x => new ListRow(
                x.Hit.InvoiceNo, x.Hit.NumberPrinted, x.Hit.Kind, x.Hit.Date, x.Hit.Customer, x.Hit.ProjectNo, x.Hit.Gross,
                saved.ContainsKey(x.Hit.InvoiceNo), x.Company, "p2plus", "", "",
                "", x.Hit.CreatedAt, saved.GetValueOrDefault(x.Hit.InvoiceNo).By ?? "", saved.GetValueOrDefault(x.Hit.InvoiceNo).At ?? "", 0, "",
                saved.GetValueOrDefault(x.Hit.InvoiceNo).Files ?? []))
            .ToList();
        var mine = _own.All()
            .Where(o => call.Scope!.Has(o.Company) && (filter is null || string.Equals(o.Company, filter, StringComparison.OrdinalIgnoreCase)))
            .Where(o => upload is null || o.Import?.FileId == upload)
            .Where(o => !string.Equals(text, "P2Plus", StringComparison.OrdinalIgnoreCase) && OwnMatches(o, text))
            .Select(o => new ListRow(o.Number, o.IsIssued ? o.Number : o.AssignedNumber, o.Kind, o.Draft.Date, BuyerOf(o), o.ProjectNo, o.Draft.Totals.RemainingGross,
                false, o.Company, "hive", o.Id, o.Status, o.CreatedBy, o.CreatedAt, o.ModifiedBy, o.ModifiedAt, o.Import?.FileId ?? 0, o.Import?.FileName ?? "",
                FileNames(o)));
        Respond(call, 200, rows.Concat(mine).OrderByDescending(r => r.Date).ThenByDescending(r => r.InvoiceNo, StringComparer.Ordinal)
            .Take(upload is null ? Math.Max(top, 1) + 50 : int.MaxValue));
    }

    /// <summary>CreatedBy is empty for a P2Plus invoice: the service brought it.</summary>
    private sealed record ListRow(string InvoiceNo, string NumberPrinted, string Kind, DateOnly? Date, string Customer, string ProjectNo,
        decimal Gross, bool HasDraft, string Company, string Source, string Id, string Status,
        string CreatedBy, string CreatedAt, string ModifiedBy, string ModifiedAt, long UploadId, string UploadName,
        IReadOnlyList<string> Attachments);

    private static List<string> FileNames(OwnInvoice o) => o.Draft.Attachments.Select(f => f.Name).ToList();

    /// <summary>The list search over attached files: a part of a name, or the word for them, which finds every invoice with one.</summary>
    private static bool FilesMatch(IReadOnlyList<string> files, string text)
        => files.Any(f => f.Contains(text, StringComparison.OrdinalIgnoreCase))
            || files.Count > 0 && text.Length >= 3 && new[] { "Attachments", "Anlagen", "Anhang" }.Any(w => w.StartsWith(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the text is in the user's name; the domain is not searched, because it is the same for everyone.</summary>
    private static bool IsUser(string user, string text) => text.Length >= 3 && user.Split('@')[0].Split('\\')[^1].Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Excel files dropped for a company, or for every company the caller sees.</summary>
    private void Uploads(ApiCall call)
    {
        string? code = call.Query("company");
        if (code is not null && SeenCompany(call, code) is null)
        {
            Fail(call, 400, "noCompany", $"There is no company {code}.", ("company", code));
            return;
        }
        Respond(call, 200, _own.Uploads().Where(u => call.Scope!.Has(u.Company) && (code is null || string.Equals(u.Company, code.Trim(), StringComparison.OrdinalIgnoreCase))));
    }

    private const int MostImports = 500;
    private static readonly TimeSpan CompanyWait = TimeSpan.FromSeconds(5);

    /// <summary>What came in from Excel and P2Plus, newest first; "more" when older entries were left out.</summary>
    private async Task Imports(ApiCall call, CancellationToken ct)
    {
        await NameCompanies(ct);
        string text = (call.Query("search") ?? "").Trim();
        int limit = int.TryParse(call.Query("limit"), out int n) ? Math.Clamp(n, 1, MostImports) : MostImports;
        var now = _own.Uploads().ToDictionary(u => u.Id);
        var found = _imports.Newest()
            .Where(i => call.Scope!.All || i.Company is { } company && call.Scope.Has(company))
            .Where(i => text.Length == 0 || IsUser(i.By, text) || new[] { i.Subject, i.Profile, i.Company ?? "" }.Any(v => v.Contains(text, StringComparison.OrdinalIgnoreCase)))
            .Take(limit + 1).ToList();
        Respond(call, 200, new
        {
            more = found.Count > limit,
            imports = found.Take(limit).Select(i =>
            {
                var upload = i.FileId is { } file ? now.GetValueOrDefault(file) : null;
                return new
                {
                    i.Id, i.Source, i.Subject, i.Profile, company = i.Company ?? "", i.At, i.By, uploadId = i.FileId ?? 0,
                    i.Created, i.Existing, i.Errors, i.Skipped, drafts = upload?.Drafts, issued = upload?.Issued, i.Reason,
                };
            }),
        });
    }

    /// <summary>
    /// Asks P2Plus once for the company of invoices saved before the history kept it. While P2Plus does not answer they stay
    /// without one, and the list is shown all the same.
    /// </summary>
    private async Task NameCompanies(CancellationToken ct)
    {
        if (!P2PlusCompanies.UsesP2Plus(Companies()) || _imports.WithoutCompany(20) is not { Count: > 0 } open) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(CompanyWait);
        try
        {
            foreach (string no in open)
                _imports.SetCompany(no, await source.LoadAsync(no, wait.Token) is { } record ? CompanyOf(P2PlusInvoiceMapper.Map(record)) : P2PlusCompanies.Unassigned);
        }
        catch (P2PlusUnavailableException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private void UploadedFile(ApiCall call)
    {
        if (long.TryParse(call.Query("id"), out long id) && _own.UploadedFile(id) is { } file && call.Scope!.Has(file.Company))
            call.RespondFile(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.Name, inline: false);
        else Fail(call, 404, "uploadMissing", "There is no such Excel upload.");
    }

    private static string BuyerOf(OwnInvoice o)
        => o.Buyer.Name.Trim().Length > 0 ? o.Buyer.Name.Trim() : o.Draft.Recipient.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";

    private static readonly System.Globalization.CultureInfo German = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

    /// <summary>The list search over an invoice made in Hive BDC: the same columns as for P2Plus ones, plus its source tag and state in English and German.</summary>
    internal static bool OwnMatches(OwnInvoice o, string text)
    {
        string t = text.Trim();
        if (t.Length == 0) return true;
        bool Has(string? value) => value is { Length: > 0 } && value.Contains(t, StringComparison.OrdinalIgnoreCase);
        string word = o.Kind switch { "prepayment" => "Prepayment", "correction" => "Correction", _ => "Invoice" };
        if (Has(o.Number) || Has(o.AssignedNumber) || Has(o.ProjectNo) || Has(o.CustomerNo) || Has(BuyerOf(o)) || Has(o.Buyer.Name) || Has("Invoice") || Has("Rechnung")
            || Has(o.IsIssued ? "Issued" : "Draft") || Has(o.IsIssued ? "Ausgestellt" : "Entwurf") || Has(o.Draft.Date?.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture))
            || Has(o.Draft.Totals.RemainingGross.ToString("N2", German)) || Has(o.Import?.FileName) || IsUser(o.CreatedBy, t) || IsUser(o.ModifiedBy, t)
            || FilesMatch(FileNames(o), t))
            return true;
        if (t.Length >= 3 && word.StartsWith(t, StringComparison.OrdinalIgnoreCase)) return true;
        string digits = P2PlusReader.AmountDigits(t);
        if (digits.Length == 0) return false;
        decimal g = Math.Abs(o.Draft.Totals.RemainingGross);
        return (Math.Floor(g).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + ((int)Math.Round(g * 100 % 100)).ToString("00", System.Globalization.CultureInfo.InvariantCulture)).Contains(digits, StringComparison.Ordinal);
    }

    private async Task Invoice(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        var (printed, proposed) = loaded;
        var stored = drafts.Load(printed.InvoiceNo);
        ReworkDraft draft = proposed;
        string? warning = null;
        if (stored?.Draft is { } saved)
        {
            ReworkEngine.Recalculate(saved, printed.Gross);
            draft = saved;
        }
        else if (stored is not null)
        {
            proposed.Version = stored.Version;
            warning = stored.Problem + " The proposed rework is shown; saving replaces the stored draft.";
        }
        var match = P2PlusCompanies.For(Companies(), printed.NumberPrinted, printed.Plant);
        Respond(call, 200, new
        {
            printed, draft, saved = stored?.Draft is not null, savedAt = stored?.SavedAt, savedBy = stored?.SavedBy, warning,
            sellerMissing = match.Company is null, references = References(printed.InvoiceNo),
            company = match.Company is { } c ? new { c.Code, c.Name } : null, companyProblem = match.Problem,
        });
    }

    private async Task Recalculate(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        Respond(call, 200, draft);
    }

    private async Task Terms(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        Respond(call, 200, new { terms = InvoiceTerms.Shown(draft, loaded.Printed, SellerOf(loaded.Printed)) });
    }

    private async Task Save(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        draft.InvoiceNo = loaded.Printed.InvoiceNo;
        draft.OrderNo = loaded.Printed.OrderKey;
        string owner = AttachmentStore.OwnerOfP2Plus(draft.InvoiceNo);
        var problems = ReworkEngine.CheckPositions(draft, loaded.Printed);
        problems.AddRange(_files.Check(owner, draft));
        if (problems.Count > 0)
        {
            RespondProblems(call, 400, problems);
            return;
        }
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        _files.Keep(owner, draft);
        var result = drafts.Save(draft, draft.Version, call.User ?? "", CompanyOf(loaded.Printed));
        if (!result.Saved)
        {
            Respond(call, 409, new { error = "This invoice was saved in another window. Reload it to see that version.", code = "conflict", version = result.Version });
            return;
        }
        _files.Release(owner, draft);
        var answer = JsonSerializer.SerializeToNode(draft, DraftStore.Json)!.AsObject();
        (answer["savedBy"], answer["savedAt"]) = (call.User ?? "", result.At);
        Respond(call, 200, answer);
    }

    /// <summary>
    /// The invoice a file belongs to: ?no= for a P2Plus invoice, ?id= for one made here. Answers the refusal itself and
    /// returns null then; a file for an issued invoice needs the role that changes it.
    /// </summary>
    private async Task<string?> FileOwner(ApiCall call, bool write, CancellationToken ct)
    {
        string id = (call.Query("id") ?? "").Trim(), no = (call.Query("no") ?? "").Trim();
        if (id.Length > 0)
        {
            if (SeenOwn(call, id) is not { } invoice)
            {
                Fail(call, 404, "missing", $"There is no Hive BDC invoice {id}.");
                return null;
            }
            return write && invoice.IsIssued && !Allowed(call, EditorRoles.EditIssued) ? null : AttachmentStore.OwnerOfOwn(invoice.Id);
        }
        if (no.Length is > 0 and <= 60) return await SeenNumber(call, no, ct) is { } seen ? AttachmentStore.OwnerOfP2Plus(seen) : null;
        Respond(call, 400, new { error = "Name the invoice with ?no= or ?id=." });
        return null;
    }

    private async Task Attach(ApiCall call, CancellationToken ct)
    {
        if (await FileOwner(call, write: true, ct) is not { } owner) return;
        var with = (call.Query("with") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (file, problem) = _files.Add(owner, call.Query("name") ?? "", call.RawBody, with, call.User ?? "");
        if (file is not null) Respond(call, 200, file);
        else Fail(call, problem!.Code == AttachmentStore.TooLarge().Code ? 413 : 400, problem.Code, problem.Text, problem.Args.Select(a => (a.Key, a.Value)).ToArray());
    }

    /// <summary>What a browser shows itself; the other types are always a download.</summary>
    private static readonly string[] Shown = ["application/pdf", "image/png", "image/jpeg"];

    private async Task Attached(ApiCall call, CancellationToken ct)
    {
        if (await FileOwner(call, write: false, ct) is not { } owner) return;
        if (_files.Read(owner, call.Query("file") ?? "") is { } found)
            call.RespondFile(found.Content, found.File.Type, found.File.Name, inline: call.Query("show") == "1" && Shown.Contains(found.File.Type));
        else Fail(call, 404, "attachmentMissing", "This file is no longer there.");
    }

    private async Task Pdf(ApiCall call, CancellationToken ct)
    {
        if (await Saved(call, ct) is not { } s) return;
        var result = Print(s.Draft, s.Printed);
        if (result.File is { } pdf) call.RespondFile(pdf, result.ContentType, result.FileName, inline: true);
        else Respond(call, 422, new { error = string.Join(" ", result.Problems), result.Problems, result.Warnings });
    }

    private async Task Preview(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        RespondPreview(call, Print(draft, loaded.Printed), CompanyOf(loaded.Printed));
    }

    private void RespondPreview(ApiCall call, ExportResult result, string company)
    {
        if (result.File is not { } pdf)
        {
            Respond(call, 422, new { error = string.Join(" ", result.Problems), result.Problems, result.Warnings });
            return;
        }
        if (call.Query("keep") == "1")
        {
            string id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var now = _clock.GetUtcNow();
            lock (_previews)
            {
                _previews.RemoveAll(p => now - p.At > PreviewLifetime);
                _previews.Add((id, now, result, company));
                if (_previews.Count > KeptPreviews) _previews.RemoveRange(0, _previews.Count - KeptPreviews);
            }
            Respond(call, 200, new { id, result.Warnings });
            return;
        }
        if (result.Warnings.Count > 0) call.Header("X-Print-Warnings", Uri.EscapeDataString(string.Join("\n", result.Warnings)));
        call.RespondFile(pdf, result.ContentType, result.FileName, inline: true);
    }

    private void KeptPreview(ApiCall call)
    {
        string id = call.Query("id") ?? "";
        var now = _clock.GetUtcNow();
        ExportResult? kept;
        lock (_previews) kept = _previews.LastOrDefault(p => p.Id == id && now - p.At <= PreviewLifetime && call.Scope!.Has(p.Company)).Pdf;
        if (kept?.File is { } pdf) call.RespondFile(pdf, kept.ContentType, kept.FileName, inline: true);
        else Fail(call, 404, "previewGone", "This preview is no longer kept. Open the PDF tab again.");
    }

    /// <summary>
    /// The invoice's company decides the print: its letterhead filled with the draft, or the generic Hive BDC layout
    /// when no company of the installation has one. No company, missing seller data or a missing letterhead stop it.
    /// </summary>
    private ExportResult Print(ReworkDraft draft, InvoiceView printed, CompanyMatch? forced = null)
    {
        var list = Companies();
        var match = forced ?? P2PlusCompanies.For(list, printed.NumberPrinted, printed.Plant);
        if (match.Company is not { } company)
            return list.Count == 0
                ? EInvoiceExport.Pdf(draft, printed, null)
                : new ExportResult(null, "", "", [match.Problem!], []);
        var problems = P2PlusCompanies.PrintProblems(company, list, SettingsFolder);
        if (problems.Count > 0) return new ExportResult(null, "", "", problems.Select(p => p.Text).ToList(), []);
        if (company.Layout.Trim().Length == 0) return EInvoiceExport.Pdf(draft, printed, company.Seller);
        string path = P2PlusCompanies.LayoutPath(company, SettingsFolder);
        byte[] layout;
        try
        {
            layout = File.ReadAllBytes(path);
        }
        catch (IOException ex)
        {
            return new ExportResult(null, "", "", [$"The layout {path} cannot be read: {ex.Message}"], []);
        }
        return InvoiceLayout.Pdf(layout, draft, printed, company);
    }

    private IReadOnlyDictionary<string, string>? SellerOf(InvoiceView printed)
        => P2PlusCompanies.For(Companies(), printed.NumberPrinted, printed.Plant).Company?.Seller is { Count: > 0 } seller
            ? new Dictionary<string, string>(seller, StringComparer.OrdinalIgnoreCase) : null;

    /// <summary>The ZUGFeRD carrier: the letterhead PDF when the company has one, else the generic one.</summary>
    private Func<ExportResult>? Carrier(ReworkDraft draft, InvoiceView printed)
    {
        var match = P2PlusCompanies.For(Companies(), printed.NumberPrinted, printed.Plant);
        return match.Company is { Layout.Length: > 0 } ? () => Print(draft.PrintedAs(EInvoiceExport.Zugferd), printed) : null;
    }

    private async Task Check(ApiCall call, CancellationToken ct)
    {
        if (await Saved(call, ct) is not { } s) return;
        var seller = SellerOf(s.Printed);
        var files = _files.Load(AttachmentStore.OwnerOfP2Plus(s.Draft.InvoiceNo), s.Draft);
        object Of(string format)
        {
            var r = EInvoiceExport.EInvoice(s.Draft, s.Printed, seller, format, produce: false, files: files);
            return new { ok = r.Ok && r.Problems.Count == 0, r.Problems, r.Warnings };
        }
        Respond(call, 200, new { zugferd = Of(EInvoiceExport.Zugferd), xrechnung = Of(EInvoiceExport.XRechnung) });
    }

    private async Task Export(ApiCall call, CancellationToken ct)
    {
        string format = (call.Query("format") ?? "").Trim().ToLowerInvariant();
        if (format is not (EInvoiceExport.Zugferd or EInvoiceExport.XRechnung))
        {
            Respond(call, 400, new { error = "Name the format with ?format=zugferd or ?format=xrechnung." });
            return;
        }
        if (await Saved(call, ct) is not { } s) return;
        var result = EInvoiceExport.EInvoice(s.Draft, s.Printed, SellerOf(s.Printed), format, carrier: Carrier(s.Draft, s.Printed),
            files: _files.Load(AttachmentStore.OwnerOfP2Plus(s.Draft.InvoiceNo), s.Draft));
        if (result.File is { Length: > 0 } file) call.RespondFile(file, result.ContentType, result.FileName, inline: false);
        else Respond(call, 422, new { error = string.Join(" ", result.Problems), result.Problems, result.Warnings });
    }

    private void ListCompanies(ApiCall call)
    {
        var list = Companies();
        var seen = Seen(call);
        Respond(call, 200, new
        {
            editable = companies is not null,
            restricted = !call.Scope!.All,
            problems = P2PlusCompanies.Validate(seen).Select(p => p.Text),
            messages = Messages(P2PlusCompanies.Validate(seen)),
            companies = seen.Select(c => new
            {
                c.Code, c.Name, c.Match, c.Seller, c.Layout, c.NumberPattern, c.Color,
                importNames = (c.Imports ?? []).Select(p => p.Name),
                connectors = P2PlusCompanies.HasP2Plus(c) ? new[] { P2PlusCompanies.P2PlusConnector } : [],
                layoutFound = c.Layout.Trim().Length > 0 && File.Exists(P2PlusCompanies.LayoutPath(c, SettingsFolder)),
                problems = P2PlusCompanies.PrintProblems(c, list, SettingsFolder).Select(p => p.Text),
                messages = Messages(P2PlusCompanies.PrintProblems(c, list, SettingsFolder)),
            }),
        });
    }

    private void SaveCompanies(ApiCall call)
    {
        if (companies is null)
        {
            Fail(call, 409, "noSettings", "The editor runs without a settings file (--settings); companies cannot be saved.");
            return;
        }
        List<P2PlusCompany>? list = null;
        try
        {
            list = JsonSerializer.Deserialize<List<P2PlusCompany>>(call.Body, DraftStore.Json);
        }
        catch (JsonException)
        {
        }
        if (list is null)
        {
            Respond(call, 400, new { error = "The company list in the request could not be read." });
            return;
        }
        var before = Companies();
        if (!call.Scope!.All)
        {
            if (list.Any(c => !before.Any(b => call.Scope.Has(b.Code) && string.Equals(b.Code, c.Code.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                Fail(call, 403, "companyLimited", "You see some of the companies only, so you can change those but not add a company or change a company code.");
                return;
            }
            // The page sends the companies it shows; the others stay, each at its place.
            var sent = new Queue<P2PlusCompany>(list);
            list = before.SelectMany(b => !call.Scope.Has(b.Code) ? [b] : sent.TryDequeue(out var next) ? [next] : Array.Empty<P2PlusCompany>()).Concat(sent).ToList();
        }
        foreach (var (c, index) in list.Select((c, index) => (c, index)))
        {
            c.Code = c.Code.Trim();
            c.Name = c.Name.Trim();
            c.Match = c.Match.Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
            c.Seller = c.Seller.Where(kv => kv.Value.Trim().Length > 0).ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
            c.Layout = c.Layout.Trim();
            c.NumberPattern = c.NumberPattern.Trim();
            c.Color = (c.Color ?? "").Trim().ToUpperInvariant();
            // The page does not send the imports; a company whose code changed is the one at the same place.
            c.Imports ??= (before.FirstOrDefault(x => string.Equals(x.Code, c.Code, StringComparison.OrdinalIgnoreCase))
                           ?? (list.Count == before.Count && !list.Any(x => string.Equals(x.Code.Trim(), before[index].Code, StringComparison.OrdinalIgnoreCase)) ? before[index] : null))?.Imports;
            c.Connectors = c.Connectors?.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList();
        }
        if (P2PlusCompanies.Validate(list) is { Count: > 0 } problems)
        {
            RespondProblems(call, 400, problems);
            return;
        }
        companies.Save(list);
        ListCompanies(call);
    }

    /// <summary>The company named by ?company= with its layout file; answers 400 or 404 itself and returns null then.</summary>
    private (P2PlusCompany Company, string Path)? LayoutOf(ApiCall call, bool mustExist = true)
    {
        string code = (call.Query("company") ?? "").Trim();
        var company = SeenCompany(call, code);
        if (company is null)
        {
            Fail(call, 404, "noCompany", $"There is no company {code}.", ("company", code));
            return null;
        }
        string path = P2PlusCompanies.LayoutPath(company, SettingsFolder);
        if (path.Length == 0)
        {
            Fail(call, 404, "companyNoLayout", $"Company {company.Code} has no layout file set.", ("company", company.Code));
            return null;
        }
        if (mustExist && !File.Exists(path))
        {
            Fail(call, 404, "companyLayoutMissing", $"The layout of company {company.Code} is missing: {path}.", ("company", company.Code), ("path", path));
            return null;
        }
        return (company, path);
    }

    private void LayoutInfo(ApiCall call)
    {
        if (LayoutOf(call) is not { } l) return;
        try
        {
            var info = LayoutFile.Info(File.ReadAllBytes(l.Path));
            Respond(call, 200, new { company = l.Company.Code, file = Path.GetFileName(l.Path), info.Images, info.Texts, info.Placeholders, info.Unsupported });
        }
        catch (Exception ex) when (ex is DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or InvalidDataException or FileFormatException or IOException or System.Xml.XmlException)
        {
            Respond(call, 422, new { error = $"The layout {Path.GetFileName(l.Path)} cannot be read: {ex.Message}" });
        }
    }

    private void LayoutImage(ApiCall call)
    {
        if (LayoutOf(call) is not { } l) return;
        var image = LayoutFile.Image(File.ReadAllBytes(l.Path), call.Query("id") ?? "", out var type);
        if (image is null) Fail(call, 404, "noImage", "The layout has no such image.");
        else if (!LayoutFile.ServableImage(type)) Fail(call, 415, "imageType", $"The layout image is {type}; only PNG, JPEG and GIF are shown.", ("type", type));
        else call.RespondFile(image, type.ToLowerInvariant(), "image", inline: true);
    }

    private void ReplaceLayoutImage(ApiCall call)
    {
        if (LayoutOf(call) is not { } l) return;
        var updated = LayoutFile.ReplaceImage(File.ReadAllBytes(l.Path), call.Query("id") ?? "", call.RawBody, out var problem);
        if (updated is null)
        {
            Respond(call, 400, new { error = problem });
            return;
        }
        WriteLayout(call, l, updated);
    }

    private void SetLayoutTexts(ApiCall call)
    {
        if (LayoutOf(call) is not { } l) return;
        Dictionary<string, string>? changes = null;
        try
        {
            changes = JsonSerializer.Deserialize<Dictionary<string, string>>(call.Body, DraftStore.Json);
        }
        catch (JsonException)
        {
        }
        if (changes is null || changes.Count == 0)
        {
            Respond(call, 400, new { error = "Send the changed texts as {\"id\": \"text\"}." });
            return;
        }
        var updated = LayoutFile.SetTexts(File.ReadAllBytes(l.Path), changes, out var problem);
        if (updated is null)
        {
            Respond(call, 400, new { error = problem });
            return;
        }
        WriteLayout(call, l, updated);
    }

    private void LayoutDownload(ApiCall call)
    {
        if (LayoutOf(call) is not { } l) return;
        call.RespondFile(File.ReadAllBytes(l.Path), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", Path.GetFileName(l.Path), inline: false);
    }

    private void LayoutUpload(ApiCall call)
    {
        if (LayoutOf(call, mustExist: false) is not { } l) return;
        if (LayoutFile.CheckUpload(call.RawBody) is { Count: > 0 } problems)
        {
            RespondProblems(call, 400, problems);
            return;
        }
        WriteLayout(call, l, call.RawBody);
    }

    /// <summary>Writes the letterhead; a folder the service account may not create files in is a 409 that names it.</summary>
    private void WriteLayout(ApiCall call, (P2PlusCompany Company, string Path) l, byte[] docx)
    {
        string? backup;
        try
        {
            backup = LayoutFile.Write(l.Path, docx, _clock);
        }
        catch (UnauthorizedAccessException)
        {
            string folder = Path.GetDirectoryName(l.Path)!;
            Fail(call, 409, "layoutFolderNotWritable",
                $"The service account may not create files in {folder}, where the letterhead keeps its previous version. Keep the letterhead in a subfolder of the settings folder (for example letterheads\\mb.docx under Companies) and give NT SERVICE\\HiveBDC Modify on that subfolder.",
                ("folder", folder));
            return;
        }
        LayoutSaved(call, l, backup);
    }

    private void LayoutSaved(ApiCall call, (P2PlusCompany Company, string Path) l, string? backup)
    {
        var info = LayoutFile.Info(File.ReadAllBytes(l.Path));
        Respond(call, 200, new { company = l.Company.Code, file = Path.GetFileName(l.Path), backup = backup is null ? null : Path.GetFileName(backup),
            info.Images, info.Texts, info.Placeholders, info.Unsupported });
    }

    /// <summary>The versions the reference folder holds for an invoice: "" for {no}.pdf, else the part between the dots.</summary>
    private List<string> References(string invoiceNo)
    {
        string folder = _options.ReferenceFolder;
        if (folder.Length == 0 || !Directory.Exists(folder) || !SafeName(invoiceNo)) return [];
        return Directory.EnumerateFiles(folder, invoiceNo + "*.pdf")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n is not null && (n.Equals(invoiceNo, StringComparison.OrdinalIgnoreCase) || n.StartsWith(invoiceNo + ".", StringComparison.OrdinalIgnoreCase)))
            .Select(n => n!.Length == invoiceNo.Length ? "" : n[(invoiceNo.Length + 1)..])
            .Where(SafeName)
            .OrderBy(v => v == "sent" ? 0 : 1).ThenBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task Reference(ApiCall call, CancellationToken ct)
    {
        string no = (call.Query("no") ?? "").Trim();
        string which = (call.Query("which") ?? "").Trim();
        string folder = _options.ReferenceFolder;
        if (!SafeName(no) || (which.Length > 0 && !SafeName(which)))
        {
            Respond(call, 400, new { error = "Invoice number or version not allowed." });
            return;
        }
        if (await SeenNumber(call, no, ct) is not { } seen) return;
        no = seen;
        string root = folder.Length == 0 ? "" : Path.GetFullPath(folder);
        string file = root.Length == 0 ? "" : Path.GetFullPath(Path.Combine(root, which.Length == 0 ? $"{no}.pdf" : $"{no}.{which}.pdf"));
        if (root.Length == 0 || !file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
        {
            Fail(call, 404, "noPrinted", $"No earlier printed version of {no} is stored.", ("number", no));
            return;
        }
        call.RespondFile(File.ReadAllBytes(file), "application/pdf", Path.GetFileName(file), inline: true);
    }

    private static bool SafeName(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= 64 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_');

    /// <summary>The saved rework with its printed invoice; without a saved one, 409 (the screen may differ from P2Plus).</summary>
    private async Task<(InvoiceView Printed, ReworkDraft Draft)?> Saved(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return null;
        var stored = drafts.Load(loaded.Printed.InvoiceNo);
        if (stored?.Draft is not { } draft)
        {
            Fail(call, 409, "saveFirst", "Save the invoice first: the PDF and the e-invoice are made from the saved version.");
            return null;
        }
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        return (loaded.Printed, draft);
    }

    private async Task Drop(ApiCall call, CancellationToken ct)
    {
        string no = (call.Query("no") ?? "").Trim();
        if (no.Length == 0)
        {
            Respond(call, 400, new { error = "Name the invoice with ?no=." });
            return;
        }
        if (await SeenNumber(call, no, ct) is not { } seen) return;
        no = seen;
        bool deleted = drafts.Delete(no);
        _files.Drop(AttachmentStore.OwnerOfP2Plus(no));
        Respond(call, 200, new { deleted });
    }

    /// <summary>The printed invoice and its proposed rework; answers 400 or 404 itself and returns null then.</summary>
    private async Task<(InvoiceView Printed, ReworkDraft Proposed)?> Printed(ApiCall call, CancellationToken ct)
    {
        string no = (call.Query("no") ?? "").Trim();
        if (no.Length == 0)
        {
            Respond(call, 400, new { error = "Name the invoice with ?no=." });
            return null;
        }
        if (await SeenP2Plus(call, no, ct) is not { } found) return null;
        var (record, printed) = found;
        var referenced = record.ReferencedInvoices.ToDictionary(
            kv => kv.Key,
            kv => (InvoiceView?)P2PlusInvoiceMapper.Map(new P2PlusInvoiceRecord { Invoice = kv.Value }),
            StringComparer.OrdinalIgnoreCase);
        return (printed, ReworkEngine.Propose(printed, referenced, drafts.LatestForOrder(printed.OrderKey, printed.InvoiceNo)));
    }

    private static ReworkDraft? Body(ApiCall call)
    {
        try
        {
            if (JsonSerializer.Deserialize<ReworkDraft>(call.Body, DraftStore.Json) is { } draft) return draft;
        }
        catch (JsonException)
        {
        }
        Respond(call, 400, new { error = "The draft in the request could not be read." });
        return null;
    }

    private static void Respond(ApiCall call, int status, object body)
        => call.Respond(status, JsonSerializer.SerializeToUtf8Bytes(body, DraftStore.Json));

    // ---- Invoices made in Hive BDC ----

    /// <summary>The role a route needs: reading Read, work on drafts Write, the rest by name (design 2026-12-06, roles).</summary>
    internal static string Needed(ApiCall call) => (call.Method, call.Path) switch
    {
        ("POST", "/invoices/own/issue" or "/invoices/own/xrechnung") => EditorRoles.Issue,
        ("PUT", "/invoices/own/issued") => EditorRoles.EditIssued,
        ("PUT", var path) when path == "/invoices/companies" || path.StartsWith("/invoices/layout", StringComparison.Ordinal) => EditorRoles.ManageCompanies,
        ("POST", "/p2plus/recalculate" or "/p2plus/preview" or "/invoices/own/recalculate" or "/invoices/own/preview"
            or "/p2plus/terms" or "/invoices/own/terms") => EditorRoles.Read,
        ("GET", _) => EditorRoles.Read,
        _ => EditorRoles.Write,
    };

    private bool May(ApiCall call, string role) => EditorRoles.Allows(role, call.User, call.Roles, _options.Roles);

    /// <summary>Answers 403 itself when the user lacks the role.</summary>
    private bool Allowed(ApiCall call, string role)
    {
        if (May(call, role)) return true;
        if (call.Roles is not null)
            Fail(call, 403, "roleEntra", $"{call.User} has no app role {role} in the Hive BDC Entra app; ask your administrator.", ("role", role));
        else
            Fail(call, 403, "roleLocal", $"{call.User} may not do this: the editor settings name the users with role {role} (HiveBDC:P2Plus:Roles).", ("role", role));
        return false;
    }

    /// <summary>An error with a code the console translates; the English text is shown where it has none.</summary>
    private static void Fail(ApiCall call, int status, string code, string error, params (string Key, string Value)[] args)
        => Respond(call, status, new { error, code, args = args.ToDictionary(a => a.Key, a => a.Value) });

    private void Me(ApiCall call)
    {
        Respond(call, 200, new
        {
            user = call.User ?? "",
            signedIn = call.Roles is not null,
            read = May(call, EditorRoles.Read),
            write = May(call, EditorRoles.Write),
            issue = May(call, EditorRoles.Issue),
            editIssued = May(call, EditorRoles.EditIssued),
            manageCompanies = May(call, EditorRoles.ManageCompanies),
            p2plus = SeesP2Plus(call),
        });
    }

    private async Task Customers(ApiCall call, CancellationToken ct)
    {
        string text = (call.Query("q") ?? "").Trim();
        if (NoConnector(call, call.Query("company"))) return;
        Respond(call, 200, text.Length < 2 ? [] : await source.SearchCustomersAsync(text, 20, ct));
    }

    /// <summary>Answers 400 itself when the named company has no P2Plus connector (failure case C2).</summary>
    private bool NoConnector(ApiCall call, string? code)
    {
        if (code is null && SeesP2Plus(call)) return false;
        if (call.Scope!.All && Companies().Count == 0 || SeenCompany(call, code) is { } company && P2PlusCompanies.HasP2Plus(company)) return false;
        Fail(call, 400, "noConnector", $"Company {code} has no P2Plus connector.", ("company", code ?? ""));
        return true;
    }

    private sealed class CreateRequest
    {
        public string Company { get; set; } = "";
        public string Kind { get; set; } = "invoice";

        /// <summary>Start from this P2Plus invoice (its saved rework when it has one) or this Hive BDC invoice.</summary>
        public string CopyNo { get; set; } = "";
        public string CopyId { get; set; } = "";

        /// <summary>The invoice a correction corrects: a P2Plus invoice or an issued Hive BDC one. Copied too, unless a copy is named.</summary>
        public string CorrectsNo { get; set; } = "";
        public string CorrectsId { get; set; } = "";
    }

    private async Task CreateOwn(ApiCall call, CancellationToken ct)
    {
        CreateRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<CreateRequest>(call.Body, DraftStore.Json);
        }
        catch (JsonException)
        {
        }
        if (request is null)
        {
            Respond(call, 400, new { error = "The new invoice in the request could not be read." });
            return;
        }
        var company = SeenCompany(call, request.Company);
        if (company is null)
        {
            Fail(call, 400, "noCompany", $"Choose a company for the new invoice; there is no company '{request.Company}'.", ("company", request.Company));
            return;
        }
        if ((request.CopyNo.Trim().Length > 0 || request.CorrectsNo.Trim().Length > 0) && NoConnector(call, company.Code)) return;
        bool corrects = request.CorrectsNo.Trim().Length > 0 || request.CorrectsId.Trim().Length > 0;
        string kind = corrects ? "correction" : request.Kind.Trim().ToLowerInvariant();
        if (!OwnInvoice.Kinds.Contains(kind))
        {
            Fail(call, 400, "kindUnknown", $"Unknown kind '{request.Kind}': invoice, prepayment or correction.", ("kind", request.Kind));
            return;
        }
        var invoice = new OwnInvoice { Company = company.Code, Kind = kind };
        string copyNo = request.CopyNo.Trim(), copyId = request.CopyId.Trim();
        if (copyNo.Length == 0 && copyId.Length == 0)
        {
            copyNo = request.CorrectsNo.Trim();
            copyId = request.CorrectsId.Trim();
        }
        if (copyNo.Length > 0)
        {
            if (await SeenP2Plus(call, copyNo, ct) is not { } found) return;
            var printed = found.Printed;
            var from = drafts.Load(printed.InvoiceNo)?.Draft ?? ReworkEngine.Propose(printed, new Dictionary<string, InvoiceView?>());
            CopyFrom(invoice, from, printed.BuyerAddress, printed.CustomerNo, printed.ProjectNo);
        }
        else if (copyId.Length > 0)
        {
            if (SeenOwn(call, copyId) is not { } other)
            {
                Fail(call, 404, "missing", $"There is no Hive BDC invoice {copyId}.");
                return;
            }
            var buyer = other.Buyer;
            CopyFrom(invoice, other.Draft, new AddressView(buyer.Name, buyer.Street, buyer.Postcode, buyer.City, buyer.Country) { NameLines = buyer.NameLines },
                other.CustomerNo, other.ProjectNo);
        }
        if (request.CorrectsNo.Trim().Length > 0)
        {
            if (await SeenP2Plus(call, request.CorrectsNo.Trim(), ct) is not { } found) return;
            var printed = found.Printed;
            invoice.CorrectedNumber = printed.NumberPrinted.Length > 0 ? printed.NumberPrinted : printed.InvoiceNo;
            invoice.CorrectedDate = printed.Date;
        }
        else if (request.CorrectsId.Trim().Length > 0)
        {
            if (SeenOwn(call, request.CorrectsId) is not { IsIssued: true } corrected)
            {
                Fail(call, 400, "correctsNotIssued", "A correction corrects an issued invoice; this one is not issued.");
                return;
            }
            invoice.CorrectedNumber = corrected.Number;
            invoice.CorrectedDate = corrected.Draft.Date;
        }
        invoice.Draft.Title = OwnInvoice.TitleFor(kind);
        invoice.Draft.Date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), Berlin.Zone).DateTime);
        invoice.Draft.DueDate = null;
        OwnInvoice.Recalculate(invoice.Draft);
        var created = _own.Create(invoice, call.User ?? "");
        OwnAnswer(call, created.Id);
    }

    /// <summary>
    /// One draft per row of an Excel file. The file's import is found by its name and headings; when several or none fit, the
    /// answer names the company's imports in <c>choose</c> and nothing is saved.
    /// </summary>
    private void Import(ApiCall call)
    {
        string code = (call.Query("company") ?? "").Trim();
        var company = SeenCompany(call, code);
        if (company is null)
        {
            Fail(call, 400, "noCompany", $"There is no company {code}.", ("company", code));
            return;
        }
        var profiles = company.Imports ?? [];
        string fileName = (call.Query("name") ?? "").Replace('\\', '/').Split('/')[^1].Trim();
        if (fileName.Length > 200) fileName = fileName[^200..];
        string wanted = (call.Query("profile") ?? "").Trim();
        void Refuse(int status, string profileName, EditorMessage reason)
        {
            _imports.Refused(company.Code, profileName, fileName, call.User ?? "", reason);
            Fail(call, status, reason.Code, reason.Text, reason.Args.Select(a => (a.Key, a.Value)).ToArray());
        }
        if (profiles.Count == 0)
        {
            Refuse(409, "", new("importNone", $"No Excel import is set up for {company.Name}.", ("company", company.Name)));
            return;
        }
        try
        {
            var fitting = wanted.Length > 0
                ? profiles.Where(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList()
                : InvoiceImport.Fitting(profiles, fileName, call.RawBody);
            if (fitting.Count != 1)
            {
                if (wanted.Length > 0) Refuse(404, "", new("importUnknown", $"{company.Name} has no import {wanted}.", ("company", company.Name), ("import", wanted)));
                else Respond(call, 200, new { choose = (fitting.Count > 1 ? fitting : profiles).Select(p => p.Name) });
                return;
            }
            var profile = fitting[0];
            var read = InvoiceImport.Read(profile, company, call.RawBody, customer => _own.BuyerVatId(company.Code, customer));
            if (read.Refused is { } refused)
            {
                Refuse(422, profile.Name, refused);
                return;
            }
            var replace = (call.Query("replace") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var saved = _own.Import(company.Code, profile.Name, fileName, call.RawBody, read.Invoices, replace, call.User ?? "",
                read.Errors.Count, read.Skipped.Count);
            Respond(call, 200, new
            {
                profile = profile.Name,
                created = saved.Created.Select(o => Row(o, false)),
                existing = saved.Existing.Select(e => Row(e.Invoice, e.Different)),
                skipped = read.Skipped.Select(Left),
                errors = read.Errors.Select(Left),
            });
        }
        catch (ExcelFileException ex)
        {
            Refuse(422, wanted, new(ex.Code, ex.Message));
        }

        static object Row(OwnInvoice o, bool different) => new
        {
            o.Id, number = o.IsIssued ? o.Number : o.AssignedNumber, buyer = BuyerOf(o), net = o.Draft.Totals.RemainingNet, gross = o.Draft.Totals.RemainingGross,
            o.Status, o.Version, different, warnings = Messages(o.Import?.Warnings ?? []),
        };
        static object Left(ImportRow r) => new { r.Row, r.Number, r.Buyer, reason = new { r.Reason.Code, text = r.Reason.Text, args = r.Reason.Args } };
    }

    /// <summary>Takes buyer, texts, contacts and the positions on the invoice; deductions and P2Plus links stay behind.</summary>
    private static void CopyFrom(OwnInvoice invoice, ReworkDraft from, AddressView buyer, string customerNo, string projectNo)
    {
        var copy = JsonSerializer.Deserialize<ReworkDraft>(JsonSerializer.Serialize(from, DraftStore.Json), DraftStore.Json)!;
        invoice.Buyer = new OwnBuyer { Name = buyer.Name, Street = buyer.Street, Postcode = buyer.Postcode, City = buyer.City, Country = buyer.Country, NameLines = buyer.NameLines };
        invoice.CustomerNo = customerNo;
        invoice.ProjectNo = projectNo;
        invoice.Draft = new ReworkDraft
        {
            YourOrder = copy.YourOrder,
            YourReference = copy.YourReference,
            CustomerOrderNo = copy.CustomerOrderNo,
            ContractNo = copy.ContractNo,
            TenderNo = copy.TenderNo,
            BuyerReference = copy.BuyerReference,
            BuyerEInvoiceAddress = copy.BuyerEInvoiceAddress,
            EInvoiceFormat = copy.EInvoiceFormat,
            VatCategory = copy.VatCategory,
            BuyerVatId = copy.BuyerVatId,
            VatNote = copy.VatNote,
            BuyerVatNote = copy.BuyerVatNote,
            SellerVatNote = copy.SellerVatNote,
            Subject = copy.Subject,
            Recipient = copy.Recipient,
            Initials = copy.Initials,
            OnSite = copy.OnSite,
            Contact = copy.Contact,
            CustomerContact = copy.CustomerContact,
            Positions = copy.Positions.Where(p => p.Included && p.Rule is null).Select((p, i) =>
            {
                p.Position = i + 1;
                p.Source = ReworkEngine.Manual;
                p.Edited = false;
                p.FixedNet = null;
                return p;
            }).ToList(),
        };
    }

    private void OwnAnswer(ApiCall call, string id)
    {
        if (SeenOwn(call, id) is not { } invoice)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {id}.");
            return;
        }
        var list = Companies();
        var company = list.FirstOrDefault(c => string.Equals(c.Code, invoice.Company, StringComparison.OrdinalIgnoreCase));
        var problems = company is null
            ? [CompanyGone(invoice.Company)]
            : P2PlusCompanies.PrintProblems(company.PrintingFor(invoice), list, SettingsFolder);
        if (company is not null && company.NumberPattern.Trim().Length == 0 && invoice.AssignedNumber.Length == 0 && !invoice.IsIssued)
            problems.Add(new("noRange", $"Company {company.Code} has no number range, so its invoices cannot be issued yet; set it on the Companies page.",
                ("company", company.Code)));
        Respond(call, 200, new
        {
            invoice,
            company = company is null ? null : new { company.Code, company.Name, company.NumberPattern },
            companyProblems = problems.Select(p => p.Text),
            companyMessages = Messages(problems),
            versions = _own.Versions(invoice.Id),
            xrechnungNeeds = XRechnungNeeds(invoice),
            p2plus = company is not null && P2PlusCompanies.HasP2Plus(company),
            may = new
            {
                write = May(call, EditorRoles.Write),
                issue = May(call, EditorRoles.Issue),
                editIssued = May(call, EditorRoles.EditIssued),
            },
        });
    }

    /// <summary>The terms the current version still needs for its XRechnung; empty when it has one or is a draft.</summary>
    private List<string> XRechnungNeeds(OwnInvoice invoice)
        => invoice.IsIssued && _own.File(invoice.Id, invoice.Issue, "xrechnung") is null
            && EInvoiceExport.Issued(_own.File(invoice.Id, invoice.Issue, "zugferd")) is { } issued ? EInvoiceExport.XRechnungNeeds(issued) : [];

    /// <summary>What a draft that says XRechnung still needs for it; nothing for another choice.</summary>
    private static List<EditorMessage> ChosenXRechnungProblems(OwnInvoice invoice, P2PlusCompany company)
    {
        if (invoice.Draft.EInvoiceFormat != EInvoiceExport.XRechnung) return [];
        var problems = InvoiceTerms.Of(invoice.Draft, invoice.View(), company.Seller, invoice)
            .Where(t => t is { Level: InvoiceTerms.XRechnung, Filled: false }).Select(t => Needed(t.Term)).ToList();
        if (invoice.Draft.BuyerEInvoiceAddress.Trim().Length > 0 && !EInvoiceExport.IsEInvoiceAddress(invoice.Draft.BuyerEInvoiceAddress))
            problems.Add(BadAddress());
        if (problems.Count > 0) problems.Insert(0, Chosen(invoice));
        return problems;
    }

    private static EditorMessage Chosen(OwnInvoice invoice) => invoice.Number.Length > 0 && invoice.IsIssued
        ? new("xrechnungChosenChange", "XRechnung is chosen but cannot be made yet, so nothing was saved.")
        : new("xrechnungChosen", "XRechnung is chosen but cannot be made yet, so nothing was issued. Fill in what is missing, or choose ZUGFeRD and add the XRechnung later.");

    private static EditorMessage Needed(string term) => new("xrechnung" + term, term switch
    {
        "BT-10" => "XRechnung needs the buyer reference or Leitweg-ID (BT-10).",
        "BT-42" => "XRechnung needs the phone number of your contact (BT-42).",
        "BT-43" => "XRechnung needs the e-mail address of your contact (BT-43).",
        "BT-49" => "XRechnung needs the buyer's e-invoice address (BT-49).",
        _ => $"XRechnung needs {term}.",
    });

    private static EditorMessage BadAddress()
        => new("xrechnungAddress", "The buyer's e-invoice address (BT-49) must be an e-mail address or a Leitweg-ID.");

    private OwnInvoice? OwnBody(ApiCall call)
    {
        try
        {
            if (JsonSerializer.Deserialize<OwnInvoice>(call.Body, DraftStore.Json) is { } invoice)
            {
                invoice.Id = (call.Query("id") ?? invoice.Id).Trim();
                if (!call.Scope!.All && (invoice.Company.Trim().Length > 0 && !call.Scope.Has(invoice.Company)
                                         || _own.Load(invoice.Id) is { } stored && !call.Scope.Has(stored.Company)))
                {
                    Fail(call, 404, "missing", $"There is no Hive BDC invoice {invoice.Id}.");
                    return null;
                }
                invoice.Draft ??= new ReworkDraft();
                invoice.Buyer ??= new OwnBuyer();
                OwnInvoice.Recalculate(invoice.Draft);
                if (invoice.Draft.Title.Trim().Length == 0) invoice.Draft.Title = OwnInvoice.TitleFor(invoice.Kind);
                return invoice;
            }
        }
        catch (JsonException)
        {
        }
        Respond(call, 400, new { error = "The invoice in the request could not be read." });
        return null;
    }

    private void RecalculateOwn(ApiCall call)
    {
        if (OwnBody(call) is { } invoice) Respond(call, 200, invoice.Draft);
    }

    private void SaveOwn(ApiCall call)
    {
        if (OwnBody(call) is not { } invoice) return;
        var problems = OwnInvoice.PositionProblems(invoice.Draft);
        if (!OwnInvoice.Kinds.Contains(invoice.Kind))
            problems.Add(new("kindUnknown", $"Unknown kind '{invoice.Kind}': invoice, prepayment or correction.", ("kind", invoice.Kind)));
        string owner = AttachmentStore.OwnerOfOwn(invoice.Id);
        problems.AddRange(_files.Check(owner, invoice.Draft));
        if (problems.Count > 0)
        {
            RespondProblems(call, 400, problems);
            return;
        }
        _files.Keep(owner, invoice.Draft);
        var (outcome, _) = _own.Save(invoice, invoice.Version, call.User ?? "");
        if (OwnRefused(call, outcome)) return;
        _files.Release(owner, invoice.Draft);
        OwnAnswer(call, invoice.Id);
    }

    private void DeleteOwn(ApiCall call)
    {
        string id = (call.Query("id") ?? "").Trim();
        switch (SeenOwn(call, id) is null ? OwnOutcome.Missing : _own.Delete(id))
        {
            case OwnOutcome.Done:
                _files.Drop(AttachmentStore.OwnerOfOwn(id));
                Respond(call, 200, new { deleted = true });
                break;
            case OwnOutcome.Issued: Fail(call, 405, "issuedNoDelete", "An issued invoice cannot be deleted; correct it with a correction invoice."); break;
            default: Fail(call, 404, "missing", $"There is no Hive BDC invoice {id}."); break;
        }
    }

    /// <summary>Answers the refusals every write shares; false when the write went through.</summary>
    private bool OwnRefused(ApiCall call, OwnOutcome outcome)
    {
        (int status, string code, string error) = outcome switch
        {
            OwnOutcome.Done => (0, "", ""),
            OwnOutcome.Missing => (404, "missing", "There is no such invoice."),
            OwnOutcome.Conflict => (409, "conflict", "This invoice was saved in another window. Reload it to see that version."),
            OwnOutcome.Issued => (409, "issued", "This invoice is issued: it is read only, and only a user with role Invoices.EditIssued can change it."),
            OwnOutcome.NotIssued => (409, "notIssued", "This invoice is not issued yet; save it as a draft."),
            OwnOutcome.RangeFull => (409, "rangeFull", "The company's number range is full; nothing was issued. Widen the counter on the Companies page."),
            OwnOutcome.Taken => (409, "numberTaken", "The number is already used by another invoice of this company; nothing was issued."),
            _ => (500, "internal", outcome.ToString()),
        };
        if (status == 0) return false;
        Fail(call, status, code, error);
        return true;
    }

    private (P2PlusCompany? Company, EditorMessage? Problem) OwnCompany(OwnInvoice invoice, string code)
    {
        var company = Companies().FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
        return company is null ? (null, CompanyGone(code)) : (company.PrintingFor(invoice), null);
    }

    private static EditorMessage CompanyGone(string code)
        => new("companyGone", $"The company {code} of this invoice no longer exists; add it again on the Companies page.", ("company", code));

    private static IEnumerable<object> Messages(IEnumerable<EditorMessage> problems) => problems.Select(p => new { p.Code, text = p.Text, args = p.Args });

    private void TermsOwn(ApiCall call)
    {
        if (OwnBody(call) is not { } invoice) return;
        if (SeenOwn(call, invoice.Id) is not { } stored)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {invoice.Id}.");
            return;
        }
        invoice.Import = stored.Import;
        invoice.AssignedNumber = stored.AssignedNumber;
        invoice.Number = stored.Number;
        invoice.Status = stored.Status;
        var (company, _) = OwnCompany(invoice, stored.Company);
        var seller = company is { Seller.Count: > 0 } ? new Dictionary<string, string>(company.Seller, StringComparer.OrdinalIgnoreCase) : null;
        Respond(call, 200, new { terms = InvoiceTerms.Shown(invoice.Draft, invoice.View(), seller, invoice) });
    }

    private void PreviewOwn(ApiCall call)
    {
        if (OwnBody(call) is not { } invoice) return;
        if (SeenOwn(call, invoice.Id) is not { } stored)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {invoice.Id}.");
            return;
        }
        invoice.Import = stored.Import;
        var (company, problem) = OwnCompany(invoice, stored.Company);
        if (company is null)
        {
            Respond(call, 422, new { error = problem, problems = new[] { problem } });
            return;
        }
        if (stored.IsIssued) invoice.Number = stored.Number;
        else invoice.Number = "";
        RespondPreview(call, Print(invoice.Draft, invoice.View(), new CompanyMatch(company, null)), stored.Company);
    }

    /// <summary>The print and the e-invoices of an invoice whose number is set. Null with the reasons when the print or ZUGFeRD fails.</summary>
    private (IssuedFiles? Files, List<EditorMessage> Problems, List<string> Warnings) Render(OwnInvoice invoice, P2PlusCompany company)
    {
        var view = invoice.View();
        var problems = invoice.IssueProblems();
        problems.AddRange(InvoiceLayout.Required(invoice.Draft, view));
        problems.AddRange(ChosenXRechnungProblems(invoice, company));
        if (problems.Count > 0) return (null, problems, []);
        var pdf = Print(invoice.Draft, view, new CompanyMatch(company, null));
        var warnings = pdf.Warnings.ToList();
        if (pdf.File is not { } printedPdf) return (null, pdf.Problems.Select(p => new EditorMessage("print", p, ("text", p))).ToList(), warnings);
        var seller = company.Seller.Count > 0 ? new Dictionary<string, string>(company.Seller, StringComparer.OrdinalIgnoreCase) : null;
        var attached = _files.Load(AttachmentStore.OwnerOfOwn(invoice.Id), invoice.Draft);
        var zugferd = EInvoiceExport.EInvoice(invoice.Draft, view, seller, EInvoiceExport.Zugferd, files: attached,
            carrier: () => invoice.Draft.EInvoiceFormat == EInvoiceExport.Zugferd ? pdf
                : Print(invoice.Draft.PrintedAs(EInvoiceExport.Zugferd), view, new CompanyMatch(company, null)));
        if (zugferd.File is not { Length: > 0 } zugferdPdf)
            return (null, [new("eInvoiceFailed", "The e-invoice check failed, so nothing was issued."),
                .. zugferd.Problems.Concat(zugferd.Warnings).Select(p => new EditorMessage("eInvoice", p, ("text", p)))], warnings);
        bool addressFits = invoice.Draft.BuyerEInvoiceAddress.Trim().Length == 0 || EInvoiceExport.IsEInvoiceAddress(invoice.Draft.BuyerEInvoiceAddress);
        var xrechnung = addressFits ? EInvoiceExport.EInvoice(invoice.Draft, view, seller, EInvoiceExport.XRechnung, files: attached)
            : new ExportResult(null, "", "", [BadAddress().Text], []);
        if (xrechnung.File is { Length: > 0 } made) return (new IssuedFiles(printedPdf, zugferdPdf, made, ""), [], warnings);
        var reasons = xrechnung.Problems.Concat(xrechnung.Warnings).ToList();
        if (invoice.Draft.EInvoiceFormat == EInvoiceExport.XRechnung)
            return (null, [Chosen(invoice), .. reasons.Select(p => new EditorMessage("eInvoice", p, ("text", p)))], warnings);
        return (new IssuedFiles(printedPdf, zugferdPdf, null, "XRechnung was not made: " + string.Join(" ", reasons)), [], warnings);
    }

    private async Task IssueOwn(ApiCall call, CancellationToken ct)
    {
        if (OwnBody(call) is not { } invoice) return;
        if (SeenOwn(call, invoice.Id) is not { } stored)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {invoice.Id}.");
            return;
        }
        if (stored.IsIssued)
        {
            OwnRefused(call, OwnOutcome.Issued);
            return;
        }
        invoice.Import = stored.Import;
        invoice.AssignedNumber = stored.AssignedNumber;
        var (company, problem) = OwnCompany(invoice, stored.Company);
        if (company is null)
        {
            Fail(call, 409, problem!.Code, problem.Text, problem.Args.Select(a => (a.Key, a.Value)).ToArray());
            return;
        }
        var list = Companies();
        var before = new List<EditorMessage>();
        if (company.NumberPattern.Trim().Length == 0 && invoice.AssignedNumber.Length == 0)
            before.Add(new("noRange", $"Company {company.Code} has no number range; set it on the Companies page.", ("company", company.Code)));
        before.AddRange(P2PlusCompanies.PrintProblems(company, list, SettingsFolder));
        before.AddRange(invoice.IssueProblems());
        before.AddRange(ChosenXRechnungProblems(invoice, company));
        if (invoice.Draft.Date is null) before.Add(new("dateMissing", "The invoice date is missing."));
        string owner = AttachmentStore.OwnerOfOwn(invoice.Id);
        before.AddRange(_files.Check(owner, invoice.Draft));
        if (before.Count > 0)
        {
            RespondProblems(call, 400, before);
            return;
        }
        _files.Keep(owner, invoice.Draft);
        var (outcome, ticket, _) = _own.BeginIssue(invoice.Id, invoice.Version, company.Code, company.NumberPattern, invoice.Draft.Date!.Value);
        if (OwnRefused(call, outcome)) return;
        using (ticket)
        {
            string number = ticket!.Number;
            if (P2PlusCompanies.HasP2Plus(company))
            {
                IReadOnlyList<InvoiceSummary> known;
                try
                {
                    known = await source.SearchAsync(number, 5, ct);
                }
                catch (P2PlusUnavailableException ex)
                {
                    Fail(call, 503, "issueP2PlusDown", $"P2Plus could not be asked whether {number} is free, so nothing was issued: {ex.Message}", ("number", number));
                    return;
                }
                if (known.Any(h => string.Equals(h.NumberPrinted, number, StringComparison.OrdinalIgnoreCase) || string.Equals(h.InvoiceNo, number, StringComparison.OrdinalIgnoreCase)))
                {
                    Fail(call, 409, "numberInP2Plus", $"The number {number} exists in P2Plus, so nothing was issued. Change the number range of {company.Name} on the Companies page.",
                        ("number", number), ("company", company.Name));
                    return;
                }
            }
            invoice.Number = number;
            var (files, problems, warnings) = Render(invoice, company);
            if (files is null)
            {
                RespondProblems(call, 422, problems, warnings);
                return;
            }
            ticket.Complete(invoice, files, call.User ?? "");
        }
        _files.Release(owner, invoice.Draft);
        OwnAnswer(call, invoice.Id);
    }

    /// <summary>Problems as English text and as codes with values, which the console translates.</summary>
    private static void RespondProblems(ApiCall call, int status, List<EditorMessage> problems, List<string>? warnings = null)
        => Respond(call, status, new
        {
            error = string.Join(" ", problems.Select(p => p.Text)),
            problems = problems.Select(p => p.Text),
            messages = Messages(problems),
            warnings = warnings ?? [],
        });

    private sealed class XRechnungRequest
    {
        public long Version { get; set; }
        public Dictionary<string, string>? Fields { get; set; }
    }

    private void AddXRechnung(ApiCall call)
    {
        XRechnungRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<XRechnungRequest>(call.Body, DraftStore.Json);
        }
        catch (JsonException)
        {
        }
        if (request is null)
        {
            Respond(call, 400, new { error = "The fields in the request could not be read." });
            return;
        }
        string id = (call.Query("id") ?? "").Trim();
        if (SeenOwn(call, id) is not { } invoice)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {id}.");
            return;
        }
        if (!invoice.IsIssued)
        {
            OwnRefused(call, OwnOutcome.NotIssued);
            return;
        }
        if (invoice.Version != request.Version || _own.File(id, invoice.Issue, "xrechnung") is not null)
        {
            OwnRefused(call, OwnOutcome.Conflict);
            return;
        }
        if (EInvoiceExport.Issued(_own.File(id, invoice.Issue, "zugferd")) is not { } issued)
        {
            Fail(call, 409, "xrechnungNoSource", "This version has no ZUGFeRD file to make the XRechnung from.");
            return;
        }
        var needs = EInvoiceExport.XRechnungNeeds(issued);
        var fields = (request.Fields ?? []).ToDictionary(f => f.Key, f => (f.Value ?? "").Trim());
        if (fields.Keys.FirstOrDefault(term => !needs.Contains(term)) is { } closed)
        {
            Fail(call, 400, "xrechnungClosed", $"{closed} is part of the issued invoice and cannot be changed here.", ("term", closed));
            return;
        }
        var problems = needs.Where(term => fields.GetValueOrDefault(term, "").Length == 0).Select(Needed).ToList();
        if (fields.GetValueOrDefault("BT-49", "") is { Length: > 0 } address && !EInvoiceExport.IsEInvoiceAddress(address)) problems.Add(BadAddress());
        if (problems.Count > 0)
        {
            RespondProblems(call, 422, problems);
            return;
        }
        var made = EInvoiceExport.XRechnungOf(issued, fields);
        if (made.File is not { Length: > 0 } xml)
        {
            RespondProblems(call, 422, made.Problems.Select(p => new EditorMessage("eInvoice", p, ("text", p))).ToList());
            return;
        }
        if (fields.TryGetValue("BT-10", out var reference)) invoice.Draft.BuyerReference = reference;
        if (fields.TryGetValue("BT-49", out var buyerAddress)) invoice.Draft.BuyerEInvoiceAddress = buyerAddress;
        if (fields.TryGetValue("BT-42", out var phone)) (invoice.Draft.Contact ??= new DraftContact()).Phone = phone;
        if (fields.TryGetValue("BT-43", out var email)) (invoice.Draft.Contact ??= new DraftContact()).Email = email;
        if (OwnRefused(call, _own.AddXRechnung(invoice, request.Version, xml, fields, call.User ?? ""))) return;
        OwnAnswer(call, id);
    }

    private sealed class ChangeRequest
    {
        public OwnInvoice? Invoice { get; set; }
        public string Reason { get; set; } = "";
    }

    private void ChangeIssued(ApiCall call)
    {
        ChangeRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<ChangeRequest>(call.Body, DraftStore.Json);
        }
        catch (JsonException)
        {
        }
        if (request?.Invoice is not { } invoice)
        {
            Respond(call, 400, new { error = "The change in the request could not be read." });
            return;
        }
        string reason = request.Reason.Trim();
        if (reason.Length == 0)
        {
            Fail(call, 400, "reasonMissing", "Say why the issued invoice changes; the reason is kept with the new version.");
            return;
        }
        invoice.Id = (call.Query("id") ?? invoice.Id).Trim();
        OwnInvoice.Recalculate(invoice.Draft);
        if (SeenOwn(call, invoice.Id) is not { } stored)
        {
            Fail(call, 404, "missing", $"There is no Hive BDC invoice {invoice.Id}.");
            return;
        }
        if (!stored.IsIssued)
        {
            OwnRefused(call, OwnOutcome.NotIssued);
            return;
        }
        if (stored.Version != invoice.Version)
        {
            OwnRefused(call, OwnOutcome.Conflict);
            return;
        }
        invoice.Import = stored.Import;
        var (company, problem) = OwnCompany(invoice, stored.Company);
        if (company is null)
        {
            Fail(call, 409, problem!.Code, problem.Text, problem.Args.Select(a => (a.Key, a.Value)).ToArray());
            return;
        }
        invoice.Number = stored.Number;
        string owner = AttachmentStore.OwnerOfOwn(invoice.Id);
        if (_files.Check(owner, invoice.Draft) is { Count: > 0 } attached)
        {
            RespondProblems(call, 400, attached);
            return;
        }
        // No Release here: an earlier version of the issued invoice still names the files this change drops.
        _files.Keep(owner, invoice.Draft);
        var (files, problems, warnings) = Render(invoice, company);
        if (files is null)
        {
            RespondProblems(call, 422, problems, warnings);
            return;
        }
        var (outcome, _) = _own.SaveChange(invoice, invoice.Version, files, call.User ?? "", reason);
        if (OwnRefused(call, outcome)) return;
        OwnAnswer(call, invoice.Id);
    }

    private void OwnVersion(ApiCall call)
    {
        string id = (call.Query("id") ?? "").Trim();
        if (!int.TryParse(call.Query("v"), out int v) || SeenOwn(call, id) is null || _own.Version(id, v) is not { } invoice)
        {
            Fail(call, 404, "noVersion", "There is no such version.");
            return;
        }
        Respond(call, 200, invoice);
    }

    private void OwnFile(ApiCall call)
    {
        string id = (call.Query("id") ?? "").Trim();
        string format = (call.Query("format") ?? "").Trim().ToLowerInvariant();
        if (!int.TryParse(call.Query("v"), out int v) || SeenOwn(call, id) is null || _own.Version(id, v) is not { } invoice)
        {
            Fail(call, 404, "noVersion", "There is no such version.");
            return;
        }
        var file = _own.File(id, v, format);
        if (file is null)
        {
            string why = _own.Versions(id).FirstOrDefault(x => x.Issue == v)?.Notes ?? "";
            Respond(call, 404, new { error = format is "pdf" or "zugferd" or "xrechnung" ? $"This version has no {format} file. {why}".Trim() : "Name the format: pdf, zugferd or xrechnung." });
            return;
        }
        string stem = EInvoiceExport.FileStem(invoice.View()) + (v > 1 ? $"-v{v}" : "");
        if (format == "xrechnung") call.RespondFile(file, "application/xml", stem + ".xml", inline: false);
        else call.RespondFile(file, "application/pdf", stem + (format == "zugferd" ? "-zugferd" : "") + ".pdf", inline: format == "pdf");
    }
}