"use client";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { Fragment, useEffect, useState } from "react";
import { ArrowLeft, Search } from "lucide-react";
import { featuresOf, useConsole } from "@/components/console-context";
import { useT } from "@/components/i18n";
import { Notice } from "@/components/notice";
import { useCompany } from "@/components/p2plus-company";
import { PageHeading } from "@/components/page-heading";
import { DataGrid, StatusPill, localQuery, type ColumnFilter, type ColumnFilters, type GridColumn } from "@/components/ui/data-grid";
import { problemText, type MessageKey } from "@/i18n";
import { api } from "@/lib/api";
import { choices, importRows, RESULTS, type ImportedDocument, type ImportResult, type ImportRow, type InvoiceImport } from "@/lib/importhistory";
import { day } from "@/lib/format";
import { isRecord, isText, useListHref, useRememberList, useSessionState } from "@/lib/list-state";
import { newestFirst } from "@/lib/logic";
import { recordTime, userName } from "@/lib/p2pluslogic";

const TONES: Record<ImportResult, "green" | "amber" | "rose" | "blue"> = { done: "green", incomplete: "amber", open: "blue", failed: "rose" };
const STEPS = ["received", "read", "produced", "compressed", "delivered", "skipped", "waiting", "failed", "done"];

/** A file name breaks after an underscore before it breaks inside a word. */
const breakable = (name: string) =>
  name.split("_").map((part, i) => (
    <Fragment key={i}>
      {i > 0 && (
        <>
          _<wbr />
        </>
      )}
      {part}
    </Fragment>
  ));

/** Sorting and column filters of a grid whose rows are all here, kept by the tab under `key`. */
function useGridQuery(first: ColumnFilters, key: string) {
  const [sort, setSort] = useSessionState<string | undefined>(key + ".sort", undefined, isText);
  const [direction, setDirection] = useSessionState<string | undefined>(key + ".direction", undefined, isText);
  const [filters, setFilters] = useSessionState<ColumnFilters>(key + ".filters", first, isRecord<ColumnFilters>);
  return {
    sort,
    direction,
    filters,
    onSort: (key: string, dir: "asc" | "desc") => {
      setSort(key);
      setDirection(dir);
    },
    onFilter: (key: string, value: ColumnFilter | null) =>
      setFilters((f) => {
        const next = { ...f };
        if (value === null) delete next[key];
        else next[key] = value;
        return next;
      }),
  };
}

/** The filter and the search the address asks for; the button "Excel uploads" opens the page with them. */
export type Asked = { search: string; source: string; company: string };

/** Everything that came in, one line per import. Each half is asked on its own, so one that fails takes away only its lines. */
export function ImportHistory({ search, source, company }: Asked) {
  const { t, language, error: message } = useT();
  const router = useRouter();
  const { me } = useConsole();
  const { list } = useCompany();
  const { instance, invoices } = featuresOf(me);
  const [text, setText] = useState(search);
  const [found, setFound] = useState<{
    imports: InvoiceImport[];
    documents: ImportedDocument[];
    more: boolean;
    missing: string[];
    failed: boolean;
  } | null>(null);
  const query = new URLSearchParams(Object.entries({ search, source, company }).filter(([, v]) => v)).toString();
  useRememberList("history", "/history/", query);
  const grid = useGridQuery({ ...(source ? { source: [source] } : {}), ...(company ? { company: [company] } : {}) }, "history.grid." + query);

  useEffect(() => {
    if (!me) return;
    let live = true;
    const query = `?limit=500${search ? `&search=${encodeURIComponent(search)}` : ""}`;
    Promise.allSettled([
      invoices ? api<{ imports: InvoiceImport[]; more: boolean }>(`/invoices/imports${query}`) : null,
      instance ? api<{ documents: ImportedDocument[]; more: boolean }>(`/history/documents${query}`) : null,
    ]).then(([a, b]) => {
      if (!live) return;
      const missing: string[] = [];
      if (a.status === "rejected") missing.push(t("history.noInvoices", { reason: message(a.reason) }));
      if (b.status === "rejected") missing.push(t("history.noDocuments", { reason: message(b.reason) }));
      const imports = a.status === "fulfilled" ? a.value : null;
      const documents = b.status === "fulfilled" ? b.value : null;
      setFound({
        imports: imports?.imports ?? [],
        documents: documents?.documents ?? [],
        more: Boolean(imports?.more || documents?.more),
        missing,
        failed: missing.length > 0 && !imports && !documents,
      });
    });
    return () => {
      live = false;
    };
    // t and message change with the language only
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [me, instance, invoices, search]);

  const rows = found ? importRows(found.imports, found.documents, list?.companies ?? []) : [];
  const sourceName = (s: string) => ({ excel: "Excel", p2plus: "P2Plus", erp: "ERP" })[s] ?? s;
  const who = (r: ImportRow) => (r.by === null ? t("record.service") : userName(r.by));
  const option = (value: string) => ({ value, label: value });
  const columns: GridColumn<ImportRow>[] = [
    {
      key: "at",
      label: t("history.when"),
      sortKey: "at",
      width: 138,
      value: (r) => Date.parse(r.at),
      render: (r) => <span className="nowrap">{recordTime(r.at)}</span>,
    },
    {
      key: "source",
      label: t("history.source"),
      sortKey: "source",
      filter: "select",
      options: choices(
        rows.map((r) => r.source),
        source,
      ).map((s) => ({ value: s, label: sourceName(s) })),
      width: 92,
      value: (r) => r.source,
      render: (r) => sourceName(r.source),
    },
    {
      key: "document",
      label: t("history.document"),
      sortKey: "document",
      filter: "text",
      width: 250,
      value: (r) => r.document,
      render: (r) => (
        <span className="history-document">
          {r.href ? (
            <Link className="cell-link" href={r.href}>
              {breakable(r.document)}
            </Link>
          ) : (
            <strong>{breakable(r.document || "-")}</strong>
          )}
          {r.detail && <small>{r.detail}</small>}
        </span>
      ),
    },
    {
      key: "company",
      label: t("history.company"),
      sortKey: "company",
      filter: "select",
      options: choices(
        rows.map((r) => r.company),
        company,
      ).map(option),
      width: 112,
      value: (r) => r.company,
      render: (r) => r.company,
    },
    {
      key: "result",
      label: t("history.result"),
      sortKey: "result",
      filter: "select",
      options: RESULTS.map((r) => ({ value: r, label: t(`history.${r}`) })),
      width: 256,
      value: (r) => r.result,
      render: (r) => (
        <span className="history-result">
          <StatusPill tone={TONES[r.result]}>{t(`history.${r.result}`)}</StatusPill>
          <span>
            {r.lines.map(([key, args]) => (
              <span key={key}>{t(key, args)}</span>
            ))}
            {r.reason && <span>{problemText(language, r.reason)}</span>}
            {r.message && (
              <span className="history-message" title={r.message}>
                {r.message}
              </span>
            )}
          </span>
        </span>
      ),
    },
    {
      key: "user",
      label: t("history.user"),
      sortKey: "user",
      filter: "text",
      width: 136,
      value: who,
      render: (r) => <span title={r.by || undefined}>{who(r)}</span>,
    },
  ];
  const shown = localQuery(rows, columns, grid.sort, grid.direction, grid.filters);

  return (
    <>
      <PageHeading eyebrow={t("nav.work")} title={t("nav.history")} description={t("history.description")} />
      <form
        className="list-toolbar"
        role="search"
        onSubmit={(event) => {
          event.preventDefault();
          const value = text.trim();
          router.push(value ? `/history/?search=${encodeURIComponent(value)}` : "/history/");
        }}
      >
        <div className="field search">
          <label htmlFor="history-search">{t("history.search")}</label>
          <div className="search-box">
            <Search size={17} />
            <input
              id="history-search"
              type="search"
              autoComplete="off"
              value={text}
              onChange={(e) => setText(e.target.value)}
              placeholder={t("history.searchPlaceholder")}
            />
          </div>
        </div>
        <div className="list-toolbar-right">
          {found && <span className="record-count">{t("history.count", { count: String(shown.length) })}</span>}
        </div>
      </form>
      {found?.missing.map((m) => (
        <Notice key={m} kind={found.failed ? "error" : "warn"}>
          {m}
        </Notice>
      ))}
      {found?.more && <Notice kind="info">{t("history.more")}</Notice>}
      {!found?.failed && (
        <DataGrid
          label={t("nav.history")}
          columns={columns}
          rows={shown}
          busy={found === null}
          {...grid}
          rowClassName={(r) => (r.result === "failed" ? "row-warn" : undefined)}
          empty={
            found && (
              <p className="grid-empty">
                {rows.length ? t("history.noneFiltered") : search ? t("history.noneFound", { search }) : t("history.none")}
              </p>
            )
          }
        />
      )}
    </>
  );
}

type Step = {
  id: string;
  at: string;
  documentId: string;
  documentNumber?: string;
  dataAreaId?: string;
  step: string;
  state: string;
  target?: string;
  message: string;
};

/** Every step of one document of the ERP or an inbound flow. */
export function DocumentSteps({ id, company }: { id: string; company: string }) {
  const { t, error: message } = useT();
  const [steps, setSteps] = useState<Step[] | null>(null);
  const [error, setError] = useState("");
  const back = useListHref("history", "/history/");
  const grid = useGridQuery({}, "history.steps." + id);
  useEffect(() => {
    let live = true;
    api(`/history?limit=1000&document=${encodeURIComponent(id)}`)
      .then((answer) => {
        if (!live) return;
        const own = (e: Step) => e.documentId === id && (!company || !e.dataAreaId || e.dataAreaId === company);
        setSteps(
          newestFirst(answer.events)
            .filter(own)
            .map((e: Step) => ({ ...e, id: String(e.id) })),
        );
      })
      .catch((e) => live && setError(message(e)));
    return () => {
      live = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id, company]);
  const stepName = (s: string) => (STEPS.includes(s) ? t(`history.step.${s}` as MessageKey) : s);
  const columns: GridColumn<Step>[] = [
    {
      key: "at",
      label: t("history.when"),
      sortKey: "at",
      width: 170,
      value: (e) => e.at,
      // The service writes the time of its own machine, without an offset.
      render: (e) => <span className="nowrap">{`${day(e.at.slice(0, 10))} ${e.at.slice(11, 19)}`}</span>,
    },
    {
      key: "step",
      label: t("history.step"),
      sortKey: "step",
      filter: "text",
      width: 130,
      value: (e) => stepName(e.step),
      render: (e) => <StatusPill tone={e.state === "ok" ? "green" : e.state === "waiting" ? "amber" : "rose"}>{stepName(e.step)}</StatusPill>,
    },
    {
      key: "target",
      label: t("history.where"),
      sortKey: "target",
      filter: "text",
      width: 150,
      hideBelow: 1300,
      value: (e) => e.target ?? "",
      render: (e) => e.target ?? "",
    },
    {
      key: "message",
      label: t("history.message"),
      sortKey: "message",
      filter: "text",
      value: (e) => e.message,
      render: (e) => <span className="message-cell">{e.message}</span>,
    },
  ];
  const number = steps?.find((s) => s.documentNumber)?.documentNumber ?? id;
  return (
    <>
      <Link href={back} className="back-link">
        <ArrowLeft size={15} /> {t("history.all")}
      </Link>
      <PageHeading eyebrow={t("nav.history")} title={t("history.stepsOf", { document: number })} description={t("history.stepsAbout")} />
      {error && <Notice kind="error">{error}</Notice>}
      {!error && (
        <DataGrid
          label={t("history.stepsOf", { document: number })}
          columns={columns}
          rows={steps ? localQuery(steps, columns, grid.sort, grid.direction, grid.filters) : []}
          busy={steps === null}
          {...grid}
          rowClassName={(e) => (e.state === "ok" ? undefined : "row-warn")}
          empty={steps && <p className="grid-empty">{steps.length ? t("history.noneFiltered") : t("history.noneSteps")}</p>}
        />
      )}
    </>
  );
}