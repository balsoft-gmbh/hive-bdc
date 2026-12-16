"use client";
import { useEffect, useMemo, useState } from "react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { featuresOf, useConsole } from "@/components/console-context";
import { useSettings, type Theme, type UserSettings } from "@/components/i18n";
import { useCompany } from "@/components/p2plus-company";
import { hasPage, PAGES } from "@/components/shell";
import { LANGUAGES, pickLanguage, type Language } from "@/i18n";
import { day, FORMATS, moneyText, timeZones, type Format } from "@/lib/format";

// My settings (design 2026-12-06-user-settings.md): what each user sets for themselves. Saved on the server for a
// signed-in user, in this browser otherwise; the page says which.

const THEMES: { value: Theme; label: "settings.themeLight" | "settings.themeDark" | "settings.themeSystem" }[] = [
  { value: "light", label: "settings.themeLight" },
  { value: "dark", label: "settings.themeDark" },
  { value: "system", label: "settings.themeSystem" },
];

// A new format or time zone draws the page again; the note that it was saved has to outlive that.
let savedAt = 0;

const example = (f: Format) => `${day("2026-12-31", f)}, ${moneyText(1234.56, f)}`;

export default function AccountPage() {
  const { t, error: message, settings, stored, save, language } = useSettings();
  const { me } = useConsole();
  const features = featuresOf(me);
  const { list } = useCompany();
  const [form, setForm] = useState<UserSettings>(settings);
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState(() => Date.now() < savedAt + 5000);
  const [error, setError] = useState("");
  useEffect(() => setForm(settings), [settings]);

  const zones = useMemo(() => timeZones(), []);
  const pages = PAGES.flatMap((g) => g.pages).filter((p) => hasPage(p, features));
  const browserLanguage =
    LANGUAGES.find((l) => l.code === pickLanguage(null, typeof navigator === "undefined" ? [] : navigator.languages))?.name ?? "";
  const dirty = JSON.stringify(form) !== JSON.stringify(settings);
  const set = (change: Partial<UserSettings>) => {
    setSaved(false);
    setForm((f) => {
      const next: Record<string, unknown> = { ...f, ...change };
      for (const k of Object.keys(next)) if (next[k] === "" || next[k] === undefined) delete next[k];
      return next as UserSettings;
    });
  };
  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError("");
    try {
      await save(form);
      savedAt = Date.now();
      setSaved(true);
    } catch (err) {
      setError(message(err));
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <PageHeading eyebrow={me?.name ?? ""} title={t("settings.title")} description={t("settings.description")} />
      {stored ? (
        <Notice kind="ok">{t("settings.server", { user: me?.user ?? me?.name ?? "" })}</Notice>
      ) : (
        <Notice kind="warn">{t("settings.local")}</Notice>
      )}
      <form className="panel editor-panel" onSubmit={submit} aria-label={t("settings.title")}>
        <div className="editor-grid">
          <label className="field">
            <span>{t("settings.language")}</span>
            <select value={form.language ?? ""} onChange={(e) => set({ language: (e.target.value || undefined) as Language | undefined })}>
              <option value="">{t("settings.languageBrowser", { language: browserLanguage })}</option>
              {LANGUAGES.map((l) => (
                <option key={l.code} value={l.code} lang={l.code}>
                  {l.name}
                </option>
              ))}
            </select>
          </label>
          <label className="field">
            <span>{t("settings.timeZone")}</span>
            <select value={form.timeZone ?? "Europe/Berlin"} onChange={(e) => set({ timeZone: e.target.value })} aria-describedby="zone-hint">
              {zones.map((z) => (
                <option key={z} value={z}>
                  {z.replace(/_/g, " ")}
                </option>
              ))}
            </select>
            <small id="zone-hint" className="muted">
              {t("settings.timeZoneHint")}
            </small>
          </label>
          <label className="field">
            <span>{t("settings.format")}</span>
            <select value={form.format ?? ""} onChange={(e) => set({ format: (e.target.value || undefined) as Format | undefined })}>
              <option value="">{t("settings.formatLanguage", { example: example((form.language ?? language) === "de" ? "de" : "en") })}</option>
              {FORMATS.map((f) => (
                <option key={f} value={f}>
                  {example(f)}
                </option>
              ))}
            </select>
          </label>
          <label className="field">
            <span>{t("settings.theme")}</span>
            <select value={form.theme ?? "light"} onChange={(e) => set({ theme: e.target.value as Theme })}>
              {THEMES.map((th) => (
                <option key={th.value} value={th.value}>
                  {t(th.label)}
                </option>
              ))}
            </select>
          </label>
          <label className="field">
            <span>{t("settings.startPage")}</span>
            <select value={form.startPage ?? ""} onChange={(e) => set({ startPage: e.target.value || undefined })}>
              <option value="">{t("settings.startFirst")}</option>
              {pages.map((p) => (
                <option key={p.href} value={p.href}>
                  {t(p.label)}
                </option>
              ))}
            </select>
          </label>
          {features.invoices && (
            <label className="field">
              <span>{t("settings.startCompany")}</span>
              <select value={form.startCompany ?? ""} onChange={(e) => set({ startCompany: e.target.value || undefined })}>
                <option value="">{t("settings.startCompanyLast")}</option>
                {(list?.companies ?? []).map((c) => (
                  <option key={c.code} value={c.code}>
                    {c.name || c.code}
                  </option>
                ))}
              </select>
            </label>
          )}
        </div>
        {error && <Notice kind="error">{error}</Notice>}
        {saved && !dirty && <Notice kind="ok">{t("settings.saved")}</Notice>}
        <div className="button-row">
          <button className="button primary" type="submit" disabled={busy || !dirty}>
            {busy ? t("common.saving") : dirty ? t("common.save") : t("common.saved")}
          </button>
        </div>
      </form>
    </>
  );
}