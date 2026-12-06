// The P2Plus invoice editor's browser side: the shapes the editor API answers with (P2Plus/EditorApi.cs) and the
// number and date handling for German invoice text. Amounts are recalculated by the service, never here.

export type Contact = { name: string; phone: string; email: string };

export type PrintedPosition = {
  position: number;
  text: string;
  quantity: number;
  unit: string;
  unitPrice: number;
  total: number;
  vatRate: number;
  vat: number;
  articleNo: string;
  reference: string;
};

export type InvoiceView = {
  invoiceNo: string;
  numberPrinted: string;
  plant: string;
  kind: "prepayment" | "invoice" | "correction";
  date: string | null;
  postingDate: string | null;
  projectNo: string;
  customerNo: string;
  orderNo: string;
  yourOrder: string;
  serialRange: string;
  yourReference: string;
  deliveryDate: string | null;
  acceptanceDate: string | null;
  debtorNo: string;
  net: number;
  vat: number;
  gross: number;
  subject: string[];
  recipient: string[];
  buyerAddress: { name: string; street: string; postcode: string; city: string; country: string };
  onSite: Contact;
  contact: Contact;
  positions: PrintedPosition[];
  orderKey: string;
  correctedInvoiceNo?: string;
  correctedInvoiceDate?: string | null;
  orderPositions: PrintedPosition[];
};

export type DraftPosition = {
  position: number;
  text: string;
  quantity: number;
  unit: string;
  unitPrice: number;
  total: number;
  vatRate: number;
  vat: number;
  articleNo: string;
  description: string;
  source: "p2plus" | "order" | "manual";
  included: boolean;
  rule: string | null;
  edited: boolean;
};

export type PaymentEntry = { date: string | null; amount: number };

export type DeductionBlock = {
  invoiceNo: string;
  numberPrinted: string;
  kind: string;
  date: string | null;
  net: number;
  vat: number;
  gross: number;
  included: boolean;
  payments: PaymentEntry[];
  unresolved: boolean;
};

export type DraftTotals = {
  positionsNet: number;
  positionsVat: number;
  deductionsNet: number;
  deductionsVat: number;
  remainingNet: number;
  remainingVat: number;
  remainingGross: number;
  bookedGross: number;
  difference: number;
  warning: string | null;
};

export type ReworkDraft = {
  shape: number;
  invoiceNo: string;
  version: number;
  title: string;
  date: string | null;
  postingDate: string | null;
  acceptanceDate: string | null;
  yourOrder: string;
  yourReference: string;
  buyerReference: string;
  buyerEInvoiceAddress: string;
  dueDate: string | null;
  subject: string[];
  recipient: string[];
  positions: DraftPosition[];
  deductions: DeductionBlock[];
  totals: DraftTotals;
};

export type InvoiceAnswer = {
  printed: InvoiceView;
  draft: ReworkDraft;
  saved: boolean;
  savedAt: string | null;
  warning: string | null;
  sellerMissing: boolean;
  references: string[];
};

export type FormatCheck = { ok: boolean; problems: string[]; warnings: string[] };
export type ExportCheck = { zugferd: FormatCheck; xrechnung: FormatCheck };

/** The file name a download answer names in Content-Disposition, else the fallback. */
export function fileNameOf(disposition: string | null, fallback: string) {
  const star = /filename\*=UTF-8''([^;]+)/i.exec(disposition ?? "");
  if (star) return decodeURIComponent(star[1]);
  const plain = /filename="([^"]+)"/i.exec(disposition ?? "");
  return plain ? plain[1] : fallback;
}

/** "sent" as the clerk calls it; another stored version keeps its name. */
export function referenceLabel(which: string) {
  return which === "sent" ? "As sent" : which === "" ? "Printed" : which === "p2plus" ? "P2Plus export" : which;
}

export type InvoiceHit = {
  invoiceNo: string;
  numberPrinted: string;
  kind: InvoiceView["kind"];
  date: string | null;
  customer: string;
  projectNo: string;
  gross: number;
  hasDraft: boolean;
};

const euro = new Intl.NumberFormat("de-DE", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const plain = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 4 });

/** 1302736.74 as "1.302.736,74", as the invoice prints it. */
export function money(value: number | null | undefined) {
  return value == null || Number.isNaN(value) ? "" : euro.format(value);
}

/** A quantity or rate without trailing zeros: 2 as "2", 0.5 as "0,5". */
export function amount(value: number | null | undefined) {
  return value == null || Number.isNaN(value) ? "" : plain.format(value);
}

/**
 * A number typed the German way ("1.234,56", "1234,5", "-10") or with a decimal point ("1234.56"). Null when it is not
 * a number, so the field shows the problem instead of saving a zero.
 */
export function parseAmount(text: string): number | null {
  const t = text.replace(/\s|€|EUR/gi, "");
  if (!t) return null;
  let normal: string;
  if (t.includes(",")) normal = t.replace(/\./g, "").replace(",", ".");
  else if (/^-?\d{1,3}(\.\d{3})+$/.test(t)) normal = t.replace(/\./g, "");
  else normal = t;
  if (!/^-?\d+(\.\d+)?$/.test(normal)) return null;
  return Number(normal);
}

/** "2026-08-28" as "28.08.2026"; empty for no date. */
export function germanDay(iso: string | null | undefined) {
  const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(iso ?? "");
  return m ? `${m[3]}.${m[2]}.${m[1]}` : "";
}

/** "28.08.2026" (or "28.8.26") as "2026-08-28"; null when it is no real day. */
export function parseGermanDay(text: string): string | null {
  const m = /^\s*(\d{1,2})\.(\d{1,2})\.(\d{2}|\d{4})\s*$/.exec(text);
  if (!m) return null;
  const year = m[3].length === 2 ? 2000 + Number(m[3]) : Number(m[3]);
  const month = Number(m[2]);
  const day = Number(m[1]);
  const d = new Date(Date.UTC(year, month - 1, day));
  if (d.getUTCFullYear() !== year || d.getUTCMonth() !== month - 1 || d.getUTCDate() !== day) return null;
  return `${year}-${String(month).padStart(2, "0")}-${String(day).padStart(2, "0")}`;
}

export function kindLabel(kind: string) {
  return kind === "prepayment" ? "Prepayment" : kind === "correction" ? "Correction" : kind === "invoice" ? "Invoice" : kind;
}

/** Why the proposal left a position out. */
export function ruleLabel(rule: string | null) {
  return rule === "R1" ? "Deducts an earlier invoice: shown below as its own block" : "";
}

/** A changed position: the service then works out its total and VAT from quantity and unit price. */
export function editPosition(draft: ReworkDraft, index: number, change: Partial<Pick<DraftPosition, "text" | "quantity" | "unitPrice" | "unit">>): ReworkDraft {
  const positions = draft.positions.map((p, i) => (i === index ? { ...p, ...change, edited: true } : p));
  return { ...draft, positions };
}

/** The long text under a position; it does not touch the amounts. */
export function describePosition(draft: ReworkDraft, index: number, description: string): ReworkDraft {
  return { ...draft, positions: draft.positions.map((p, i) => (i === index ? { ...p, description } : p)) };
}

const key = (text: string) => text.trim().toLowerCase();

/** The order's positions that are not on the invoice yet (same text), to add. */
export function orderPositionsToOffer(printed: InvoiceView, draft: ReworkDraft) {
  const taken = new Set(draft.positions.map((p) => key(p.text)));
  return printed.orderPositions.filter((p) => key(p.text) && !taken.has(key(p.text)));
}

/** A new position after the highest number: one of the order's positions, or an empty one at the usual VAT rate. */
export function addPosition(draft: ReworkDraft, from?: PrintedPosition): ReworkDraft {
  const next = draft.positions.reduce((max, p) => Math.max(max, p.position), 0) + 1;
  const rates = draft.positions.filter((p) => p.included).map((p) => p.vatRate);
  const rate = rates.length ? rates.sort((a, b) => rates.filter((r) => r === b).length - rates.filter((r) => r === a).length)[0] : 19;
  const added: DraftPosition = from
    ? { position: next, text: from.text, quantity: from.quantity, unit: from.unit, unitPrice: from.unitPrice, total: from.total, vatRate: from.vatRate,
        vat: from.vat, articleNo: from.articleNo, description: from.reference, source: "order", included: true, rule: null, edited: true }
    : { position: next, text: "", quantity: 1, unit: "", unitPrice: 0, total: 0, vatRate: rate, vat: 0, articleNo: "",
        description: "", source: "manual", included: true, rule: null, edited: true };
  return { ...draft, positions: [...draft.positions, added] };
}

/** Only an added position can be removed; a P2Plus position is left out instead. */
export function removePosition(draft: ReworkDraft, index: number): ReworkDraft {
  if (draft.positions[index]?.source === "p2plus") return draft;
  return { ...draft, positions: draft.positions.filter((_, i) => i !== index) };
}

export function togglePosition(draft: ReworkDraft, index: number): ReworkDraft {
  return { ...draft, positions: draft.positions.map((p, i) => (i === index ? { ...p, included: !p.included } : p)) };
}

export function toggleDeduction(draft: ReworkDraft, index: number): ReworkDraft {
  return { ...draft, deductions: draft.deductions.map((d, i) => (i === index ? { ...d, included: !d.included } : d)) };
}

export function setPayments(draft: ReworkDraft, index: number, payments: PaymentEntry[]): ReworkDraft {
  return { ...draft, deductions: draft.deductions.map((d, i) => (i === index ? { ...d, payments } : d)) };
}

/** The sum of the payment lines typed into a deduction block. */
export function paid(block: DeductionBlock) {
  return Math.round(block.payments.reduce((sum, p) => sum + (p.amount || 0), 0) * 100) / 100;
}

/** True when the draft differs from what was loaded or saved last (the save button and the leave warning). */
export function changed(a: ReworkDraft | null, b: ReworkDraft | null) {
  if (!a || !b) return false;
  const strip = (d: ReworkDraft) => JSON.stringify({ ...d, totals: null, version: null });
  return strip(a) !== strip(b);
}
