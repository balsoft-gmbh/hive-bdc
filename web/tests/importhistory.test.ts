// npm test: the history of everything that came in (design 2026-12-16-one-import-history.md, cases 1, 3, 4, 6, 8).
import { test } from "node:test";
import assert from "node:assert/strict";
import { choices, companyCode, importRows, type ImportedDocument, type InvoiceImport } from "../src/lib/importhistory";

const excel = (change: Partial<InvoiceImport> = {}): InvoiceImport => ({
  id: 1,
  source: "excel",
  subject: "Umlage.xlsx",
  profile: "Umlage",
  company: "HO",
  at: "2026-12-16T08:05:00.0000000+00:00",
  by: "anna@contoso.example",
  uploadId: 7,
  created: 8,
  existing: 0,
  errors: 0,
  skipped: 0,
  drafts: 8,
  issued: 0,
  reason: null,
  ...change,
});
const erp = (change: Partial<ImportedDocument> = {}): ImportedDocument => ({
  id: 1,
  at: "2026-12-16T09:05:00+01:00",
  documentId: "RE-1",
  documentNumber: "RE-1",
  documentType: "SalesInvoice",
  dataAreaId: "HO",
  input: "a.json",
  source: "",
  step: "done",
  state: "ok",
  message: "Finished.",
  ...change,
});
const first = (i: InvoiceImport) => importRows([i], [], [])[0];
const said = (i: InvoiceImport) => first(i).lines.map(([key, args]) => [key, ...Object.values(args)].join(" "));

test("both lists become one by time, whatever the offset", () => {
  const rows = importRows(
    [excel({ id: 1, at: "2026-12-16T08:05:00+00:00" }), excel({ id: 2, at: "2026-12-16T10:00:00+00:00" })],
    [erp({ id: 1, at: "2026-12-16T09:30:00+01:00" }), erp({ id: 2, at: "2026-12-16T08:30:00+01:00" })],
    [],
  );
  assert.deepEqual(
    rows.map((r) => r.id),
    ["i2", "d1", "i1", "d2"],
  );
});

test("an Excel file says what came of it, and what is there now only when that differs", () => {
  assert.deepEqual(said(excel()), ["history.made 8"]);
  assert.deepEqual(said(excel({ drafts: 5, issued: 3 })), ["history.made 8", "history.now 5 3"]);
  assert.deepEqual(said(excel({ created: 7, drafts: 7, existing: 1, errors: 2, skipped: 3 })), [
    "history.made 7",
    "history.existing 1",
    "history.errors 2",
    "history.skipped 3",
  ]);
  assert.deepEqual(said(excel({ created: null, existing: null, errors: null, skipped: null, drafts: 2, issued: 6 })), ["history.invoices 2 6"]);
});

test("the result is done, incomplete, open or failed", () => {
  assert.equal(first(excel()).result, "done");
  assert.equal(first(excel({ created: 0, existing: 8, uploadId: 0 })).result, "done");
  assert.equal(first(excel({ errors: 1 })).result, "incomplete");
  assert.equal(first(excel({ created: 0, skipped: 3, uploadId: 0 })).result, "incomplete");
  assert.equal(first(excel({ created: null, uploadId: 0, reason: { code: "importNone", text: "no" } })).result, "failed");
  const state = (change: Partial<ImportedDocument>) => importRows([], [erp(change)], [])[0].result;
  assert.equal(state({}), "done");
  assert.equal(state({ step: "delivered" }), "open");
  assert.equal(state({ step: "waiting", state: "waiting" }), "open");
  assert.equal(state({ step: "failed", state: "failed" }), "failed");
});

test("a line opens what belongs to it; a refused file opens nothing", () => {
  assert.equal(first(excel()).href, "/invoices/?upload=7");
  assert.equal(first(excel({ uploadId: 0 })).href, null);
  assert.equal(first(excel({ source: "p2plus", subject: "M-1/2", uploadId: 0 })).href, "/invoices/p2plus/?no=M-1%2F2");
  const [document] = importRows([], [erp({ documentId: "a&b", dataAreaId: "Holding GmbH" })], [{ code: "HO", name: "Holding GmbH" }]);
  assert.equal(document.href, "/history/?document=a%26b&company=Holding%20GmbH");
  assert.equal(document.company, "HO");
});

test("the service has no user name, an unknown user stays empty, an inbound document names its system", () => {
  assert.equal(importRows([], [erp()], [])[0].by, null);
  assert.equal(first(excel({ by: "" })).by, "");
  assert.equal(importRows([], [erp()], [])[0].source, "erp");
  assert.equal(importRows([], [erp({ source: "DocuWare" })], [])[0].source, "DocuWare");
  assert.equal(importRows([], [erp({ documentNumber: null })], [])[0].document, "a.json");
});

test("a company is found by code or name, the choices hold each value once and the one asked for", () => {
  assert.equal(companyCode(" holding gmbh ", [{ code: "HO", name: "Holding GmbH" }]), "HO");
  assert.equal(companyCode("1000", [{ code: "HO", name: "" }]), "1000");
  assert.equal(companyCode("", [{ code: "HO", name: "" }]), "");
  assert.deepEqual(choices(["b", "", "a", "b"], "c"), ["a", "b", "c"]);
});