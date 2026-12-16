import { expect, test, type Page } from "@playwright/test";
import { mock, opened, watchCsp } from "./helpers";

// One console with the instance pages and the invoices (design 2026-12-06-one-console-with-invoices.md, failure cases
// 3, 4, 8, 9): the menu shows what the host has, Companies and Layout sit under SET UP.

const companies = {
  editable: true,
  problems: [],
  companies: [
    {
      code: "MB",
      name: "Muster Bau GmbH",
      match: ["12C"],
      connectors: ["p2plus"],
      seller: {},
      layout: "",
      numberPattern: "",
      layoutFound: false,
      problems: [],
    },
  ],
};
const invoiceMe = { user: "clerk", signedIn: false, read: true, write: true, issue: true, editIssued: false, manageCompanies: true, p2plus: true };
const service = { name: "Clerk", roles: [], canRetry: false, canChange: false, version: "9.9.9", mode: "service", signIn: "local", user: "clerk" };

async function menu(page: Page) {
  return page
    .getByRole("navigation", { name: /Main navigation|Hauptnavigation/ })
    .getByRole("link")
    .allInnerTexts();
}

const words = (links: string[]) => links.map((l) => l.split("\n")[0].trim());

test.beforeEach(async ({ request }) => {
  await request.post("/__mock/reset");
  await mock(request, {
    "GET /invoices/me": invoiceMe,
    "GET /p2plus/status": { licensed: true, database: "reachable", problem: null },
    "GET /invoices": [],
    "GET /invoices/companies": companies,
  });
});

test("the console of the Windows service has the instance pages and the invoices in one menu", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: true } } });
  const violations = await watchCsp(page);
  await page.goto("/");
  await opened(page);
  expect(words(await menu(page))).toEqual([
    "Overview",
    "Invoices",
    "Document history",
    "Outbound",
    "Inbound",
    "Connections",
    "Companies",
    "Layout",
    "Users and roles",
    "Service",
  ]);
  // One card in the sidebar on every page: the company the user works in.
  await expect(page.getByRole("button", { name: "Company: Muster Bau GmbH" })).toBeVisible();
  await expect(page.locator(".instance-card")).toHaveCount(0);

  await page.getByRole("link", { name: "Invoices", exact: true }).click();
  await expect(page).toHaveURL(/\/invoices\/$/);
  await expect(page.getByRole("button", { name: /^Company:/ })).toBeVisible();
  await expect(page.locator(".instance-card")).toHaveCount(0);
  await expect(page.getByRole("navigation", { name: "Breadcrumb" })).toContainText("Invoices");

  await page.getByRole("link", { name: "Companies", exact: true }).click();
  await expect(page.getByRole("link", { name: "Companies", exact: true })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("navigation", { name: "Breadcrumb" })).toContainText("Companies");
  await page.getByRole("link", { name: "Hive BDC, back to the overview" }).click();
  await expect(page.getByRole("heading", { name: "Needs attention" })).toBeVisible();
  expect(violations).toEqual([]);
});

test("an old P2Plus link opens the invoices in the one menu (case 8)", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: true } } });
  await page.goto("/p2plus/");
  await expect(page).toHaveURL(/\/invoices\//);
  await expect(page.getByRole("link", { name: "Invoices", exact: true })).toHaveAttribute("aria-current", "page");
});

test("without the licence feature p2plus the menu has no invoice pages (case 3)", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: false } } });
  await page.goto("/");
  await opened(page);
  expect(words(await menu(page))).toEqual(["Overview", "Document history", "Outbound", "Inbound", "Connections", "Users and roles", "Service"]);
});

test("the Azure instance, which names no features, keeps its instance menu", async ({ page }) => {
  await page.goto("/");
  await opened(page);
  expect(words(await menu(page))).toEqual(["Overview", "Document history", "Outbound", "Inbound", "Connections", "Users and roles", "Service"]);
});

test("the editor runner shows the invoice pages only and never reads the instance (case 4)", async ({ page, request }) => {
  const asked: string[] = [];
  page.on("request", (r) => asked.push(new URL(r.url()).pathname));
  await mock(request, { "GET /me": { ...service, mode: "editor", features: { instance: false, invoices: true } } });
  await page.goto("/invoices/");
  await opened(page);
  expect(words(await menu(page))).toEqual(["Invoices", "Document history", "Companies", "Layout"]);
  await expect(page.getByRole("link", { name: "Hive BDC, back to the overview" })).toHaveAttribute("href", "/invoices/");
  expect(asked.filter((p) => ["/api/status", "/api/config", "/api/service/updates"].includes(p))).toEqual([]);
  await expect(page.locator(".error-banner")).toHaveCount(0);
});

test("in German the menu, its groups and the breadcrumb are German (case 9)", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: true } } });
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  await page.goto("/invoices/");
  await opened(page);
  expect(words(await menu(page))).toEqual([
    "Übersicht",
    "Rechnungen",
    "Dokumentverlauf",
    "Ausgang",
    "Eingang",
    "Verbindungen",
    "Firmen",
    "Layout",
    "Benutzer und Rollen",
    "Dienst",
  ]);
  await expect(page.locator(".nav-label")).toHaveText(["ARBEIT", "EINRICHTUNG"]);
  await expect(page.getByRole("navigation", { name: "Pfad" })).toContainText("Rechnungen");
});

test("Overview names the chosen company and lists only its documents, with all companies one click away", async ({ page, request }) => {
  await mock(request, {
    "GET /me": { ...service, features: { instance: true, invoices: true } },
    "GET /history/attention": {
      events: [
        {
          id: 2,
          documentId: "d-mb",
          documentNumber: "MB-1",
          documentType: "SalesInvoice",
          dataAreaId: "Muster Bau GmbH",
          step: "export",
          state: "failed",
          message: "broken",
        },
        {
          id: 1,
          documentId: "d-x",
          documentNumber: "X-1",
          documentType: "SalesInvoice",
          dataAreaId: "DEMF",
          step: "export",
          state: "failed",
          message: "broken",
        },
      ],
    },
  });
  await page.goto("/");
  await opened(page);
  await expect(page.getByRole("heading", { level: 1, name: "Overview: Muster Bau GmbH (MB)" })).toBeVisible();
  const grid = page.locator("#attention");
  await expect(grid.getByText("MB-1")).toBeVisible();
  await expect(grid.getByText("X-1")).toHaveCount(0);
  await page.getByRole("button", { name: "Show all companies" }).click();
  await expect(grid.getByText("X-1")).toBeVisible();
});

test("the header names the company on every page and follows a switch at once", async ({ page, request }) => {
  const two = { ...companies, companies: [...companies.companies, { ...companies.companies[0], code: "MH", name: "Muster Holding", match: [] }] };
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: true } }, "GET /invoices/companies": two });
  await page.goto("/");
  await opened(page);
  const pill = page.getByRole("group", { name: "Working in Muster Bau GmbH" });
  await expect(pill).toBeVisible();
  await expect(pill).toContainText("MB");
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await page.getByRole("menuitemradio", { name: "Muster Holding" }).click();
  await expect(page.getByRole("group", { name: "Working in Muster Holding" })).toBeVisible();
  await expect(page.getByRole("status").filter({ hasText: "Now working in Muster Holding." })).toHaveCount(1);
  for (const path of ["/history/", "/connections/", "/invoices/"]) {
    await page.goto(path);
    await opened(page);
    await expect(page.getByRole("group", { name: "Working in Muster Holding" })).toBeVisible();
  }
});

test("a company color set on the Companies page shows in the header for everyone", async ({ page, request }) => {
  const blue = { ...companies, companies: [{ ...companies.companies[0], color: "#0B3D91" }] };
  await mock(request, { "GET /me": { ...service, features: { instance: true, invoices: true } }, "GET /invoices/companies": blue });
  await page.goto("/history/");
  await opened(page);
  const pill = page.getByRole("group", { name: "Working in Muster Bau GmbH" });
  await expect(pill.locator(".company-pill-mark")).toHaveCSS("background-color", "rgb(11, 61, 145)");
  await expect(pill.locator(".company-pill-mark")).toHaveCSS("color", "rgb(255, 255, 255)");
});