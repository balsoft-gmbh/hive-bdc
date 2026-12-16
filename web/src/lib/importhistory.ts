import type { MessageKey } from "../i18n";

// The history of everything that came in (design 2026-12-16-one-import-history.md): Excel files and P2Plus invoices from
// the invoice API, documents of the ERP and of inbound flows from the service, as one list by time.

type Reason = { code: string; text: string; args?: Record<string, string> };

/** An Excel file or a P2Plus invoice. The counts are null where they were not kept; drafts and issued are the ones of now. */
export type InvoiceImport = {
  id: number;
  source: "excel" | "p2plus";
  subject: string;
  profile: string;
  company: string;
  at: string;
  by: string;
  uploadId: number;
  created: number | null;
  existing: number | null;
  errors: number | null;
  skipped: number | null;
  drafts: number | null;
  issued: number | null;
  reason: Reason | null;
};

/** A document with its newest step; source names the document system of an inbound flow, empty for the ERP. */
export type ImportedDocument = {
  id: number;
  at: string;
  documentId: string;
  documentNumber?: string | null;
  documentType?: string | null;
  dataAreaId?: string | null;
  input: string;
  source: string;
  step: string;
  state: string;
  message: string;
};

export const RESULTS = ["done", "incomplete", "open", "failed"] as const;
export type ImportResult = (typeof RESULTS)[number];

export type ImportRow = {
  id: string;
  at: string;
  /** "excel", "p2plus", "erp", or the name of a document system. */
  source: string;
  document: string;
  detail: string;
  href: string | null;
  company: string;
  result: ImportResult;
  /** null: the service itself; empty: not known. */
  by: string | null;
  lines: [MessageKey, Record<string, string>][];
  reason: Reason | null;
  message: string;
};

type Named = { code: string; name: string };

/** The code of the company a document names by code or by name; anything else stays as the document has it. */
export function companyCode(named: string, companies: Named[]): string {
  const same = (a: string) => a.trim() !== "" && a.trim().toLowerCase() === named.trim().toLowerCase();
  return companies.find((c) => same(c.code) || same(c.name))?.code ?? named;
}

function ofExcel(i: InvoiceImport): Pick<ImportRow, "result" | "lines"> {
  if (i.reason) return { result: "failed", lines: [] };
  const now: ImportRow["lines"][number] = [
    i.created === null ? "history.invoices" : "history.now",
    { drafts: String(i.drafts ?? 0), issued: String(i.issued ?? 0) },
  ];
  if (i.created === null) return { result: "done", lines: [now] };
  const lines: ImportRow["lines"] = [["history.made", { count: String(i.created) }]];
  for (const name of ["existing", "errors", "skipped"] as const) if (i[name]) lines.push([`history.${name}`, { count: String(i[name]) }]);
  if (i.created > 0 && (i.issued || i.drafts !== i.created)) lines.push(now);
  return { result: i.errors || i.created + (i.existing ?? 0) === 0 ? "incomplete" : "done", lines };
}

const stateOf = (d: ImportedDocument): ImportResult =>
  d.state !== "ok" ? (d.state === "waiting" ? "open" : "failed") : d.step === "done" ? "done" : "open";

export const stepsLink = (documentId: string, company = "") =>
  `/history/?document=${encodeURIComponent(documentId)}${company ? `&company=${encodeURIComponent(company)}` : ""}`;

/** Both lists as one, newest first. */
export function importRows(imports: InvoiceImport[], documents: ImportedDocument[], companies: Named[]): ImportRow[] {
  const rows: ImportRow[] = imports.map((i) => ({
    id: `i${i.id}`,
    at: i.at,
    source: i.source,
    document: i.subject,
    detail: i.profile,
    href: i.source === "p2plus" ? `/invoices/p2plus/?no=${encodeURIComponent(i.subject)}` : i.uploadId ? `/invoices/?upload=${i.uploadId}` : null,
    company: i.company,
    by: i.by,
    reason: i.reason,
    message: "",
    ...(i.source === "excel" ? ofExcel(i) : { result: "done" as const, lines: [["history.saved", {}]] as ImportRow["lines"] }),
  }));
  for (const d of documents)
    rows.push({
      id: `d${d.id}`,
      at: d.at,
      source: d.source || "erp",
      document: d.documentNumber || d.input || d.documentId,
      detail: d.documentType ?? "",
      href: stepsLink(d.documentId, d.dataAreaId ?? ""),
      company: companyCode(d.dataAreaId ?? "", companies),
      result: stateOf(d),
      by: null,
      lines: [],
      reason: null,
      message: d.message,
    });
  return rows.sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
}

/** The values of a column that has a choice of them, each once, in order. */
export const choices = (values: string[], also = "") => [...new Set([...values, also])].filter(Boolean).sort((a, b) => a.localeCompare(b));