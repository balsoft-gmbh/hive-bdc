"use client";
/* eslint-disable @typescript-eslint/no-explicit-any */
import Link from "next/link";
import { useEffect, useState } from "react";
import { FileText, LoaderCircle, Printer } from "lucide-react";
import { api } from "@/lib/api";
import { useT } from "./i18n";
import { Notice } from "./notice";
import { Hint, ICON, Panel, Result } from "./setup-parts";

type Printed = { number: string; no: string; url: string; warnings: string[] };

/**
 * The test run for the invoice database: the newest invoice opened as the invoice page opens it and printed with its
 * company's layout, nothing saved or issued.
 */
export function TestPrint({ readOnly }: { readOnly: boolean }) {
  const { t } = useT();
  const [busy, setBusy] = useState(false);
  const [printed, setPrinted] = useState<Printed | null>(null);
  const [none, setNone] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => () => {
    if (printed) URL.revokeObjectURL(printed.url);
  }, [printed]);

  const run = async () => {
    setBusy(true);
    setError("");
    setNone(false);
    setPrinted(null);
    try {
      const rows = await api<any[]>("/invoices?top=1&q=P2Plus");
      const first = rows.find((r) => r.source === "p2plus");
      if (!first) {
        setNone(true);
        return;
      }
      const no = String(first.invoiceNo);
      const opened = await api(`/p2plus/invoice?no=${encodeURIComponent(no)}`);
      const kept = await api<{ id: string; warnings: string[] }>(`/p2plus/preview?no=${encodeURIComponent(no)}&keep=1`, {
        method: "POST",
        body: JSON.stringify(opened.draft),
      });
      const pdf = await fetch(`/api/invoices/preview?id=${encodeURIComponent(kept.id)}`, { credentials: "same-origin" });
      if (!pdf.ok) throw new Error(t("msg.print", { text: String(pdf.status) }));
      setPrinted({ number: String(first.numberPrinted || no), no, url: URL.createObjectURL(await pdf.blob()), warnings: kept.warnings || [] });
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Panel id="print-heading" title={t("testPrint.title")} line={t("testPrint.line")}>
      {!readOnly && (
        <div className="setup-inline">
          <button type="button" className="button secondary" disabled={busy} onClick={() => void run()}>
            {busy ? <LoaderCircle className="spin" {...ICON} /> : <Printer {...ICON} />}
            {t("testPrint.run")}
          </button>
          <span aria-live="polite" className="setup-check-line">
            {busy ? (
              <span className="muted">{t("testPrint.running")}</span>
            ) : printed ? (
              <Result ok>{t("testPrint.done", { number: printed.number })}</Result>
            ) : none ? (
              <Result ok={false}>{t("testPrint.none")}</Result>
            ) : null}
          </span>
        </div>
      )}
      {printed && (
        <div className="setup-inline">
          <a className="button primary" href={printed.url} target="_blank" rel="noreferrer">
            <FileText {...ICON} />
            {t("testPrint.open")}
          </a>
          <Link href={`/invoices/p2plus/?no=${encodeURIComponent(printed.no)}`}>{t("testPrint.openInvoice")}</Link>
        </div>
      )}
      {printed?.warnings.map((w) => (
        <Hint key={w} warn>
          {w}
        </Hint>
      ))}
      {error && <Notice kind="error">{error}</Notice>}
    </Panel>
  );
}
