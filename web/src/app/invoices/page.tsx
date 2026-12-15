"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState } from "react";
import { Plus, Search } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useCompany, useEditorMe } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { InvoiceImport } from "@/components/invoice-import";
import { kindKey } from "@/i18n";
import { api } from "@/lib/api";
import { germanDay, hasP2Plus, money, OWN_KINDS, usesP2Plus, type InvoiceHit, type OwnAnswer } from "@/lib/p2pluslogic";

type Status = { licensed: boolean; database: string; problem: string | null };

/** Where a row opens: a Hive BDC invoice by its id, a P2Plus one by its number. */
function rowLink(h: InvoiceHit) {
  return h.source === "hive" ? `/invoices/own/?id=${encodeURIComponent(h.id ?? "")}` : `/invoices/p2plus/?no=${encodeURIComponent(h.invoiceNo)}`;
}

function NewInvoice({ company, p2plus, onCancel }: { company: { code: string; name: string }; p2plus: boolean; onCancel: () => void }) {
  const { t, error: message } = useT();
  const router = useRouter();
  const [kind, setKind] = useState<string>("invoice");
  const [corrects, setCorrects] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const create = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError("");
    try {
      const body = { company: company.code, kind, ...(kind === "correction" && corrects.trim() ? { correctsNo: corrects.trim() } : {}) };
      const a = await api<OwnAnswer>("/invoices/own", { method: "POST", body: JSON.stringify(body) });
      router.push(`/invoices/own/?id=${encodeURIComponent(a.invoice.id)}`);
    } catch (err) {
      setError(message(err));
      setBusy(false);
    }
  };
  return (
    <form className="panel new-invoice" onSubmit={create} aria-label={t("list.newTitle", { company: company.name || company.code })}>
      <h2>{t("list.newTitle", { company: company.name || company.code })}</h2>
      <div className="new-invoice-fields">
        <label className="field">
          <span>{t("list.newKind")}</span>
          <select value={kind} onChange={(e) => setKind(e.target.value)}>
            {OWN_KINDS.map((k) => (
              <option key={k.kind} value={k.kind}>
                {t(kindKey(k.kind))}
              </option>
            ))}
          </select>
        </label>
        {kind === "correction" && p2plus && (
          <label className="field">
            <span>{t("list.newCorrects")}</span>
            <input value={corrects} onChange={(e) => setCorrects(e.target.value)} />
          </label>
        )}
      </div>
      {error && <Notice kind="error">{error}</Notice>}
      <div className="button-row">
        <button className="button primary" type="submit" disabled={busy}>
          {t("list.newCreate")}
        </button>
        <button className="button secondary" type="button" onClick={onCancel}>
          {t("common.cancel")}
        </button>
      </div>
    </form>
  );
}

function InvoiceList() {
  const router = useRouter();
  const params = useSearchParams();
  const search = params.get("q") ?? "";
  const { t, error: message } = useT();
  const [text, setText] = useState(search);
  const [hits, setHits] = useState<InvoiceHit[] | null>(null);
  const [status, setStatus] = useState<Status | null>(null);
  const [error, setError] = useState("");
  const [making, setMaking] = useState(false);
  const [changes, setChanges] = useState(0);
  const { list, code, error: companyError } = useCompany();
  const me = useEditorMe();
  const company = list?.companies.find((c) => c.code === code);
  const p2plus = list ? usesP2Plus(list.companies) : false;
  const companyP2Plus = company ? hasP2Plus(company) : code === "";

  useEffect(() => {
    if (!p2plus) return;
    api<Status>("/p2plus/status")
      .then(setStatus)
      .catch((e) => setError(message(e)));
    // message changes with the language only; the status is asked once
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [p2plus]);

  useEffect(() => {
    // Without the company list (an older service) the list is not filtered.
    if (code === null && !companyError) return;
    let live = true;
    setText(search);
    setHits(null);
    setError("");
    api<InvoiceHit[]>(`/invoices?q=${encodeURIComponent(search)}&top=100${code === null ? "" : `&company=${encodeURIComponent(code)}`}`)
      .then((h) => live && setHits(h))
      .catch((e) => live && setError(message(e)));
    return () => {
      live = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [search, code, companyError, changes]);

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    router.push(`/invoices/?q=${encodeURIComponent(text.trim())}`);
  };
  const companiesLink = <Link href="/invoices/companies/">{t("nav.companies")}</Link>;
  // A sentence with a link inside: the text around {link} comes from the dictionary.
  const withLink = (sentence: string) => {
    const [before, after = ""] = sentence.split("{link}");
    return (
      <>
        {before}
        {companiesLink}
        {after}
      </>
    );
  };
  const canWrite = me ? me.write : true;

  return (
    <>
      <PageHeading
        eyebrow={t("nav.section")}
        title={
          code === "" ? t("list.titleUnassigned") : company ? t("list.titleCompany", { company: company.name || company.code }) : t("list.title")
        }
        description={companyP2Plus || (!company && p2plus) ? t("list.description") : t("list.descriptionPlain")}
        actions={
          company && canWrite && !making ? (
            <button className="button primary" type="button" onClick={() => setMaking(true)}>
              <Plus size={16} aria-hidden="true" /> {t("list.new")}
            </button>
          ) : undefined
        }
      />
      {me && !me.read && <Notice kind="error">{t("list.noRole")}</Notice>}
      {making && company && <NewInvoice company={company} p2plus={hasP2Plus(company)} onCancel={() => setMaking(false)} />}
      {company && canWrite && (company.importNames?.length ?? 0) > 0 && (
        <InvoiceImport key={company.code} company={company} canIssue={me ? me.issue : true} onChanged={() => setChanges((n) => n + 1)} />
      )}
      {company && hasP2Plus(company) && company.match.length === 0 && (
        <Notice kind="warn">{withLink(t("list.noMatch", { company: company.name || company.code }))}</Notice>
      )}
      {code === "" && <Notice kind="warn">{withLink(t("list.unassignedNote"))}</Notice>}
      {companyP2Plus && status && !status.licensed && <Notice kind="error">{t("list.licence")}</Notice>}
      {companyP2Plus && status?.licensed && status.database === "unreachable" && <Notice kind="error">{status.problem ?? t("list.dbDown")}</Notice>}
      <form className="editor-search" role="search" onSubmit={submit}>
        <Search size={17} aria-hidden="true" />
        <input
          aria-label={t("list.search")}
          placeholder={companyP2Plus || (!company && p2plus) ? t("list.searchPlaceholder") : t("list.searchPlaceholderPlain")}
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
        <button className="button primary" type="submit">
          {t("list.searchButton")}
        </button>
      </form>
      {error && <Notice kind="error">{error}</Notice>}
      <div className="panel table-panel">
        <div className="table-scroll">
          <table className="editor-table">
            <thead>
              <tr>
                <th>{t("list.colInvoice")}</th>
                <th>{t("list.colPrinted")}</th>
                <th>{t("list.colKind")}</th>
                <th>{t("list.colDate")}</th>
                <th>{t("list.colCustomer")}</th>
                <th>{t("list.colProject")}</th>
                <th className="num">{t("list.colGross")}</th>
                <th>{t("list.colState")}</th>
              </tr>
            </thead>
            <tbody>
              {hits === null && !error && (
                <tr>
                  <td colSpan={8} className="muted">
                    {t("list.reading")}
                  </td>
                </tr>
              )}
              {hits?.length === 0 && (
                <tr>
                  <td colSpan={8} className="muted">
                    {search ? t("list.none", { search }) : t("list.noneYet")}
                  </td>
                </tr>
              )}
              {hits?.map((h) => {
                const own = h.source === "hive";
                const number = h.invoiceNo;
                return (
                  <tr key={own ? `hive:${h.id}` : `p2plus:${h.invoiceNo}`}>
                    <td>
                      <span className="invoice-cell">
                        <Link href={rowLink(h)}>
                          <strong>{number || t("state.draft")}</strong>
                        </Link>
                        <span className={`badge source-tag ${own ? "source-invoice" : "source-p2plus"}`}>
                          {own ? t("source.invoice") : t("source.p2plus")}
                        </span>
                      </span>
                    </td>
                    <td>{h.numberPrinted}</td>
                    <td>{t(kindKey(h.kind))}</td>
                    <td className="nowrap">{germanDay(h.date)}</td>
                    <td>{h.customer}</td>
                    <td>{h.projectNo}</td>
                    <td className="num">{money(h.gross)}</td>
                    <td>
                      {own ? (
                        <span className={`badge ${h.status === "issued" ? "green" : "amber"}`}>
                          {h.status === "issued" ? t("state.issued") : t("state.draft")}
                        </span>
                      ) : (
                        h.hasDraft && <span className="badge amber">{t("state.saved")}</span>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </div>
    </>
  );
}

export default function InvoicesPage() {
  return (
    <Suspense>
      <InvoiceList />
    </Suspense>
  );
}
