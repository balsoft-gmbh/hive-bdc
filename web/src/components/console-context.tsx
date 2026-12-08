"use client";
import { usePathname, useRouter } from "next/navigation";
import { createContext, useCallback, useContext, useEffect, useRef, useState } from "react";
import { api } from "@/lib/api";
import { hostOf, setupNeeded, setupRedirect } from "@/lib/logic";
import { legacyConsoleRoute } from "@/lib/updatelogic";
import { useSettings, type UserSettings } from "./i18n";

export type Me = {
  name: string;
  roles: string[];
  canRetry: boolean;
  canChange: boolean;
  version: string;
  /** "editor" when HiveBDC --editor serves the console (invoices only), "service" for the console of the Windows service. */
  mode?: string;
  /** What this console has: the instance pages and the invoices. Missing on the Azure host, which has only the instance. */
  features?: Features;
  /** The signed-in user's own settings, and whether the server keeps them (false without sign-in). */
  settings?: UserSettings | null;
  settingsStored?: boolean;
  /** In the editor: "entra" when signed in with Entra ID, "local" for the Windows user. */
  signIn?: string;
  user?: string;
};

export type Features = { instance: boolean; invoices: boolean };

/** The features of the console; a host that does not name them (the Azure instance) has the instance pages only. */
export function featuresOf(me: Me | null): Features {
  if (me?.features) return me.features;
  return me?.mode === "editor" ? { instance: false, invoices: true } : { instance: true, invoices: false };
}

type ConsoleState = {
  me: Me | null;
  status: any;
  config: any;
  updates: any;
  loaded: boolean;
  error: string;
  /** Reads status, settings and updates again, as every page change did in the former console. */
  refresh: () => Promise<void>;
};

const Context = createContext<ConsoleState | null>(null);

export function useConsole() {
  const value = useContext(Context);
  if (!value) throw new Error("useConsole needs the ConsoleProvider.");
  return value;
}

/** True while the set-up assistant owns the console: its set-up is open or no source takes documents yet. */
export function isSetupPath(pathname: string) {
  return pathname === "/setup" || pathname.startsWith("/setup/");
}

/** The invoice pages (and their addresses from before /invoices/): the company picker, no set-up redirect. */
export function isEditorPath(pathname: string) {
  return ["/invoices", "/p2plus"].some((p) => pathname === p || pathname.startsWith(p + "/"));
}

export function ConsoleProvider({ children }: { children: React.ReactNode }) {
  const pathname = usePathname();
  const router = useRouter();
  const [me, setMe] = useState<Me | null>(null);
  const [status, setStatus] = useState<any>(null);
  const [config, setConfig] = useState<any>(null);
  const [updates, setUpdates] = useState<any>(null);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState("");
  const meRef = useRef<Me | null>(null);
  const { takeServer } = useSettings();

  // Status and settings are what a page needs to start; the update view follows on its own, so a slow answer there
  // never holds the page back (measured on a B1 instance: single answers of up to 4 s right after a restart).
  // Without the instance pages (the editor runner) there is nothing to read; on an invoice page the reads wait for /me.
  const refresh = useCallback(async () => {
    const known = meRef.current;
    if (known && !featuresOf(known).instance) {
      setLoaded(true);
      return;
    }
    if (!known && isEditorPath(window.location.pathname)) return;
    // Only an Azure instance updates itself from the console; the Windows service is updated by Setup.
    if (hostOf(known) === "azure")
      api("/service/updates")
        .then(setUpdates)
        .catch(() => setUpdates(null));
    try {
      const [s, c] = await Promise.all([api("/status"), api("/config")]);
      setStatus(s);
      setConfig(c);
      setError("");
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setLoaded(true);
    }
  }, []);

  useEffect(() => {
    api<Me>("/me")
      .then((m) => {
        meRef.current = m;
        setMe(m);
        takeServer(m.settings, Boolean(m.settingsStored));
        if (!featuresOf(m).instance) {
          setError("");
          setLoaded(true);
        } else if (isEditorPath(window.location.pathname)) void refresh();
        // The first refresh ran before /me was known and left the update view out.
        else if (hostOf(m) === "azure")
          api("/service/updates")
            .then(setUpdates)
            .catch(() => setUpdates(null));
      })
      .catch((e: Error) => {
        setError(e.message);
        setLoaded(true);
      });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // An address of the console before 1.9.0 (#/service/updates), which its open update page reloads into after an update,
  // opens the same place here (design 2026-11-19-update-page-after-restart.md, U6).
  useEffect(() => {
    const target = legacyConsoleRoute(window.location.hash);
    if (target) router.replace(target);
  }, [router]);

  // Who is signed in and the state of the instance are read side by side, not one after the other.
  useEffect(() => {
    void refresh();
  }, [pathname, refresh]);

  // A fresh Azure instance opens on the assistant; once set up, the assistant is gone (failure case 9). The Windows
  // service opens every page as addressed (design 2026-12-08-windows-console-gaps.md).
  useEffect(() => {
    if (!loaded || !config || !me || isEditorPath(pathname)) return;
    const target = setupRedirect(hostOf(me), setupNeeded(config), pathname);
    if (target) router.replace(target);
  }, [loaded, config, me, pathname, router]);

  return <Context.Provider value={{ me, status, config, updates, loaded, error, refresh }}>{children}</Context.Provider>;
}
