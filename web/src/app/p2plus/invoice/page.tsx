"use client";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { Fragment, Suspense, useCallback, useEffect, useRef, useState } from "react";
import { ArrowLeft, Download, Plus, Trash2 } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { api, ApiError } from "@/lib/api";
import {
  amount,
  changed,
  addPosition,
  describePosition,
  editPosition,
  fileNameOf,
  germanDay,
  kindLabel,
  money,
  paid,
  parseAmount,
  orderPositionsToOffer,
  parseGermanDay,
  referenceLabel,
  removePosition,
  ruleLabel,
  setPayments,
  toggleDeduction,
  togglePosition,
  type ExportCheck,
  type InvoiceAnswer,
  type PaymentEntry,
  type ReworkDraft,
} from "@/lib/p2pluslogic";

/** A number field that keeps what is typed until it leaves the field; a value that is no number is marked, not saved. */
function NumberField({ value, onCommit, label, money: isMoney = false }: { value: number; onCommit: (v: number) => void; label: string; money?: boolean }) {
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

function DateField({ value, onCommit, label }: { value: string | null; onCommit: (v: string | null) => void; label: string }) {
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
      placeholder="TT.MM.JJJJ"
      aria-invalid={bad || undefined}
      value={text}
      onChange={(e) => setText(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => e.key === "Enter" && commit()}
    />
  );
}

function Lines({ value, onChange, label, rows = 4 }: { value: string[]; onChange: (v: string[]) => void; label: string; rows?: number }) {
  return (
    <textarea
      aria-label={label}
      rows={rows}
      value={value.join("\n")}
      onChange={(e) => onChange(e.target.value.split("\n"))}
    />
  );
}

function Fact({ label, value }: { label: string; value: string }) {
  return (
    <div className="editor-fact">
      <span>{label}</span>
      <strong>{value || "-"}</strong>
    </div>
  );
}

function Editor() {
  const no = useSearchParams().get("no") ?? "";
  const [answer, setAnswer] = useState<InvoiceAnswer | null>(null);
  const [draft, setDraft] = useState<ReworkDraft | null>(null);
  const [baseline, setBaseline] = useState<ReworkDraft | null>(null);
  const [error, setError] = useState("");
  const [conflict, setConflict] = useState("");
  const [saving, setSaving] = useState(false);
  const [savedNote, setSavedNote] = useState("");
  const [tab, setTab] = useState<"edit" | "pdf" | string>("edit");
  const [check, setCheck] = useState<ExportCheck | null>(null);
  const [exporting, setExporting] = useState("");
  const recalcTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const recalcRun = useRef(0);

  const load = useCallback(async () => {
    setError("");
    setConflict("");
    setAnswer(null);
    try {
      const a = await api<InvoiceAnswer>(`/p2plus/invoice?no=${encodeURIComponent(no)}`);
      setAnswer(a);
      setDraft(a.draft);
      setBaseline(a.draft);
      setCheck(null);
      if (a.saved) void loadCheck();
    } catch (e) {
      setError((e as Error).message);
    }
  }, [no]);

  useEffect(() => {
    if (no) void load();
  }, [no, load]);

  const loadCheck = useCallback(async () => {
    try {
      setCheck(await api<ExportCheck>(`/p2plus/check?no=${encodeURIComponent(no)}`));
    } catch {
      setCheck(null);
    }
  }, [no]);

  const dirty = changed(draft, baseline);
  useEffect(() => {
    if (!dirty) return;
    const warn = (e: BeforeUnloadEvent) => e.preventDefault();
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [dirty]);

  // Every change goes to the service for totals; only the newest answer is taken, and only its amounts.
  const update = (next: ReworkDraft) => {
    setDraft(next);
    setSavedNote("");
    if (recalcTimer.current) clearTimeout(recalcTimer.current);
    recalcTimer.current = setTimeout(async () => {
      const run = ++recalcRun.current;
      try {
        const r = await api<ReworkDraft>(`/p2plus/recalculate?no=${encodeURIComponent(no)}`, { method: "POST", body: JSON.stringify(next) });
        if (run !== recalcRun.current) return;
        setDraft((current) =>
          current && {
            ...current,
            totals: r.totals,
            positions: current.positions.map((p, i) => (r.positions[i] ? { ...p, total: r.positions[i].total, vat: r.positions[i].vat } : p)),
          },
        );
      } catch (e) {
        if (run === recalcRun.current) setError((e as Error).message);
      }
    }, 300);
  };

  const save = async (): Promise<boolean> => {
    if (!draft) return false;
    setSaving(true);
    setConflict("");
    setError("");
    try {
      const saved = await api<ReworkDraft>(`/p2plus/draft?no=${encodeURIComponent(no)}`, { method: "PUT", body: JSON.stringify(draft) });
      setDraft(saved);
      setBaseline(saved);
      setSavedNote("Saved.");
      setAnswer((a) => a && { ...a, saved: true });
      void loadCheck();
      return true;
    } catch (e) {
      const err = e as ApiError;
      if (err.status === 409) setConflict(err.message);
      else setError(err.message);
      return false;
    } finally {
      setSaving(false);
    }
  };

  // The files are made from the saved version, so unsaved changes are saved first.
  const download = async (format: "zugferd" | "xrechnung") => {
    if ((dirty || !answer?.saved) && !(await save())) return;
    setExporting(format);
    setError("");
    try {
      const response = await fetch(`/api/p2plus/einvoice?no=${encodeURIComponent(no)}&format=${format}`, {
        headers: { "X-Requested-With": "XMLHttpRequest" },
      });
      if (!response.ok) {
        const body = await response.json().catch(() => null);
        setError((body && body.error) || `The service answered ${response.status}.`);
        void loadCheck();
        return;
      }
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      link.href = url;
      link.download = fileNameOf(response.headers.get("content-disposition"), `${no}.${format === "xrechnung" ? "xml" : "pdf"}`);
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 10_000);
    } catch {
      setError("Hive BDC did not answer. Check the connection and try again.");
    } finally {
      setExporting("");
    }
  };

  const showPdf = async () => {
    if ((dirty || !answer?.saved) && !(await save())) return;
    setTab("pdf");
  };

  const reset = async () => {
    if (!window.confirm("Drop the saved rework and start again from P2Plus?")) return;
    try {
      await api(`/p2plus/draft?no=${encodeURIComponent(no)}`, { method: "DELETE" });
      setSavedNote("");
      await load();
    } catch (e) {
      setError((e as Error).message);
    }
  };

  if (!no) return <Notice kind="error">Open an invoice from the list.</Notice>;
  if (error && !answer)
    return (
      <>
        <BackLink />
        <Notice kind="error">{error}</Notice>
      </>
    );
  if (!answer || !draft) return <p className="muted">Reading {no} from P2Plus...</p>;

  const p = answer.printed;
  const t = draft.totals;
  const offers = orderPositionsToOffer(p, draft);
  const field = <K extends keyof ReworkDraft>(key: K, value: ReworkDraft[K]) => update({ ...draft, [key]: value });

  return (
    <>
      <BackLink />
      <PageHeading
        eyebrow={`P2PLUS · ${kindLabel(p.kind).toUpperCase()}`}
        title={`${draft.title} ${p.numberPrinted}`}
        description={`${p.invoiceNo} of ${germanDay(p.date)} · ${p.buyerAddress?.name || p.recipient[0] || p.customerNo}`}
        actions={
          <>
            {answer.saved && (
              <button className="button secondary" onClick={() => void reset()}>
                Start again
              </button>
            )}
            <button className="button secondary" disabled={!!exporting || saving} onClick={() => void download("zugferd")}>
              <Download size={15} /> {exporting === "zugferd" ? "Making ZUGFeRD..." : "ZUGFeRD"}
            </button>
            <button className="button secondary" disabled={!!exporting || saving} onClick={() => void download("xrechnung")}>
              <Download size={15} /> {exporting === "xrechnung" ? "Making XRechnung..." : "XRechnung"}
            </button>
            <button className="button primary" disabled={!dirty || saving} onClick={() => void save()}>
              {saving ? "Saving..." : dirty ? "Save" : answer.saved || savedNote ? "Saved" : "No changes"}
            </button>
          </>
        }
      />
      {answer.warning && <Notice kind="warn">{answer.warning}</Notice>}
      {conflict && (
        <Notice kind="error">
          {conflict}{" "}
          <button className="button secondary small" onClick={() => void load()}>
            Reload
          </button>
        </Notice>
      )}
      {error && <Notice kind="error">{error}</Notice>}
      {savedNote && !dirty && <Notice kind="ok">{savedNote}</Notice>}
      {answer.sellerMissing && (
        <Notice kind="warn">No seller data is set up for plant {p.plant}: the PDF shows that, and no e-invoice can be made.</Notice>
      )}
      <div className="editor-tabs" role="tablist" aria-label="Views of the invoice">
        <button role="tab" aria-selected={tab === "edit"} className={tab === "edit" ? "active" : ""} onClick={() => setTab("edit")}>
          Edit
        </button>
        <button role="tab" aria-selected={tab === "pdf"} className={tab === "pdf" ? "active" : ""} onClick={() => void showPdf()}>
          PDF
        </button>
        {answer.references.map((r) => (
          <button key={r} role="tab" aria-selected={tab === `ref:${r}`} className={tab === `ref:${r}` ? "active" : ""} onClick={() => setTab(`ref:${r}`)}>
            Last printed: {referenceLabel(r)}
          </button>
        ))}
      </div>
      {check && <ExportChecks check={check} />}
      {tab === "pdf" && (
        <iframe
          className="pdf-frame"
          title={`PDF of ${p.numberPrinted}`}
          src={`/api/p2plus/pdf?no=${encodeURIComponent(no)}&v=${draft.version}`}
        />
      )}
      {tab.startsWith("ref:") && (
        <iframe
          className="pdf-frame"
          title={`${p.numberPrinted} ${referenceLabel(tab.slice(4))}`}
          src={`/api/p2plus/reference?no=${encodeURIComponent(no)}&which=${encodeURIComponent(tab.slice(4))}`}
        />
      )}
      {tab === "edit" && (
        <>

      <section className="panel editor-panel">
        <h2>Header</h2>
        <div className="editor-grid">
          <label className="field">
            <span>Title</span>
            <input value={draft.title} onChange={(e) => field("title", e.target.value)} />
          </label>
          <label className="field">
            <span>Invoice date</span>
            <DateField label="Invoice date" value={draft.date} onCommit={(v) => field("date", v)} />
          </label>
          <label className="field">
            <span>Acceptance</span>
            <DateField label="Acceptance date" value={draft.acceptanceDate} onCommit={(v) => field("acceptanceDate", v)} />
          </label>
          <label className="field">
            <span>Your order</span>
            <input value={draft.yourOrder} onChange={(e) => field("yourOrder", e.target.value)} />
          </label>
          <label className="field">
            <span>Your reference</span>
            <input value={draft.yourReference} onChange={(e) => field("yourReference", e.target.value)} />
          </label>
          <label className="field">
            <span>Payment due</span>
            <DateField label="Payment due" value={draft.dueDate} onCommit={(v) => field("dueDate", v)} />
          </label>
          <label className="field">
            <span>Leitweg-ID / buyer reference</span>
            <input value={draft.buyerReference} onChange={(e) => field("buyerReference", e.target.value)} />
          </label>
          <label className="field">
            <span>Buyer e-invoice address</span>
            <input value={draft.buyerEInvoiceAddress} onChange={(e) => field("buyerEInvoiceAddress", e.target.value)} />
          </label>
        </div>
        <div className="editor-facts">
          <Fact label="Order" value={p.orderNo} />
          <Fact label="Project" value={p.projectNo} />
          <Fact label="Customer" value={p.customerNo} />
          <Fact label="Debtor" value={p.debtorNo} />
          <Fact label="Serial numbers" value={p.serialRange} />
          <Fact label="Posting period" value={germanDay(p.postingDate)} />
          {p.correctedInvoiceNo && (
            <Fact label="Corrects" value={p.correctedInvoiceDate ? `${p.correctedInvoiceNo} of ${germanDay(p.correctedInvoiceDate)}` : p.correctedInvoiceNo} />
          )}
          <Fact label="On site" value={p.onSite.name} />
          <Fact label="Contact" value={p.contact.name} />
        </div>
        <div className="editor-grid two">
          <label className="field">
            <span>Recipient</span>
            <Lines label="Recipient" value={draft.recipient} onChange={(v) => field("recipient", v)} rows={6} />
          </label>
          <label className="field">
            <span>Subject</span>
            <Lines label="Subject" value={draft.subject} onChange={(v) => field("subject", v)} rows={6} />
          </label>
        </div>
      </section>

      <section className="panel editor-panel">
        <h2>Positions</h2>
        <div className="table-scroll">
          <table className="editor-table">
            <thead>
              <tr>
                <th>On</th>
                <th>Pos.</th>
                <th>Text</th>
                <th className="num">Quantity</th>
                <th>Unit</th>
                <th className="num">Unit price</th>
                <th className="num">Total</th>
                <th className="num">VAT %</th>
              </tr>
            </thead>
            <tbody>
              {draft.positions.map((pos, i) => (
                <Fragment key={`${pos.position}-${i}`}>
                <tr className={pos.included ? "" : "excluded"}>
                  <td className="static">
                    <input
                      type="checkbox"
                      aria-label={`Position ${pos.position} on the invoice`}
                      checked={pos.included}
                      onChange={() => update(togglePosition(draft, i))}
                    />
                  </td>
                  <td className="static">
                    {pos.position}
                    {pos.source !== "p2plus" && (
                      <button className="icon-button" aria-label={`Remove position ${pos.position}`} title="Remove the added position" onClick={() => update(removePosition(draft, i))}>
                        <Trash2 size={14} />
                      </button>
                    )}
                  </td>
                  <td className="text-cell">
                    <textarea
                      aria-label={`Text of position ${pos.position}`}
                      rows={Math.min(6, Math.max(1, Math.ceil(pos.text.length / 70)))}
                      value={pos.text}
                      onChange={(e) => update(editPosition(draft, i, { text: e.target.value }))}
                    />
                    {!pos.included && pos.rule && <small className="muted">{ruleLabel(pos.rule)}</small>}
                    {pos.source === "order" && <small className="muted">Added from the order</small>}
                    {pos.source === "manual" && <small className="muted">Added by hand</small>}
                  </td>
                  <td>
                    <NumberField label={`Quantity of position ${pos.position}`} value={pos.quantity} onCommit={(v) => update(editPosition(draft, i, { quantity: v }))} />
                  </td>
                  <td>
                    <input className="cell-input unit" aria-label={`Unit of position ${pos.position}`} value={pos.unit} onChange={(e) => update(editPosition(draft, i, { unit: e.target.value }))} />
                  </td>
                  <td>
                    <NumberField money label={`Unit price of position ${pos.position}`} value={pos.unitPrice} onCommit={(v) => update(editPosition(draft, i, { unitPrice: v }))} />
                  </td>
                  <td className="num nowrap static">{money(pos.total)}</td>
                  <td className="num static">{amount(pos.vatRate)}</td>
                </tr>
                {(pos.included || pos.description) && !pos.rule && (
                  <tr className={`description-row ${pos.included ? "" : "excluded"}`}>
                    <td />
                    <td />
                    <td colSpan={6}>
                      <textarea
                        aria-label={`Long text of position ${pos.position}`}
                        placeholder="Long text printed under the position (building, Nachtrag, dates)"
                        rows={Math.min(14, Math.max(2, pos.description.split("\n").length + 1))}
                        value={pos.description}
                        onChange={(e) => update(describePosition(draft, i, e.target.value))}
                      />
                    </td>
                  </tr>
                )}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
        <div className="position-actions">
          <button className="button secondary" onClick={() => update(addPosition(draft))}>
            <Plus size={15} /> Position
          </button>
          {offers.length > 0 && (
            <select
              aria-label="Add a position from the order"
              value=""
              onChange={(e) => {
                const from = offers[Number(e.target.value)];
                if (from) update(addPosition(draft, from));
              }}
            >
              <option value="">Add from order {p.orderNo}...</option>
              {offers.map((o, k) => (
                <option key={`${o.position}-${k}`} value={k}>
                  {o.position}. {o.text} ({money(o.total)})
                </option>
              ))}
            </select>
          )}
        </div>
      </section>

      {draft.deductions.length > 0 && (
        <section className="panel editor-panel">
          <h2>Deducted invoices</h2>
          <div className="deduction-list">
            {draft.deductions.map((d, i) => (
              <div key={d.invoiceNo} className={`deduction${d.included ? "" : " excluded"}`}>
                <div className="deduction-head">
                  <label>
                    <input type="checkbox" checked={d.included} onChange={() => update(toggleDeduction(draft, i))} aria-label={`Deduct ${d.invoiceNo}`} />
                    <strong>
                      {kindLabel(d.kind)} {d.numberPrinted || d.invoiceNo}
                    </strong>
                    <span className="muted">
                      {" "}
                      {d.invoiceNo}
                      {d.date ? ` of ${germanDay(d.date)}` : ""}
                    </span>
                  </label>
                  {d.unresolved && <span className="badge rose">Not found in P2Plus</span>}
                  <span className="deduction-sums">
                    net {money(d.net)} · VAT {money(d.vat)} · <strong>gross {money(d.net + d.vat)}</strong>
                  </span>
                </div>
                <Payments block={i} entries={d.payments} onChange={(v) => update(setPayments(draft, i, v))} />
                {d.payments.length > 0 && <div className="muted small">Payments typed: {money(paid(d))}</div>}
              </div>
            ))}
          </div>
        </section>
      )}

      <section className="panel editor-panel">
        <h2>Totals</h2>
        <table className="totals-table">
          <tbody>
            <tr>
              <td>Positions</td>
              <td className="num">{money(t.positionsNet)}</td>
            </tr>
            <tr>
              <td>Deducted</td>
              <td className="num">{money(t.deductionsNet ? -t.deductionsNet : 0)}</td>
            </tr>
            <tr className="strong">
              <td>Remaining net</td>
              <td className="num">{money(t.remainingNet)}</td>
            </tr>
            <tr>
              <td>VAT</td>
              <td className="num">{money(t.remainingVat)}</td>
            </tr>
            <tr className="strong">
              <td>Remaining gross</td>
              <td className="num">{money(t.remainingGross)}</td>
            </tr>
            <tr className="muted">
              <td>Booked in P2Plus</td>
              <td className="num">{money(t.bookedGross)}</td>
            </tr>
          </tbody>
        </table>
        {t.warning ? <Notice kind="warn">{t.warning}</Notice> : <Notice kind="ok">The remaining amount matches the P2Plus booking.</Notice>}
      </section>
        </>
      )}
    </>
  );
}

function ExportChecks({ check }: { check: ExportCheck }) {
  const rows = [
    ["ZUGFeRD", check.zugferd],
    ["XRechnung", check.xrechnung],
  ] as const;
  return (
    <section className="panel editor-panel export-checks" aria-label="E-invoice check">
      {rows.map(([name, c]) => (
        <div key={name} className="export-check">
          <span className={`badge ${c.ok ? "green" : "rose"}`}>{name}: {c.ok ? "ready" : "not ready"}</span>
          {c.problems.length > 0 && (
            <ul>
              {c.problems.map((m) => (
                <li key={m}>{m}</li>
              ))}
            </ul>
          )}
          {c.warnings.length > 0 && (
            <details>
              <summary>{c.warnings.length} note(s)</summary>
              <ul>
                {c.warnings.map((m) => (
                  <li key={m}>{m}</li>
                ))}
              </ul>
            </details>
          )}
        </div>
      ))}
    </section>
  );
}

function Payments({ block, entries, onChange }: { block: number; entries: PaymentEntry[]; onChange: (v: PaymentEntry[]) => void }) {
  const set = (i: number, change: Partial<PaymentEntry>) => onChange(entries.map((e, j) => (j === i ? { ...e, ...change } : e)));
  return (
    <div className="payments">
      {entries.map((e, i) => (
        <div className="payment-row" key={i}>
          <DateField label={`Payment ${i + 1} date, block ${block + 1}`} value={e.date} onCommit={(v) => set(i, { date: v })} />
          <NumberField money label={`Payment ${i + 1} amount, block ${block + 1}`} value={e.amount} onCommit={(v) => set(i, { amount: v })} />
          <button className="icon-button" aria-label={`Remove payment ${i + 1}`} onClick={() => onChange(entries.filter((_, j) => j !== i))}>
            <Trash2 size={16} />
          </button>
        </div>
      ))}
      <button className="button ghost small" onClick={() => onChange([...entries, { date: null, amount: 0 }])}>
        <Plus size={15} /> Payment
      </button>
    </div>
  );
}

function BackLink() {
  return (
    <Link href="/p2plus/" className="back-link">
      <ArrowLeft size={15} /> All invoices
    </Link>
  );
}

export default function P2PlusInvoicePage() {
  return (
    <Suspense>
      <Editor />
    </Suspense>
  );
}
