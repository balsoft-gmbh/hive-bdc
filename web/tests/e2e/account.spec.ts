import { expect, test } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { calls, mock, opened, watchCsp } from "./helpers";

// My settings (design 2026-12-06-user-settings.md): language, time zone, format, theme and start page per user; on the
// server when signed in, in the browser otherwise (cases 3, 6, 7 and 8).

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
    { code: "HO", name: "Holding GmbH", match: [], connectors: [], seller: {}, layout: "", numberPattern: "", layoutFound: false, problems: [] },
  ],
};
const row = {
  invoiceNo: "X-2026-AR-21001",
  numberPrinted: "12X21001",
  kind: "invoice",
  date: "2026-12-07",
  customer: "Kunde AG",
  projectNo: "",
  gross: 1234.5,
  hasDraft: false,
  company: "MB",
  source: "p2plus",
};
const me = {
  name: "Anna Weber",
  user: "anna@example.test",
  roles: ["Viewer"],
  canRetry: false,
  canChange: false,
  version: "9.9.9",
  mode: "service",
  signIn: "entra",
};
const both = { instance: true, invoices: true };

test.beforeEach(async ({ request }) => {
  await request.post("/__mock/reset");
  await mock(request, {
    "GET /invoices/me": {
      user: "anna",
      signedIn: true,
      read: true,
      write: true,
      issue: true,
      editIssued: false,
      manageCompanies: true,
      p2plus: true,
    },
    "GET /p2plus/status": { licensed: true, database: "reachable", problem: null },
    "GET /invoices": [row],
    "GET /invoices/companies": companies,
    "PUT /me/settings": {},
  });
});

test("a signed-in user's settings come from the server: German, ISO dates, dark (cases 6 and 8)", async ({ page, request }) => {
  await mock(request, {
    "GET /me": {
      ...me,
      features: both,
      settingsStored: true,
      settings: { language: "de", format: "iso", timeZone: "America/New_York", theme: "dark" },
    },
  });
  await page.goto("/invoices/");
  await opened(page);
  const line = page.getByRole("row").filter({ hasText: "X-2026-AR-21001" });
  await expect(line).toContainText("2026-12-07");
  await expect(line).toContainText("1234.50");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await expect(page.locator(".nav-label").first()).toHaveText("ARBEIT");
});

test("My settings saves on the server for a signed-in user, and the list follows at once", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...me, features: both, settingsStored: true, settings: { language: "en" } } });
  const violations = await watchCsp(page);
  await page.goto("/account/");
  await opened(page);
  await expect(page.getByText("Saved for anna@example.test")).toBeVisible();
  await page.getByLabel("Date and number format").selectOption("en");
  await page.getByLabel("Time zone").selectOption("America/New_York");
  await page.getByLabel("Start page").selectOption("/invoices/");
  await page.getByLabel("Company on the invoice pages").selectOption("HO");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Your settings are saved.")).toBeVisible();
  const put = (await calls(request)).filter((c) => c.method === "PUT" && c.path === "/me/settings");
  expect(put.at(-1)?.body).toEqual({ language: "en", format: "en", timeZone: "America/New_York", startPage: "/invoices/", startCompany: "HO" });
  await page.getByRole("link", { name: "Invoices", exact: true }).click();
  await expect(page.getByRole("row").filter({ hasText: "X-2026-AR-21001" })).toContainText("07/12/2026");
  await expect(page.getByRole("row").filter({ hasText: "X-2026-AR-21001" })).toContainText("1,234.50");
  expect(violations).toEqual([]);
});

test("without sign-in the settings stay in this browser and the page says so (case 3)", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...me, signIn: "local", features: both, settingsStored: false, settings: null } });
  await page.goto("/account/");
  await opened(page);
  await expect(page.getByText("You are not signed in with Entra ID")).toBeVisible();
  await page.getByRole("combobox", { name: /^Language/ }).selectOption("de");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Ihre Einstellungen sind gespeichert.")).toBeVisible();
  expect((await calls(request)).filter((c) => c.path === "/me/settings")).toEqual([]);
  await page.reload();
  await expect(page.getByRole("heading", { name: "Meine Einstellungen" })).toBeVisible();
});

test("the start page opens once per tab, and only when the host has it (case 7)", async ({ page, request }) => {
  await mock(request, { "GET /me": { ...me, features: both, settingsStored: true, settings: { startPage: "/invoices/", startCompany: "HO" } } });
  await page.goto("/");
  await expect(page).toHaveURL(/\/invoices\/$/);
  await expect(page.getByRole("button", { name: "Company: Holding GmbH" })).toBeVisible();
  await page.getByRole("link", { name: "Overview", exact: true }).click();
  await expect(page).toHaveURL(/\/$/);
  await expect(page.getByRole("heading", { name: "Needs attention" })).toBeVisible();

  const other = await page.context().newPage();
  await mock(request, {
    "GET /me": { ...me, features: { instance: true, invoices: false }, settingsStored: true, settings: { startPage: "/invoices/" } },
  });
  await other.goto("/");
  await expect(other.getByRole("heading", { name: "Needs attention" })).toBeVisible();
  await expect(other).toHaveURL(/\/$/);
});

for (const theme of ["light", "dark"] as const) {
  test(`My settings passes the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    await mock(request, { "GET /me": { ...me, features: both, settingsStored: true, settings: { theme } } });
    await page.goto("/account/");
    await opened(page);
    await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
    const axe = await new AxeBuilder({ page }).include("main").analyze();
    expect(axe.violations.map((v) => v.id)).toEqual([]);
  });
}

test("a dark system still opens light until the user chooses dark or the system theme", async ({ page, request }) => {
  await page.emulateMedia({ colorScheme: "dark" });
  await mock(request, { "GET /me": { ...me, features: both, settingsStored: true, settings: {} } });
  await page.goto("/account/");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  await expect(page.locator("label.field", { hasText: "Theme" }).locator("select")).toHaveValue("light");
  await mock(request, { "GET /me": { ...me, features: both, settingsStored: true, settings: { theme: "system" } } });
  await page.goto("/account/");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
});