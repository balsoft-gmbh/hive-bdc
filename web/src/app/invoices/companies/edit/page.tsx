"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState } from "react";
import { Trash2 } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useCrumbs } from "@/components/crumbs";
import { reloadCompanies, useCompany, useEditorMe } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { confirmAction } from "@/components/ui/confirm";
import { editPath, emptyForm, listBody, listed, toForm, today, type CompanyForm, type CompanyList } from "@/components/companies-parts";
import { problemText, type ApiProblem, type MessageKey } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import { hasP2Plus, inkOn, isCompanyColor, numberExample, parseMatch, SELLER_TERMS, withP2Plus, type Company } from "@/lib/p2pluslogic";

// One company of the invoices (design 2026-12-07-companies-list-and-one-card.md): its fields, Save, Cancel back to the
// list and Delete. The service takes the whole list back, so a save sends the list with this company replaced, added or
// removed, and the service's checks across companies answer here (case 1).

const LIST = "/invoices/companies/";

function CompanyEdit() {
  const { t, language, error: message } = useT();
  const router = useRouter();
  const params = useSearchParams();
  const code = params.get("code") ?? "";
  const isNew = params.get("new") === "1";
  const me = useEditorMe();
  const { choose } = useCompany();
  const [list, setList] = useState<CompanyList | null>(null);
  const [form, setForm] = useState<CompanyForm | null>(null);
  const [baseline, setBaseline] = useState("");
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<ApiProblem[]>([]);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);

  useEffect(() => {
    api<CompanyList>("/invoices/companies")
      .then((l) => {
        setList(l);
        const found = l.companies.find((c) => c.code === code);
        const start = isNew ? emptyForm() : found ? toForm(found) : null;
        setForm(start);
        setBaseline(JSON.stringify(start));
      })
      .catch((e) => setError(message(e)));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [code, isNew]);

  const title = form ? form.name || form.code || t("companies.new") : isNew ? t("companies.new") : code;
  useCrumbs([{ label: title }]);

  const ro = !list || !list.editable || (me !== null && !me.manageCompanies);
  const state = list?.companies.find((c) => c.code === code);
  const dirty = form !== null && JSON.stringify(form) !== baseline;

  const send = async (companies: Company[]) => {
    setSaving(true);
    setError("");
    setProblems([]);
    try {
      const answer = await api<CompanyList>("/invoices/companies", { method: "PUT", body: JSON.stringify(listBody(companies)) });
      reloadCompanies();
      return answer;
    } catch (e) {
      const body = e instanceof ApiError ? (e.body as { problems?: string[]; messages?: ApiProblem[] } | null) : null;
      if (body?.problems?.length) setProblems(listed({ problems: body.problems, messages: body.messages }));
      else setError(message(e));
      return null;
    } finally {
      setSaving(false);
    }
  };

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!form || !list) return;
    const { matchText, ...rest } = form;
    const company: Company = { ...rest, match: hasP2Plus({ ...rest, match: [] }) ? parseMatch(matchText) : [] };
    const answer = await send(isNew ? [...list.companies, company] : list.companies.map((c) => (c.code === code ? company : c)));
    if (!answer) return;
    setList(answer);
    setSaved(true);
    const stored = answer.companies.find((c) => c.code === company.code);
    if (stored) {
      const next = toForm(stored);
      setForm(next);
      setBaseline(JSON.stringify(next));
    }
    if (isNew || company.code !== code) router.replace(editPath(company.code));
  };

  const remove = async () => {
    if (!list || !(await confirmAction(t("companies.deleteConfirm", { name: title })))) return;
    const answer = await send(list.companies.filter((c) => c.code !== code));
    if (answer) router.push(LIST);
  };

  const edit = (change: Partial<CompanyForm>) => {
    setSaved(false);
    setForm((f) => (f ? { ...f, ...change } : f));
  };

  if (error && !form)
    return (
      <>
        <PageHeading eyebrow={t("nav.companies")} title={title} />
        <Notice kind="error">{error}</Notice>
      </>
    );
  if (list && !form)
    return (
      <>
        <PageHeading eyebrow={t("nav.companies")} title={code} />
        <Notice kind="warn">
          {t("companies.notFound", { code })} <Link href={LIST}>{t("companies.back")}</Link>
        </Notice>
      </>
    );
  if (!form) return <p className="muted">{t("company.reading")}</p>;

  const p2plus = hasP2Plus({ ...form, match: [] });
  const pattern = form.numberPattern ?? "";
  const example = numberExample(pattern, today());
  const rangeHint = !pattern.trim() ? t("companies.rangeNone") : example ? t("companies.rangeHint", { example }) : t("companies.rangeBad");
  const stateProblems = state && !dirty ? listed(state) : [];

  return (
    <form onSubmit={save} aria-label={title}>
      <PageHeading
        eyebrow={t("nav.companies")}
        title={title}
        actions={
          <>
            {state && form.layout && (
              <Link href="/invoices/layout/" className="button secondary" onClick={() => choose(form.code)}>
                {t("companies.layoutLink")}
              </Link>
            )}
            {!ro && !isNew && (
              <button type="button" className="button secondary" onClick={() => void remove()} disabled={saving}>
                <Trash2 size={15} aria-hidden="true" /> {t("companies.delete")}
              </button>
            )}
            <Link href={LIST} className="button secondary">
              {ro ? t("companies.back") : t("common.cancel")}
            </Link>
            {!ro && (
              <button type="submit" className="button primary" disabled={!dirty || saving}>
                {saving ? t("common.saving") : dirty ? t("common.save") : t("common.saved")}
              </button>
            )}
          </>
        }
      />
      {error && <Notice kind="error">{error}</Notice>}
      {problems.length > 0 && (
        <Notice kind="error">
          {problems.length === 1 ? problemText(language, problems[0]) : problems.map((p, i) => <div key={i}>{problemText(language, p)}</div>)}
        </Notice>
      )}
      {saved && !dirty && <Notice kind="ok">{t("companies.savedNote")}</Notice>}
      {stateProblems.length > 0 && <Notice kind="warn">{stateProblems.map((p) => problemText(language, p)).join(" ")}</Notice>}
      {list && !list.editable && <Notice kind="warn">{t("companies.readOnly")}</Notice>}
      {list && list.editable && me !== null && !me.manageCompanies && <Notice kind="warn">{t("companies.noRole")}</Notice>}
      <section className="panel editor-panel company-card">
        <div className="editor-grid">
          <label className="field">
            <span>{t("companies.code")}</span>
            <input value={form.code} disabled={ro || Boolean(list?.restricted)} required onChange={(e) => edit({ code: e.target.value })} />
          </label>
          <label className="field">
            <span>{t("companies.name")}</span>
            <input value={form.name} disabled={ro} onChange={(e) => edit({ name: e.target.value })} />
          </label>
          <label className="field">
            <span>{t("companies.range")}</span>
            <input
              value={pattern}
              disabled={ro}
              placeholder={t("companies.rangePlaceholder")}
              aria-describedby="range-hint"
              onChange={(e) => edit({ numberPattern: e.target.value })}
            />
            <small id="range-hint" className={example || !pattern.trim() ? "muted" : "field-error"}>
              {rangeHint}
            </small>
          </label>
          <div className="field">
            <span id="company-color-label">{t("companies.color")}</span>
            <div className="company-color-row">
              <input
                type="color"
                aria-labelledby="company-color-label"
                value={isCompanyColor(form.color ?? "") ? (form.color ?? "").toLowerCase() : "#e8a317"}
                disabled={ro}
                onChange={(e) => edit({ color: e.target.value.toUpperCase() })}
              />
              <span
                className="company-color-sample"
                style={isCompanyColor(form.color ?? "") ? { background: form.color, color: inkOn(form.color!) } : undefined}
              >
                {form.name || form.code || t("companies.colorSample")}
              </span>
              {form.color && !ro && (
                <button type="button" className="button secondary" onClick={() => edit({ color: "" })}>
                  {t("companies.colorReset")}
                </button>
              )}
            </div>
            <small className="muted">{form.color ? t("companies.colorHint") : t("companies.colorNone")}</small>
          </div>
          <label className="field">
            <span>{t("companies.letterhead")}</span>
            <input value={form.layout} disabled={ro} placeholder="layout/letterhead.docx" onChange={(e) => edit({ layout: e.target.value })} />
          </label>
          <label className="field checkbox-field">
            <input
              type="checkbox"
              checked={p2plus}
              disabled={ro}
              onChange={(e) => edit(withP2Plus(form, e.target.checked) as Partial<CompanyForm>)}
            />
            <span>
              {t("companies.p2plus")} <span className="muted small">{t("companies.p2plusHint")}</span>
            </span>
          </label>
          {p2plus && (
            <label className="field">
              <span>{t("companies.match")}</span>
              <input value={form.matchText} disabled={ro} placeholder="17C, plant:12" onChange={(e) => edit({ matchText: e.target.value })} />
            </label>
          )}
        </div>
      </section>
      <section className="panel editor-panel company-card" aria-label={t("companies.seller")}>
        <h2 className="company-sub">{t("companies.seller")}</h2>
        <div className="editor-grid">
          {SELLER_TERMS.map((s) => (
            <label key={s.term} className="field">
              <span>
                {t(`seller.${s.term}` as MessageKey)} <span className="muted">{s.term}</span>
              </span>
              <input
                value={form.seller[s.term] ?? ""}
                disabled={ro}
                onChange={(e) => edit({ seller: { ...form.seller, [s.term]: e.target.value } })}
              />
            </label>
          ))}
        </div>
      </section>
    </form>
  );
}

export default function CompanyEditPage() {
  return (
    <Suspense fallback={null}>
      <CompanyEdit />
    </Suspense>
  );
}