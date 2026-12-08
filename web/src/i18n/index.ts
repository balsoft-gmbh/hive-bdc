import { de } from "./de";
import { en, type MessageKey, type Messages } from "./en";

// The console's languages. A new language is one more file typed Messages (the typecheck then names every missing key)
// and one more line here; nothing else changes.
export const LANGUAGES = [
  { code: "en", name: "English", locale: "en-GB", messages: en as Messages },
  { code: "de", name: "Deutsch", locale: "de-DE", messages: de },
] as const;

export type Language = (typeof LANGUAGES)[number]["code"];
export type { MessageKey };
export type Args = Record<string, string | number>;

export const DEFAULT_LANGUAGE: Language = "en";
export const STORAGE_KEY = "hivebdc.language";

export function isLanguage(code: unknown): code is Language {
  return typeof code === "string" && LANGUAGES.some((l) => l.code === code);
}

/** The saved choice first, then the browser's languages in order, then English. */
export function pickLanguage(saved: string | null | undefined, browser: readonly string[] | undefined): Language {
  if (isLanguage(saved)) return saved;
  for (const tag of browser ?? []) {
    const code = tag.toLowerCase().split("-")[0];
    if (isLanguage(code)) return code;
  }
  return DEFAULT_LANGUAGE;
}

export function localeOf(language: Language): string {
  return LANGUAGES.find((l) => l.code === language)?.locale ?? "en-GB";
}

/** The text of a key with its {placeholders} filled; a placeholder without a value stays as it is. */
export function translate(language: Language, key: MessageKey, args?: Args): string {
  const messages = LANGUAGES.find((l) => l.code === language)?.messages ?? en;
  const text: string = messages[key] ?? en[key] ?? key;
  if (!args) return text;
  return text.replace(/\{(\w+)\}/g, (all, name: string) => (name in args ? String(args[name]) : all));
}

/** The placeholders a text names, for the check that every language has the same ones. */
export function placeholders(text: string): string[] {
  return [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
}

/** An API error in the user's language: its code when the dictionary has it, otherwise the English text of the server. */
export type ApiProblem = { code?: string; text: string; args?: Args };

/** One problem of a list in the user's language: its code when the dictionary has it, otherwise the server's text. */
export function problemText(language: Language, p: ApiProblem): string {
  return apiMessage(language, { code: p.code, error: p.text, args: { text: p.text, ...p.args } }, p.text);
}

export function apiMessage(
  language: Language,
  body: { code?: string; error?: string; args?: Args; messages?: ApiProblem[] } | null | undefined,
  fallback: string,
): string {
  if (!body?.code && body?.messages?.length) return body.messages.map((m) => problemText(language, m)).join(" ");
  if (body?.code) {
    const key = `msg.${body.code}` as MessageKey;
    if (key in en) return translate(language, key, body.args);
  }
  return body?.error || fallback;
}

/** The dictionary key of an invoice kind; an unknown kind reads as an invoice. */
export function kindKey(kind: string | null | undefined): MessageKey {
  return kind === "prepayment" ? "kind.prepayment" : kind === "correction" ? "kind.correction" : "kind.invoice";
}
