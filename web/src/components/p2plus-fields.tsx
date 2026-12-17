"use client";
import Link from "next/link";
import { useEffect, useRef, useState } from "react";
import { ArrowLeft, Bold } from "lucide-react";
import { amount, germanDay, money, parseAmount, parseGermanDay, toggleBold } from "@/lib/p2pluslogic";
import type { ReworkDraft } from "@/lib/p2pluslogic";
import { formatting } from "@/lib/format";
import { useListHref } from "@/lib/list-state";
import { Bt } from "./bt-fields";
import { useT } from "./i18n";

// The editor's input fields, shared by the P2Plus invoice page and the page of invoices made in Hive BDC. Amounts and
// dates are typed as the invoice prints them (1.234,56 and 06.12.2026) in every language of the console.

/** A number field that keeps what is typed until it leaves the field; a value that is no number is marked, not saved. */
export function NumberField({
  value,
  onCommit,
  label,
  money: isMoney = false,
}: {
  value: number;
  onCommit: (v: number) => void;
  label: string;
  money?: boolean;
}) {
  const shown = isMoney ? money(value) : amount(value);
  const [text, setText] = useState(shown);
  const [bad, setBad] = useState(false);
  useEffect(() => setText(shown), [shown]);
  const commit = () => {
    const v = parseAmount(text);
    setBad(v === null);
    if (v !== null && v !== value) onCommit(v);
  };
  return (
    <input
      className="cell-input num"
      aria-label={label}
      aria-invalid={bad || undefined}
      value={text}
      onChange={(e) => setText(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => e.key === "Enter" && commit()}
    />
  );
}

export function DateField({ value, onCommit, label }: { value: string | null; onCommit: (v: string | null) => void; label: string }) {
  const { t } = useT();
  const shown = germanDay(value);
  const [text, setText] = useState(shown);
  const [bad, setBad] = useState(false);
  useEffect(() => setText(shown), [shown]);
  const commit = () => {
    if (!text.trim()) {
      setBad(false);
      if (value !== null) onCommit(null);
      return;
    }
    const v = parseGermanDay(text);
    setBad(v === null);
    if (v !== null && v !== value) onCommit(v);
  };
  return (
    <input
      className="cell-input date"
      aria-label={label}
      placeholder={t(formatting().format === "iso" ? "common.dateHintIso" : formatting().format === "en" ? "common.dateHintEn" : "common.dateHint")}
      aria-invalid={bad || undefined}
      value={text}
      onChange={(e) => setText(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => e.key === "Enter" && commit()}
    />
  );
}

export function Lines({ value, onChange, label, rows = 4 }: { value: string[]; onChange: (v: string[]) => void; label: string; rows?: number }) {
  return <textarea aria-label={label} rows={rows} value={value.join("\n")} onChange={(e) => onChange(e.target.value.split("\n"))} />;
}

/** The text below the remaining amount; the words between ** print bold. */
export function Remark({ value, onChange, disabled = false }: { value: string; onChange: (v: string) => void; disabled?: boolean }) {
  const { t } = useT();
  const area = useRef<HTMLTextAreaElement>(null);
  const bold = () => {
    const box = area.current;
    if (!box) return;
    const next = toggleBold(value, box.selectionStart, box.selectionEnd);
    box.focus();
    if (next.text === value) return;
    onChange(next.text);
    requestAnimationFrame(() => box.setSelectionRange(next.start, next.end));
  };
  return (
    <section className="panel editor-panel" aria-label={t("remark.title")}>
      <div className="remark-head">
        <h2>
          {t("remark.title")} <Bt term="BT-22" />
        </h2>
        <button
          type="button"
          className="button secondary"
          title={t("remark.boldHint")}
          disabled={disabled}
          onMouseDown={(e) => e.preventDefault()}
          onClick={bold}
        >
          <Bold size={14} /> {t("remark.bold")}
        </button>
      </div>
      <textarea
        ref={area}
        aria-label={t("remark.title")}
        rows={Math.min(14, Math.max(4, value.split("\n").length + 1))}
        value={value}
        disabled={disabled}
        onChange={(e) => onChange(e.target.value)}
      />
      <p className="muted small">{t("remark.note")}</p>
    </section>
  );
}

type Format = NonNullable<ReworkDraft["eInvoiceFormat"]>;

/**
 * Which e-invoice the buyer gets. On a P2Plus invoice it is only printed; an invoice made here is not issued as XRechnung
 * while a field for it is missing (`decides`). Both files can be made whatever it says.
 */
export function EInvoiceFormat({
  value,
  onChange,
  decides = false,
}: {
  value: Format | undefined;
  onChange: (v: Format) => void;
  decides?: boolean;
}) {
  const { t } = useT();
  return (
    <label className="field">
      <span>
        {t("own.eInvoiceFormat")} {!decides && <Bt />}
      </span>
      <select value={value ?? ""} onChange={(e) => onChange(e.target.value as Format)}>
        <option value="">{t(decides ? "own.eInvoiceFormatOpen" : "own.eInvoiceFormatNone")}</option>
        <option value="xrechnung">XRechnung</option>
        <option value="zugferd">ZUGFeRD</option>
      </select>
    </label>
  );
}

/** Back to the invoice list as it was last shown in this tab (its search), else the plain list. */
export function BackLink() {
  const { t } = useT();
  const href = useListHref("invoices", "/invoices/");
  return (
    <Link href={href} className="back-link">
      <ArrowLeft size={15} /> {t("common.back")}
    </Link>
  );
}