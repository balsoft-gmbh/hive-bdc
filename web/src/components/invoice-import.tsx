"use client";
import Link from "next/link";
import { useRef, useState } from "react";
import { FileSpreadsheet, LoaderCircle, Stamp } from "lucide-react";
import { useT } from "@/components/i18n";
import { problemText, type ApiProblem } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import { isImported, money, type ImportAnswer, type ImportedInvoice, type OwnAnswer } from "@/lib/p2pluslogic";
import { Notice } from "./notice";

type Props = { company: { code: string; name: string }; canIssue: boolean; drop: boolean; onChanged: () => void };

/**
 * The monthly Excel file as invoices: one draft per row (POST /invoices/import). When the service cannot tell which
 * import the file is, the clerk picks it; "Issue all" issues the drafts one by one, so one refusal stops no other.
 * Without `drop` only the result of the last file is left.
 */
export function InvoiceImport({ company, canIssue, drop, onChanged }: Props) {
  const { t, language, error: message } = useT();
  const input = useRef<HTMLInputElement>(null);
  const [over, setOver] = useState(false);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const [choose, setChoose] = useState<string[]>([]);
  const [answer, setAnswer] = useState<ImportAnswer | null>(null);
  const [issued, setIssued] = useState<Record<string, true | string>>({});

  const send = async (f: File, profile = "", replace = "") => {
    setBusy("read");
    setError("");
    setChoose([]);
    if (!replace) setAnswer(null);
    setIssued({});
    setFile(f);
    try {
      const query = new URLSearchParams({ company: company.code, name: f.name });
      if (profile) query.set("profile", profile);
      if (replace) query.set("replace", replace);
      const a = await api<ImportAnswer | { choose: string[] }>(`/invoices/import?${query}`, {
        method: "POST",
        body: f,
        headers: { "Content-Type": "application/octet-stream" },
      });
      if (!isImported(a)) setChoose(a.choose);
      else {
        setAnswer(a);
        onChanged();
      }
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy("");
      if (input.current) input.current.value = "";
    }
  };

  const drafts = answer ? [...answer.created, ...answer.existing].filter((r) => r.status !== "issued" && issued[r.id] !== true) : [];

  const issueAll = async () => {
    if (!window.confirm(t("import.confirmIssue", { count: drafts.length, company: company.name || company.code }))) return;
    setBusy("issue");
    for (const row of drafts) {
      let result: true | string = true;
      try {
        const id = encodeURIComponent(row.id);
        const { invoice } = await api<OwnAnswer>(`/invoices/own?id=${id}`);
        await api(`/invoices/own/issue?id=${id}`, { method: "POST", body: JSON.stringify(invoice) });
      } catch (e) {
        const body = e instanceof ApiError ? (e.body as { messages?: ApiProblem[] } | null) : null;
        result = body?.messages?.length ? body.messages.map((m) => problemText(language, m)).join(" ") : message(e);
      }
      setIssued((all) => ({ ...all, [row.id]: result }));
    }
    setBusy("");
    onChanged();
  };

  const invoiceRow = (row: ImportedInvoice, existing: boolean) => {
    const result = issued[row.id];
    const done = result === true || row.status === "issued";
    return (
      <tr key={row.id}>
        <td>
          <Link href={`/invoices/own/?id=${encodeURIComponent(row.id)}`}>
            <strong>{row.number}</strong>
          </Link>
        </td>
        <td>{row.buyer}</td>
        <td className="num">{money(row.net)}</td>
        <td className="num">{money(row.gross)}</td>
        <td>
          <span className={`badge ${done ? "green" : "amber"}`}>{done ? t("state.issued") : t("state.draft")}</span>
        </td>
        <td>
          {existing && <div>{row.different ? t("import.different") : t("import.same")}</div>}
          {existing && row.different && !done && answer && file && (
            <button className="button secondary small" disabled={!!busy} onClick={() => void send(file, answer.profile, row.number)}>
              {t("import.replace", { number: row.number })}
            </button>
          )}
          {!done && row.warnings.map((w, i) => <div key={i}>{problemText(language, w)}</div>)}
          {typeof result === "string" && <div className="import-failed">{t("import.notIssued", { reason: result })}</div>}
        </td>
      </tr>
    );
  };

  const left = answer ? [...answer.errors.map((r) => ({ ...r, error: true })), ...answer.skipped.map((r) => ({ ...r, error: false }))] : [];

  if (!drop && !answer) return null;
  return (
    <section className="invoice-import" aria-label={t("import.title")}>
      {drop && (
        <>
          <p className="import-or">{t("import.or")}</p>
          <div
            className={`drop-zone${over ? " over" : ""}`}
            onDragOver={(e) => {
              e.preventDefault();
              setOver(true);
            }}
            onDragLeave={() => setOver(false)}
            onDrop={(e) => {
              e.preventDefault();
              setOver(false);
              if (!busy && e.dataTransfer.files[0]) void send(e.dataTransfer.files[0]);
            }}
          >
            {busy ? <LoaderCircle className="spin" size={18} strokeWidth={1.75} /> : <FileSpreadsheet size={18} strokeWidth={1.75} />}
            <span aria-live="polite">{busy === "read" ? t("import.reading") : busy === "issue" ? t("import.issuing") : t("import.drop")}</span>
            <button type="button" className="button secondary" disabled={!!busy} onClick={() => input.current?.click()}>
              {t("import.chooseFile")}
            </button>
            <input
              ref={input}
              type="file"
              accept=".xlsx"
              aria-label={t("import.file")}
              className="sr-only"
              tabIndex={-1}
              onChange={(e) => e.target.files?.[0] && void send(e.target.files[0])}
            />
          </div>
        </>
      )}
      {error && <Notice kind="error">{error}</Notice>}
      {choose.length > 0 && file && (
        <Notice kind="warn">
          <div>{t("import.which", { file: file.name })}</div>
          <div className="import-choices">
            {choose.map((name) => (
              <button key={name} className="button secondary small" disabled={!!busy} onClick={() => void send(file, name)}>
                {name}
              </button>
            ))}
          </div>
        </Notice>
      )}
      {answer && file && (
        <div className="import-result">
          <div className="import-head">
            <div>
              <h2>{t("import.result", { file: file.name })}</h2>
              <p className="muted small">
                {t("import.counts", {
                  created: answer.created.length,
                  existing: answer.existing.length,
                  errors: answer.errors.length,
                  skipped: answer.skipped.length,
                })}
              </p>
            </div>
            <div className="import-choices">
              <button className="button secondary" disabled={!!busy} onClick={() => setAnswer(null)}>
                {t("import.close")}
              </button>
              {canIssue && drafts.length > 0 && (
                <button className="button secondary" disabled={!!busy} onClick={() => void issueAll()}>
                  <Stamp size={15} /> {t("import.issueAll", { count: drafts.length })}
                </button>
              )}
            </div>
          </div>
          {answer.created.length + answer.existing.length > 0 && (
            <div className="table-scroll">
              <table className="editor-table">
                <thead>
                  <tr>
                    <th>{t("list.colInvoice")}</th>
                    <th>{t("list.colCustomer")}</th>
                    <th className="num">{t("own.net")}</th>
                    <th className="num">{t("list.colGross")}</th>
                    <th>{t("list.colState")}</th>
                    <th>{t("import.note")}</th>
                  </tr>
                </thead>
                <tbody>
                  {answer.created.map((r) => invoiceRow(r, false))}
                  {answer.existing.map((r) => invoiceRow(r, true))}
                </tbody>
              </table>
            </div>
          )}
          {left.length > 0 && (
            <>
              <h3>{t("import.left")}</h3>
              <ul className="import-left">
                {left.map((r) => (
                  <li key={r.row} className={r.error ? "import-failed" : "muted"}>
                    {t("import.row", { row: r.row })} {[r.number, r.buyer].filter(Boolean).join(" · ")}: {problemText(language, r.reason)}
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
    </section>
  );
}