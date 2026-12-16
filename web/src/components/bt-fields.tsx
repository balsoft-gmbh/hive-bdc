"use client";
import Link from "next/link";
import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import { Tags } from "lucide-react";
import { Notice } from "@/components/notice";
import { useT } from "@/components/i18n";
import type { MessageKey } from "@/i18n";
import { api } from "@/lib/api";
import { btLook, btPanel, btValue, type BtTerm } from "@/lib/p2pluslogic";

// The "Show BT fields" button of the draft pages: the EN 16931 term each field becomes and which are mandatory. Terms,
// values and rules come from the service (P2Plus/InvoiceTerms.cs), which takes them from the export itself.

const STORE = "hivebdc.showBt";

type BtState = { on: boolean; terms: Record<string, BtTerm>; error: string };

const Context = createContext<BtState>({ on: false, terms: {}, error: "" });

const termKey = (term: string) => `term.${term}` as MessageKey;

/** The button's state, kept in this browser, and the terms of the draft on screen; only the newest answer is taken. */
export function useBtFields(path: string, body: unknown) {
  const { error: message } = useT();
  const [on, setOn] = useState(false);
  const [terms, setTerms] = useState<Record<string, BtTerm>>({});
  const [error, setError] = useState("");
  const run = useRef(0);
  const sent = body ? JSON.stringify(body) : "";
  useEffect(() => {
    try {
      setOn(localStorage.getItem(STORE) === "1");
    } catch {
      // Storage can be blocked; the tags then start hidden.
    }
  }, []);
  useEffect(() => {
    if (!on || !sent) return;
    const mine = ++run.current;
    const timer = setTimeout(async () => {
      try {
        const answer = await api<{ terms: BtTerm[] }>(path, { method: "POST", body: sent });
        if (mine !== run.current) return;
        setTerms(Object.fromEntries(answer.terms.map((one) => [one.term, one])));
        setError("");
      } catch (e) {
        if (mine !== run.current) return;
        setTerms({});
        setError(message(e));
      }
    }, 300);
    return () => clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on, path, sent]);
  const change = (next: boolean) => {
    setOn(next);
    try {
      localStorage.setItem(STORE, next ? "1" : "0");
    } catch {
      // As above.
    }
  };
  return { on, terms, error, change };
}

export function BtProvider({ bt, children }: { bt: BtState; children: ReactNode }) {
  return <Context.Provider value={bt}>{children}</Context.Provider>;
}

function Tag({ term, state }: { term: string; state?: BtTerm }) {
  const { t } = useT();
  const look = btLook(state);
  const meaning = look.meaning ? `: ${t(`bt.${look.meaning}`)}${state?.rule ? ` (${state.rule})` : ""}` : "";
  return (
    <span className={look.className} title={`${term} ${t(termKey(term))}${meaning}`}>
      {term}
      {look.mark}
    </span>
  );
}

/** The terms a field becomes; without a term the field is only printed. */
export function Bt({ term }: { term?: string | string[] }) {
  const { on, terms } = useContext(Context);
  const { t } = useT();
  if (!on) return null;
  if (!term)
    return (
      <span className="bt-print" title={t("bt.printNote")}>
        {t("bt.print")}
      </span>
    );
  return (
    <span className="bt-tags">
      {[term].flat().map((one) => (
        <Tag key={one} term={one} state={terms[one]} />
      ))}
    </span>
  );
}

export function BtBar({ bt }: { bt: ReturnType<typeof useBtFields> }) {
  const { t } = useT();
  const sample = (className: string, label: string, meaning: string) => (
    <span>
      <span className={className}>{label}</span> {meaning}
    </span>
  );
  // With XRechnung chosen its fields are mandatory, so nothing on the page is "only for XRechnung".
  const onlyXRechnung = Object.values(bt.terms).length === 0 || Object.values(bt.terms).some((one) => one.level === "xrechnung");
  return (
    <>
      <div className="bt-bar">
        <button type="button" className="button secondary" aria-pressed={bt.on} onClick={() => bt.change(!bt.on)}>
          <Tags size={15} /> {t(bt.on ? "bt.hide" : "bt.show")}
        </button>
        {bt.on && (
          <div className="bt-legend">
            {sample("bt-tag bt-always", "BT *", t("bt.always"))}
            {sample("bt-tag bt-always bt-missing", "BT *", t("bt.missing"))}
            {onlyXRechnung && sample("bt-tag bt-xrechnung", "BT XR", t("bt.xrechnung"))}
            {onlyXRechnung && sample("bt-tag bt-xrechnung bt-missing", "BT XR", t("bt.xrechnungMissing"))}
            {sample("bt-tag bt-optional", "BT", t("bt.optional"))}
            {sample("bt-print", t("bt.print"), t("bt.printNote"))}
          </div>
        )}
      </div>
      {bt.on && bt.error && <Notice kind="warn">{t("bt.failed", { error: bt.error })}</Notice>}
    </>
  );
}

/** The terms without an input on the page, with their value and where it comes from. */
export function BtPanel({ kindIsInput = false }: { kindIsInput?: boolean }) {
  const { on, terms } = useContext(Context);
  const { t } = useT();
  const rows = btPanel(terms, kindIsInput);
  if (!on || rows.length === 0) return null;
  return (
    <section className="panel editor-panel bt-panel" aria-label={t("bt.other")}>
      <h2>{t("bt.other")}</h2>
      <p className="muted small">{t("bt.otherNote")}</p>
      <div className="table-scroll">
        <table className="editor-table">
          <thead>
            <tr>
              <th>BT</th>
              <th>{t("bt.field")}</th>
              <th>{t("bt.value")}</th>
              <th>{t("bt.source")}</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((one) => (
              <tr key={one.term}>
                <td className="nowrap">
                  <Tag term={one.term} state={one} />
                </td>
                <td>{t(termKey(one.term))}</td>
                <td>{btValue(one) || <span className="muted">{t(one.atIssue ? "bt.atIssue" : "bt.empty")}</span>}</td>
                <td>{one.source === "companies" ? <Link href="/invoices/companies/">{t("bt.companies")}</Link> : t(`bt.${one.source}`)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}