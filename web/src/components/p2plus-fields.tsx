"use client";
import Link from "next/link";
import { useEffect, useState } from "react";
import { ArrowLeft } from "lucide-react";
import { amount, germanDay, money, parseAmount, parseGermanDay } from "@/lib/p2pluslogic";
import { formatting } from "@/lib/format";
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

export function BackLink() {
  const { t } = useT();
  return (
    <Link href="/invoices/" className="back-link">
      <ArrowLeft size={15} /> {t("common.back")}
    </Link>
  );
}
