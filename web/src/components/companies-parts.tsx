"use client";
import { type ApiProblem } from "@/i18n";
import { formatting } from "@/lib/format";
import { type Company, type CompanyList, type CompanyState } from "@/lib/p2pluslogic";

// What the Companies list and the edit page of one company share (design 2026-12-07-companies-list-and-one-card.md).

/** A company as the edit page holds it: the P2Plus match as the text the user types. */
export type CompanyForm = Company & { matchText: string };

export const toForm = (c: Company): CompanyForm => ({
  code: c.code,
  name: c.name,
  match: c.match,
  seller: { ...c.seller },
  layout: c.layout,
  numberPattern: c.numberPattern ?? "",
  color: c.color ?? "",
  connectors: c.connectors ?? (c.match.length > 0 ? ["p2plus"] : []),
  matchText: c.match.join(", "),
});

export const emptyForm = (): CompanyForm => ({
  code: "",
  name: "",
  match: [],
  seller: {},
  layout: "",
  numberPattern: "",
  color: "",
  connectors: [],
  matchText: "",
});

/** The coded messages when the service sends them, otherwise its English sentences. */
export const listed = (x: { problems: string[]; messages?: ApiProblem[] }): ApiProblem[] => x.messages ?? x.problems.map((text) => ({ text }));

/** Today in the user's time zone, for the next number of a range. */
export function today() {
  return new Intl.DateTimeFormat("en-CA", { timeZone: formatting().timeZone }).format(new Date());
}

export const editPath = (code: string) => `/invoices/companies/edit/?code=${encodeURIComponent(code)}`;

/** The company list as the service takes it back. */
export const listBody = (companies: Company[]) =>
  companies.map(({ code, name, match, seller, layout, numberPattern, color, connectors }) => ({
    code,
    name,
    match,
    seller,
    layout,
    numberPattern,
    color: color ?? "",
    connectors,
  }));

export type { CompanyList, CompanyState };
