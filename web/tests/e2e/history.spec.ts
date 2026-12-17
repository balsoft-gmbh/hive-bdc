import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { calls, mock, opened } from "./helpers";

// One history for everything that comes in (design 2026-12-16-one-import-history.md, cases 1, 3, 4, 7 to 11).

const service = {
  name: "Clerk",
  roles: ["Viewer"],
  canRetry: false,
  canChange: false,
  version: "9.9.9",
  mode: "service",
  signIn: "entra",
  user: "clerk",
};
const both = { "GET /me": { ...service, features: { instance: true, invoices: true } } };
const longName = "Weiterberechnung_Dezember_2026_mit_einem_sehr_langen_Dateinamen_der_nicht_in_die_Spalte_passt.xlsx";
const line = {
  id: 1,
  source: "excel",
  subject: "Umlage_November.xlsx",
  profile: "Umlage",
  company: "HO",
  at: "2026-12-16T08:05:00.0000000+00:00",
  by: "anna.berg@contoso.example",
  uploadId: 7,
  created: 8,
  existing: 2,
  errors: 0,
  skipped: 1,
  drafts: 5,
  issued: 3,
  reason: null as unknown,
};
const refused = {
  ...line,
  id: 2,
  subject: longName,
  at: "2026-12-16T09:05:00.0000000+00:00",
  by: "otto@contoso.example",
  uploadId: 0,
  created: null,
  existing: null,
  errors: null,
  skipped: null,
  drafts: null,
  issued: null,
  reason: { code: "importColumns", text: "English text", args: { columns: "Netto1" } },
};
const taken = {
  ...refused,
  id: 3,
  source: "p2plus",
  subject: "M-2026-AR-00042",
  profile: "",
  company: "MB",
  at: "2026-12-15T09:05:00.0000000+00:00",
  reason: null,
};
const before = {
  ...taken,
  id: 4,
  subject: "M-2026-AR-00007",
  at: "2026-12-01T09:05:00.0000000+00:00",
  by: "",
  reason: { code: "importLastSave", text: "x", args: {} },
};
const document = {
  id: 42,
  at: "2026-12-16T09:30:00+01:00",
  documentId: "SI-0042",
  documentNumber: "SI-0042",
  documentType: "SalesInvoice",
  dataAreaId: "MB",
  input: "a.json",
  source: "",
  step: "done",
  state: "ok",
  message: "Delivered.",
};
const inbound = {
  ...document,
  id: 43,
  at: "2026-12-14T09:30:00+01:00",
  documentId: "17",
  documentNumber: "17",
  documentType: "Requisitions",
  source: "DocuWare",
  step: "failed",
  state: "failed",
  message: "The record has no field PROJECT.",
};
const lists = {
  ...both,
  "GET /invoices/imports": { imports: [refused, line, taken, before], more: false },
  "GET /history/documents": { documents: [document, inbound], more: false },
};
const cells = (page: Page, name: RegExp) => page.getByRole("row", { name }).getByRole("cell");
const names = (page: Page) =>
  page.locator("tbody tr").evaluateAll((rows) => rows.map((r) => r.querySelector(".history-document")?.firstElementChild?.textContent));

test.beforeEach(async ({ request }) => {
  await request.post("/__mock/reset");
});

test("Excel, P2Plus and ERP stand in one list by time, each with company, result and user", async ({ page, request }) => {
  await mock(request, lists);
  await page.goto("/history/");
  await opened(page);
  await expect(page.locator("tbody tr")).toHaveCount(6);
  expect(await names(page)).toEqual([longName, "SI-0042", "Umlage_November.xlsx", "M-2026-AR-00042", "17", "M-2026-AR-00007"]);
  const excel = cells(page, /Umlage_November/);
  await expect(excel.nth(0)).toHaveText("16/12/2026 09:05");
  await expect(excel.nth(1)).toHaveText("Excel");
  await expect(excel.nth(3)).toHaveText("HO");
  await expect(excel.nth(4)).toHaveText("DoneNew drafts: 8already there: 2skipped: 1now drafts: 5, issued: 3");
  await expect(excel.nth(5)).toHaveText("anna.berg");
  await expect(excel.nth(5).locator("span")).toHaveAttribute("title", "anna.berg@contoso.example");
  await expect(cells(page, /Weiterberechnung/).nth(4)).toHaveText("FailedThe file has no column Netto1; nothing was imported.");
  await expect(page.getByRole("link", { name: longName })).toHaveCount(0);
  await expect(cells(page, /AR-00042/).nth(4)).toHaveText("DoneSaved in Hive BDC");
  await expect(cells(page, /AR-00007/).nth(4)).toContainText("time and user are those of the last save");
  await expect(cells(page, /AR-00007/).nth(5)).toHaveText("");
  await expect(cells(page, /SI-0042/).nth(1)).toHaveText("ERP");
  await expect(cells(page, /SI-0042/).nth(5)).toHaveText("Service");
  await expect(cells(page, /Requisitions/).nth(1)).toHaveText("DocuWare");
});

test("a line opens the invoices of the file, the P2Plus invoice or the steps of the document", async ({ page, request }) => {
  await mock(request, {
    ...lists,
    "GET /history": {
      events: [
        { id: 41, at: "2026-12-16 09:29:00", documentId: "SI-0042", step: "received", state: "ok", message: "Received a.json." },
        {
          id: 42,
          at: "2026-12-16 09:30:00",
          documentId: "SI-0042",
          documentNumber: "RE-42",
          dataAreaId: "MB",
          step: "done",
          state: "ok",
          message: "Delivered.",
        },
        { id: 40, at: "2026-12-16 09:28:00", documentId: "SI-0042", dataAreaId: "XY", step: "done", state: "ok", message: "Another company." },
      ],
    },
  });
  await page.goto("/history/");
  await expect(page.getByRole("link", { name: "Umlage_November.xlsx" })).toHaveAttribute("href", "/invoices/?upload=7");
  await expect(page.getByRole("link", { name: "M-2026-AR-00042" })).toHaveAttribute("href", "/invoices/p2plus/?no=M-2026-AR-00042");
  await page.getByRole("link", { name: "SI-0042" }).click();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Steps of RE-42");
  await expect(page.locator("tbody tr")).toHaveText([
    /16\/12\/2026 09:30:00.*Done.*Delivered\./,
    /16\/12\/2026 09:29:00.*Received.*Received a\.json\./,
  ]);
  await page.locator(".back-link").click();
  await expect(page).toHaveURL(/\/history\/$/);
  await expect(page.locator("tbody tr")).toHaveCount(6);
});

test("the steps of a document go back to the list with its search", async ({ page, request }) => {
  await mock(request, {
    ...lists,
    "GET /history": { events: [{ id: 42, at: "2026-12-16 09:30:00", documentId: "SI-0042", documentNumber: "RE-42", step: "done", state: "ok", message: "Delivered." }] },
  });
  await page.goto("/history/?search=SI");
  await page.getByRole("link", { name: "SI-0042" }).click();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Steps of RE-42");
  await expect(page.locator(".back-link")).toHaveAttribute("href", "/history/?search=SI");
  await page.locator(".back-link").click();
  await expect(page).toHaveURL(/\/history\/\?search=SI$/);
  await expect(page.getByLabel("Search", { exact: true })).toHaveValue("SI");
});

test("source, company, result and user filter the list, and the address can ask for a filter", async ({ page, request }) => {
  await mock(request, lists);
  await page.goto("/history/?source=excel&company=HO");
  await expect(page.locator("tbody tr")).toHaveCount(2);
  await expect(page.getByRole("button", { name: "Remove filter Source: Excel" })).toBeVisible();
  await page.getByRole("button", { name: "Result column options" }).click();
  await page.getByRole("checkbox", { name: "Failed" }).check();
  await page.getByRole("button", { name: "Apply" }).click();
  expect(await names(page)).toEqual([longName]);
  await page.getByRole("button", { name: "Clear filters" }).click();
  await expect(page.locator("tbody tr")).toHaveCount(6);
  await page.getByRole("button", { name: "User column options" }).click();
  await page.getByRole("textbox", { name: "Filter User" }).fill("anna");
  await page.getByRole("button", { name: "Apply" }).click();
  expect(await names(page)).toEqual(["Umlage_November.xlsx"]);
  await page.goto("/history/?source=excel&company=NONE");
  await expect(page.getByText("No entry fits the filter.")).toBeVisible();
});

test("the search asks both, and says when older entries are left out or nothing was found", async ({ page, request }) => {
  await mock(request, { ...lists, "GET /invoices/imports": { imports: [line], more: true } });
  const asked: string[] = [];
  page.on(
    "request",
    (r) =>
      /\/api\/(invoices\/imports|history\/documents)/.test(r.url()) &&
      asked.push(new URL(r.url()).pathname + "?" + new URL(r.url()).searchParams.get("search")),
  );
  await page.goto("/history/");
  await expect(page.getByText("Only the newest entries are shown; the search finds older ones.")).toBeVisible();
  await mock(request, { "GET /invoices/imports": { imports: [], more: false }, "GET /history/documents": { documents: [], more: false } });
  asked.length = 0;
  await page.getByLabel("Search", { exact: true }).fill("a&b");
  await page.getByLabel("Search", { exact: true }).press("Enter");
  await expect(page.getByText('Nothing found for "a&b".')).toBeVisible();
  expect([...new Set(asked)].sort()).toEqual(["/api/history/documents?a&b", "/api/invoices/imports?a&b"]);
});

test("one half that fails takes away only its own lines; both failing show the errors", async ({ page, request }) => {
  await mock(request, { ...lists, "GET /invoices/imports": { __status: 403, error: "x", code: "licence" } });
  await page.goto("/history/");
  await expect(page.locator("tbody tr")).toHaveCount(2);
  await expect(page.locator(".notice-warn")).toContainText("Excel and P2Plus are missing here: ");
  await mock(request, { ...lists, "GET /history/documents": { __status: 500, error: "internal error" } });
  await page.goto("/history/");
  await expect(page.locator("tbody tr")).toHaveCount(4);
  await expect(page.locator(".notice-warn")).toContainText("The documents of the ERP are missing here: internal error");
  await mock(request, { "GET /invoices/imports": { __status: 500, error: "also" } });
  await page.goto("/history/");
  await expect(page.locator(".notice-error")).toHaveCount(2);
  await expect(page.locator("table")).toHaveCount(0);
});

test("a host without the invoices or without the service asks only what it has", async ({ page, request }) => {
  const asked: string[] = [];
  page.on("request", (r) => asked.push(new URL(r.url()).pathname));
  await mock(request, { ...lists, "GET /me": { ...service, features: { instance: true, invoices: false } } });
  await page.goto("/history/");
  await expect(page.locator("tbody tr")).toHaveCount(2);
  expect(asked).not.toContain("/api/invoices/imports");
  asked.length = 0;
  await mock(request, { "GET /me": { ...service, mode: "editor", features: { instance: false, invoices: true } } });
  await page.goto("/history/");
  await expect(page.locator("tbody tr")).toHaveCount(4);
  expect(asked).not.toContain("/api/history/documents");
  await expect(page.locator(".notice")).toHaveCount(0);
});

test("a long error takes three lines at most and is whole in its tooltip", async ({ page, request }) => {
  const long = "Required field is empty. ".repeat(20).trim();
  await mock(request, { ...lists, "GET /history/documents": { documents: [{ ...inbound, message: long }], more: false } });
  await page.goto("/history/?source=DocuWare");
  const message = page.locator(".history-message");
  await expect(message).toHaveAttribute("title", long);
  expect(await message.evaluate((e) => Math.round(e.clientHeight / Number.parseFloat(getComputedStyle(e).lineHeight)))).toBe(3);
});

test("in German the page, its filters and the reasons are German", async ({ page, request }) => {
  await mock(request, lists);
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  await page.goto("/history/?source=excel");
  await opened(page);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Dokumentverlauf");
  await expect(page.getByRole("columnheader")).toHaveText(["Wann", "Quelle", "Dokument", "Firma", "Ergebnis", "Benutzer"]);
  await expect(page.getByRole("button", { name: "Filter Quelle: Excel entfernen" })).toBeVisible();
  await expect(cells(page, /Umlage_November/).nth(4)).toContainText("Neue Entwürfe: 8");
  await expect(cells(page, /Weiterberechnung/).nth(4)).toContainText("FehlgeschlagenIn der Datei fehlt");
  await page.getByRole("button", { name: "Optionen der Spalte Benutzer" }).click();
  await expect(page.locator(".column-menu")).toContainText("Aufsteigend sortieren");
  expect(await calls(request)).toEqual([]);
});

for (const theme of ["light", "dark"] as const) {
  test(`the history passes the accessibility check in the ${theme} theme and nothing runs over`, async ({ page, request }) => {
    await mock(request, lists);
    await page.addInitScript((value) => localStorage.setItem("hivebdc-theme", value), theme);
    await page.emulateMedia({ colorScheme: theme });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 800 });
      await page.goto("/history/");
      await expect(page.locator("tbody tr")).toHaveCount(6);
      expect(
        await page.evaluate(() => window.document.documentElement.scrollWidth - window.document.documentElement.clientWidth),
      ).toBeLessThanOrEqual(0);
      if (width === 1280) expect(await page.locator(".table-scroll").evaluate((e) => e.scrollWidth - e.clientWidth)).toBeLessThanOrEqual(0);
      const spilled = await page.evaluate(() =>
        [...window.document.querySelectorAll(".data-grid td")].filter((td) => td.scrollWidth > td.clientWidth + 1).map((td) => td.textContent),
      );
      expect(spilled).toEqual([]);
      const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa"]).exclude("[data-tabster-dummy]").analyze();
      const serious = result.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
      expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`)).toEqual([]);
    }
  });
}