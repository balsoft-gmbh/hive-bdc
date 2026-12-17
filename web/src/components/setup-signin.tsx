"use client";
/* eslint-disable @typescript-eslint/no-explicit-any */
import Link from "next/link";
import { useEffect, useState } from "react";
import { LoaderCircle, LogIn } from "lucide-react";
import { api, ApiError } from "@/lib/api";
import { hostOf } from "@/lib/logic";
import { STEP, stepHref } from "@/app/setup/steps";
import { useConsole } from "./console-context";
import { useT } from "./i18n";
import { Notice } from "./notice";
import { CopyButton, Facts, Hint, ICON, Loading, Panel, Result, SelectField, StepActions, StepFrame, TextField, type Progress } from "./setup-parts";

type SignInState = { tenantId: string; clientId: string; active: boolean; canEdit: boolean; dashboardOnly?: boolean; redirectUris: string[]; roles: Role[]; address?: string; certificateThumbprint?: string };
type Certificate = { thumbprint: string; subject: string; expires: string };
const LOCAL_REDIRECTS = ["http://127.0.0.1/signin", "http://localhost/signin"];
type Role = { value: string; displayName: string; description: string };
type Line = { ok: boolean; code: string };

const codeOf = (error: unknown) => (error instanceof ApiError && (error.body as any)?.code) || "";

/**
 * Step 2 (design 2026-12-08-onboarding-wizard.md): tenant and client ID typed in, the tenant checked against Entra,
 * and the values IT enters in the app registration. The Azure host signs in through App Service.
 */
export function SignInStep({ progress }: { progress: Progress }) {
  const { me } = useConsole();
  const { t } = useT();
  const [saved, setSaved] = useState(false);
  const next = (
    <Link className="button primary" href={stepHref(progress.open > STEP.signIn ? STEP.source : STEP.licence)}>
      {t("setup.next")}
    </Link>
  );
  if (hostOf(me) === "azure") {
    return (
      <StepFrame step={STEP.signIn} progress={progress} readOnly={false}>
        <Notice kind="info">{t("signIn.azure")}</Notice>
        <StepActions back={STEP.licence} next={next} />
      </StepFrame>
    );
  }
  return (
    <StepFrame step={STEP.signIn} progress={progress} readOnly={false}>
      <SignInForm returnTo={stepHref(STEP.signIn)} onSaved={() => setSaved(true)} />
      <StepActions back={STEP.licence} next={saved ? undefined : next} />
    </StepFrame>
  );
}

/** The sign-in form of the set-up step and of the Service page: one form, two places. */
export function SignInForm({ returnTo, onSaved }: { returnTo: string; onSaved?: () => void }) {
  const { t } = useT();
  const [state, setState] = useState<SignInState | null>(null);
  const [loadError, setLoadError] = useState("");
  const [tenant, setTenant] = useState("");
  const [client, setClient] = useState("");
  const [address, setAddress] = useState("");
  const [thumbprint, setThumbprint] = useState("");
  const [certificates, setCertificates] = useState<Certificate[] | null>(null);
  const [netLine, setNetLine] = useState<Line | null>(null);
  const [netBusy, setNetBusy] = useState(false);
  const [line, setLine] = useState<Line | null>(null);
  const [busy, setBusy] = useState<"" | "check" | "save">("");
  const [saved, setSaved] = useState(false);

  useEffect(() => {
    api<SignInState>("/setup/sign-in")
      .then((s) => {
        setState(s);
        setTenant(s.tenantId);
        setClient(s.clientId);
        setAddress(s.address || "");
        setThumbprint(s.certificateThumbprint || "");
      })
      .catch((e: Error) => setLoadError(e.message));
    api<Certificate[]>("/setup/certificates")
      .then(setCertificates)
      .catch(() => setCertificates([]));
  }, []);

  const cleanAddress = address.trim().replace(/\/+$/, "");
  const network = cleanAddress ? { address: cleanAddress, certificateThumbprint: thumbprint } : {};
  const redirects = cleanAddress ? [`${cleanAddress}/signin`] : LOCAL_REDIRECTS;

  const checkAddress = async () => {
    setNetBusy(true);
    setNetLine(null);
    try {
      const answer = await api("/setup/console/check", { method: "POST", body: JSON.stringify(network) });
      setNetLine({ ok: Boolean(answer.ok), code: answer.code });
    } catch (error) {
      setNetLine({ ok: false, code: codeOf(error) || "consoleHttps" });
    } finally {
      setNetBusy(false);
    }
  };

  const say = (ok: boolean, code: string) => setLine({ ok, code });
  const text = (l: Line) => t(`signIn.code.${l.code}` as any, { tenant: tenant.trim() });

  const check = async () => {
    setBusy("check");
    setLine(null);
    try {
      const answer = await api("/setup/sign-in/check", { method: "POST", body: JSON.stringify({ tenantId: tenant.trim() }) });
      say(Boolean(answer.ok), answer.code);
    } catch (error) {
      say(false, codeOf(error) || "signInUnreachable");
    } finally {
      setBusy("");
    }
  };

  const save = async () => {
    setBusy("save");
    setLine(null);
    try {
      await api("/setup/sign-in", { method: "PUT", body: JSON.stringify({ tenantId: tenant.trim(), clientId: client.trim(), ...network }) });
      setSaved(true);
      onSaved?.();
    } catch (error) {
      say(false, codeOf(error) || "signInUnreachable");
    } finally {
      setBusy("");
    }
  };

  const ro = !state?.canEdit;
  const edit = (set: (v: string) => void) => (v: string) => {
    set(v);
    setLine(null);
  };

  return (
    <>
      {loadError && <Notice kind="error">{loadError}</Notice>}
      {!state && !loadError && <Loading text={t("signIn.checking")} />}
      {state && (
        <>
          <Panel id="signin-heading" title={t("signIn.title")} line={t("signIn.line")}>
            {saved ? (
              <div className="setup-inline">
                <Result ok>{t("signIn.afterSave")}</Result>
                <a className="button primary" href={`/signin?return=${encodeURIComponent(returnTo)}`}>
                  <LogIn {...ICON} />
                  {t("signIn.signInNow")}
                </a>
              </div>
            ) : (
              <>
                {state.dashboardOnly && <Notice kind="info">{t("setup.dashboardOnly")}</Notice>}
                {state.active && <Result ok>{t("signIn.active", { tenant: state.tenantId })}</Result>}
                {state.active && ro && !state.dashboardOnly && <Hint>{t("signIn.onlyAdmin")}</Hint>}
                {!state.active && !state.dashboardOnly && <Hint warn>{t("signIn.localNote")}</Hint>}
                <div className="setup-fields">
                  <TextField id="signin-tenant" label={t("signIn.tenant")} value={tenant} disabled={ro} onChange={edit(setTenant)} />
                  <TextField id="signin-client" label={t("signIn.client")} value={client} disabled={ro} onChange={edit(setClient)} />
                </div>
                {!ro && (
                  <div className="setup-inline">
                    <button type="button" className="button secondary" disabled={busy !== "" || !tenant.trim()} onClick={() => void check()}>
                      {busy === "check" && <LoaderCircle className="spin" {...ICON} />}
                      {t("signIn.check")}
                    </button>
                    <button type="button" className="button primary" disabled={busy !== "" || !tenant.trim() || !client.trim()} onClick={() => void save()}>
                      {busy === "save" && <LoaderCircle className="spin" {...ICON} />}
                      {t("signIn.save")}
                    </button>
                    <span aria-live="polite" className="setup-check-line">
                      {line && <Result ok={line.ok}>{text(line)}</Result>}
                    </span>
                  </div>
                )}
              </>
            )}
          </Panel>
          {!saved && (
            <Panel id="signin-network-heading" title={t("signIn.networkTitle")} line={t("signIn.networkLine")}>
              <div className="setup-fields">
                <TextField
                  id="signin-address"
                  label={t("signIn.address")}
                  value={address}
                  hint={t("signIn.addressHint")}
                  disabled={ro}
                  onChange={(v) => {
                    setAddress(v);
                    setNetLine(null);
                  }}
                />
                <SelectField
                  id="signin-certificate"
                  label={t("signIn.certificate")}
                  value={thumbprint}
                  disabled={ro || !cleanAddress}
                  options={[
                    { value: "", label: t("signIn.certificateChoose") },
                    ...(certificates || []).map((c) => ({
                      value: c.thumbprint,
                      label: t("signIn.certificateOption", { subject: c.subject, date: new Date(c.expires).toLocaleDateString() }),
                    })),
                  ]}
                  onChange={(v) => {
                    setThumbprint(v);
                    setNetLine(null);
                  }}
                />
              </div>
              {certificates && certificates.length === 0 && cleanAddress && <Hint warn>{t("signIn.certificateNone")}</Hint>}
              {!ro && cleanAddress && (
                <div className="setup-inline">
                  <button type="button" className="button secondary" disabled={netBusy} onClick={() => void checkAddress()}>
                    {netBusy && <LoaderCircle className="spin" {...ICON} />}
                    {t("signIn.checkAddress")}
                  </button>
                  <span aria-live="polite" className="setup-check-line">
                    {netLine && <Result ok={netLine.ok}>{t(`signIn.code.${netLine.code}` as any)}</Result>}
                  </span>
                </div>
              )}
              {cleanAddress && cleanAddress !== (state.address || "") && <Hint>{t("signIn.restart")}</Hint>}
            </Panel>
          )}
          <Panel id="signin-it-heading" title={t("signIn.itTitle")} line={t("signIn.itLine")}>
            <Facts
              items={[
                { label: t("signIn.platform"), value: t("signIn.platformValue") },
                {
                  label: t("signIn.redirects"),
                  value: (
                    <ul className="setup-uris">
                      {redirects.map((uri) => (
                        <li key={uri}>
                          <code>{uri}</code>
                          <CopyButton text={uri} label={t("signIn.copyRedirect", { uri })} />
                        </li>
                      ))}
                    </ul>
                  ),
                },
                {
                  label: t("signIn.roles"),
                  value: (
                    <ul className="setup-roles">
                      {state.roles.map((r) => (
                        <li key={r.value}>
                          <code>{r.value}</code> {t(`role.${r.value}` as "role.Viewer")}
                          <small className="setup-hint">{t(`role.${r.value}.text` as "role.Viewer.text")}</small>
                        </li>
                      ))}
                    </ul>
                  ),
                  copy: { text: state.roles.map((r) => r.value).join("\n"), label: t("signIn.copyRoles") },
                },
              ]}
            />
          </Panel>
        </>
      )}
    </>
  );
}