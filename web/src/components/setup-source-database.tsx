"use client";
/* eslint-disable @typescript-eslint/no-explicit-any */
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState } from "react";
import { DatabaseZap, LoaderCircle } from "lucide-react";
import { api, ApiError } from "@/lib/api";
import { hasDatabase } from "@/lib/logic";
import { STEP, stepHref } from "@/app/setup/steps";
import { useConsole } from "./console-context";
import { useT } from "./i18n";
import { TogglePill } from "./toggle-pill";
import { Hint, ICON, Panel, Result, StepActions, TextField, type Progress } from "./setup-parts";

type Answer = { ok: boolean; code: string; invoices?: number; canWrite?: boolean };

const codeOf = (error: unknown) => (error instanceof ApiError && (error.body as any)?.code) || "dbUnreachable";

/**
 * Step 3 for the invoice database (design 2026-12-08-onboarding-wizard.md): server, database, login and password,
 * tested read-only and saved as the sqlserver connection the invoice pages read. The password never comes back.
 */
export function DatabaseSource({ progress, readOnly }: { progress: Progress; readOnly: boolean }) {
  const { config, refresh } = useConsole();
  const { t } = useT();
  const router = useRouter();
  const saved = hasDatabase(config) ? (config.connections || []).find((c: any) => c.id === config.p2plus.connection) : null;
  const settings = saved?.settings || {};
  const [server, setServer] = useState<string>(settings.Server || "");
  const [database, setDatabase] = useState<string>(settings.Database || "");
  const [user, setUser] = useState<string>(settings.UserName || "");
  const [password, setPassword] = useState("");
  const [trust, setTrust] = useState<boolean>(settings.TrustServerCertificate === "true");
  const [answer, setAnswer] = useState<Answer | null>(null);
  const [busy, setBusy] = useState<"" | "test" | "save">("");
  const [dirty, setDirty] = useState(!saved);
  const stored = Boolean(saved?.hasSecret);

  const body = () => JSON.stringify({ server: server.trim(), database: database.trim(), userName: user.trim(), password, trustServerCertificate: trust });
  const edit = (set: (v: any) => void) => (v: any) => {
    set(v);
    setDirty(true);
    setAnswer(null);
  };
  const ready = server.trim() && database.trim() && user.trim() && (password || stored);

  const test = async () => {
    setBusy("test");
    setAnswer(null);
    try {
      setAnswer(await api<Answer>("/setup/check-database", { method: "POST", body: body() }));
    } catch (error) {
      setAnswer({ ok: false, code: codeOf(error) });
    } finally {
      setBusy("");
    }
  };

  const save = async () => {
    setBusy("save");
    try {
      await api("/setup/database", { method: "POST", body: body() });
      await refresh();
      router.push(stepHref(STEP.companies));
    } catch (error) {
      setAnswer({ ok: false, code: codeOf(error) });
      setBusy("");
    }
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
      <button type="button" className="button primary" disabled={!ready || busy !== ""} onClick={() => void save()}>
        {busy === "save" && <LoaderCircle className="spin" {...ICON} />}
        {t("db.save")}
      </button>
    );
  }

  return (
    <>
      <Panel id="db-heading" title={t("db.title")} line={t("db.line")}>
        <div className="setup-fields">
          <TextField id="db-server" label={t("db.server")} value={server} hint={t("db.serverHint")} disabled={readOnly} onChange={edit(setServer)} />
          <TextField id="db-database" label={t("db.database")} value={database} disabled={readOnly} onChange={edit(setDatabase)} />
          <TextField id="db-user" label={t("db.user")} value={user} disabled={readOnly} onChange={edit(setUser)} />
          <TextField
            id="db-password"
            label={t("db.password")}
            type="password"
            value={password}
            hint={stored ? t("db.passwordStored") : undefined}
            disabled={readOnly}
            onChange={edit(setPassword)}
          />
        </div>
        <div className="setup-trust">
          <TogglePill label={t("db.trust")} checked={trust} disabled={readOnly} onChange={edit(setTrust)} />
          <Hint warn={trust}>{t("db.trustHint")}</Hint>
        </div>
        {!readOnly && (
          <div className="setup-inline">
            <button type="button" className="button secondary" disabled={!ready || busy !== ""} onClick={() => void test()}>
              {busy === "test" ? <LoaderCircle className="spin" {...ICON} /> : <DatabaseZap {...ICON} />}
              {t("db.test")}
            </button>
            <span aria-live="polite" className="setup-check-line">
              {busy === "test" ? (
                <span className="muted">{t("db.testing")}</span>
              ) : (
                answer && <Result ok={answer.ok}>{t(`db.code.${answer.code}` as any, { count: (answer.invoices ?? 0).toLocaleString() })}</Result>
              )}
            </span>
          </div>
        )}
        {answer?.ok && answer.canWrite && <Hint warn>{t("db.canWrite")}</Hint>}
      </Panel>
      <StepActions back={STEP.signIn} next={next} />
    </>
  );
}
