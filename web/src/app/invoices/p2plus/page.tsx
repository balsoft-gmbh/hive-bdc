"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Fragment, Suspense, useCallback, useEffect, useRef, useState } from "react";
import { ChevronRight, Copy, Download, Plus, Trash2 } from "lucide-react";
import { Bt, BtBar, BtPanel, BtProvider, useBtFields } from "@/components/bt-fields";
import { AttachmentPreview } from "@/components/attachment-preview";
import { InvoiceAttachments } from "@/components/invoice-attachments";
import { Notice } from "@/components/notice";
import { BackLink, DateField, EInvoiceFormat, Lines, NumberField, Remark } from "@/components/p2plus-fields";
import { PageHeading } from "@/components/page-heading";
import { RecordLine } from "@/components/created-changed";
import { useEditorMe } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { kindKey } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import {
  amount,
  changed,
  addPosition,
  CONTACT_TERMS,
  CONTACTS,
  contactOf,
  describePosition,
  editPosition,
  fileNameOf,
  germanDay,
  money,
  paid,
  orderPositionsToOffer,
  removePosition,
  setContact,
  setPayments,
  toggleDeduction,
  togglePosition,
  type ExportCheck,
  type InvoiceAnswer,
  type OwnAnswer,
  type PaymentEntry,
  type ReworkDraft,
  openTab,
} from "@/lib/p2pluslogic";

function Fact({ label, value, bt }: { label: string; value: string; bt?: string | string[] }) {
  return (
    <div className="editor-fact">
      <span>
        {label} <Bt term={bt} />
      </span>
      <strong>{value || "-"}</strong>
    </div>
  );
}

function Editor() {
  const params = useSearchParams();
  const no = params.get("no") ?? "";
  const { t, error: message } = useT();
  const router = useRouter();
  const me = useEditorMe();
  const [copying, setCopying] = useState(false);
  const [answer, setAnswer] = useState<InvoiceAnswer | null>(null);
  const [draft, setDraft] = useState<ReworkDraft | null>(null);
  const [baseline, setBaseline] = useState<ReworkDraft | null>(null);
  const [error, setError] = useState("");
  const [conflict, setConflict] = useState("");
  const [saving, setSaving] = useState(false);
  const [savedNote, setSavedNote] = useState("");
  const [chosenTab, setTab] = useState(params.get("view") === "files" ? "files" : "edit");
  const [shownFile, setShownFile] = useState("");
  const files = draft?.attachments ?? [];
  const tab = openTab(chosenTab, files);
  const [check, setCheck] = useState<ExportCheck | null>(null);
  const [exporting, setExporting] = useState("");
  const recalcTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const recalcRun = useRef(0);
  const [preview, setPreview] = useState<{ url: string; warnings: string[] } | null>(null);
  const [previewError, setPreviewError] = useState("");
  const [previewing, setPreviewing] = useState(false);
  const previewRun = useRef(0);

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
      setError(message(e));
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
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

  const bt = useBtFields(`/p2plus/terms?no=${encodeURIComponent(no)}`, draft);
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
        setDraft(
          (current) =>
            current && {
              ...current,
              totals: r.totals,
              positions: current.positions.map((p, i) => (r.positions[i] ? { ...p, total: r.positions[i].total, vat: r.positions[i].vat } : p)),
            },
        );
      } catch (e) {
        if (run === recalcRun.current) setError(message(e));
      }
    }, 300);
  };

  const save = async (): Promise<boolean> => {
    if (!draft) return false;
    setSaving(true);
    setConflict("");
    setError("");
    try {
      const { savedBy, savedAt, ...saved } = await api<ReworkDraft & Pick<InvoiceAnswer, "savedBy" | "savedAt">>(
        `/p2plus/draft?no=${encodeURIComponent(no)}`,
        { method: "PUT", body: JSON.stringify(draft) },
      );
      setDraft(saved);
      setBaseline(saved);
      setSavedNote(t("p2.saved"));
      setAnswer((a) => a && { ...a, saved: true, savedBy, savedAt });
      void loadCheck();
      return true;
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) setConflict(message(e));
      else setError(message(e));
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
        setError(body ? message(new ApiError(body.error ?? "", response.status, body)) : `${response.status}`);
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
      setError(t("p2.noAnswer"));
    } finally {
      setExporting("");
    }
  };

  // The PDF tab is the print of the draft as it is on screen, saved or not: the same renderer, so what shows is what prints.
  useEffect(() => {
    if (tab !== "pdf" || !draft) return;
    const run = ++previewRun.current;
    const timer = setTimeout(async () => {
      setPreviewing(true);
      try {
        const kept = await api<{ id: string; warnings: string[] }>(`/p2plus/preview?no=${encodeURIComponent(no)}&keep=1`, {
          method: "POST",
          body: JSON.stringify(draft),
        });
        if (run !== previewRun.current) return;
        setPreviewError("");
        setPreview({ url: `/api/invoices/preview?id=${encodeURIComponent(kept.id)}`, warnings: kept.warnings });
      } catch (e) {
        if (run === previewRun.current) setPreviewError(message(e));
      } finally {
        if (run === previewRun.current) setPreviewing(false);
      }
    }, 600);
    return () => clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tab, draft, no]);

  const reset = async () => {
    if (!window.confirm(t("p2.confirmReset"))) return;
    try {
      await api(`/p2plus/draft?no=${encodeURIComponent(no)}`, { method: "DELETE" });
      setSavedNote("");
      await load();
    } catch (e) {
      setError(message(e));
    }
  };

  // A new invoice made in Hive BDC from this one (its saved rework when there is one), of the same company.
  const copy = async () => {
    if (!answer?.company) return;
    setCopying(true);
    setError("");
    try {
      const a = await api<OwnAnswer>("/invoices/own", { method: "POST", body: JSON.stringify({ company: answer.company.code, copyNo: no }) });
      router.push(`/invoices/own/?id=${encodeURIComponent(a.invoice.id)}`);
    } catch (e) {
      setError(message(e));
      setCopying(false);
    }
  };

  if (!no) return <Notice kind="error">{t("own.openFromList")}</Notice>;
  if (error && !answer)
    return (
      <>
        <BackLink />
        <Notice kind="error">{error}</Notice>
      </>
    );
  if (!answer || !draft) return <p className="muted">{t("p2.reading", { no })}</p>;

  const p = answer.printed;
  const sums = draft.totals;
  const canWrite = me ? me.write : true;
  const companiesLink = <Link href="/invoices/companies/">{t("nav.companies")}</Link>;
  const reference = (which: string) =>
    which === "sent" ? t("p2.refSent") : which === "" ? t("p2.refPrinted") : which === "p2plus" ? t("p2.refExport") : which;
  const offers = orderPositionsToOffer(p, draft);
  const field = <K extends keyof ReworkDraft>(key: K, value: ReworkDraft[K]) => update({ ...draft, [key]: value });

  return (
    <>
      <BackLink />
      <PageHeading
        eyebrow={t("p2.eyebrow", { kind: t(kindKey(p.kind)).toUpperCase() })}
        title={
          <span className="title-with-tag">
            {draft.title} {p.numberPrinted} <span className="badge source-tag source-p2plus">{t("source.p2plus")}</span>
          </span>
        }
        description={t("p2.of", {
          no: p.invoiceNo,
          date: germanDay(draft.date ?? p.date),
          buyer: p.buyerAddress?.name || p.recipient[0] || p.customerNo,
        })}
        actions={
          <>
            {answer.company && canWrite && (
              <button className="button secondary" disabled={copying} onClick={() => void copy()}>
                <Copy size={15} /> {t("p2.copyAsNew")}
              </button>
            )}
            {answer.saved && canWrite && (
              <button className="button secondary" onClick={() => void reset()}>
                {t("p2.startAgain")}
              </button>
            )}
            <button className="button secondary" disabled={!!exporting || saving} onClick={() => void download("zugferd")}>
              <Download size={15} /> {exporting === "zugferd" ? t("p2.making", { format: "ZUGFeRD" }) : "ZUGFeRD"}
            </button>
            <button className="button secondary" disabled={!!exporting || saving} onClick={() => void download("xrechnung")}>
              <Download size={15} /> {exporting === "xrechnung" ? t("p2.making", { format: "XRechnung" }) : "XRechnung"}
            </button>
            {canWrite && (
              <button className="button primary" disabled={!dirty || saving} onClick={() => void save()}>
                {saving ? t("common.saving") : dirty ? t("common.save") : answer.saved || savedNote ? t("common.saved") : t("common.noChanges")}
              </button>
            )}
          </>
        }
      />
      <RecordLine created={{ by: t("record.service"), at: p.createdAt }} changed={{ by: answer.savedBy, at: answer.savedAt }} />
      {answer.warning && <Notice kind="warn">{answer.warning}</Notice>}
      {conflict && (
        <Notice kind="error">
          {conflict}{" "}
          <button className="button secondary small" onClick={() => void load()}>
            {t("common.reload")}
          </button>
        </Notice>
      )}
      {error && <Notice kind="error">{error}</Notice>}
      {savedNote && !dirty && <Notice kind="ok">{savedNote}</Notice>}
      {answer.companyProblem ? (
        <Notice kind="error">
          {(() => {
            const [before, after = ""] = t("p2.companyProblem", { problem: answer.companyProblem }).split("{link}");
            return (
              <>
                {before}
                {companiesLink}
                {after}
              </>
            );
          })()}
        </Notice>
      ) : (
        answer.sellerMissing && <Notice kind="warn">{t("p2.sellerMissing", { plant: p.plant })}</Notice>
      )}
      <div className="editor-tabs" role="tablist" aria-label={t("p2.views")}>
        <button role="tab" aria-selected={tab === "edit"} className={tab === "edit" ? "active" : ""} onClick={() => setTab("edit")}>
          {t("own.tabEdit")}
        </button>
        <button role="tab" aria-selected={tab === "pdf"} className={tab === "pdf" ? "active" : ""} onClick={() => setTab("pdf")}>
          {dirty ? t("own.tabPdfUnsaved") : t("own.tabPdf")}
        </button>
        {answer.references.map((r) => (
          <button
            key={r}
            role="tab"
            aria-selected={tab === `ref:${r}`}
            className={tab === `ref:${r}` ? "active" : ""}
            onClick={() => setTab(`ref:${r}`)}
          >
            {t("p2.lastPrinted", { which: reference(r) })}
          </button>
        ))}
        {files.length > 0 && (
          <button role="tab" aria-selected={tab === "files"} className={tab === "files" ? "active" : ""} onClick={() => setTab("files")}>
            {t("attach.tab", { count: files.length })}
          </button>
        )}
      </div>
      {check && <ExportChecks check={check} />}
      {tab === "pdf" && (
        <>
          {previewError && <Notice kind="error">{previewError}</Notice>}
          {preview && preview.warnings.length > 0 && (
            <Notice kind="warn">
              {preview.warnings.map((w) => (
                <div key={w}>{w}</div>
              ))}
            </Notice>
          )}
          <p className="muted small preview-state" aria-live="polite">
            {previewing ? t("p2.printingDraft") : dirty ? t("p2.previewUnsaved") : answer.saved ? t("p2.previewSaved") : t("p2.previewProposal")}
          </p>
          {preview && !previewError && <iframe className="pdf-frame" title={t("p2.pdfOf", { no: p.numberPrinted })} src={preview.url} />}
        </>
      )}
      {tab.startsWith("ref:") && (
        <iframe
          className="pdf-frame"
          title={`${p.numberPrinted} ${reference(tab.slice(4))}`}
          src={`/api/p2plus/reference?no=${encodeURIComponent(no)}&which=${encodeURIComponent(tab.slice(4))}`}
        />
      )}
      {tab === "files" && <AttachmentPreview owner={`no=${encodeURIComponent(no)}`} files={files} chosen={shownFile} onChoose={setShownFile} />}
      {tab === "edit" && <BtBar bt={bt} />}
      {tab === "edit" && (
        <BtProvider bt={bt}>
          <section className="panel editor-panel">
            <h2>{t("own.header")}</h2>
            <div className="editor-grid">
              <label className="field">
                <span>
                  {t("own.title")} <Bt />
                </span>
                <input value={draft.title} onChange={(e) => field("title", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.date")} <Bt term="BT-2" />
                </span>
                <DateField label={t("own.date")} value={draft.date} onCommit={(v) => field("date", v)} />
              </label>
              <label className="field">
                <span>
                  {t("own.initials")} <Bt />
                </span>
                <input value={draft.initials ?? ""} maxLength={12} onChange={(e) => field("initials", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.acceptance")} <Bt term="BT-72" />
                </span>
                <DateField label={t("own.acceptance")} value={draft.acceptanceDate} onCommit={(v) => field("acceptanceDate", v)} />
              </label>
              <label className="field">
                <span>
                  {t("own.yourOrder")} <Bt term="BT-13" />
                </span>
                <input value={draft.yourOrder} onChange={(e) => field("yourOrder", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.yourReference")} <Bt />
                </span>
                <input value={draft.yourReference} onChange={(e) => field("yourReference", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.customerOrder")} <Bt term="BT-22" />
                </span>
                <input value={draft.customerOrderNo ?? ""} onChange={(e) => field("customerOrderNo", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.contractNo")} <Bt term="BT-12" />
                </span>
                <input value={draft.contractNo ?? ""} onChange={(e) => field("contractNo", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.tenderNo")} <Bt term="BT-17" />
                </span>
                <input value={draft.tenderNo ?? ""} onChange={(e) => field("tenderNo", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.periodStart")} <Bt term="BT-73" />
                </span>
                <DateField label={t("own.periodStart")} value={draft.periodStart ?? null} onCommit={(v) => field("periodStart", v)} />
              </label>
              <label className="field">
                <span>
                  {t("own.periodEnd")} <Bt term="BT-74" />
                </span>
                <DateField label={t("own.periodEnd")} value={draft.periodEnd ?? null} onCommit={(v) => field("periodEnd", v)} />
              </label>
              <div>
                <label className="field">
                  <span>
                    {t("own.due")} <Bt term="BT-9" />
                  </span>
                  <DateField label={t("own.due")} value={draft.dueDate} onCommit={(v) => field("dueDate", v)} />
                </label>
                {p.valueDate && p.valueDate !== draft.dueDate && (
                  <div className="field-hint">
                    {t("p2.valueDate", { date: germanDay(p.valueDate) })}{" "}
                    <button type="button" className="link-button" onClick={() => field("dueDate", p.valueDate ?? null)}>
                      {t("p2.takeValueDate")}
                    </button>
                  </div>
                )}
              </div>
              <label className="field">
                <span>
                  {t("own.buyerReference")} <Bt term="BT-10" />
                </span>
                <input value={draft.buyerReference} onChange={(e) => field("buyerReference", e.target.value)} />
              </label>
              <label className="field">
                <span>
                  {t("own.buyerAddress")} <Bt term="BT-49" />
                </span>
                <input value={draft.buyerEInvoiceAddress} onChange={(e) => field("buyerEInvoiceAddress", e.target.value)} />
              </label>
              <EInvoiceFormat value={draft.eInvoiceFormat} onChange={(v) => field("eInvoiceFormat", v)} />
            </div>
            <div className="editor-facts">
              <Fact label={t("p2.order")} value={p.orderNo} />
              <Fact label={t("own.project")} value={p.projectNo} bt="BT-11" />
              <Fact label={t("list.colCustomer")} value={p.customerNo} />
              <Fact label={t("p2.debtor")} value={p.debtorNo} />
              <Fact label={t("p2.serials")} value={p.serialRange} />
              {p.correctedInvoiceNo && (
                <Fact
                  label={t("own.corrects")}
                  bt={["BT-25", "BT-26"]}
                  value={
                    p.correctedInvoiceDate
                      ? t("p2.correctsOf", { no: p.correctedInvoiceNo, date: germanDay(p.correctedInvoiceDate) })
                      : p.correctedInvoiceNo
                  }
                />
              )}
            </div>
            <div className="editor-grid contacts">
              {CONTACTS.map((which) => {
                const c = contactOf(draft, p, which);
                const label = t(`own.${which}`);
                const [name, phone, email] = CONTACT_TERMS[which];
                return (
                  <Fragment key={which}>
                    <label className="field">
                      <span>
                        {label} <Bt term={name} />
                      </span>
                      <input value={c.name} onChange={(e) => update(setContact(draft, p, which, { name: e.target.value }))} />
                    </label>
                    <label className="field">
                      <span>
                        {t("own.phone", { label })} <Bt term={phone} />
                      </span>
                      <input value={c.phone} onChange={(e) => update(setContact(draft, p, which, { phone: e.target.value }))} />
                    </label>
                    <label className="field">
                      <span>
                        {t("own.email", { label })} <Bt term={email} />
                      </span>
                      <input value={c.email} onChange={(e) => update(setContact(draft, p, which, { email: e.target.value }))} />
                    </label>
                  </Fragment>
                );
              })}
            </div>
            <div className="editor-grid two">
              <label className="field">
                <span>
                  {t("own.recipient")} <Bt term="BT-44" />
                </span>
                <Lines label={t("own.recipient")} value={draft.recipient} onChange={(v) => field("recipient", v)} rows={6} />
              </label>
              <label className="field">
                <span>
                  {t("own.subject")} <Bt term="BT-22" />
                </span>
                <Lines label={t("own.subject")} value={draft.subject} onChange={(v) => field("subject", v)} rows={6} />
              </label>
            </div>
          </section>

          <section className="panel editor-panel">
            <h2>{t("own.positions")}</h2>
            <div className="table-scroll">
              <table className="editor-table">
                <thead>
                  <tr>
                    <th>{t("p2.colOn")}</th>
                    <th>
                      {t("own.colPos")} <Bt term="BT-126" />
                    </th>
                    <th>
                      {t("own.colText")} <Bt term={["BT-153", "BT-154"]} />
                    </th>
                    <th className="num">
                      {t("own.colQuantity")} <Bt term="BT-129" />
                    </th>
                    <th>
                      {t("own.colUnit")} <Bt term="BT-130" />
                    </th>
                    <th className="num">
                      {t("own.colPrice")} <Bt term="BT-146" />
                    </th>
                    <th className="num">
                      {t("own.colTotal")} <Bt term="BT-131" />
                    </th>
                    <th className="num">
                      {t("own.colVat")} <Bt term={["BT-152", "BT-151"]} />
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {draft.positions.map((pos, i) =>
                    pos.rule === "R1" ? null : (
                      <Fragment key={`${pos.position}-${i}`}>
                        <tr className={pos.included ? "" : "excluded"}>
                          <td className="static">
                            <input
                              type="checkbox"
                              aria-label={t("p2.onInvoice", { pos: pos.position })}
                              checked={pos.included}
                              onChange={() => update(togglePosition(draft, i))}
                            />
                          </td>
                          <td className="static">
                            {pos.position}
                            {pos.source !== "p2plus" && (
                              <button
                                className="icon-button"
                                aria-label={t("own.removePosition", { pos: pos.position })}
                                title={t("p2.removeAdded")}
                                onClick={() => update(removePosition(draft, i))}
                              >
                                <Trash2 size={14} />
                              </button>
                            )}
                          </td>
                          <td className="text-cell">
                            <textarea
                              aria-label={t("own.textOf", { pos: pos.position })}
                              rows={Math.min(6, Math.max(1, Math.ceil(pos.text.length / 70)))}
                              value={pos.text}
                              onChange={(e) => update(editPosition(draft, i, { text: e.target.value }))}
                            />
                            {pos.source === "order" && <small className="muted">{t("p2.fromOrder")}</small>}
                            {pos.source === "manual" && <small className="muted">{t("p2.byHand")}</small>}
                          </td>
                          <td>
                            <NumberField
                              label={t("own.quantityOf", { pos: pos.position })}
                              value={pos.quantity}
                              onCommit={(v) => update(editPosition(draft, i, { quantity: v }))}
                            />
                          </td>
                          <td>
                            <input
                              className="cell-input unit"
                              aria-label={t("own.unitOf", { pos: pos.position })}
                              value={pos.unit}
                              onChange={(e) => update(editPosition(draft, i, { unit: e.target.value }))}
                            />
                          </td>
                          <td>
                            <NumberField
                              money
                              label={t("own.priceOf", { pos: pos.position })}
                              value={pos.unitPrice}
                              onCommit={(v) => update(editPosition(draft, i, { unitPrice: v }))}
                            />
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
                                aria-label={t("own.longTextOf", { pos: pos.position })}
                                placeholder={t("p2.longTextPlaceholder")}
                                rows={Math.min(14, Math.max(2, pos.description.split("\n").length + 1))}
                                value={pos.description}
                                onChange={(e) => update(describePosition(draft, i, e.target.value))}
                              />
                            </td>
                          </tr>
                        )}
                      </Fragment>
                    ),
                  )}
                </tbody>
              </table>
            </div>
            <div className="position-actions">
              <button className="button secondary" onClick={() => update(addPosition(draft))}>
                <Plus size={15} /> {t("own.addPosition")}
              </button>
              {offers.length > 0 && (
                <select
                  aria-label={t("p2.addFromOrder")}
                  value=""
                  onChange={(e) => {
                    const from = offers[Number(e.target.value)];
                    if (from) update(addPosition(draft, from));
                  }}
                >
                  <option value="">{t("p2.addFromOrderOption", { order: p.orderNo })}</option>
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
              <h2>{t("p2.deducted")}</h2>
              {/* One line as on the print; the single invoices open below it, at once when one was not found. */}
              <details className="deductions" open={draft.deductions.some((d) => d.unresolved)}>
                <summary className="deduction deduction-total">
                  <ChevronRight size={16} aria-hidden />
                  <strong>
                    {t("p2.paidSum")} <Bt term="BT-113" />
                  </strong>
                  <span className="muted">
                    {t("p2.deductedOf", {
                      included: String(draft.deductions.filter((d) => d.included).length),
                      all: String(draft.deductions.length),
                    })}
                  </span>
                  <span className="deduction-sums">
                    {t("p2.sums", { net: money(sums.deductionsNet), vat: money(sums.deductionsVat) })}{" "}
                    <strong>{t("p2.grossSum", { gross: money(sums.deductionsGross) })}</strong>
                  </span>
                </summary>
                <div className="deduction-list">
                  {draft.deductions.map((d, i) => (
                    <div key={d.invoiceNo} className={`deduction${d.included ? "" : " excluded"}`}>
                      <div className="deduction-head">
                        <label>
                          <input
                            type="checkbox"
                            checked={d.included}
                            onChange={() => update(toggleDeduction(draft, i))}
                            aria-label={t("p2.deduct", { no: d.invoiceNo })}
                          />
                          <strong>
                            {t(kindKey(d.kind))} {d.numberPrinted || d.invoiceNo}
                          </strong>
                          <span className="muted">
                            {" "}
                            {d.invoiceNo}
                            {d.date ? ` · ${germanDay(d.date)}` : ""}
                          </span>
                        </label>
                        {d.unresolved && <span className="badge rose">{t("p2.notFound")}</span>}
                        <span className="deduction-sums">
                          {t("p2.sums", { net: money(d.net), vat: money(d.vat) })}{" "}
                          <strong>{t("p2.grossSum", { gross: money(d.net + d.vat) })}</strong>
                        </span>
                      </div>
                      <Payments block={i} entries={d.payments} onChange={(v) => update(setPayments(draft, i, v))} />
                      {d.payments.length > 0 && <div className="muted small">{t("p2.paymentsTyped", { sum: money(paid(d)) })}</div>}
                    </div>
                  ))}
                </div>
              </details>
            </section>
          )}

          <section className="panel editor-panel">
            <h2>{t("own.totals")}</h2>
            <table className="totals-table">
              <tbody>
                <tr>
                  <td>
                    {t("p2.positionsNet")} <Bt term="BT-109" />
                  </td>
                  <td className="num">{money(sums.positionsNet)}</td>
                </tr>
                <tr>
                  <td>{t("p2.deductedNet")}</td>
                  <td className="num">{money(sums.deductionsNet ? -sums.deductionsNet : 0)}</td>
                </tr>
                <tr className="strong">
                  <td>{t("p2.remainingNet")}</td>
                  <td className="num">{money(sums.remainingNet)}</td>
                </tr>
                <tr>
                  <td>{t("own.vat")}</td>
                  <td className="num">{money(sums.remainingVat)}</td>
                </tr>
                <tr className="strong">
                  <td>
                    {t("p2.remainingGross")} <Bt term="BT-115" />
                  </td>
                  <td className="num">{money(sums.remainingGross)}</td>
                </tr>
                <tr className="muted">
                  <td>{t("p2.booked")}</td>
                  <td className="num">{money(sums.bookedGross)}</td>
                </tr>
              </tbody>
            </table>
            {sums.warning ? <Notice kind="warn">{sums.warning}</Notice> : <Notice kind="ok">{t("p2.matches")}</Notice>}
          </section>
          <Remark value={draft.remark ?? ""} onChange={(v) => field("remark", v)} />
          <InvoiceAttachments
            onShow={(file) => {
              setShownFile(file);
              setTab("files");
            }}
            owner={`no=${encodeURIComponent(no)}`}
            files={draft.attachments ?? []}
            canChange={canWrite}
            onChange={(change) => {
              setTab("edit");
              setSavedNote("");
              setDraft((current) => current && { ...current, attachments: change(current.attachments ?? []) });
            }}
          />
          <BtPanel />
        </BtProvider>
      )}
    </>
  );
}

function ExportChecks({ check }: { check: ExportCheck }) {
  const { t } = useT();
  const rows = [
    ["ZUGFeRD", check.zugferd],
    ["XRechnung", check.xrechnung],
  ] as const;
  return (
    <section className="panel editor-panel export-checks" aria-label={t("p2.check")}>
      {rows.map(([name, c]) => (
        <div key={name} className="export-check">
          <span className={`badge ${c.ok ? "green" : "rose"}`}>{c.ok ? t("p2.ready", { name }) : t("p2.notReady", { name })}</span>
          {c.problems.length > 0 && (
            <ul>
              {c.problems.map((m) => (
                <li key={m}>{m}</li>
              ))}
            </ul>
          )}
          {c.warnings.length > 0 && (
            <details>
              <summary>{t("p2.notes", { count: c.warnings.length })}</summary>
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
  const { t } = useT();
  const set = (i: number, change: Partial<PaymentEntry>) => onChange(entries.map((e, j) => (j === i ? { ...e, ...change } : e)));
  return (
    <div className="payments">
      {entries.map((e, i) => (
        <div className="payment-row" key={i}>
          <DateField label={t("p2.paymentDate", { n: i + 1, block: block + 1 })} value={e.date} onCommit={(v) => set(i, { date: v })} />
          <NumberField money label={t("p2.paymentAmount", { n: i + 1, block: block + 1 })} value={e.amount} onCommit={(v) => set(i, { amount: v })} />
          <button
            className="icon-button"
            aria-label={t("p2.removePayment", { n: i + 1 })}
            onClick={() => onChange(entries.filter((_, j) => j !== i))}
          >
            <Trash2 size={16} />
          </button>
        </div>
      ))}
      <button className="button ghost small" onClick={() => onChange([...entries, { date: null, amount: 0 }])}>
        <Plus size={15} /> {t("p2.payment")}
      </button>
    </div>
  );
}

export default function P2PlusInvoicePage() {
  return (
    <Suspense>
      <Editor />
    </Suspense>
  );
}