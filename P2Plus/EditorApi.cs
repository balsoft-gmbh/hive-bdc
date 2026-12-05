using System.Text.Json;
using Balsoft.Hive.BDC.Hosting;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// The P2Plus editor's API, behind the host's own access check:
///   GET    /p2plus/status            licence and database state
///   GET    /p2plus/invoices?q=&amp;top=  search
///   GET    /p2plus/invoice?no=       printed invoice and the saved draft (or the proposed rework)
///   POST   /p2plus/recalculate?no=   totals for an edited draft, nothing saved
///   PUT    /p2plus/draft?no=         save (409 when another window saved first)
///   DELETE /p2plus/draft?no=         drop the saved draft
///   GET    /p2plus/pdf?no=           the saved rework as PDF (Hive BDC's Word invoice, drawn by its renderer)
///   GET    /p2plus/check?no=         what stops or warns for the PDF, ZUGFeRD and XRechnung
///   GET    /p2plus/einvoice?no=&amp;format=zugferd|xrechnung   the e-invoice file of the saved rework
///   GET    /p2plus/reference?no=&amp;which=   an earlier printed version from the reference folder
/// Every route but status answers 403 when the licence lacks feature p2plus. P2Plus itself is only read.
/// </summary>
public sealed class EditorApi(IP2PlusSource source, DraftStore drafts, Func<bool> licensed, P2PlusOptions? options = null)
{
    private readonly P2PlusOptions _options = options ?? new P2PlusOptions();

    public async Task<bool> TryRoute(ApiCall call, CancellationToken ct)
    {
        if (!call.Path.StartsWith("/p2plus/", StringComparison.Ordinal)) return false;
        try
        {
            if ((call.Method, call.Path) == ("GET", "/p2plus/status"))
            {
                await Status(call, ct);
                return true;
            }
            if (!licensed())
            {
                Respond(call, 403, new { error = "The licence does not include the P2Plus editor (feature p2plus)." });
                return true;
            }
            switch ((call.Method, call.Path))
            {
                case ("GET", "/p2plus/invoices"): await Search(call, ct); break;
                case ("GET", "/p2plus/invoice"): await Invoice(call, ct); break;
                case ("POST", "/p2plus/recalculate"): await Recalculate(call, ct); break;
                case ("PUT", "/p2plus/draft"): await Save(call, ct); break;
                case ("DELETE", "/p2plus/draft"): Drop(call); break;
                case ("GET", "/p2plus/pdf"): await Pdf(call, ct); break;
                case ("GET", "/p2plus/check"): await Check(call, ct); break;
                case ("GET", "/p2plus/einvoice"): await Export(call, ct); break;
                case ("GET", "/p2plus/reference"): Reference(call); break;
                default: Respond(call, 404, new { error = "Not found." }); break;
            }
        }
        catch (P2PlusUnavailableException ex)
        {
            Respond(call, 503, new { error = ex.Message });
        }
        return true;
    }

    private async Task Status(ApiCall call, CancellationToken ct)
    {
        bool isLicensed = licensed();
        string database = "unchecked";
        string? problem = null;
        if (isLicensed)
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
        var hits = await source.SearchAsync(call.Query("q") ?? "", top, ct);
        var saved = drafts.SavedInvoices();
        Respond(call, 200, hits.Select(h => new
        {
            h.InvoiceNo, h.NumberPrinted, h.Kind, h.Date, h.Customer, h.ProjectNo, h.Gross, hasDraft = saved.Contains(h.InvoiceNo),
        }));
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
        Respond(call, 200, new
        {
            printed, draft, saved = stored?.Draft is not null, savedAt = stored?.SavedAt, warning,
            sellerMissing = _options.SellerFor(printed.Plant) is null, references = References(printed.InvoiceNo),
        });
    }

    private async Task Recalculate(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        Respond(call, 200, draft);
    }

    private async Task Save(ApiCall call, CancellationToken ct)
    {
        if (await Printed(call, ct) is not { } loaded) return;
        if (Body(call) is not { } draft) return;
        draft.InvoiceNo = loaded.Printed.InvoiceNo;
        draft.OrderNo = loaded.Printed.OrderKey;
        if (ReworkEngine.CheckPositions(draft, loaded.Printed) is { Count: > 0 } problems)
        {
            Respond(call, 400, new { error = string.Join(" ", problems), problems });
            return;
        }
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        var result = drafts.Save(draft, draft.Version);
        if (!result.Saved)
        {
            Respond(call, 409, new { error = "This invoice was saved in another window. Reload it to see that version.", version = result.Version });
            return;
        }
        Respond(call, 200, draft);
    }

    private async Task Pdf(ApiCall call, CancellationToken ct)
    {
        if (await Saved(call, ct) is not { } s) return;
        var result = EInvoiceExport.Pdf(s.Draft, s.Printed, _options.SellerFor(s.Printed.Plant));
        if (result.File is { } pdf) call.RespondFile(pdf, result.ContentType, result.FileName, inline: true);
        else Respond(call, 422, new { error = string.Join(" ", result.Problems), result.Problems, result.Warnings });
    }

    private async Task Check(ApiCall call, CancellationToken ct)
    {
        if (await Saved(call, ct) is not { } s) return;
        var seller = _options.SellerFor(s.Printed.Plant);
        object Of(string format)
        {
            var r = EInvoiceExport.EInvoice(s.Draft, s.Printed, seller, format, produce: false);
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
        var result = EInvoiceExport.EInvoice(s.Draft, s.Printed, _options.SellerFor(s.Printed.Plant), format);
        if (result.File is { Length: > 0 } file) call.RespondFile(file, result.ContentType, result.FileName, inline: false);
        else Respond(call, 422, new { error = string.Join(" ", result.Problems), result.Problems, result.Warnings });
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

    private void Reference(ApiCall call)
    {
        string no = (call.Query("no") ?? "").Trim();
        string which = (call.Query("which") ?? "").Trim();
        string folder = _options.ReferenceFolder;
        if (!SafeName(no) || (which.Length > 0 && !SafeName(which)))
        {
            Respond(call, 400, new { error = "Invoice number or version not allowed." });
            return;
        }
        string root = folder.Length == 0 ? "" : Path.GetFullPath(folder);
        string file = root.Length == 0 ? "" : Path.GetFullPath(Path.Combine(root, which.Length == 0 ? $"{no}.pdf" : $"{no}.{which}.pdf"));
        if (root.Length == 0 || !file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
        {
            Respond(call, 404, new { error = $"No earlier printed version of {no} is stored." });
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
            Respond(call, 409, new { error = "Save the invoice first: the PDF and the e-invoice are made from the saved version." });
            return null;
        }
        ReworkEngine.Recalculate(draft, loaded.Printed.Gross);
        return (loaded.Printed, draft);
    }

    private void Drop(ApiCall call)
    {
        string no = (call.Query("no") ?? "").Trim();
        if (no.Length == 0)
        {
            Respond(call, 400, new { error = "Name the invoice with ?no=." });
            return;
        }
        Respond(call, 200, new { deleted = drafts.Delete(no) });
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
        var record = await source.LoadAsync(no, ct);
        if (record is null)
        {
            Respond(call, 404, new { error = $"P2Plus has no invoice {no}." });
            return null;
        }
        var printed = P2PlusInvoiceMapper.Map(record);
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
}
