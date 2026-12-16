using System.Globalization;
using Balsoft.Hive.BDC.Connectors;
using Balsoft.Hive.BDC.Storage;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The history as one line per document, and what of it a person limited to some companies sees (design
/// 2026-12-16-one-import-history.md). A caller without a limit, the desktop app and the Azure instance see everything.
/// </summary>
public sealed partial class LocalStatusServer
{
    private const int MostSteps = 5000;
    private const int MostDocuments = 500;

    /// <summary>A search finds the steps of at most this many documents (<see cref="IStateStore.Events"/>).</summary>
    private const int MostFound = 20;

    private static bool Limited(ApiCall call) => call.Scope is { All: false };

    /// <summary>
    /// The steps newest first, each with the company of its arrival. The company is known only once the document was read,
    /// so the steps before that take it from the later ones, but never from another arrival of the same file.
    /// </summary>
    private static List<(DocumentEvent Step, string? Company)> WithCompany(IEnumerable<DocumentEvent> events)
    {
        var known = new Dictionary<(string, string), string>();
        var steps = new List<(DocumentEvent, string?)>();
        foreach (var e in events.OrderByDescending(e => e.Id))
        {
            var arrival = (e.DocumentId, e.Input);
            if (e.Step is EventSteps.Done or EventSteps.Failed) known.Remove(arrival);
            if (e.DataAreaId is { Length: > 0 } company) known[arrival] = company;
            steps.Add((e, known.GetValueOrDefault(arrival)));
        }
        return steps;
    }

    /// <summary>The steps the caller may see, newest first. A limited person does not see a step whose company is unknown.</summary>
    private static List<(DocumentEvent Step, string? Company)> Seen(ApiCall call, IEnumerable<DocumentEvent> events)
        => WithCompany(events).Where(s => !Limited(call) || s.Company is { } company && call.Scope!.Has(company)).ToList();

    private IReadOnlyList<DocumentEvent> SeenSteps(ApiCall call, string? search, int limit, bool exact)
        => Limited(call)
            ? Seen(call, _ledger.Events(search, MostSteps, exact)).Take(limit).Select(s => s.Step).Reverse().ToList()
            : _ledger.Events(search, limit, exact);

    private IEnumerable<DocumentEvent> SeenAttention(ApiCall call, int limit)
        => Limited(call)
            ? _ledger.Attention(1000).Where(e => e.DataAreaId is { } company && call.Scope!.Has(company)).Take(limit)
            : _ledger.Attention(limit);

    /// <summary>The counts are those of the whole service; the last exports only those of the caller's companies.</summary>
    private ExportLedger.MetricsSnapshot SeenMetrics(ApiCall call, int recent)
    {
        if (!Limited(call)) return _ledger.Metrics(recent);
        var all = _ledger.Metrics(MostSteps);
        return all with { Recent = all.Recent.Where(e => e.DataAreaId is { } company && call.Scope!.Has(company)).Take(recent).ToList() };
    }

    /// <summary>The technical log names documents and users of every company, so a limited person does not get it.</summary>
    private static readonly object NoLog = new
    {
        lines = Array.Empty<string>(), note = "The technical log names documents of every company. Only a person who sees every company can read it.",
    };

    /// <summary>Whether the caller may put the document back: the files lying in the error folder are those of its newest arrival.</summary>
    private bool MayRetry(ApiCall call, string documentId)
        => !Limited(call) || documentId.Trim().Length > 0
            && WithCompany(_ledger.Events(documentId, MostSteps, exact: true)).FirstOrDefault().Company is { } company && call.Scope!.Has(company);

    /// <summary>
    /// GET /history/documents?search=&amp;limit=: one line per document with its newest step, newest first. "source" is the
    /// document system of an inbound flow, empty for a document the ERP handed over; "at" has the offset of this machine.
    /// </summary>
    private object ImportedDocuments(ApiCall call)
    {
        string search = (call.Query("search") ?? "").Trim();
        int limit = int.TryParse(call.Query("limit"), out int n) ? Math.Clamp(n, 1, MostDocuments) : MostDocuments;
        var events = _ledger.Events(search, MostSteps);
        var steps = Seen(call, events);
        var company = steps.Where(s => s.Company is not null).GroupBy(s => s.Step.DocumentId).ToDictionary(g => g.Key, g => g.First().Company!);
        var documents = steps
            .GroupBy(s => (s.Step.DocumentId, Company: s.Company ?? company.GetValueOrDefault(s.Step.DocumentId) ?? ""))
            .Select(g => (g.Key.Company, Newest: g.First().Step, Steps: g.Select(s => s.Step).ToList()))
            .ToList();
        var systems = SourceCatalog.Describe(ConnectorRegistry.BuiltIn(), new SourceRuntime(Snapshot(), _log)).Select(s => s.Descriptor).ToList();
        return new
        {
            more = documents.Count > limit || events.Count >= MostSteps
                || search.Length > 0 && events.Select(e => e.DocumentId).Distinct().Count() >= MostFound,
            documents = documents.Take(limit).Select(d => new
            {
                id = d.Newest.Id,
                at = WithOffset(d.Newest.At),
                documentId = d.Newest.DocumentId,
                documentNumber = d.Steps.Select(s => s.DocumentNumber).FirstOrDefault(v => v is { Length: > 0 }),
                documentType = d.Steps.Select(s => s.DocumentType).FirstOrDefault(v => v is { Length: > 0 }),
                dataAreaId = d.Company,
                input = d.Newest.Input,
                source = systems.FirstOrDefault(s => d.Newest.Input == $"{s.Name} {s.RecordNoun} {d.Newest.DocumentId}")?.Name ?? "",
                step = d.Newest.Step,
                state = d.Newest.State,
                message = d.Newest.Message,
            }).ToArray(),
        };
    }

    /// <summary>The stores keep the machine's own time without an offset; the invoice history is in UTC, and the page sorts both together.</summary>
    private static string WithOffset(string? at)
        => DateTime.TryParseExact(at, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
            : at ?? "";
}