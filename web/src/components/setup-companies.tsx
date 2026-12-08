"use client";
/* eslint-disable @typescript-eslint/no-explicit-any */
import Link from "next/link";
import { useEffect, useState } from "react";
import { Building2, Plus } from "lucide-react";
import { api } from "@/lib/api";
import { folderEntries, hasDatabase, sourceEntries } from "@/lib/logic";
import { STEP, isDone, entryName, stepHref } from "@/app/setup/steps";
import { editPath } from "./companies-parts";
import { useConsole } from "./console-context";
import { useT } from "./i18n";
import { Notice } from "./notice";
import { StatusPill } from "./ui/data-grid";
import { Facts, ICON, Loading, Panel, StepActions, StepFrame, type Progress } from "./setup-parts";

type Company = { code: string; name: string; connectors: string[]; numberPattern: string; layoutFound: boolean };

/**
 * Step 4 (design 2026-12-08-onboarding-wizard.md): for the invoice database its companies, each opened on the
 * Companies and Layout pages; for F&O and folders the company entries per data area, changed under Outbound.
 */
export function CompaniesStep({ progress, readOnly }: { progress: Progress; readOnly: boolean }) {
  const { config } = useConsole();
  const { t } = useT();
  const database = hasDatabase(config);
  const entries = [...sourceEntries(config), ...folderEntries(config)];
  const [companies, setCompanies] = useState<Company[] | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    if (!database) return;
    api<{ companies: Company[] }>("/invoices/companies")
      .then((answer) => setCompanies(answer.companies))
      .catch((e: Error) => setError(e.message));
  }, [database]);

  const next = isDone(progress, STEP.companies) ? (
    <Link className="button primary" href={stepHref(entries.length ? STEP.destinations : STEP.testRun)}>
      {t("setup.next")}
    </Link>
  ) : undefined;

  return (
    <StepFrame step={STEP.companies} progress={progress} readOnly={readOnly}>
      {database && (
        <Panel
          id="companies-heading"
          title={t("setup.step.4")}
          line={t("setupCompanies.stepLine")}
          state={
            !readOnly && (
              <Link className="button secondary" href="/invoices/companies/edit/?new=1">
                <Plus {...ICON} />
                {t("setupCompanies.add")}
              </Link>
            )
          }
        >
          {error && <Notice kind="error">{t("setupCompanies.unavailable", { text: error })}</Notice>}
          {!companies && !error && <Loading text={t("setupCompanies.stepLine")} />}
          {companies && companies.length === 0 && <p className="muted">{t("setupCompanies.none")}</p>}
          {companies && companies.length > 0 && (
            <ul className="setup-company-list">
              {companies.map((c) => (
                <li key={c.code}>
                  <Building2 {...ICON} aria-hidden="true" />
                  <span className="setup-company-name">
                    <strong>{c.name}</strong> <code>{c.code}</code>
                  </span>
                  <StatusPill tone={c.connectors.includes("p2plus") ? "green" : "neutral"}>
                    {c.connectors.includes("p2plus") ? t("setupCompanies.reads") : t("setupCompanies.notReading")}
                  </StatusPill>
                  <Link href={editPath(c.code)}>{t("setupCompanies.edit")}</Link>
                  <Link href="/invoices/layout/">{t("setupCompanies.layout")}</Link>
                </li>
              ))}
            </ul>
          )}
        </Panel>
      )}
      {entries.length > 0 && (
        <Panel
          id="companies-fo-heading"
          title={t("setupCompanies.foTitle")}
          line={t("setupCompanies.foLine")}
          state={
            <Link className="button secondary" href="/outbound/">
              {t("setupCompanies.openOutbound")}
            </Link>
          }
        >
          <Facts items={entries.map((e) => ({ label: entryName(e.type, e.company.dataAreaId), value: e.company.input || e.company.source?.kind || "" }))} />
        </Panel>
      )}
      <StepActions back={STEP.source} next={next} />
    </StepFrame>
  );
}
