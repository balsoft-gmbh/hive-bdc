"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Fragment, Suspense, useCallback, useEffect, useRef, useState } from "react";
import { Copy, Download, FilePlus2, Plus, Search, Stamp, Trash2 } from "lucide-react";
import { Bt, BtBar, BtPanel, BtProvider, useBtFields } from "@/components/bt-fields";
import { AttachmentPreview } from "@/components/attachment-preview";
import { InvoiceAttachments } from "@/components/invoice-attachments";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { RecordLine } from "@/components/created-changed";
import { XRechnungBox } from "@/components/xrechnung-box";
import { BackLink, DateField, EInvoiceFormat, Lines, NumberField, Remark } from "@/components/p2plus-fields";
import { useT } from "@/components/i18n";
import { apiMessage, kindKey, problemText as translateProblem, type Args } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import { useListHref } from "@/lib/list-state";
import {
  openWarnings,
  ZERO_VAT,
  addPosition,
  berlinTime,
  CONTACT_TERMS,
  CONTACTS,
  describePosition,
  editPosition,
  germanDay,
  money,
  OWN_KINDS,
  ownChanged,
  ownTitle,
  pickBuyer,
  removePosition,
  type Contact,
  type ContactKey,
  type CustomerHit,
  type OwnAnswer,
  type OwnInvoice,
  type ReworkDraft,
  openTab,
  withAmounts,
} from "@/lib/p2pluslogic";

// An invoice made in Hive BDC: a draft until it is issued, then read only. Issuing takes the next number of the
// company's range and keeps the PDF and the e-invoices; a user with role Invoices.EditIssued may change it later with a reason,
// which keeps a new version. A mistake is otherwise put right with a correction invoice.

const EMPTY_CONTACT: Contact = { name: "", phone: "", email: "" };

type Problem = { code?: string; text: string; args?: Args };

function BuyerSearch({ onPick, disabled, company }: { onPick: (hit: CustomerHit) => void; disabled: boolean; company: string }) {
  const { t, error: message } = useT();
  const [text, setText] = useState("");
  const [hits, setHits] = useState<CustomerHit[] | null>(null);
  const [error, setError] = useState("");
  useEffect(() => {
    const q = text.trim();
    if (q.length < 2) {
      setHits(null);
      return;
    }
    let live = true;
    const timer = setTimeout(() => {
      api<CustomerHit[]>(`/p2plus/customers?q=${encodeURIComponent(q)}&company=${encodeURIComponent(company)}`)
        .then((h) => {
          if (!live) return;
          setHits(h);
          setError("");
        })
        .catch((e) => live && setError(message(e)));
    }, 300);
    return () => {
      live = false;
      clearTimeout(timer);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [text, company]);
  return (
    <div className="buyer-search">
      <label className="field">
        <span>{t("own.buyerSearch")}</span>
        <span className="buyer-search-input">
          <Search size={15} aria-hidden="true" />
          <input
            aria-label={t("own.buyerSearchLabel")}
            placeholder={t("own.buyerSearchPlaceholder")}
            value={text}
            disabled={disabled}
            onChange={(e) => setText(e.target.value)}
          />
        </span>
      </label>
      {error && <Notice kind="error">{error}</Notice>}
      {hits && hits.length === 0 && <p className="muted small">{t("own.buyerNone", { text: text.trim() })}</p>}
      {hits && hits.length > 0 && (
        <ul className="buyer-hits" aria-label={t("own.buyerHits")}>
          {hits.map((h) => (
            <li key={h.customerNo}>
              <button
                type="button"
                className="buyer-hit"
                onClick={() => {
                  onPick(h);
                  setText("");
                  setHits(null);
                }}
              >
                <strong>{h.name}</strong>
                <span className="muted">
                  {h.customerNo} · {[h.address.street, `${h.address.postcode} ${h.address.city}`.trim()].filter(Boolean).join(", ")}
                </span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

function OwnEditor() {
  const backToList = useListHref("invoices", "/invoices/");
  const { t, language, error: message } = useT();
  const router = useRouter();
  const params = useSearchParams();
  const id = params.get("id") ?? "";
  const [answer, setAnswer] = useState<OwnAnswer | null>(null);
  const [invoice, setInvoice] = useState<OwnInvoice | null>(null);
  const [baseline, setBaseline] = useState<OwnInvoice | null>(null);
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<Problem[]>([]);
  const [conflict, setConflict] = useState("");
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState("");
  const [chosenTab, setTab] = useState(params.get("view") === "files" ? "files" : "edit");
  const [shownFile, setShownFile] = useState("");
  const files = invoice?.draft.attachments ?? [];
  const tab = openTab(chosenTab, files);
  const [editing, setEditing] = useState(false);
  const [reason, setReason] = useState("");
  const [adding, setAdding] = useState(false);
  const [preview, setPreview] = useState<{ url: string; warnings: string[] } | null>(null);
  const [previewError, setPreviewError] = useState("");
  const [previewing, setPreviewing] = useState(false);
  const recalcTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const recalcRun = useRef(0);
  const previewRun = useRef(0);

  const take = (a: OwnAnswer) => {
    setAnswer(a);
    setInvoice(a.invoice);
    setBaseline(a.invoice);
  };

  const load = useCallback(async () => {
    setError("");
    setConflict("");
    setProblems([]);
    try {
      take(await api<OwnAnswer>(`/invoices/own?id=${encodeURIComponent(id)}`));
      setEditing(false);
      setAdding(false);
    } catch (e) {
      setError(message(e));
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id]);

  useEffect(() => {
    if (id) void load();
  }, [id, load]);

  const bt = useBtFields(`/invoices/own/terms?id=${encodeURIComponent(id)}`, invoice);
  const dirty = ownChanged(invoice, baseline);
  useEffect(() => {
    if (!dirty) return;
    const warn = (e: BeforeUnloadEvent) => e.preventDefault();
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [dirty]);

  // Totals come from the service, as for P2Plus invoices; only the newest answer is taken.
  const update = (next: OwnInvoice) => {
    setInvoice(next);
    setNote("");
    if (recalcTimer.current) clearTimeout(recalcTimer.current);
    recalcTimer.current = setTimeout(async () => {
      const run = ++recalcRun.current;
      try {
        const d = await api<ReworkDraft>(`/invoices/own/recalculate?id=${encodeURIComponent(id)}`, { method: "POST", body: JSON.stringify(next) });
        if (run !== recalcRun.current) return;
        setInvoice(
          (current) =>
            current && {
              ...current,
              draft: {
                ...current.draft,
                totals: d.totals,
                positions: current.draft.positions.map((p, i) => withAmounts(p, d.positions[i])),
              },
            },
        );
      } catch (e) {
        if (run === recalcRun.current) setError(message(e));
      }
    }, 300);
  };

  const send = async (what: string, path: string, method: string, body: unknown, done: string) => {
    setBusy(what);
    setError("");
    setConflict("");
    setProblems([]);
    try {
      take(await api<OwnAnswer>(path, { method, body: JSON.stringify(body) }));
      setNote(done);
      return true;
    } catch (e) {
      const body = e instanceof ApiError ? (e.body as { code?: string; messages?: Problem[]; problems?: string[] } | null) : null;
      const listed: Problem[] = body?.messages ?? (body?.problems ?? []).map((text) => ({ text }));
      if (body?.code === "conflict") setConflict(message(e));
      else if (listed.length) setProblems(listed);
      else setError(message(e));
      return false;
    } finally {
      setBusy("");
    }
  };

  const save = () => invoice && send("save", `/invoices/own?id=${encodeURIComponent(id)}`, "PUT", invoice, t("own.savedDraft"));

  const issue = async () => {
    if (!invoice || !answer?.company) return;
    if (
      !window.confirm(
        invoice.assignedNumber
          ? t("own.confirmIssueAssigned", { number: invoice.assignedNumber })
          : t("own.confirmIssue", { company: answer.company.name || answer.company.code }),
      )
    )
      return;
    if (await send("issue", `/invoices/own/issue?id=${encodeURIComponent(id)}`, "POST", invoice, t("own.issued"))) setTab("edit");
  };

  const saveChange = async () => {
    if (!invoice) return;
    if (await send("change", `/invoices/own/issued?id=${encodeURIComponent(id)}`, "PUT", { invoice, reason }, t("own.changed"))) {
      setEditing(false);
      setReason("");
    }
  };

  const drop = async () => {
    if (!window.confirm(t("own.confirmDelete"))) return;
    try {
      await api(`/invoices/own?id=${encodeURIComponent(id)}`, { method: "DELETE" });
      router.push(backToList);
    } catch (e) {
      setError(message(e));
    }
  };

  const startNew = async (body: Record<string, string>) => {
    if (!answer?.company) return;
    setBusy("new");
    try {
      const a = await api<OwnAnswer>("/invoices/own", { method: "POST", body: JSON.stringify({ company: answer.company.code, ...body }) });
      router.push(`/invoices/own/?id=${encodeURIComponent(a.invoice.id)}`);
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy("");
    }
  };

  // The PDF tab prints what is on screen; an issued invoice's kept files are on their own tabs.
  useEffect(() => {
    if (tab !== "pdf" || !invoice) return;
    const run = ++previewRun.current;
    const timer = setTimeout(async () => {
      setPreviewing(true);
      try {
        const kept = await api<{ id: string; warnings: string[] }>(`/invoices/own/preview?id=${encodeURIComponent(id)}&keep=1`, {
          method: "POST",
          body: JSON.stringify(invoice),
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
  }, [tab, invoice, id]);

  if (!id) return <Notice kind="error">{t("own.openFromList")}</Notice>;
  if (error && !answer)
    return (
      <>
        <BackLink />
        <Notice kind="error">{error}</Notice>
      </>
    );
  if (!answer || !invoice) return <p className="muted">{t("own.reading")}</p>;

  const issued = invoice.status === "issued";
  const locked = issued && !editing;
  const d = invoice.draft;
  const sums = d.totals;
  const zeroVat = d.positions.some((p) => p.vatRate === 0);
  const canWrite = answer.may.write ?? true;
  const problemText = (p: Problem) => translateProblem(language, p);
  const draftField = <K extends keyof ReworkDraft>(key: K, value: ReworkDraft[K]) => update({ ...invoice, draft: { ...d, [key]: value } });
  const buyerField = (key: keyof OwnInvoice["buyer"], value: string) => update({ ...invoice, buyer: { ...invoice.buyer, [key]: value } });
  const contact = (which: ContactKey) => d[which] ?? EMPTY_CONTACT;
  const setContactField = (which: ContactKey, change: Partial<Contact>) => draftField(which, { ...contact(which), ...change });
  const current = answer.versions.at(-1);
  const changed = invoice.changes.filter((c) => !c.added);
  const file = (v: number, format: string) => `/api/invoices/own/file?id=${encodeURIComponent(id)}&v=${v}&format=${format}`;
  const pattern = answer.company?.numberPattern;
  const origin = answer.invoice.import;

  return (
    <>
      <BackLink />
      <PageHeading
        eyebrow={t("own.eyebrow", { kind: t(kindKey(invoice.kind)).toUpperCase() })}
        title={
          <span className="title-with-tag">
            {issued ? `${d.title} ${invoice.number}` : t("own.titleDraft", { title: d.title })}{" "}
            <span className="badge source-tag source-invoice">{t("source.invoice")}</span>
            {!issued && <span className="badge amber">{t("state.draft")}</span>}
          </span>
        }
        description={
          issued
            ? t("own.issuedBy", { when: berlinTime(invoice.issuedAt), who: invoice.issuedBy, company: answer.company?.name ?? invoice.company })
            : invoice.assignedNumber
              ? t("own.notIssuedAssigned", { number: invoice.assignedNumber })
              : pattern
                ? t("own.notIssuedPattern", { company: answer.company?.name ?? invoice.company, pattern })
                : t("own.notIssued", { company: answer.company?.name ?? invoice.company })
        }
        actions={
          issued ? (
            <>
              {canWrite && (
                <>
                  <button className="button secondary" disabled={!!busy} onClick={() => void startNew({ copyId: id, kind: invoice.kind })}>
                    <Copy size={15} /> {t("own.copy")}
                  </button>
                  <button className="button secondary" disabled={!!busy} onClick={() => void startNew({ correctsId: id })}>
                    <FilePlus2 size={15} /> {t("own.correction")}
                  </button>
                </>
              )}
              {current && (
                <>
                  <a className="button secondary" href={file(current.issue, "zugferd")} download>
                    <Download size={15} /> ZUGFeRD
                  </a>
                  {current.xrechnung ? (
                    <a className="button secondary" href={file(current.issue, "xrechnung")} download>
                      <Download size={15} /> XRechnung
                    </a>
                  ) : (
                    <button className="button secondary" aria-expanded={adding} disabled={!!busy || editing} onClick={() => setAdding(!adding)}>
                      <FilePlus2 size={15} /> XRechnung
                    </button>
                  )}
                </>
              )}
              {answer.may.editIssued && !editing && (
                <button
                  className="button primary"
                  onClick={() => {
                    setEditing(true);
                    setAdding(false);
                  }}
                >
                  {t("own.editIssued")}
                </button>
              )}
            </>
          ) : canWrite ? (
            <>
              <button className="button secondary" disabled={!!busy} onClick={() => void drop()}>
                <Trash2 size={15} /> {t("own.delete")}
              </button>
              <button className="button secondary" disabled={!dirty || !!busy} onClick={() => void save()}>
                {busy === "save" ? t("common.saving") : dirty ? t("own.saveDraft") : t("common.saved")}
              </button>
              {answer.may.issue && (
                <button
                  className="button primary"
                  disabled={!!busy || !(answer.company?.numberPattern || invoice.assignedNumber)}
                  onClick={() => void issue()}
                >
                  <Stamp size={15} /> {busy === "issue" ? t("own.issuing") : t("own.issue")}
                </button>
              )}
            </>
          ) : undefined
        }
      />
      <RecordLine
        created={{ by: answer.invoice.createdBy, at: answer.invoice.createdAt }}
        changed={{ by: answer.invoice.modifiedBy, at: answer.invoice.modifiedAt }}
        excel={origin?.fileId ? { id: origin.fileId, name: origin.fileName, row: origin.row } : null}
      />
      {answer.companyProblems.length > 0 && !issued && (
        <Notice kind="warn">
          {(answer.companyMessages ?? answer.companyProblems.map((text) => ({ text }))).map((m) => problemText(m)).join(" ")}{" "}
          <Link href="/invoices/companies/">{t("nav.companies")}</Link>
        </Notice>
      )}
      {conflict && (
        <Notice kind="error">
          {conflict}{" "}
          <button className="button secondary small" onClick={() => void load()}>
            {t("common.reload")}
          </button>
        </Notice>
      )}
      {error && <Notice kind="error">{error}</Notice>}
      {problems.length > 0 && (
        <Notice kind="error">
          <div>
            {problems.map((p, i) => (
              <div key={i}>{problemText(p)}</div>
            ))}
          </div>
        </Notice>
      )}
      {!issued && openWarnings(invoice).length > 0 && (
        <Notice kind="warn">
          <div>
            {openWarnings(invoice).map((w, i) => (
              <div key={i}>{problemText(w)}</div>
            ))}
          </div>
        </Notice>
      )}
      {note && !dirty && <Notice kind="ok">{note}</Notice>}
      {issued && !editing && !answer.may.editIssued && <Notice kind="info">{t("own.readOnly")}</Notice>}
      {issued && changed.length > 0 && (
        <Notice kind="warn">
          {changed.map((c) => (
            <div key={c.issue}>{t("own.changedAfter", { issue: c.issue, who: c.by, when: berlinTime(c.at), reason: c.reason })}</div>
          ))}
        </Notice>
      )}
      {adding && !editing && current && !current.xrechnung && (
        <XRechnungBox
          key={invoice.version}
          answer={answer}
          onClose={() => setAdding(false)}
          onMade={(a) => {
            take(a);
            setAdding(false);
            setNote(t("own.xrechnungMade"));
            const link = document.createElement("a");
            link.href = file(current.issue, "xrechnung");
            link.download = "";
            link.click();
          }}
        />
      )}
      {editing && (
        <section className="panel editor-panel change-reason" aria-label={t("own.editIssued")}>
          <label className="field">
            <span>{t("own.reasonLabel")}</span>
            <input value={reason} onChange={(e) => setReason(e.target.value)} />
          </label>
          <div className="position-actions">
            <button
              className="button secondary"
              onClick={() => {
                setEditing(false);
                setInvoice(baseline);
                setReason("");
              }}
            >
              {t("common.cancel")}
            </button>
            <button className="button primary" disabled={!reason.trim() || !!busy} onClick={() => void saveChange()}>
              {busy === "change" ? t("common.saving") : t("own.saveVersion")}
            </button>
          </div>
        </section>
      )}

      <div className="editor-tabs" role="tablist" aria-label={t("p2.views")}>
        <button role="tab" aria-selected={tab === "edit"} className={tab === "edit" ? "active" : ""} onClick={() => setTab("edit")}>
          {locked ? t("own.tabInvoice") : t("own.tabEdit")}
        </button>
        {!locked && (
          <button role="tab" aria-selected={tab === "pdf"} className={tab === "pdf" ? "active" : ""} onClick={() => setTab("pdf")}>
            {dirty ? t("own.tabPdfUnsaved") : t("own.tabPdf")}
          </button>
        )}
        {answer.versions.map((v) => (
          <button
            key={v.issue}
            role="tab"
            aria-selected={tab === `v:${v.issue}`}
            className={tab === `v:${v.issue}` ? "active" : ""}
            onClick={() => setTab(`v:${v.issue}`)}
          >
            {v.issue === 1 ? t("own.tabIssued") : t("own.tabVersion", { issue: v.issue })}
          </button>
        ))}
        {files.length > 0 && (
          <button role="tab" aria-selected={tab === "files"} className={tab === "files" ? "active" : ""} onClick={() => setTab("files")}>
            {t("attach.tab", { count: files.length })}
          </button>
        )}
      </div>

      {tab === "pdf" && !locked && (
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
            {previewing ? t("own.printing") : issued ? t("own.previewChange") : t("own.previewDraft")}
          </p>
          {preview && !previewError && (
            <iframe className="pdf-frame" title={t("p2.pdfOf", { no: invoice.number || t("state.draft") })} src={preview.url} />
          )}
        </>
      )}
      {tab.startsWith("v:") && (
        <iframe className="pdf-frame" title={t("own.tabVersion", { issue: tab.slice(2) })} src={file(Number(tab.slice(2)), "pdf")} />
      )}

      {tab === "files" && <AttachmentPreview owner={`id=${encodeURIComponent(id)}`} files={files} chosen={shownFile} onChoose={setShownFile} />}
      {tab === "edit" && <BtBar bt={bt} />}
      {tab === "edit" && (
        <BtProvider bt={bt}>
          <fieldset className="own-form" disabled={locked}>
            <section className="panel editor-panel">
              <h2>{t("own.buyer")}</h2>
              {!locked && answer.p2plus && <BuyerSearch disabled={locked} company={invoice.company} onPick={(h) => update(pickBuyer(invoice, h))} />}
              <div className="editor-grid">
                <label className="field">
                  <span>
                    {t("own.buyerName")} <Bt term="BT-44" />
                  </span>
                  <input value={invoice.buyer.name} onChange={(e) => buyerField("name", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.street")} <Bt term="BT-50" />
                  </span>
                  <input value={invoice.buyer.street} onChange={(e) => buyerField("street", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.postcode")} <Bt term="BT-53" />
                  </span>
                  <input value={invoice.buyer.postcode} onChange={(e) => buyerField("postcode", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.city")} <Bt term="BT-52" />
                  </span>
                  <input value={invoice.buyer.city} onChange={(e) => buyerField("city", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.country")} <Bt term="BT-55" />
                  </span>
                  <input
                    value={invoice.buyer.country}
                    maxLength={2}
                    placeholder="DE"
                    onChange={(e) => buyerField("country", e.target.value.toUpperCase())}
                  />
                </label>
                <label className="field">
                  <span>
                    {t("own.customerNo")} <Bt />
                  </span>
                  <input value={invoice.customerNo} onChange={(e) => update({ ...invoice, customerNo: e.target.value })} />
                </label>
                <label className="field">
                  <span>
                    {t("own.project")} <Bt term="BT-11" />
                  </span>
                  <input value={invoice.projectNo} onChange={(e) => update({ ...invoice, projectNo: e.target.value })} />
                </label>
                <label className="field">
                  <span>
                    {t("own.buyerReference")} <Bt term="BT-10" />
                  </span>
                  <input value={d.buyerReference} onChange={(e) => draftField("buyerReference", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.buyerAddress")} <Bt term="BT-49" />
                  </span>
                  <input value={d.buyerEInvoiceAddress} onChange={(e) => draftField("buyerEInvoiceAddress", e.target.value)} />
                </label>
                <EInvoiceFormat value={d.eInvoiceFormat} onChange={(v) => draftField("eInvoiceFormat", v)} decides />
              </div>
              <div className="editor-grid">
                <label className="field">
                  <span>
                    {t("own.buyerVatId")} <Bt term="BT-48" />
                  </span>
                  <input value={d.buyerVatId ?? ""} onChange={(e) => draftField("buyerVatId", e.target.value)} />
                </label>
                {(zeroVat || d.vatCategory) && (
                  <label className="field">
                    <span>
                      {t("own.vatCategory")} <Bt term="BT-151" />
                    </span>
                    <select value={d.vatCategory ?? ""} onChange={(e) => draftField("vatCategory", e.target.value)}>
                      <option value="">{t("own.vatCategoryNone")}</option>
                      {ZERO_VAT.map((c) => (
                        <option key={c} value={c}>
                          {t(`own.vatCategory${c}`)}
                        </option>
                      ))}
                    </select>
                  </label>
                )}
                {invoice.import &&
                  (["vatNote", "buyerVatNote", "sellerVatNote"] as const).map((key) => (
                    <label className="field" key={key}>
                      <span>
                        {t(`own.${key}`)} <Bt term={key === "vatNote" ? "BT-120" : undefined} />
                      </span>
                      <input value={d[key] ?? ""} onChange={(e) => draftField(key, e.target.value)} />
                    </label>
                  ))}
              </div>
              <div className="editor-grid two">
                <label className="field">
                  <span>
                    {t("own.recipient")} <Bt term="BT-44" />
                  </span>
                  <Lines label={t("own.recipient")} value={d.recipient} onChange={(v) => draftField("recipient", v)} rows={6} />
                </label>
                <label className="field">
                  <span>
                    {t("own.subject")} <Bt term="BT-22" />
                  </span>
                  <Lines label={t("own.subject")} value={d.subject} onChange={(v) => draftField("subject", v)} rows={6} />
                </label>
              </div>
            </section>

            <section className="panel editor-panel">
              <h2>{t("own.header")}</h2>
              <div className="editor-grid">
                <label className="field">
                  <span>
                    {t("own.kind")} <Bt term="BT-3" />
                  </span>
                  <select
                    value={invoice.kind}
                    disabled={issued}
                    onChange={(e) => {
                      const kind = e.target.value as OwnInvoice["kind"];
                      const title = d.title === ownTitle(invoice.kind) ? ownTitle(kind) : d.title;
                      update({ ...invoice, kind, draft: { ...d, title } });
                    }}
                  >
                    {OWN_KINDS.map((k) => (
                      <option key={k.kind} value={k.kind}>
                        {t(kindKey(k.kind))}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="field">
                  <span>
                    {t("own.title")} <Bt />
                  </span>
                  <input value={d.title} onChange={(e) => draftField("title", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.date")} <Bt term="BT-2" />
                  </span>
                  <DateField label={t("own.date")} value={d.date} onCommit={(v) => draftField("date", v)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.initials")} <Bt />
                  </span>
                  <input value={d.initials ?? ""} maxLength={12} onChange={(e) => draftField("initials", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.due")} <Bt term="BT-9" />
                  </span>
                  <DateField label={t("own.due")} value={d.dueDate} onCommit={(v) => draftField("dueDate", v)} />
                </label>
                {invoice.import && (
                  <label className="field">
                    <span>
                      {t("own.paymentTerms")} <Bt term="BT-20" />
                    </span>
                    <input value={d.paymentTerms ?? ""} onChange={(e) => draftField("paymentTerms", e.target.value)} />
                  </label>
                )}
                <label className="field">
                  <span>
                    {t("own.acceptance")} <Bt term="BT-72" />
                  </span>
                  <DateField label={t("own.acceptance")} value={d.acceptanceDate} onCommit={(v) => draftField("acceptanceDate", v)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.yourOrder")} <Bt term="BT-13" />
                  </span>
                  <input value={d.yourOrder} onChange={(e) => draftField("yourOrder", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.yourReference")} <Bt />
                  </span>
                  <input value={d.yourReference} onChange={(e) => draftField("yourReference", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.customerOrder")} <Bt term="BT-22" />
                  </span>
                  <input value={d.customerOrderNo ?? ""} onChange={(e) => draftField("customerOrderNo", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.contractNo")} <Bt term="BT-12" />
                  </span>
                  <input value={d.contractNo ?? ""} onChange={(e) => draftField("contractNo", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.tenderNo")} <Bt term="BT-17" />
                  </span>
                  <input value={d.tenderNo ?? ""} onChange={(e) => draftField("tenderNo", e.target.value)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.periodStart")} <Bt term="BT-73" />
                  </span>
                  <DateField label={t("own.periodStart")} value={d.periodStart ?? null} onCommit={(v) => draftField("periodStart", v)} />
                </label>
                <label className="field">
                  <span>
                    {t("own.periodEnd")} <Bt term="BT-74" />
                  </span>
                  <DateField label={t("own.periodEnd")} value={d.periodEnd ?? null} onCommit={(v) => draftField("periodEnd", v)} />
                </label>
                {invoice.kind === "correction" && (
                  <>
                    <label className="field">
                      <span>
                        {t("own.corrects")} <Bt term="BT-25" />
                      </span>
                      <input value={invoice.correctedNumber} onChange={(e) => update({ ...invoice, correctedNumber: e.target.value })} />
                    </label>
                    <label className="field">
                      <span>
                        {t("own.correctsOf")} <Bt term="BT-26" />
                      </span>
                      <DateField
                        label={t("own.correctsOf")}
                        value={invoice.correctedDate}
                        onCommit={(v) => update({ ...invoice, correctedDate: v })}
                      />
                    </label>
                  </>
                )}
              </div>
              <div className="editor-grid contacts">
                {CONTACTS.map((which) => {
                  const c = contact(which);
                  const label = t(`own.${which}`);
                  const [name, phone, email] = CONTACT_TERMS[which];
                  return (
                    <Fragment key={which}>
                      <label className="field">
                        <span>
                          {label} <Bt term={name} />
                        </span>
                        <input value={c.name} onChange={(e) => setContactField(which, { name: e.target.value })} />
                      </label>
                      <label className="field">
                        <span>
                          {t("own.phone", { label })} <Bt term={phone} />
                        </span>
                        <input value={c.phone} onChange={(e) => setContactField(which, { phone: e.target.value })} />
                      </label>
                      <label className="field">
                        <span>
                          {t("own.email", { label })} <Bt term={email} />
                        </span>
                        <input value={c.email} onChange={(e) => setContactField(which, { email: e.target.value })} />
                      </label>
                    </Fragment>
                  );
                })}
              </div>
            </section>

            <section className="panel editor-panel">
              <h2>{t("own.positions")}</h2>
              <div className="table-scroll">
                <table className="editor-table">
                  <thead>
                    <tr>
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
                    {d.positions.length === 0 && (
                      <tr>
                        <td colSpan={7} className="muted">
                          {t("own.noPosition")}
                        </td>
                      </tr>
                    )}
                    {d.positions.map((pos, i) => (
                      <Fragment key={`${pos.position}-${i}`}>
                        <tr>
                          <td className="static">
                            {pos.position}
                            {!locked && (
                              <button
                                className="icon-button"
                                aria-label={t("own.removePosition", { pos: pos.position })}
                                onClick={() => update({ ...invoice, draft: removePosition(d, i) })}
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
                              onChange={(e) => update({ ...invoice, draft: editPosition(d, i, { text: e.target.value }) })}
                            />
                          </td>
                          <td>
                            <NumberField
                              label={t("own.quantityOf", { pos: pos.position })}
                              value={pos.quantity}
                              onCommit={(v) => update({ ...invoice, draft: editPosition(d, i, { quantity: v }) })}
                            />
                          </td>
                          <td>
                            <input
                              className="cell-input unit"
                              aria-label={t("own.unitOf", { pos: pos.position })}
                              value={pos.unit}
                              onChange={(e) => update({ ...invoice, draft: editPosition(d, i, { unit: e.target.value }) })}
                            />
                          </td>
                          <td>
                            <NumberField
                              money
                              label={t("own.priceOf", { pos: pos.position })}
                              value={pos.unitPrice}
                              onCommit={(v) => update({ ...invoice, draft: editPosition(d, i, { unitPrice: v }) })}
                            />
                          </td>
                          <td className="num nowrap static">{money(pos.total)}</td>
                          <td>
                            <NumberField
                              label={t("own.vatOf", { pos: pos.position })}
                              value={pos.vatRate}
                              onCommit={(v) => update({ ...invoice, draft: editPosition(d, i, { vatRate: v }) })}
                            />
                          </td>
                        </tr>
                        <tr className="description-row">
                          <td />
                          <td colSpan={6}>
                            <textarea
                              aria-label={t("own.longTextOf", { pos: pos.position })}
                              placeholder={t("own.longTextPlaceholder")}
                              rows={Math.min(14, Math.max(2, pos.description.split("\n").length + 1))}
                              value={pos.description}
                              onChange={(e) => update({ ...invoice, draft: describePosition(d, i, e.target.value) })}
                            />
                          </td>
                        </tr>
                      </Fragment>
                    ))}
                  </tbody>
                </table>
              </div>
              {!locked && (
                <div className="position-actions">
                  <button className="button secondary" onClick={() => update({ ...invoice, draft: addPosition(d) })}>
                    <Plus size={15} /> {t("own.addPosition")}
                  </button>
                </div>
              )}
            </section>

            <section className="panel editor-panel">
              <h2>{t("own.totals")}</h2>
              <table className="totals-table">
                <tbody>
                  <tr>
                    <td>
                      {t("own.net")} <Bt term="BT-109" />
                    </td>
                    <td className="num">{money(sums.remainingNet)}</td>
                  </tr>
                  <tr>
                    <td>
                      {t("own.vat")} <Bt term="BT-110" />
                    </td>
                    <td className="num">{money(sums.remainingVat)}</td>
                  </tr>
                  <tr className="strong">
                    <td>
                      {t("own.gross")} <Bt term={["BT-112", "BT-115"]} />
                    </td>
                    <td className="num">{money(sums.remainingGross)}</td>
                  </tr>
                </tbody>
              </table>
              {zeroVat && !d.vatCategory && <p className="muted small">{t("own.zeroVat")}</p>}
            </section>
            <Remark value={d.remark ?? ""} onChange={(v) => draftField("remark", v)} disabled={locked} />
            <InvoiceAttachments
              onShow={(file) => {
                setShownFile(file);
                setTab("files");
              }}
              owner={`id=${encodeURIComponent(id)}`}
              files={d.attachments ?? []}
              canChange={!locked && canWrite}
              onChange={(change) => {
                setTab("edit");
                setNote("");
                setInvoice((current) => current && { ...current, draft: { ...current.draft, attachments: change(current.draft.attachments ?? []) } });
              }}
            />
          </fieldset>
          <BtPanel kindIsInput />
        </BtProvider>
      )}
      {issued && answer.versions.length > 0 && (
        <section className="panel editor-panel" aria-label={t("own.versions")}>
          <h2>{t("own.versions")}</h2>
          <table className="editor-table">
            <thead>
              <tr>
                <th>{t("own.colVersion")}</th>
                <th>{t("own.colWhen")}</th>
                <th>{t("own.colWho")}</th>
                <th>{t("own.colWhy")}</th>
                <th>{t("own.colFiles")}</th>
              </tr>
            </thead>
            <tbody>
              {answer.versions.map((v) => (
                <tr key={v.issue}>
                  <td>{v.issue}</td>
                  <td className="nowrap">{berlinTime(v.at)}</td>
                  <td>{v.by}</td>
                  <td>{v.issue === 1 ? t("state.issued") : v.reason}</td>
                  <td className="nowrap">
                    <a href={file(v.issue, "pdf")} target="_blank" rel="noreferrer">
                      PDF
                    </a>
                    {" · "}
                    <a href={file(v.issue, "zugferd")} download>
                      ZUGFeRD
                    </a>
                    {v.xrechnung && (
                      <>
                        {" · "}
                        <a href={file(v.issue, "xrechnung")} download>
                          XRechnung
                        </a>
                      </>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          {invoice.changes.map(
            (c, i) =>
              c.added && (
                <p className="muted small" key={i}>
                  {t("own.xrechnungAdded", {
                    issue: c.issue,
                    who: c.by,
                    when: berlinTime(c.at),
                    fields: Object.entries(c.added)
                      .map(([term, value]) => `${term} ${value}`)
                      .join(", "),
                  })}
                </p>
              ),
          )}
          <p className="muted small">{t("own.versionsNote", { date: germanDay(d.date) })}</p>
        </section>
      )}
    </>
  );
}

export default function OwnInvoicePage() {
  return (
    <Suspense>
      <OwnEditor />
    </Suspense>
  );
}