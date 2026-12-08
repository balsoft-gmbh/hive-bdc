"use client";
import { createContext, Fragment, useCallback, useContext, useEffect, useMemo, useState } from "react";
import { apiMessage, isLanguage, localeOf, pickLanguage, STORAGE_KEY, translate, type Args, type Language, type MessageKey } from "@/i18n";
import { api, ApiError } from "@/lib/api";
import { DEFAULT_TIME_ZONE, FORMATS, knownZone, setFormatting, type Format } from "@/lib/format";

// The user's settings (design 2026-12-06-user-settings.md): language, time zone, format, theme and start page. A signed-in
// user's settings live on the server and follow them to every browser; the browser keeps a copy so a page paints at once.
// Without sign-in the console cannot tell who sits at the browser, so the settings stay in this browser only (case 3).

export type Theme = "light" | "dark" | "system";
export type UserSettings = { language?: Language; timeZone?: string; format?: Format; theme?: Theme; startPage?: string; startCompany?: string };

const SETTINGS_KEY = "hivebdc.settings";
const THEME_KEY = "hivebdc-theme";

type SettingsState = {
  language: Language;
  setLanguage: (language: Language) => void;
  t: (key: MessageKey, args?: Args) => string;
  /** An error from the API in this language: its code when known, else the server's English text. */
  error: (e: unknown, fallback?: string) => string;
  settings: UserSettings;
  /** The format and time zone in force (the defaults filled in). */
  format: Format;
  timeZone: string;
  /** "light" or "dark" as shown now. */
  shownTheme: "light" | "dark";
  /** True when the settings are kept on the server for the signed-in user. */
  stored: boolean;
  /** True once the server's settings were taken (or there are none to take). */
  serverRead: boolean;
  save: (next: UserSettings) => Promise<void>;
  setTheme: (theme: Theme) => void;
  /** Called with /api/me: the server's settings and whether it keeps them. */
  takeServer: (settings: UserSettings | null | undefined, stored: boolean) => void;
};

const Context = createContext<SettingsState | null>(null);

/** Only the values the console knows; anything else is dropped (an old or edited browser copy). */
export function cleanSettings(raw: unknown): UserSettings {
  const s = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
  const text = (v: unknown) => (typeof v === "string" && v.trim() ? v.trim() : undefined);
  const out: UserSettings = {};
  if (isLanguage(s.language)) out.language = s.language;
  if (knownZone(text(s.timeZone))) out.timeZone = text(s.timeZone);
  if (FORMATS.includes(s.format as Format)) out.format = s.format as Format;
  if (s.theme === "light" || s.theme === "dark" || s.theme === "system") out.theme = s.theme;
  if (text(s.startPage)?.startsWith("/")) out.startPage = text(s.startPage);
  if (text(s.startCompany)) out.startCompany = text(s.startCompany);
  return out;
}

function readLocal(): UserSettings {
  try {
    const saved = cleanSettings(JSON.parse(localStorage.getItem(SETTINGS_KEY) ?? "{}"));
    // The language and theme switches of the console before the settings page.
    const language = localStorage.getItem(STORAGE_KEY);
    const theme = localStorage.getItem(THEME_KEY);
    if (!saved.language && isLanguage(language)) saved.language = language;
    if (!saved.theme && (theme === "light" || theme === "dark")) saved.theme = theme;
    return saved;
  } catch {
    return {};
  }
}

function writeLocal(settings: UserSettings) {
  try {
    localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
    if (settings.language) localStorage.setItem(STORAGE_KEY, settings.language);
    else localStorage.removeItem(STORAGE_KEY);
    // The script in the page head paints this theme before React starts; "system" leaves it to the system.
    if (settings.theme === "light" || settings.theme === "dark") localStorage.setItem(THEME_KEY, settings.theme);
    else localStorage.removeItem(THEME_KEY);
  } catch {
    // Storage can be blocked; the settings then last until the page closes.
  }
}

export function LanguageProvider({ children }: { children: React.ReactNode }) {
  // English and the defaults on the first render (the static export), then the browser's copy, then the server's.
  const [settings, setSettings] = useState<UserSettings>({});
  const [browser, setBrowser] = useState<readonly string[]>([]);
  const [stored, setStored] = useState(false);
  const [serverRead, setServerRead] = useState(false);
  const [systemDark, setSystemDark] = useState(false);
  useEffect(() => {
    setSettings(readLocal());
    setBrowser(navigator.languages);
    const query = matchMedia("(prefers-color-scheme: dark)");
    const sync = () => setSystemDark(query.matches);
    sync();
    query.addEventListener("change", sync);
    return () => query.removeEventListener("change", sync);
  }, []);

  const language = pickLanguage(settings.language, browser);
  const format: Format = settings.format ?? (language === "de" ? "de" : "en");
  const timeZone = settings.timeZone ?? DEFAULT_TIME_ZONE;
  const shownTheme = settings.theme === "light" || settings.theme === "dark" ? settings.theme : systemDark ? "dark" : "light";
  // Set before the pages render, so every date and amount below reads the user's format.
  setFormatting(format, timeZone);

  useEffect(() => {
    document.documentElement.lang = localeOf(language).split("-")[0];
  }, [language]);
  useEffect(() => {
    document.documentElement.dataset.theme = shownTheme;
  }, [shownTheme]);

  const save = useCallback(
    async (next: UserSettings) => {
      const clean = cleanSettings(next);
      setSettings(clean);
      writeLocal(clean);
      if (stored) await api<UserSettings>("/me/settings", { method: "PUT", body: JSON.stringify(clean) });
    },
    [stored],
  );
  const quietly = useCallback((next: UserSettings) => void save(next).catch(() => undefined), [save]);
  const takeServer = useCallback((server: UserSettings | null | undefined, keeps: boolean) => {
    setStored(keeps);
    if (keeps && server) {
      const clean = cleanSettings(server);
      setSettings(clean);
      writeLocal(clean);
    }
    setServerRead(true);
  }, []);

  const value = useMemo<SettingsState>(
    () => ({
      language,
      setLanguage: (next) => quietly({ ...settings, language: next }),
      t: (key, args) => translate(language, key, args),
      error: (e, fallback = translate(language, "p2.noAnswer")) =>
        e instanceof ApiError ? apiMessage(language, e.body as never, e.message || fallback) : e instanceof Error ? e.message || fallback : fallback,
      settings,
      format,
      timeZone,
      shownTheme,
      stored,
      serverRead,
      save,
      setTheme: (theme) => quietly({ ...settings, theme }),
      takeServer,
    }),
    [language, settings, format, timeZone, shownTheme, stored, serverRead, save, quietly, takeServer],
  );
  // A new format or time zone draws the pages again, so every date and amount on the screen follows it.
  return (
    <Context.Provider value={value}>
      <Fragment key={`${format}|${timeZone}`}>{children}</Fragment>
    </Context.Provider>
  );
}

export function useT() {
  const value = useContext(Context);
  if (!value) throw new Error("useT needs the LanguageProvider.");
  return value;
}

export const useSettings = useT;
