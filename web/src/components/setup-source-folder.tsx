"use client";
/* eslint-disable @typescript-eslint/no-explicit-any */
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState } from "react";
import { FolderSearch, LoaderCircle } from "lucide-react";
import { api } from "@/lib/api";
import { companyList, folderEntries, postBody, typeLabel, withFolderSource } from "@/lib/logic";
import { STEP, stepHref } from "@/app/setup/steps";
import { useConsole } from "./console-context";
import { useT } from "./i18n";
import { Hint, ICON, Panel, Result, SelectField, StepActions, TextField, holdStep, useConfigSave, type Progress } from "./setup-parts";

type Answer = { ok: boolean; code: string; account: string; files: { name: string; size: number; modified: string }[] };

/**
 * Step 3 for a folder on this machine or a share (design 2026-12-08-onboarding-wizard.md): the service account's
 * read and write rights checked, then each company of the type reads the folder, as the dashboard sets an input.
 */
export function FolderSource({ progress, readOnly }: { progress: Progress; readOnly: boolean }) {
  const { config, refresh } = useConsole();
  const { t } = useT();
  const router = useRouter();
  const existing = folderEntries(config);
  const types = (config.documentTypes || []) as any[];
  const [path, setPath] = useState<string>(existing[0]?.company.input || "");
  const [type, setType] = useState<string>(existing[0]?.type.id || types[0]?.id || "");
  const [companies, setCompanies] = useState<string>(
    existing.filter((e) => e.type.id === (existing[0]?.type.id || "")).map((e) => e.company.dataAreaId).join(", "),
  );
  const [answer, setAnswer] = useState<Answer | null>(null);
  const [dirty, setDirty] = useState(existing.length === 0);
  const { save, slot, busy } = useConfigSave();

  const edit = (set: (v: string) => void) => (v: string) => {
    set(v);
    setDirty(true);
    setAnswer(null);
  };

  const list = companyList(companies);
  const store = () => {
    holdStep(STEP.source);
    void save(withFolderSource(postBody(config), type, list, path), async () => {
      await refresh();
      router.push(stepHref(STEP.companies));
    });
  };

  let next = null;
  if (!dirty) {
    next = (
      <Link className="button primary" href={stepHref(STEP.companies)}>
        {t("setup.next")}
      </Link>
    );
  } else if (!readOnly) {
    next = (
      <button type="button" className="button primary" disabled={!answer?.ok || !type || list.length === 0 || busy} onClick={store}>
        {busy && <LoaderCircle className="spin" {...ICON} />}
        {t("folder.save")}
      </button>
    );
  }

  return (
    <>
      <Panel id="folder-heading" title={t("folder.title")} line={t("folder.line")}>
        <div className="setup-fields">
          <SelectField
            id="folder-type"
            label={t("folder.type")}
            value={type}
            options={types.map((x) => ({ value: x.id, label: typeLabel(x) }))}
            disabled={readOnly}
            onChange={edit(setType)}
          />
          <TextField id="folder-companies" label={t("folder.companies")} value={companies} hint={t("folder.companiesHint")} disabled={readOnly} onChange={edit(setCompanies)} />
        </div>
        <FolderCheck path={path} disabled={readOnly} onPath={edit(setPath)} onAnswer={setAnswer} />
      </Panel>
      {slot}
      <StepActions back={STEP.signIn} next={next} />
    </>
  );
}

/**
 * The folder and its check, in the set-up and under Outbound: the path, "Check folder" (read, write and delete a probe
 * file as the service account) and the newest files.
 */
export function FolderCheck({ path, disabled, onPath, onAnswer }: { path: string; disabled: boolean; onPath: (v: string) => void; onAnswer?: (a: Answer | null) => void }) {
  const { t } = useT();
  const [answer, setAnswer] = useState<Answer | null>(null);
  const [checking, setChecking] = useState(false);
  const say = (a: Answer | null) => {
    setAnswer(a);
    onAnswer?.(a);
  };
  const check = async () => {
    setChecking(true);
    say(null);
    try {
      say(await api<Answer>("/setup/check-folder", { method: "POST", body: JSON.stringify({ path: path.trim() }) }));
    } catch {
      say({ ok: false, code: "folderMissing", account: "", files: [] });
    } finally {
      setChecking(false);
    }
  };
  return (
    <>
      <div className="setup-fields one">
        <TextField
          id="folder-path"
          label={t("folder.path")}
          value={path}
          hint={t("folder.pathHint")}
          disabled={disabled}
          onChange={(v) => {
            onPath(v);
            say(null);
          }}
        />
      </div>
      {!disabled && (
        <div className="setup-inline">
          <button type="button" className="button secondary" disabled={checking || !path.trim()} onClick={() => void check()}>
            {checking ? <LoaderCircle className="spin" {...ICON} /> : <FolderSearch {...ICON} />}
            {t("folder.check")}
          </button>
          <span aria-live="polite" className="setup-check-line">
            {checking ? (
              <span className="muted">{t("folder.checking")}</span>
            ) : (
              answer && <Result ok={answer.ok}>{t(`folder.code.${answer.code}` as any, { account: answer.account })}</Result>
            )}
          </span>
        </div>
      )}
      {answer && answer.account && <Hint>{t("folder.account", { account: answer.account })}</Hint>}
      {answer && (answer.ok || answer.code === "folderWrite") && (
        <div className="setup-files">
          <h3>{t("folder.newest")}</h3>
          {answer.files.length === 0 ? (
            <p className="muted">{t("folder.empty")}</p>
          ) : (
            <ul>
              {answer.files.map((f) => (
                <li key={f.name}>
                  <code>{f.name}</code>
                  <span className="muted">{new Date(f.modified).toLocaleString()}</span>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </>
  );
}