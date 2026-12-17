"use client";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useState } from "react";
import { Building2, Plus, Search, X as Clear } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useEditorMe, companyStyle } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { DataGrid, StatusPill, localQuery, type ColumnFilter, type ColumnFilters, type GridColumn } from "@/components/ui/data-grid";
import { editPath, listed, today, type CompanyList } from "@/components/companies-parts";
import { problemText } from "@/i18n";
import { api } from "@/lib/api";
import { hasP2Plus, numberExample } from "@/lib/p2pluslogic";
import { isRecord, isText, useSessionState } from "@/lib/list-state";

// The companies that issue invoices, as a list (design 2026-12-07-companies-list-and-one-card.md): a click on a company
// opens its edit page, "New company" an empty one. The service refuses a list in which two companies claim the same
// P2Plus invoices or two ranges can give the same number; that answer shows on the edit page that saves.

type Row = { id: string; code: string; name: string; color: string; range: string; letterhead: string; p2plus: boolean; problem: string };

export default function CompaniesPage() {
  const { t, language, error: message } = useT();
  const router = useRouter();
  const me = useEditorMe();
  const [list, setList] = useState<CompanyList | null>(null);
  const [error, setError] = useState("");
  const [search, setSearch] = useSessionState("companies.search", "", isText);
  const [sort, setSort] = useSessionState<string | undefined>("companies.sort", undefined, isText);
  const [direction, setDirection] = useSessionState<string | undefined>("companies.direction", undefined, isText);
  const [filters, setFilters] = useSessionState<ColumnFilters>("companies.filters", {}, isRecord<ColumnFilters>);

  useEffect(() => {
    api<CompanyList>("/invoices/companies")
      .then(setList)
      .catch((e) => setError(message(e)));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const ro = !list || !list.editable || (me !== null && !me.manageCompanies);
  const all: Row[] = (list?.companies ?? []).map((c) => {
    const pattern = (c.numberPattern ?? "").trim();
    const next = pattern ? numberExample(pattern, today()) : null;
    const problems = listed(c);
    return {
      id: c.code,
      code: c.code,
      name: c.name || c.code,
      color: c.color ?? "",
      range: !pattern ? "" : next ? `${pattern}  (${next})` : pattern,
      letterhead: !c.layout ? "" : c.layoutFound ? (c.layout.split("/").pop() ?? c.layout) : `!${c.layout}`,
      p2plus: hasP2Plus(c),
      problem: problems.length ? problemText(language, problems[0]) : "",
    };
  });
  const term = search.trim().toLowerCase();
  const matching = all.filter((r) => !term || r.name.toLowerCase().includes(term) || r.code.toLowerCase().includes(term));

  const columns: GridColumn<Row>[] = [
    {
      key: "name",
      label: t("companies.colCompany"),
      sortKey: "name",
      filter: "text",
      width: 260,
      value: (r) => r.name,
      render: (r) => (
        <Link href={editPath(r.code)} className="cell-link">
          <span className="company-dot" style={companyStyle(r.color)} aria-hidden="true" />
          {r.name}
        </Link>
      ),
    },
    { key: "code", label: t("companies.colCode"), sortKey: "code", filter: "text", width: 140, value: (r) => r.code, render: (r) => r.code },
    {
      key: "range",
      label: t("companies.colRange"),
      sortKey: "range",
      value: (r) => r.range,
      render: (r) => (r.range ? <span className="wrap-cell">{r.range}</span> : <span className="cell-muted">{t("companies.noRange")}</span>),
    },
    {
      key: "letterhead",
      label: t("companies.colLetterhead"),
      sortKey: "letterhead",
      value: (r) => r.letterhead,
      render: (r) =>
        !r.letterhead ? (
          <span className="cell-muted">{t("companies.noLetterhead")}</span>
        ) : r.letterhead.startsWith("!") ? (
          <span className="field-error">{t("companies.letterheadMissing")}</span>
        ) : (
          <span className="wrap-cell">{r.letterhead}</span>
        ),
    },
    {
      key: "p2plus",
      label: t("companies.colP2Plus"),
      width: 110,
      value: (r) => (r.p2plus ? "P2Plus" : ""),
      render: (r) => (r.p2plus ? <span className="badge source-tag source-p2plus">{t("source.p2plus")}</span> : null),
    },
    {
      key: "state",
      label: t("companies.colState"),
      width: 150,
      value: (r) => (r.problem ? t("companies.attention") : t("companies.ready")),
      render: (r) => (
        <span title={r.problem || undefined}>
          <StatusPill tone={r.problem ? "amber" : "green"}>{r.problem ? t("companies.attention") : t("companies.ready")}</StatusPill>
        </span>
      ),
    },
  ];
  const rows = localQuery(matching, columns, sort, direction, filters);
  const onFilter = (key: string, value: ColumnFilter | null) =>
    setFilters((f) => {
      const next = { ...f };
      if (value === null) delete next[key];
      else next[key] = value;
      return next;
    });
  const listProblems = list ? listed(list) : [];

  return (
    <>
      <PageHeading
        eyebrow={t("nav.section")}
        title={t("nav.companies")}
        description={t("companies.description")}
        actions={
          !ro && !list?.restricted && (
            <button type="button" className="button primary" onClick={() => router.push("/invoices/companies/edit/?new=1")}>
              <Plus size={16} aria-hidden="true" /> {t("companies.add")}
            </button>
          )
        }
      />
      {error && <Notice kind="error">{error}</Notice>}
      {listProblems.length > 0 && <Notice kind="warn">{listProblems.map((p) => problemText(language, p)).join(" ")}</Notice>}
      {list && !list.editable && <Notice kind="warn">{t("companies.readOnly")}</Notice>}
      {list && list.editable && me !== null && !me.manageCompanies && <Notice kind="warn">{t("companies.noRole")}</Notice>}
      {list?.restricted && <Notice kind="info">{t("companies.limited")}</Notice>}
      <div className="list-toolbar">
        <div className="field search">
          <label htmlFor="companies-search">{t("companies.search")}</label>
          <div className="search-box">
            <Search size={18} strokeWidth={1.75} aria-hidden="true" />
            <input
              id="companies-search"
              autoComplete="off"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder={t("companies.searchPlaceholder")}
            />
            {search && (
              <button type="button" className="icon-button small" aria-label={t("common.cancel")} onClick={() => setSearch("")}>
                <Clear size={15} strokeWidth={1.75} />
              </button>
            )}
          </div>
        </div>
        <div className="list-toolbar-right">
          <span className="record-count">{rows.length === 1 ? t("companies.countOne") : t("companies.count", { count: rows.length })}</span>
        </div>
      </div>
      <DataGrid
        label={t("nav.companies")}
        columns={columns}
        rows={rows}
        busy={!list && !error}
        sort={sort}
        direction={direction}
        onSort={(key, dir) => {
          setSort(key);
          setDirection(dir);
        }}
        filters={filters}
        onFilter={onFilter}
        empty={
          <div className="empty-state compact">
            <Building2 size={22} strokeWidth={1.75} aria-hidden="true" />
            <h2>{term ? t("companies.noMatch") : t("companies.none")}</h2>
          </div>
        }
      />
    </>
  );
}