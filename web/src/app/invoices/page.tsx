"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState } from "react";
import { FileSpreadsheet, Plus, Search } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useCompany, useEditorMe } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { UploadInvoices } from "@/components/excel-uploads";
import { InvoiceImport } from "@/components/invoice-import";
import { InvoiceTable } from "@/components/invoice-table";
import { kindKey } from "@/i18n";
import { api } from "@/lib/api";
import { useRememberList } from "@/lib/list-state";
import { hasP2Plus, listUsesP2Plus, OWN_KINDS, type CompanyState, type InvoiceHit, type OwnAnswer } from "@/lib/p2pluslogic";

type Status = { licensed: boolean; database: string; problem: string | null };

type NewProps = { company: CompanyState; canIssue: boolean; onCancel: () => void; onChanged: () => void };

function NewInvoice({ company, canIssue, onCancel, onChanged }: NewProps) {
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
    <section className="panel new-invoice">
      <form onSubmit={create} aria-label={t("list.newTitle", { company: company.name || company.code })}>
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
          {kind === "correction" && hasP2Plus(company) && (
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
      {(company.importNames?.length ?? 0) > 0 && (
        <InvoiceImport company={company} canIssue={canIssue} drop={kind === "invoice"} onChanged={onChanged} />
      )}
    </section>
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
  useRememberList("invoices", "/invoices/", search ? `q=${encodeURIComponent(search)}` : "");
  const me = useEditorMe();
  const company = list?.companies.find((c) => c.code === code);
  const p2plus = list ? listUsesP2Plus(list) : false;
  const companyP2Plus = company ? hasP2Plus(company) : code === "" && p2plus;
  const noCompany = Boolean(list?.restricted) && code === "";

  useEffect(() => {
    if (!p2plus) return;
    api<Status>("/p2plus/status")
      .then(setStatus)
      .catch((e) => setError(message(e)));
    // message changes with the language only; the status is asked once
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [p2plus]);

  // The box follows the address only; reloading the list must not take away what someone is typing.
  useEffect(() => setText(search), [search]);

  useEffect(() => {
    // Without the company list (an older service) the list is not filtered.
    if (code === null && !companyError) return;
    let live = true;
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
          code === "" && !noCompany
            ? t("list.titleUnassigned")
            : company
              ? t("list.titleCompany", { company: company.name || company.code })
              : t("list.title")
        }
        description={companyP2Plus || (!company && p2plus) ? t("list.description") : t("list.descriptionPlain")}
        actions={
          company ? (
            <>
              {(company.importNames?.length ?? 0) > 0 && (
                <Link className="button secondary" href={`/history/?source=excel&company=${encodeURIComponent(company.code)}`}>
                  <FileSpreadsheet size={16} aria-hidden="true" /> {t("upload.title")}
                </Link>
              )}
              {canWrite && !making && (
                <button className="button primary" type="button" onClick={() => setMaking(true)}>
                  <Plus size={16} aria-hidden="true" /> {t("list.new")}
                </button>
              )}
            </>
          ) : undefined
        }
      />
      {me && !me.read && <Notice kind="error">{t("list.noRole")}</Notice>}
      {making && company && canWrite && (
        <NewInvoice
          key={company.code}
          company={company}
          canIssue={me ? me.issue : true}
          onCancel={() => setMaking(false)}
          onChanged={() => setChanges((n) => n + 1)}
        />
      )}
      {company && hasP2Plus(company) && company.match.length === 0 && (
        <Notice kind="warn">{withLink(t("list.noMatch", { company: company.name || company.code }))}</Notice>
      )}
      {noCompany && <Notice kind="info">{t("list.noCompany")}</Notice>}
      {code === "" && !noCompany && <Notice kind="warn">{withLink(t("list.unassignedNote"))}</Notice>}
      {companyP2Plus && status && !status.licensed && <Notice kind="error">{t("list.licence")}</Notice>}
      {companyP2Plus && status?.licensed && status.database === "unreachable" && <Notice kind="error">{status.problem ?? t("list.dbDown")}</Notice>}
      <form className="editor-search" role="search" onSubmit={submit}>
        <Search size={17} aria-hidden="true" />
        <input
          aria-label={t("list.search")}
          placeholder={companyP2Plus || (!company && p2plus) ? t("list.searchPlaceholder") : t("list.searchPlaceholderPlain")}
          value={text}
          onChange={(e) => {
            setText(e.target.value);
            // An emptied box shows all invoices again without pressing Search.
            if (e.target.value.trim() === "" && search !== "") router.replace("/invoices/");
          }}
        />
        <button className="button primary" type="submit">
          {t("list.searchButton")}
        </button>
      </form>
      {error && <Notice kind="error">{error}</Notice>}
      {!error && <InvoiceTable hits={hits} empty={search ? t("list.none", { search }) : t("list.noneYet")} />}
    </>
  );
}

/** ?upload= shows the invoices of one Excel file. */
function Invoices() {
  const params = useSearchParams();
  const upload = params.get("upload");
  return upload ? <UploadInvoices key={upload} id={upload} /> : <InvoiceList />;
}

export default function InvoicesPage() {
  return (
    <Suspense>
      <Invoices />
    </Suspense>
  );
}