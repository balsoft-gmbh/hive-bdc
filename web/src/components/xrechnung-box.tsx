"use client";
import { useState } from "react";
import { FilePlus2 } from "lucide-react";
import { useT } from "@/components/i18n";
import { problemText, type ApiProblem } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import type { OwnAnswer } from "@/lib/p2pluslogic";
import { Bt } from "./bt-fields";
import { Notice } from "./notice";

const LABELS = { "BT-10": "own.buyerReference", "BT-49": "own.buyerAddress", "BT-42": "term.BT-42", "BT-43": "term.BT-43" } as const;

/** Makes the XRechnung of an issued invoice that has none: only the terms it still needs are open, the rest stays as issued. */
export function XRechnungBox({ answer, onMade, onClose }: { answer: OwnAnswer; onMade: (a: OwnAnswer) => void; onClose: () => void }) {
  const { t, language, error: message } = useT();
  const { invoice, may } = answer;
  const needs = answer.xrechnungNeeds ?? [];
  const d = invoice.draft;
  const [fields, setFields] = useState<Record<string, string>>({
    "BT-10": d.buyerReference ?? "",
    "BT-42": d.contact?.phone ?? "",
    "BT-43": d.contact?.email ?? "",
    "BT-49": d.buyerEInvoiceAddress ?? "",
  });
  const [problems, setProblems] = useState<ApiProblem[]>([]);
  const [busy, setBusy] = useState(false);

  const make = async () => {
    setBusy(true);
    setProblems([]);
    try {
      const body = { version: invoice.version, fields: Object.fromEntries(needs.map((term) => [term, fields[term] ?? ""])) };
      onMade(await api<OwnAnswer>(`/invoices/own/xrechnung?id=${encodeURIComponent(invoice.id)}`, { method: "POST", body: JSON.stringify(body) }));
    } catch (e) {
      const listed = e instanceof ApiError ? (e.body as { messages?: ApiProblem[] } | null)?.messages : undefined;
      setProblems(listed?.length ? listed : [{ text: message(e) }]);
      setBusy(false);
    }
  };

  return (
    <section className="panel editor-panel xrechnung-box" aria-label={t("own.xrechnungMake")}>
      <h2>{t("own.xrechnungMake")}</h2>
      <p className="muted small">{t(!may.issue ? "own.xrechnungNoRight" : needs.length ? "own.xrechnungHint" : "own.xrechnungHintNone")}</p>
      <form
        onSubmit={(e) => {
          e.preventDefault();
          void make();
        }}
      >
        {may.issue && needs.length > 0 && (
          <div className="editor-grid">
            {needs.map((term, i) => (
              <label className="field" key={term}>
                <span>
                  {term in LABELS ? t(LABELS[term as keyof typeof LABELS]) : term} <Bt term={term} />
                </span>
                <input autoFocus={i === 0} value={fields[term] ?? ""} onChange={(e) => setFields({ ...fields, [term]: e.target.value })} />
              </label>
            ))}
          </div>
        )}
        {problems.length > 0 && (
          <Notice kind="error">
            <div>
              {problems.map((p, i) => (
                <div key={i}>{problemText(language, p)}</div>
              ))}
            </div>
          </Notice>
        )}
        <div className="position-actions">
          <button type="button" className="button secondary" onClick={onClose}>
            {t("common.cancel")}
          </button>
          {may.issue && (
            <button className="button primary" disabled={busy || needs.some((term) => !fields[term]?.trim())}>
              <FilePlus2 size={15} /> {busy ? t("own.xrechnungMaking") : t("own.xrechnungMake")}
            </button>
          )}
        </div>
      </form>
    </section>
  );
}