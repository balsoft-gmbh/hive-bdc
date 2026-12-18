import { amountText, day as dayInFormat, formatting, moment, moneyText, type Format } from "./format";
import type { ApiProblem } from "@/i18n";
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
  /** When P2Plus got it; only a day where P2Plus kept no time. */
  createdAt?: string;
  postingDate: string | null;
  valueDate?: string | null;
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
  /** The line's amount when it is given: the service works out the unit price from the quantity. */
  fixedNet?: number | null;
  total: number;
  vatRate: number;
  vat: number;
  articleNo: string;
  description: string;
  source: "p2plus" | "order" | "manual";
  included: boolean;
  rule: string | null;
  edited: boolean;
  /** Alignment and tab stops of the P2Plus long text, line by line; the print keeps them. */
  descriptionLayout?: { text: string; align: string; tabs: { position: number; kind: string }[] }[];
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
  /** BT-113, the sum of the amounts already paid. */
  deductionsGross: number;
  remainingNet: number;
  remainingVat: number;
  remainingGross: number;
  bookedGross: number;
  difference: number;
  warning: string | null;
};

/** A file the e-invoice carries (BG-24); the service keeps its content and sets id, name, type and size. */
export type DraftAttachment = { id: string; name: string; type: string; size: number; description: string };

/** How the browser can show a file; a table file is only a download. */
export function shownAs(file: DraftAttachment): "pdf" | "picture" | null {
  if (file.type === "application/pdf") return "pdf";
  return file.type === "image/png" || file.type === "image/jpeg" ? "picture" : null;
}

/** The address of an attached file; `owner` is "no=..." or "id=...". */
export function attachmentUrl(owner: string, file: DraftAttachment, show = false): string {
  return `/api/invoices/attachments?${owner}&file=${encodeURIComponent(file.id)}${show ? "&show=1" : ""}`;
}

/** The tab that is open: the attachments' tab goes back to the form when the last file is removed. */
export function openTab(chosen: string, files: DraftAttachment[]): string {
  return chosen === "files" && files.length === 0 ? "edit" : chosen;
}

/** What the service takes (P2Plus/Attachments.cs): all files of an invoice together, and their types. */
export const ATTACHMENT_LIMIT = 10 * 1024 * 1024;
export const ATTACHMENT_TYPES = ".pdf,.png,.jpg,.jpeg,.csv,.xlsx,.ods";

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
  /** The buyer's own order number next to the purchase order; printed and sent in the note. */
  customerOrderNo: string;
  contractNo: string;
  tenderNo: string;
  /** Service period (BT-73, BT-74); one of the two is enough. */
  periodStart: string | null;
  periodEnd: string | null;
  buyerReference: string;
  buyerEInvoiceAddress: string;
  /** The e-invoice format the print names; empty: none. */
  eInvoiceFormat?: "" | "xrechnung" | "zugferd";
  attachments?: DraftAttachment[];
  dueDate: string | null;
  remark?: string;
  subject: string[];
  recipient: string[];
  /** The clerk's initials after the invoice date ("14.04.2026/sci"). */
  initials: string;
  /** BT-151 of the positions at 0 % (AE, E, K, G, O); empty: not said. */
  vatCategory?: string;
  /** BT-48. */
  buyerVatId?: string;
  /** The VAT lines of an imported file, printed word for word. */
  vatNote?: string;
  buyerVatNote?: string;
  sellerVatNote?: string;
  /** BT-20 as printed. */
  paymentTerms?: string;
  /** Null until edited: the print then takes P2Plus's contact. */
  onSite: Contact | null;
  contact: Contact | null;
  customerContact: Contact | null;
  positions: DraftPosition[];
  deductions: DeductionBlock[];
  totals: DraftTotals;
};

export type InvoiceAnswer = {
  printed: InvoiceView;
  draft: ReworkDraft;
  saved: boolean;
  savedAt: string | null;
  savedBy?: string | null;
  warning: string | null;
  sellerMissing: boolean;
  references: string[];
  company: { code: string; name: string } | null;
  companyProblem: string | null;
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
  /** The company code; "" when no company claims the invoice. */
  company: string;
  /** p2plus, or hive for an invoice made in Hive BDC (opened by its id; its number is empty until it is issued). */
  source?: "p2plus" | "hive";
  id?: string;
  status?: string;
  /** Empty for a P2Plus invoice: the service brought it. */
  createdBy?: string;
  /** A time, or only a day ("2026-12-16") where P2Plus kept no time. */
  createdAt?: string;
  modifiedBy?: string;
  modifiedAt?: string;
  /** The Excel upload an invoice came from; 0 without one. */
  uploadId?: number;
  uploadName?: string;
  /** The names of the attached files, as saved. */
  attachments?: string[];
};

/** One dropped Excel file and the invoices that still come from it. */
export type ExcelUpload = { id: number; company: string; profile: string; name: string; at: string; by: string; drafts: number; issued: number };

export const uploadLink = (id: number) => `/invoices/?upload=${id}`;

export type Company = {
  code: string;
  name: string;
  match: string[];
  seller: Record<string, string>;
  layout: string;
  /** The number range of the invoices made in Hive BDC, such as H-{yyyy}-{nnnn}; empty: they cannot be issued. */
  numberPattern?: string;
  /** "p2plus" when the company's invoices also come from P2Plus. */
  connectors?: string[];
  /** The company's color in the console as #RRGGBB, the same for every user; empty: the console's gold. */
  color?: string;
};

/** True for a color the service keeps: #RRGGBB. */
export const isCompanyColor = (value: string) => /^#[0-9a-f]{6}$/i.test(value.trim());

/** Dark or white text on the company color, whichever reads better (WCAG relative luminance). */
export function inkOn(color: string): "#1b1b1b" | "#ffffff" {
  const channel = (i: number) => {
    const v = parseInt(color.slice(1 + i * 2, 3 + i * 2), 16) / 255;
    return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
  };
  const l = 0.2126 * channel(0) + 0.7152 * channel(1) + 0.0722 * channel(2);
  return (l + 0.05) / 0.05 >= 1.05 / (l + 0.05) ? "#1b1b1b" : "#ffffff";
}

export type CompanyState = Company & { importNames?: string[]; layoutFound: boolean; problems: string[]; messages?: ApiProblem[] };
/** `restricted`: the user sees only the companies assigned to them, and these are all the list has. */
export type CompanyList = { editable: boolean; restricted?: boolean; problems: string[]; messages?: ApiProblem[]; companies: CompanyState[] };

export type LayoutImage = { id: string; part: string; contentType: string; bytes: number };
export type LayoutText = { id: string; part: string; text: string };
export type LayoutInfo = { company: string; file: string; images: LayoutImage[]; texts: LayoutText[]; placeholders: string[]; unsupported: string[] };

/** The seller terms the Companies page asks for, in the order of an invoice footer. */
export const SELLER_TERMS: { term: string; label: string }[] = [
  { term: "BT-27", label: "Name" },
  { term: "BT-35", label: "Street" },
  { term: "BT-38", label: "Postcode" },
  { term: "BT-37", label: "City" },
  { term: "BT-40", label: "Country code" },
  { term: "BT-31", label: "VAT ID" },
  { term: "BT-32", label: "Tax number" },
  { term: "BT-30", label: "Register number" },
  { term: "BT-33", label: "Legal details" },
  { term: "BT-41", label: "Contact" },
  { term: "BT-42", label: "Contact phone" },
  { term: "BT-43", label: "Contact e-mail" },
  { term: "BT-84", label: "IBAN" },
  { term: "BT-86", label: "BIC" },
];

/** The value of the company switcher for invoices no company claims. */
export const UNASSIGNED = "";

/**
 * The company the switcher shows: the stored choice while it still exists ("" for Unassigned), else the first company,
 * else Unassigned.
 */
export function selectedCompany(stored: string | null, companies: { code: string }[]) {
  if (stored === UNASSIGNED) return UNASSIGNED;
  if (stored && companies.some((c) => c.code.toLowerCase() === stored.toLowerCase()))
    return companies.find((c) => c.code.toLowerCase() === stored.toLowerCase())!.code;
  return companies[0]?.code ?? UNASSIGNED;
}

/** "17C, plant:12, *" typed on the Companies page as the match list; blanks and repeats dropped. */
export function parseMatch(text: string) {
  const seen = new Set<string>();
  return text
    .split(/[,;\n]/)
    .map((m) => m.trim())
    .filter((m) => m && !seen.has(m.toLowerCase()) && seen.add(m.toLowerCase()));
}

/** The match list as the Companies page shows it, in words. */
export function describeMatch(match: string[]) {
  if (match.length === 0) return "No invoices";
  return match
    .map((m) => (m === "*" ? "every other invoice" : m.toLowerCase().startsWith("plant:") ? `plant ${m.slice(6)}` : `numbers ${m}...`))
    .join(", ");
}

/** A size in bytes as the Layout page shows it. */
export function sizeLabel(bytes: number) {
  return bytes < 1024
    ? `${bytes} B`
    : bytes < 1024 * 1024
      ? `${Math.round(bytes / 1024)} KB`
      : `${(bytes / 1024 / 1024).toFixed(1).replace(".", ",")} MB`;
}

/** The fixed texts the user changed, by id, for PUT /p2plus/layout/texts. */
export function changedTexts(before: LayoutText[], edited: Record<string, string>) {
  const out: Record<string, string> = {};
  for (const t of before) if (edited[t.id] !== undefined && edited[t.id] !== t.text) out[t.id] = edited[t.id];
  return out;
}

/** 1302736.74 in the user's format: "1.302.736,74" (de), "1,302,736.74" (en) or "1302736.74" (iso). */
export function money(value: number | null | undefined) {
  return moneyText(value);
}

/** A quantity or rate without trailing zeros in the user's format: 2 as "2", 0.5 as "0,5" or "0.5". */
export function amount(value: number | null | undefined) {
  return amountText(value);
}

/**
 * What leaving a number field saves: undefined for no change, null for no number. A field nobody typed in shows a
 * rounded value, which must not replace the exact one.
 */
export function typedNumber(text: string, shown: string, value: number): number | null | undefined {
  if (text === shown) return undefined;
  const typed = parseAmount(text);
  return typed === value ? undefined : typed;
}

/**
 * A number typed in the user's format: German "1.234,56", "1234,5", "-10" or with a decimal point ("1234.56"); in the
 * en format commas group thousands ("1,234.56"). Null when it is not a number, so the field shows the problem instead
 * of saving a zero.
 */
export function parseAmount(text: string, format: Format = formatting().format): number | null {
  const t = text.replace(/\s|€|EUR/gi, "");
  if (!t) return null;
  let normal: string;
  if (format !== "de") normal = t.replace(/,/g, "");
  else if (t.includes(",")) normal = t.replace(/\./g, "").replace(",", ".");
  else if (/^-?\d{1,3}(\.\d{3})+$/.test(t)) normal = t.replace(/\./g, "");
  else normal = t;
  if (!/^-?\d+(\.\d+)?$/.test(normal)) return null;
  return Number(normal);
}

/** "2026-08-28" in the user's format ("28.08.2026", "28/08/2026" or "2026-08-28"); empty for no date. */
export function germanDay(iso: string | null | undefined) {
  return dayInFormat(iso);
}

/** "28.08.2026", "28.8.26", "28/08/2026" or "2026-08-28" as "2026-08-28"; null when it is no real day. */
export function parseGermanDay(text: string): string | null {
  const iso = /^\s*(\d{4})-(\d{1,2})-(\d{1,2})\s*$/.exec(text);
  const m = iso ? [iso[0], iso[3], iso[2], iso[1]] : /^\s*(\d{1,2})[./](\d{1,2})[./](\d{2}|\d{4})\s*$/.exec(text);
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

/**
 * A changed position: the service then works out its total and VAT from quantity and unit price. A typed unit price
 * releases a fixed amount.
 */
export function editPosition(
  draft: ReworkDraft,
  index: number,
  change: Partial<Pick<DraftPosition, "text" | "quantity" | "unitPrice" | "unit" | "vatRate">>,
): ReworkDraft {
  const positions = draft.positions.map((p, i) => (i === index ? { ...p, ...change, ...("unitPrice" in change ? { fixedNet: null } : {}), edited: true } : p));
  return { ...draft, positions };
}

/** The position with the amounts the service worked out, and its unit price when that follows from a fixed amount. */
export function withAmounts(position: DraftPosition, answer: DraftPosition | undefined): DraftPosition {
  if (!answer) return position;
  const unitPrice = position.fixedNet != null ? answer.unitPrice : position.unitPrice;
  return { ...position, total: answer.total, vat: answer.vat, unitPrice };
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
    ? {
        position: next,
        text: from.text,
        quantity: from.quantity,
        unit: from.unit,
        unitPrice: from.unitPrice,
        total: from.total,
        vatRate: from.vatRate,
        vat: from.vat,
        articleNo: from.articleNo,
        description: from.reference,
        source: "order",
        included: true,
        rule: null,
        edited: true,
      }
    : {
        position: next,
        text: "",
        quantity: 1,
        unit: "",
        unitPrice: 0,
        total: 0,
        vatRate: rate,
        vat: 0,
        articleNo: "",
        description: "",
        source: "manual",
        included: true,
        rule: null,
        edited: true,
      };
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

/** The contacts of the header in the order the editors show them. */
export const CONTACTS = ["customerContact", "onSite", "contact"] as const;
export type ContactKey = (typeof CONTACTS)[number];

/** The EN 16931 terms of a contact's name, phone and e-mail; the on-site contact is only printed. */
export const CONTACT_TERMS: Record<ContactKey, string[]> = {
  customerContact: ["BT-56", "BT-57", "BT-58"],
  onSite: [],
  contact: ["BT-41", "BT-42", "BT-43"],
};

/** The contact the print shows: the clerk's edit, else P2Plus's. P2Plus has no customer contact. */
export function contactOf(draft: ReworkDraft, printed: InvoiceView, which: ContactKey): Contact {
  const source = which === "customerContact" ? null : printed[which];
  return draft[which] ?? { name: source?.name ?? "", phone: source?.phone ?? "", email: source?.email ?? "" };
}

/** One contact field changed; the other fields keep what the print showed until then. */
export function setContact(draft: ReworkDraft, printed: InvoiceView, which: ContactKey, change: Partial<Contact>): ReworkDraft {
  return { ...draft, [which]: { ...contactOf(draft, printed, which), ...change } };
}

// ---- Invoices made in Hive BDC ----

export type OwnBuyer = { name: string; street: string; postcode: string; city: string; country: string; nameLines: number };
/** `added`: the terms typed for an XRechnung made after the issue; absent for a change of the invoice. */
export type OwnChange = { issue: number; by: string; at: string; reason: string; added?: Record<string, string> | null };

/** The VAT categories a position at 0 % can have, as the e-invoice names them. */
export const ZERO_VAT = ["AE", "E", "K", "G", "O"] as const;

export type OwnInvoice = {
  /** The number an imported file gave the draft; the issue takes it. */
  assignedNumber?: string;
  import?: { profile: string; fileName: string; fileId?: number; row: number; warnings: ApiProblem[] } | null;
  shape: number;
  id: string;
  company: string;
  kind: "invoice" | "prepayment" | "correction";
  /** Empty until the invoice is issued. */
  number: string;
  status: "draft" | "issued";
  customerNo: string;
  projectNo: string;
  buyer: OwnBuyer;
  correctedNumber: string;
  correctedDate: string | null;
  draft: ReworkDraft;
  version: number;
  issue: number;
  createdBy: string;
  createdAt: string;
  modifiedBy?: string;
  modifiedAt?: string;
  issuedBy: string;
  issuedAt: string;
  changes: OwnChange[];
};

/** The import's warnings that still apply: an entered VAT ID, category or country settles its own. */
export function openWarnings(invoice: OwnInvoice): ApiProblem[] {
  const settled: Record<string, string | undefined> = {
    buyerVatIdMissing: invoice.draft.buyerVatId,
    vatCategoryMissing: invoice.draft.vatCategory,
    importCountry: invoice.buyer.country,
    importPeriod: invoice.draft.periodStart ?? invoice.draft.periodEnd ?? "",
    quantityMissing: invoice.draft.positions?.some((p) => p.included && p.quantity <= 0) ? "" : "typed",
  };
  return (invoice.import?.warnings ?? []).filter((w) => !(w.code && settled[w.code]?.trim()));
}

export type ImportedInvoice = {
  id: string;
  number: string;
  buyer: string;
  net: number;
  gross: number;
  status: string;
  version: number;
  different: boolean;
  warnings: ApiProblem[];
};
export type ImportLeft = { row: number; number: string; buyer: string; reason: ApiProblem };
export type ImportAnswer = { profile: string; created: ImportedInvoice[]; existing: ImportedInvoice[]; skipped: ImportLeft[]; errors: ImportLeft[] };

/** False when the service asks which import the file is. */
export const isImported = (a: ImportAnswer | { choose: string[] }): a is ImportAnswer => !("choose" in a);

export type IssuedVersion = {
  issue: number;
  at: string;
  by: string;
  reason: string;
  number: string;
  zugferd: boolean;
  xrechnung: boolean;
  notes: string;
};

export type OwnAnswer = {
  invoice: OwnInvoice;
  company: { code: string; name: string; numberPattern: string } | null;
  companyProblems: string[];
  companyMessages?: ApiProblem[];
  versions: IssuedVersion[];
  /** The terms the current version needs for its XRechnung, when it has none. */
  xrechnungNeeds?: string[];
  may: { write?: boolean; issue: boolean; editIssued: boolean };
  /** True when the company has the P2Plus connector: the buyer can come from P2Plus. */
  p2plus?: boolean;
};

export type CustomerHit = { customerNo: string; name: string; recipient: string[]; address: OwnBuyer };

export const OWN_KINDS: { kind: OwnInvoice["kind"]; label: string }[] = [
  { kind: "invoice", label: "Invoice" },
  { kind: "prepayment", label: "Prepayment" },
  { kind: "correction", label: "Correction" },
];

/** The title the print starts with for a kind, as the service sets it. */
export function ownTitle(kind: OwnInvoice["kind"]) {
  return kind === "correction" ? "Rechnungskorrektur" : kind === "prepayment" ? "Anzahlungsrechnung" : "Rechnung";
}

/** A P2Plus customer as the buyer: address for the e-invoice, the recipient lines for the print, the customer number. */
export function pickBuyer(invoice: OwnInvoice, hit: CustomerHit): OwnInvoice {
  return {
    ...invoice,
    customerNo: hit.customerNo,
    buyer: { ...hit.address, nameLines: Math.max(1, hit.address.nameLines || 1) },
    draft: { ...invoice.draft, recipient: [...hit.recipient] },
  };
}

/** True when the invoice differs from what was loaded or saved last; totals and the save counter do not count. */
export function ownChanged(a: OwnInvoice | null, b: OwnInvoice | null) {
  if (!a || !b) return false;
  const strip = (o: OwnInvoice) => JSON.stringify({ ...o, version: null, draft: { ...o.draft, totals: null, version: null } });
  return strip(a) !== strip(b);
}

/** What a number of the pattern looks like for a date ("B{yy}{MM}/{nn}" on 2026-11-30, 6: B2611/06); null when the pattern is not usable. */
export function numberExample(pattern: string, isoDate: string, counter = 1): string | null {
  const p = pattern.trim();
  if (!p) return null;
  const [y, m] = isoDate.split("-");
  let counters = 0;
  let bad = false;
  const out = p.replace(/\{([^{}]*)\}/g, (_, name: string) => {
    if (name === "yyyy") return y;
    if (name === "yy") return y.slice(2);
    if (name === "MM") return m;
    if (/^n{1,9}$/.test(name)) {
      counters++;
      return String(counter).padStart(name.length, "0");
    }
    bad = true;
    return "";
  });
  if (bad || counters !== 1 || /[{}]/.test(out) || /[^A-Za-z0-9\-/._]/.test(out)) return null;
  return out;
}

/** An ISO time in the user's time zone and format: 06.12.2026 15:44. */
export function berlinTime(iso: string) {
  return moment(iso);
}

/** When an invoice was created or changed: day and time, or only the day where no time was kept. */
export function recordTime(at: string | null | undefined) {
  return at && at.length === 10 ? germanDay(at) : moment(at);
}

/** "n.berg" of "n.berg@contoso.example" or "CONTOSO\n.berg", for a narrow column. */
export function userName(user: string) {
  return user.split("@")[0].split("\\").at(-1) || user;
}

export const P2PLUS_CONNECTOR = "p2plus";

/** True when the company's invoices also come from P2Plus (its P2Plus connector is on). */
export function hasP2Plus(company: Pick<Company, "connectors" | "match"> | undefined | null): boolean {
  if (!company) return false;
  return company.connectors ? company.connectors.includes(P2PLUS_CONNECTOR) : company.match.length > 0;
}

/** P2Plus plays a part at all: a company has the connector, or no company is set up yet (the plain P2Plus editor). */
export function usesP2Plus(companies: Pick<Company, "connectors" | "match">[]): boolean {
  return companies.length === 0 || companies.some(hasP2Plus);
}

/** P2Plus belongs to what this user sees. Without a company it does only for someone who is not limited. */
export function listUsesP2Plus(list: Pick<CompanyList, "restricted" | "companies">): boolean {
  return list.restricted ? list.companies.some(hasP2Plus) : usesP2Plus(list.companies);
}

/** "Unassigned" is a choice while P2Plus is used, and never for someone who sees only some companies. */
export function offersUnassigned(list: Pick<CompanyList, "restricted" | "companies">): boolean {
  return !list.restricted && usesP2Plus(list.companies);
}

/** The connectors with P2Plus switched on or off; other connectors stay. */
export function withP2Plus(company: Company, on: boolean): Company {
  const others = (company.connectors ?? (company.match.length > 0 ? [P2PLUS_CONNECTOR] : [])).filter((c) => c !== P2PLUS_CONNECTOR);
  return { ...company, connectors: on ? [...others, P2PLUS_CONNECTOR] : others };
}

/** What the signed-in user may do (GET /invoices/me). */
export type EditorMe = {
  user: string;
  signedIn: boolean;
  read: boolean;
  write: boolean;
  issue: boolean;
  editIssued: boolean;
  manageCompanies: boolean;
  p2plus: boolean;
};

/** One EN 16931 term of the draft on screen (P2Plus/InvoiceTerms.cs). */
export type BtTerm = {
  term: string;
  level: "always" | "xrechnung" | "optional";
  rule: string;
  value: string;
  filled: boolean;
  source: "invoice" | "companies" | "calculated" | "fixed";
  atIssue: boolean;
};

/** How a term's tag looks and what its tooltip says; plain without an answer of the service. */
export function btLook(state?: BtTerm) {
  if (!state) return { className: "bt-tag bt-optional", mark: "", meaning: null };
  const missing = state.level !== "optional" && !state.filled && !state.atIssue;
  return {
    className: `bt-tag bt-${state.level}${missing ? " bt-missing" : ""}`,
    mark: state.level === "always" ? " *" : state.level === "xrechnung" ? " XR" : "",
    meaning: state.atIssue
      ? ("atIssue" as const)
      : missing
        ? state.level === "xrechnung"
          ? ("xrechnungMissing" as const)
          : ("missing" as const)
        : state.level,
  };
}

const BT_DATES = ["BT-2", "BT-72"];
const BT_AMOUNTS = ["BT-109", "BT-110", "BT-112", "BT-113", "BT-115"];

/** A term's value in the user's format. */
export function btValue(one: BtTerm) {
  if (!one.value) return "";
  return BT_DATES.includes(one.term) ? germanDay(one.value) : BT_AMOUNTS.includes(one.term) ? money(Number(one.value)) : one.value;
}

/** The terms no field of the page holds, in the order of an invoice; a paid amount only when there is one. */
export function btPanel(terms: Record<string, BtTerm>, kindIsInput: boolean) {
  const order = ["BT-1", ...(kindIsInput ? [] : ["BT-3"]), "BT-5", ...BT_AMOUNTS];
  const seller = ["BT-27", "BT-35", "BT-38", "BT-37", "BT-40", "BT-31", "BT-32", "BT-30", "BT-33", "BT-84", "BT-86"];
  return [...order, ...seller].map((term) => terms[term]).filter((one) => one && (one.term !== "BT-113" || one.filled));
}

/** Sets ** around the selected words, or takes them away; spaces at the ends of the selection stay outside. */
export function toggleBold(text: string, start: number, end: number): { text: string; start: number; end: number } {
  while (start < end && /\s/.test(text[start])) start++;
  while (end > start && /\s/.test(text[end - 1])) end--;
  if (start === end) return { text, start, end };
  const before = text.slice(0, start);
  const chosen = text.slice(start, end);
  const after = text.slice(end);
  if (before.endsWith("**") && after.startsWith("**")) return { text: before.slice(0, -2) + chosen + after.slice(2), start: start - 2, end: end - 2 };
  if (chosen.length > 4 && chosen.startsWith("**") && chosen.endsWith("**")) return { text: before + chosen.slice(2, -2) + after, start, end: end - 4 };
  const plain = chosen.replaceAll("**", "");
  return { text: `${before}**${plain}**${after}`, start: start + 2, end: start + 2 + plain.length };
}