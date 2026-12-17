import { useEffect, useState, type Dispatch, type SetStateAction } from "react";

// What a list shows (its address, search, sort, filters) is kept per browser tab, so opening an entry and coming back,
// a back link or the return after a delete find the list as it was.

const PREFIX = "hivebdc.list.";

type Reader = Pick<Storage, "getItem">;
type Writer = Pick<Storage, "setItem">;

function session(): Storage | null {
  try {
    return typeof window === "undefined" ? null : window.sessionStorage;
  } catch {
    return null;
  }
}

/** The stored value when it parses and passes `valid`; undefined for nothing, junk or a blocked storage. */
export function readStored<T>(storage: Reader | null, key: string, valid: (value: unknown) => value is T): T | undefined {
  try {
    const raw = storage?.getItem(PREFIX + key);
    if (raw === null || raw === undefined) return undefined;
    const value: unknown = JSON.parse(raw);
    return valid(value) ? value : undefined;
  } catch {
    return undefined;
  }
}

export function writeStored(storage: Writer | null, key: string, value: unknown): void {
  try {
    storage?.setItem(PREFIX + key, JSON.stringify(value));
  } catch {
    // A full or blocked storage only costs the remembered state.
  }
}

export const isText = (value: unknown): value is string => typeof value === "string";
export const isFlag = (value: unknown): value is boolean => typeof value === "boolean";
export const isRecord = <T extends object>(value: unknown): value is T => typeof value === "object" && value !== null && !Array.isArray(value);

/** The address the list `base` last had in this tab, when it is still an address of that list; else `base`. */
export function listHref(storage: Reader | null, key: string, base: string): string {
  const stored = readStored(storage, "href." + key, isText);
  return stored !== undefined && (stored === base || stored.startsWith(base + "?")) ? stored : base;
}

/** Keeps the list's current address (`query` without "?") for its back links. */
export function useRememberList(key: string, base: string, query: string) {
  useEffect(() => writeStored(session(), "href." + key, query ? `${base}?${query}` : base), [key, base, query]);
}

/** The address back to a list; read after mount, so the first render links the plain list. */
export function useListHref(key: string, base: string): string {
  const [href, setHref] = useState(base);
  useEffect(() => setHref(listHref(session(), key, base)), [key, base]);
  return href;
}

/** useState that the tab keeps: read after mount (no hydration mismatch), written on every change after that. */
export function useSessionState<T>(key: string, initial: T, valid: (value: unknown) => value is T): [T, Dispatch<SetStateAction<T>>] {
  const [value, setValue] = useState(initial);
  const [ready, setReady] = useState(false);
  useEffect(() => {
    const stored = readStored(session(), key, valid);
    if (stored !== undefined) setValue(stored);
    setReady(true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
  useEffect(() => {
    if (ready) writeStored(session(), key, value === undefined ? null : value);
  }, [key, ready, value]);
  return [value, setValue];
}