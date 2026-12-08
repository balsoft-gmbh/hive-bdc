// Dates, times and amounts as the user set them (design 2026-12-06-user-settings.md): the format (de 31.12.2026 and
// 1.234,56; en 31/12/2026 and 1,234.56; iso 2026-12-31 and 1234.56) and the time zone. A calendar date (an invoice
// date) never moves with the time zone; a moment (issued at, a check, a log line) is shown in it (case 6).

export type Format = "de" | "en" | "iso";
export const FORMATS: Format[] = ["de", "en", "iso"];
export const DEFAULT_TIME_ZONE = "Europe/Berlin";

let current: { format: Format; timeZone: string } = { format: "de", timeZone: DEFAULT_TIME_ZONE };

/** Set by the settings provider; every helper below reads it. */
export function setFormatting(format: Format, timeZone: string) {
  current = { format, timeZone: knownZone(timeZone) ? timeZone : DEFAULT_TIME_ZONE };
}

export function formatting() {
  return current;
}

/** True for a time zone this browser knows by its IANA name. */
export function knownZone(zone: string | null | undefined): boolean {
  if (!zone || !zone.includes("/")) return false;
  try {
    new Intl.DateTimeFormat("en", { timeZone: zone });
    return true;
  } catch {
    return false;
  }
}

/** The time zones to offer: the browser's list, with Europe/Berlin first when it has none. */
export function timeZones(): string[] {
  const list = (Intl as unknown as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf?.("timeZone") ?? [];
  return list.length ? list : [DEFAULT_TIME_ZONE, "Europe/London", "Europe/Istanbul", "America/New_York", "UTC"];
}

function dayText(y: string, m: string, d: string, format: Format) {
  return format === "iso" ? `${y}-${m}-${d}` : format === "en" ? `${d}/${m}/${y}` : `${d}.${m}.${y}`;
}

/** A calendar date "2026-12-07" in the user's format; it never moves with the time zone. */
export function day(iso: string | null | undefined, format: Format = current.format): string {
  const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(iso ?? "");
  return m ? dayText(m[1], m[2], m[3], format) : "";
}

/** A moment in the user's time zone and format: "06.12.2026 18:30". */
export function moment(iso: string | Date | null | undefined, options: { seconds?: boolean; timeZone?: string; format?: Format } = {}): string {
  if (!iso) return "";
  const date = iso instanceof Date ? iso : new Date(iso);
  if (Number.isNaN(date.getTime())) return typeof iso === "string" ? iso : "";
  const p = parts(date, options.timeZone ?? current.timeZone, options.seconds ?? false);
  const time = `${p.hour}:${p.minute}${options.seconds ? `:${p.second}` : ""}`;
  return `${dayText(p.year, p.month, p.day, options.format ?? current.format)} ${time}`;
}

/** Only the time of a moment in the user's time zone: "18:30" (or "18:30:04"). */
export function clock(iso: string | Date | null | undefined, seconds = false, timeZone = current.timeZone): string {
  const text = moment(iso, { seconds, timeZone });
  return text ? text.slice(text.indexOf(" ") + 1) : "";
}

function parts(date: Date, timeZone: string, seconds: boolean) {
  const options: Intl.DateTimeFormatOptions = {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    hourCycle: "h23",
  };
  if (seconds) options.second = "2-digit";
  if (knownZone(timeZone)) options.timeZone = timeZone;
  const list = new Intl.DateTimeFormat("en-GB", options).formatToParts(date);
  return Object.fromEntries(list.map((x) => [x.type, x.value])) as Record<string, string>;
}

const locales: Record<Format, string> = { de: "de-DE", en: "en-GB", iso: "en-US" };

/** An amount with two decimals in the user's format: 1.234,56 or 1,234.56 or 1234.56. */
export function moneyText(value: number | null | undefined, format: Format = current.format): string {
  if (value == null || Number.isNaN(value)) return "";
  return new Intl.NumberFormat(locales[format], { minimumFractionDigits: 2, maximumFractionDigits: 2, useGrouping: format !== "iso" }).format(value);
}

/** A quantity or rate without trailing zeros: 0,5 or 0.5. */
export function amountText(value: number | null | undefined, format: Format = current.format): string {
  if (value == null || Number.isNaN(value)) return "";
  return new Intl.NumberFormat(locales[format], { maximumFractionDigits: 4, useGrouping: format !== "iso" }).format(value);
}
