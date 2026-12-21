import { expect, test } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { calls, escapeRegExp, headerNamesItsTerms, mock, watchCsp } from "./helpers";

// Invoices made in Hive BDC next to the P2Plus ones (design 2026-12-06-p2plus-new-invoices.md): the source tag, the
// P2Plus connector per company (C1, C4), the languages (L1, L3) and the roles. Synthetic data only.

const seller = { "BT-27": "Muster Bau GmbH", "BT-35": "Musterweg 1", "BT-38": "12345", "BT-37": "Musterstadt", "BT-40": "DE" };
const companies = {
  editable: true,
  problems: [],
  companies: [
    {
      code: "MB",
      name: "Muster Bau GmbH",
      match: ["12C"],
      connectors: ["p2plus"],
      seller,
      layout: "",
      numberPattern: "",
      layoutFound: false,
      problems: [],
    },
    {
      code: "HO",
      name: "Holding GmbH",
      match: [],
      connectors: [],
      seller: { "BT-27": "Holding GmbH" },
      layout: "",
      numberPattern: "B{yy}{MM}/{nn}",
      layoutFound: false,
      problems: [],
    },
  ],
};
const totals = {
  positionsNet: 100,
  positionsVat: 19,
  deductionsNet: 0,
  deductionsVat: 0,
  deductionsGross: 0,
  remainingNet: 100,
  remainingVat: 19,
  remainingGross: 119,
  bookedGross: 119,
  difference: 0,
  warning: null,
};
const draft = {
  shape: 1,
  invoiceNo: "NEW-1",
  version: 0,
  title: "Rechnung",
  date: "2026-12-06",
  postingDate: null,
  acceptanceDate: null,
  yourOrder: "",
  yourReference: "",
  customerOrderNo: "",
  contractNo: "",
  tenderNo: "",
  periodStart: null,
  periodEnd: null,
  buyerReference: "",
  buyerEInvoiceAddress: "",
  dueDate: null,
  subject: [],
  recipient: ["Kunde AG"],
  initials: "",
  onSite: null,
  contact: null,
  customerContact: null,
  positions: [
    {
      position: 1,
      text: "Beratung",
      quantity: 1,
      unit: "Std",
      unitPrice: 100,
      total: 100,
      vatRate: 19,
      vat: 19,
      articleNo: "",
      description: "",
      source: "manual",
      included: true,
      rule: null,
      edited: true,
    },
  ],
  deductions: [],
  totals,
};
const own = {
  shape: 1,
  id: "NEW-1",
  company: "HO",
  kind: "invoice",
  number: "",
  status: "draft",
  customerNo: "",
  projectNo: "",
  buyer: { name: "Kunde AG", street: "", postcode: "", city: "", country: "DE", nameLines: 1 },
  correctedNumber: "",
  correctedDate: null,
  draft,
  version: 1,
  issue: 0,
  createdBy: "clerk",
  createdAt: "2026-12-06T15:00:00Z",
  issuedBy: "",
  issuedAt: "",
  changes: [],
};
const answer = {
  invoice: own,
  company: { code: "HO", name: "Holding GmbH", numberPattern: "B{yy}{MM}/{nn}" },
  companyProblems: [],
  versions: [],
  may: { write: true, issue: true, editIssued: false },
  p2plus: false,
};
const me = { user: "clerk", signedIn: false, read: true, write: true, issue: true, editIssued: false, manageCompanies: true, p2plus: true };
const rows = [
  {
    invoiceNo: "X-2026-AR-21001",
    numberPrinted: "12C21001",
    kind: "invoice",
    date: "2026-03-10",
    customer: "Example GmbH",
    projectNo: "P-1",
    gross: 714,
    hasDraft: false,
    company: "MB",
    source: "p2plus",
    id: "",
    status: "",
  },
  {
    invoiceNo: "",
    numberPrinted: "",
    kind: "invoice",
    date: "2026-12-06",
    customer: "Kunde AG",
    projectNo: "",
    gross: 119,
    hasDraft: false,
    company: "MB",
    source: "hive",
    id: "NEW-9",
    status: "draft",
  },
  {
    invoiceNo: "H-2026-0001",
    numberPrinted: "H-2026-0001",
    kind: "prepayment",
    date: "2026-12-01",
    customer: "Kunde AG",
    projectNo: "",
    gross: 238,
    hasDraft: false,
    company: "MB",
    source: "hive",
    id: "NEW-8",
    status: "issued",
  },
];

test.beforeEach(async ({ request, page }) => {
  // These tests read amounts and dates as the invoice prints them: the German format, whatever the language.
  await page.addInitScript(() => localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de" })));
  await request.post("/__mock/reset");
  await mock(request, {
    "GET /me": { name: "Clerk", roles: [], canRetry: false, canChange: false, version: "9.9.9", mode: "editor", signIn: "local", user: "clerk" },
    "GET /invoices/me": me,
    "GET /p2plus/status": { licensed: true, database: "reachable", problem: null },
    "GET /invoices": rows,
    "GET /invoices/companies": companies,
    "GET /invoices/own": answer,
  });
});

test("every invoice shows its source: P2Plus or Invoice, and a Hive BDC draft its state", async ({ page }) => {
  const violations = await watchCsp(page);
  await page.goto("/invoices/");
  const p2plus = page.getByRole("row").filter({ hasText: "X-2026-AR-21001" });
  await expect(p2plus.locator(".source-tag")).toHaveText("P2Plus");
  const draftRow = page.getByRole("row").filter({ hasText: "Kunde AG" }).filter({ hasText: "119,00" });
  await expect(draftRow.locator(".source-tag")).toHaveText("Invoice");
  await expect(draftRow.getByRole("link", { name: "Draft" })).toHaveAttribute("href", "/invoices/own/?id=NEW-9");
  await expect(page.getByRole("row").filter({ hasText: "H-2026-0001" }).getByText("Issued")).toBeVisible();
  await expect(p2plus.getByRole("link", { name: "X-2026-AR-21001" })).toHaveAttribute("href", "/invoices/p2plus/?no=X-2026-AR-21001");
  expect(violations).toEqual([]);
  const axe = await new AxeBuilder({ page }).include("main").analyze();
  expect(axe.violations.map((v) => v.id)).toEqual([]);
});

test("All invoices and a deleted draft go back to the list with its search; an emptied box shows all invoices", async ({ page, request }) => {
  await mock(request, { "DELETE /invoices/own": {} });
  await page.goto("/invoices/");
  const box = page.getByLabel("Search invoices");
  await box.fill("Kunde");
  await box.press("Enter");
  await expect(page).toHaveURL(/\/invoices\/\?q=Kunde$/);
  await page.getByRole("row").filter({ hasText: "119,00" }).getByRole("link", { name: "Draft" }).click();
  await expect(page).toHaveURL(/\/invoices\/own\/\?id=NEW-9$/);
  await expect(page.getByRole("link", { name: "All invoices" })).toHaveAttribute("href", "/invoices/?q=Kunde");
  await page.getByRole("link", { name: "All invoices" }).click();
  await expect(page).toHaveURL(/\/invoices\/\?q=Kunde$/);
  await expect(box).toHaveValue("Kunde");
  await page.getByRole("row").filter({ hasText: "119,00" }).getByRole("link", { name: "Draft" }).click();
  page.once("dialog", (d) => d.accept());
  await page.getByRole("button", { name: "Delete draft" }).click();
  await expect(page).toHaveURL(/\/invoices\/\?q=Kunde$/);
  await box.fill("");
  await expect(page).toHaveURL(/\/invoices\/$/);
  await expect(page.getByRole("row").filter({ hasText: "X-2026-AR-21001" })).toBeVisible();
});

test("text typed before the companies are loaded stays in the search box", async ({ page }) => {
  let answer = () => {};
  const typed = new Promise<void>((resolve) => (answer = resolve));
  await page.route("**/invoices/companies", async (route) => {
    await typed;
    await route.continue();
  });
  const asked = page.waitForRequest("**/invoices/companies");
  await page.goto("/invoices/");
  await asked;
  const box = page.getByLabel("Search invoices");
  await box.fill("Kunde");
  answer();
  await expect(page.getByRole("row").filter({ hasText: "X-2026-AR-21001" })).toBeVisible();
  await expect(box).toHaveValue("Kunde");
  await box.press("Enter");
  await expect(page).toHaveURL(/\/invoices\/\?q=Kunde$/);
});

test("a link straight to an invoice goes back to the plain list", async ({ page }) => {
  await page.goto("/invoices/own/?id=NEW-1");
  await expect(page.getByRole("link", { name: "All invoices" }).first()).toHaveAttribute("href", "/invoices/");
});

test("someone with assigned companies gets no Unassigned, also not from an earlier choice", async ({ page, request }) => {
  await page.addInitScript(() => localStorage.setItem("hivebdc-p2plus-company", ""));
  await mock(request, { "GET /invoices/companies": { ...companies, restricted: true, companies: [companies.companies[0]] } });
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Invoices of Muster Bau GmbH" })).toBeVisible();
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await expect(page.getByRole("menuitemradio")).toHaveCount(1);
  await expect(page.getByRole("menuitemradio", { name: "Unassigned" })).toHaveCount(0);
  await page.goto("/invoices/companies/");
  await expect(page.getByText("You see the companies assigned to you.", { exact: false })).toBeVisible();
  await expect(page.getByRole("button", { name: /New company/ })).toHaveCount(0);
});

test("someone without any company is told so and P2Plus is not asked", async ({ page, request }) => {
  const asked: string[] = [];
  page.on("request", (r) => asked.push(new URL(r.url()).pathname));
  await mock(request, {
    "GET /invoices/companies": { ...companies, restricted: true, companies: [] },
    "GET /invoices": [],
    "GET /invoices/me": { ...me, p2plus: false },
  });
  await page.goto("/invoices/");
  await expect(page.getByText("No company is assigned to you", { exact: false })).toBeVisible();
  await expect(page.getByRole("button", { name: "Company: No company" })).toBeVisible();
  await expect(page.getByText("Unassigned")).toHaveCount(0);
  expect(asked).not.toContain("/api/p2plus/status");
  await page.goto("/invoices/layout/");
  await expect(page.getByText("No company is assigned to you", { exact: false })).toBeVisible();
});

test("a company without the P2Plus connector never asks P2Plus and has no Unassigned (C1)", async ({ page, request }) => {
  const asked: string[] = [];
  page.on("request", (r) => asked.push(new URL(r.url()).pathname));
  await mock(request, {
    "GET /invoices/companies": { ...companies, companies: [companies.companies[1]] },
    "GET /invoices": [rows[2]],
    "GET /invoices/me": { ...me, p2plus: false },
  });
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Invoices of Holding GmbH" })).toBeVisible();
  await expect(page.getByText("Make, issue and keep the company's invoices.")).toBeVisible();
  await expect(page.getByLabel("Search invoices")).toHaveAttribute("placeholder", "Number, customer, project, date, amount, Draft or Attachment");
  expect(asked).not.toContain("/api/p2plus/status");
  await page.getByRole("button", { name: "Company: Holding GmbH" }).click();
  await expect(page.getByRole("menuitemradio", { name: "Unassigned" })).toHaveCount(0);
  await expect(page.getByRole("navigation", { name: "Main navigation" }).getByText("P2PLUS")).toHaveCount(0);
});

test("a new invoice is made for the chosen company and opens as a draft", async ({ page, request }) => {
  await mock(request, { "POST /invoices/own": answer });
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await page.getByRole("menuitemradio", { name: "Holding GmbH" }).click();
  await page.getByRole("button", { name: "New invoice" }).click();
  await page.getByLabel("Kind").selectOption("prepayment");
  await page.getByRole("button", { name: "Create" }).click();
  await expect(page).toHaveURL(/\/invoices\/own\/\?id=NEW-1$/);
  const sent = (await calls(request)).find((c) => c.method === "POST" && c.path === "/invoices/own");
  expect(sent?.body).toEqual({ company: "HO", kind: "prepayment" });
  await expect(page.getByRole("heading", { name: /Rechnung \(draft\)/ })).toBeVisible();
  await expect(page.getByRole("heading").getByText("Invoice", { exact: true })).toBeVisible();
  // Holding has no P2Plus connector: the buyer is typed, not searched in P2Plus.
  await expect(page.getByLabel("Search P2Plus customers")).toHaveCount(0);
});

test("a refused issue lists its problems in the chosen language (L3)", async ({ page, request }) => {
  await mock(request, {
    "POST /invoices/own/issue": {
      __status: 400,
      error: "The buyer's name is missing. Odd new problem.",
      messages: [
        { code: "buyerName", text: "The buyer's name is missing.", args: {} },
        { code: "print", text: "Odd new problem.", args: {} },
      ],
    },
  });
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  page.on("dialog", (d) => void d.accept());
  await page.goto("/invoices/own/?id=NEW-1");
  await page.getByRole("button", { name: "Ausstellen" }).click();
  await expect(page.getByText("Der Name des Käufers fehlt.")).toBeVisible();
  await expect(page.getByText("Odd new problem.")).toBeVisible();
  // One line per problem, not one column.
  const [first, second] = await Promise.all(
    ["Der Name des Käufers fehlt.", "Odd new problem."].map((text) => page.getByText(text).boundingBox()),
  );
  expect(second!.x).toBe(first!.x);
  expect(second!.y).toBeGreaterThan(first!.y);
});

test("the language switches in My settings and stays; the account menu has no language list (L2)", async ({ page }) => {
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Invoices of Muster Bau GmbH" })).toBeVisible();
  await page.getByRole("button", { name: "Account menu" }).first().click();
  await expect(page.getByRole("menuitemradio")).toHaveCount(0);
  await page.getByRole("menuitem", { name: "My settings" }).click();
  await page.getByRole("combobox", { name: "Language" }).selectOption("de");
  await page.getByRole("button", { name: "Save" }).click();
  await page.getByRole("link", { name: "Rechnungen" }).click();
  await expect(page.getByRole("heading", { name: "Rechnungen von Muster Bau GmbH" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Firmen" })).toBeVisible();
  await expect(page.locator("html")).toHaveAttribute("lang", "de");
  await page.reload();
  await expect(page.getByRole("heading", { name: "Rechnungen von Muster Bau GmbH" })).toBeVisible();
  const axe = await new AxeBuilder({ page }).include("main").analyze();
  expect(axe.violations.map((v) => v.id)).toEqual([]);
});

test("a German browser starts in German, and a language that no longer exists falls back (L2)", async ({ browser }) => {
  const context = await browser.newContext({ locale: "de-DE" });
  const page = await context.newPage();
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Rechnungen von Muster Bau GmbH" })).toBeVisible();
  await page.evaluate(() => localStorage.setItem("hivebdc.language", "xx"));
  await page.reload();
  await expect(page.getByRole("heading", { name: "Rechnungen von Muster Bau GmbH" })).toBeVisible();
  await context.close();
});

test("a user without write sees no New invoice, and one without companies no Save (roles)", async ({ page, request }) => {
  await mock(request, { "GET /invoices/me": { ...me, write: false, issue: false, manageCompanies: false } });
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Invoices of Muster Bau GmbH" })).toBeVisible();
  await expect(page.getByRole("button", { name: "New invoice" })).toHaveCount(0);
  await page.goto("/invoices/companies/");
  await expect(page.getByText("Your account may not change companies")).toBeVisible();
  await expect(page.getByRole("button", { name: "New company" })).toHaveCount(0);
});

test("Companies is a list: one row per company with its range, letterhead and state; search narrows it", async ({ page }) => {
  await page.goto("/invoices/companies/");
  const grid = page.getByRole("region", { name: "Companies" });
  await expect(grid.getByRole("link", { name: "Muster Bau GmbH" })).toHaveAttribute("href", "/invoices/companies/edit/?code=MB");
  await expect(grid.getByRole("link", { name: "Holding GmbH" })).toBeVisible();
  await expect(grid.getByText(/B\{yy\}\{MM\}\/\{nn\}\s+\(B\d{4}\/01\)/)).toBeVisible();
  await expect(page.getByText("2 companies")).toBeVisible();
  await expect(page.getByRole("region", { name: "Holding GmbH" })).toHaveCount(0);
  await page.getByLabel("Search").fill("hold");
  await expect(grid.getByRole("link", { name: "Muster Bau GmbH" })).toHaveCount(0);
  await expect(page.getByText("1 company")).toBeVisible();
  await page.getByLabel("Search").fill("nobody");
  await expect(page.getByText("No company matches.")).toBeVisible();
});

test("the company list keeps its search when an opened company goes back to it", async ({ page }) => {
  await page.goto("/invoices/companies/");
  await page.getByLabel("Search").fill("hold");
  await expect(page.getByText("1 company")).toBeVisible();
  await page.getByRole("link", { name: "Holding GmbH" }).click();
  await expect(page).toHaveURL(/\/invoices\/companies\/edit\/\?code=HO$/);
  await page.goBack();
  await expect(page.getByLabel("Search")).toHaveValue("hold");
  await expect(page.getByText("1 company")).toBeVisible();
});

test("a click on a company opens its edit page; Save sends the whole list with only that company changed", async ({ page, request }) => {
  await mock(request, { "PUT /invoices/companies": companies });
  await page.goto("/invoices/companies/");
  await page.getByRole("link", { name: "Holding GmbH" }).click();
  await expect(page).toHaveURL(/\/invoices\/companies\/edit\/\?code=HO$/);
  await expect(page.getByRole("heading", { name: "Holding GmbH" })).toBeVisible();
  await expect(page.getByRole("navigation", { name: /breadcrumb/i }).getByText("Holding GmbH")).toBeVisible();
  await expect(page.getByRole("button", { name: "Saved" })).toBeDisabled();
  await expect(page.getByLabel(/P2Plus invoices \(number prefix/)).toHaveCount(0);
  await expect(page.getByText(/^Next number: B\d{4}\/01$/)).toBeVisible();
  await page.getByLabel("Number range (Hive BDC invoices)").fill("B{yy}{MM}/{nn");
  await expect(page.getByText("Use {yyyy}, {yy}, {MM} and one counter such as {nnnn}.")).toBeVisible();
  await page.getByLabel("Number range (Hive BDC invoices)").fill("HB{yyyy}-{nnn}");
  await page.getByRole("checkbox", { name: /P2Plus connector/ }).check();
  await page.getByLabel(/P2Plus invoices \(number prefix/).fill("17C");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Saved. The invoice list and the print follow the new list.")).toBeVisible();
  const put = (await calls(request)).find((c) => c.method === "PUT" && c.path === "/invoices/companies");
  expect(put!.body.map((c: { code: string }) => c.code)).toEqual(["MB", "HO"]);
  const sentHolding = put!.body.find((c: { code: string }) => c.code === "HO");
  expect(sentHolding.numberPattern).toBe("HB{yyyy}-{nnn}");
  expect(sentHolding.connectors).toEqual(["p2plus"]);
  expect(sentHolding.match).toEqual(["17C"]);
  expect(sentHolding).not.toHaveProperty("matchText");
  expect(sentHolding).not.toHaveProperty("problems");
  expect(put!.body.find((c: { code: string }) => c.code === "MB")).toEqual(
    expect.objectContaining({ connectors: ["p2plus"], match: companies.companies[0].match }),
  );
  await page.getByRole("link", { name: "Cancel" }).click();
  await expect(page).toHaveURL(/\/invoices\/companies\/$/);
});

test("New company opens an empty edit page and adds the company to the list", async ({ page, request }) => {
  await mock(request, { "PUT /invoices/companies": companies });
  await page.goto("/invoices/companies/");
  await page.getByRole("button", { name: "New company" }).click();
  await expect(page).toHaveURL(/\/invoices\/companies\/edit\/\?new=1$/);
  await expect(page.getByRole("heading", { name: "New company" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Delete company" })).toHaveCount(0);
  await page.getByLabel("Code", { exact: true }).fill("NB");
  await page.getByLabel("Name", { exact: true }).fill("Neubau GmbH");
  await page.getByRole("button", { name: "Save" }).click();
  const put = (await calls(request)).find((c) => c.method === "PUT" && c.path === "/invoices/companies");
  expect(put!.body.map((c: { code: string }) => c.code)).toEqual(["MB", "HO", "NB"]);
});

test("Delete asks first, sends the list without the company and goes back to the list (case 5)", async ({ page, request }) => {
  await mock(request, { "PUT /invoices/companies": { ...companies, companies: [] } });
  await page.goto("/invoices/companies/edit/?code=HO");
  await page.getByRole("button", { name: "Delete company" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByText("Delete the company Holding GmbH?", { exact: false })).toBeVisible();
  await dialog.getByRole("button", { name: /Cancel/ }).click();
  expect((await calls(request)).some((c) => c.method === "PUT")).toBe(false);
  await page.getByRole("button", { name: "Delete company" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Continue" }).click();
  await expect(page).toHaveURL(/\/invoices\/companies\/$/);
  const put = (await calls(request)).find((c) => c.method === "PUT" && c.path === "/invoices/companies");
  expect(put!.body.map((c: { code: string }) => c.code)).toEqual(["MB"]);
});

test("an edit page of a company that is gone says so and links back (case 2)", async ({ page }) => {
  await page.goto("/invoices/companies/edit/?code=GONE");
  await expect(page.getByText("There is no company GONE (any more).")).toBeVisible();
  await page.getByRole("link", { name: "All companies" }).click();
  await expect(page.getByRole("heading", { name: "Companies", exact: true })).toBeVisible();
});

test("a read-only user sees the list and the values, without New, Save or Delete (case 4)", async ({ page, request }) => {
  await mock(request, { "GET /invoices/me": { ...me, manageCompanies: false } });
  await page.goto("/invoices/companies/");
  await expect(page.getByRole("link", { name: "Holding GmbH" })).toBeVisible();
  await expect(page.getByRole("button", { name: "New company" })).toHaveCount(0);
  await page.getByRole("link", { name: "Holding GmbH" }).click();
  await expect(page.getByLabel("Code", { exact: true })).toBeDisabled();
  await expect(page.getByRole("button", { name: /Save/ })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Delete company" })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "All companies" })).toBeVisible();
});

for (const theme of ["light", "dark"] as const) {
  test(`the Companies list and edit page pass the accessibility check in the ${theme} theme`, async ({ page }) => {
    await page.addInitScript((t) => localStorage.setItem("hivebdc-theme", t), theme);
    for (const path of ["/invoices/companies/", "/invoices/companies/edit/?code=MB"]) {
      await page.goto(path);
      await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
      const axe = await new AxeBuilder({ page }).include("main").analyze();
      expect(axe.violations.map((v) => v.id)).toEqual([]);
    }
  });
}

for (const [from, to] of [
  ["/p2plus/", "/invoices/"],
  ["/p2plus/invoice/?no=X-2026-AR-21001", "/invoices/p2plus/?no=X-2026-AR-21001"],
  ["/p2plus/companies/", "/invoices/companies/"],
] as const) {
  test(`an old bookmark ${from} opens ${to} (C4)`, async ({ page }) => {
    await page.goto(from);
    await expect(page).toHaveURL(new RegExp(escapeRegExp(to) + "$"));
  });
}

test("a finance user saves a draft but has no Issue button", async ({ page, request }) => {
  await mock(request, { "GET /invoices/own": { ...answer, may: { write: true, issue: false, editIssued: false } } });
  await page.goto("/invoices/own/?id=NEW-1");
  await expect(page.getByRole("button", { name: "Delete draft" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Issue" })).toHaveCount(0);
});

test("an issued invoice is read only and offers its kept files; a missing XRechnung is a button, not a download", async ({ page, request }) => {
  const issued = { ...own, number: "B2612/01", status: "issued", issue: 1, issuedBy: "clerk", issuedAt: "2026-12-06T15:00:00Z" };
  const version = { issue: 1, at: "2026-12-06T15:00:00Z", by: "clerk", reason: "", number: "B2612/01", zugferd: true, xrechnung: true, notes: "" };
  await mock(request, { "GET /invoices/own": { ...answer, invoice: issued, versions: [version] } });
  await page.goto("/invoices/own/?id=NEW-1");
  await expect(page.getByRole("heading", { name: /Rechnung B2612\/01/ })).toBeVisible();
  await expect(page.getByText("This invoice is issued and read only.", { exact: false })).toBeVisible();
  await expect(page.getByRole("link", { name: "XRechnung" }).first()).toHaveAttribute("href", "/api/invoices/own/file?id=NEW-1&v=1&format=xrechnung");
  await expect(page.getByRole("region", { name: "Issued versions" }).getByRole("link", { name: "ZUGFeRD" })).toBeVisible();
  await expect(page.getByLabel("Text of position 1", { exact: true })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Issue" })).toHaveCount(0);
  const remark = page.getByRole("region", { name: "Remark" });
  await expect(remark.getByRole("textbox")).toBeDisabled();
  await expect(remark.getByRole("button", { name: "Bold" })).toBeDisabled();

  await mock(request, {
    "GET /invoices/own": {
      ...answer,
      invoice: issued,
      versions: [{ ...version, xrechnung: false, notes: "XRechnung was not made: BT-10 is empty." }],
    },
  });
  await page.reload();
  await expect(page.getByText("XRechnung was not made: BT-10 is empty.")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "XRechnung", exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "XRechnung" })).toHaveCount(0);
});

test("an issued invoice offers its attachments without a drop area; a draft takes new ones", async ({ page, request }) => {
  const attachments = [{ id: "f1", name: "Plan.pdf", type: "application/pdf", size: 2048, description: "Hall 1" }];
  const issued = {
    ...own,
    number: "B2612/01",
    status: "issued",
    issue: 1,
    issuedBy: "clerk",
    issuedAt: "2026-12-06T15:00:00Z",
    draft: { ...own.draft, attachments },
  };
  await mock(request, { "GET /invoices/own": { ...answer, invoice: issued } });
  await page.goto("/invoices/own/?id=NEW-1");
  const area = page.getByRole("region", { name: "Attachments" });
  await expect(area.getByRole("link", { name: "Download Plan.pdf" })).toHaveAttribute("href", "/api/invoices/attachments?id=NEW-1&file=f1");
  await expect(area.locator(".drop-zone")).toHaveCount(0);

  const added = { id: "f2", name: "Neu.pdf", type: "application/pdf", size: 4096, description: "" };
  await mock(request, { "GET /invoices/own": answer, "POST /invoices/attachments": added, "PUT /invoices/own": answer });
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  await page.reload();
  const anlagen = page.getByRole("region", { name: "Anlagen" });
  await anlagen
    .getByLabel("Dateien für die Anlagen")
    .setInputFiles({ name: "Neu.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.7") });
  await expect(anlagen.getByRole("link", { name: "Neu.pdf", exact: true })).toBeVisible();
  await page.getByLabel("E-Rechnung als").selectOption("zugferd");
  await page.getByRole("button", { name: "Entwurf speichern", exact: true }).click();
  await expect.poll(async () => (await calls(request)).filter((c) => c.method === "PUT").length).toBe(1);
  expect((await calls(request)).find((c) => c.method === "PUT")!.body.draft).toMatchObject({ eInvoiceFormat: "zugferd", attachments: [added] });
});

test("problems from the service read in German: a refused save and a company's setup (L3)", async ({ page, request }) => {
  const problem = {
    code: "companiesClaimSame",
    text: "Muster Bau GmbH (17C) and Holding GmbH (17) claim the same invoices.",
    args: { a: "Muster Bau GmbH", ruleA: "17C", b: "Holding GmbH", ruleB: "17" },
  };
  const noLayout = { code: "companyNoLayout", text: "Company HO has no layout; set its letterhead on the Companies page.", args: { company: "HO" } };
  await mock(request, {
    "GET /invoices/companies": {
      ...companies,
      companies: companies.companies.map((c) => (c.code === "HO" ? { ...c, problems: [noLayout.text], messages: [noLayout] } : c)),
    },
    "PUT /invoices/companies": { __status: 400, error: problem.text, problems: [problem.text], messages: [problem] },
  });
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  await page.goto("/invoices/companies/");
  await expect(page.getByRole("row", { name: /Holding GmbH/ }).getByText("Bitte prüfen")).toBeVisible();
  await page.getByRole("link", { name: "Holding GmbH" }).click();
  await expect(page.getByText("Firma HO hat kein Layout; hinterlegen Sie den Briefbogen auf der Seite Firmen.")).toBeVisible();
  await page.getByLabel("Nummernkreis (Hive-BDC-Rechnungen)").fill("R{yyyy}-{nnnn}");
  await page.getByRole("button", { name: "Speichern" }).click();
  await expect(page.getByText("Muster Bau GmbH (17C) und Holding GmbH (17) beanspruchen dieselben Rechnungen.")).toBeVisible();
  await expect(page.getByText("claim the same invoices")).toHaveCount(0);
  await expect(page.getByLabel("Nummernkreis (Hive-BDC-Rechnungen)")).toHaveValue("R{yyyy}-{nnnn}");
});

test("an administrator picks a company color, sees a sample and saves it for everyone", async ({ page, request }) => {
  await mock(request, { "PUT /invoices/companies": companies });
  await page.goto("/invoices/companies/edit/?code=HO");
  await expect(page.getByText("Standard color.", { exact: false })).toBeVisible();
  await page.getByLabel("Color").fill("#0b3d91");
  await expect(page.locator(".company-color-sample")).toHaveCSS("background-color", "rgb(11, 61, 145)");
  await page.getByRole("button", { name: "Save" }).click();
  const put = (await calls(request)).find((c) => c.method === "PUT" && c.path === "/invoices/companies");
  expect(put!.body.find((c: { code: string }) => c.code === "HO").color).toBe("#0B3D91");
  expect(put!.body.find((c: { code: string }) => c.code === "MB").color).toBe("");
});

const importing = { ...companies, companies: companies.companies.map((c) => (c.code === "HO" ? { ...c, importNames: ["Umlage", "Zinsen"] } : c)) };
const imported = (id: string, number: string, extra = {}) => ({
  id,
  number,
  buyer: `Kunde ${number}`,
  net: 1365,
  gross: 1624.35,
  status: "draft",
  version: 1,
  different: false,
  warnings: [],
  ...extra,
});
const noVatId = { code: "buyerVatIdMissing", text: "Reverse charge needs the buyer's VAT ID; enter it before issuing.", args: {} };
const importAnswer = {
  profile: "Umlage",
  created: [imported("NEW-1", "B2611/03"), imported("NEW-2", "B2611/04", { warnings: [noVatId] })],
  existing: [imported("NEW-3", "B2611/05", { different: true }), imported("NEW-4", "B2611/06", { status: "issued" })],
  skipped: [{ row: 9, number: "", buyer: "Kunde Null", reason: { code: "importNoAmount", text: "No amount.", args: {} } }],
  errors: [
    { row: 10, number: "B2611/08", buyer: "Kunde X", reason: { code: "importCellError", text: "x", args: { column: "Netto", value: "#REF!" } } },
  ],
};
const excel = { name: "Umlage November.xlsx", mimeType: "application/octet-stream", buffer: Buffer.from("PK excel") };

test("a dropped Excel file becomes drafts, and Issue all goes on after a refusal (X13)", async ({ page, request }) => {
  await mock(request, {
    "GET /invoices/companies": importing,
    "POST /invoices/import": importAnswer,
    "POST /invoices/own/issue?id=NEW-1": answer,
    "POST /invoices/own/issue?id=NEW-2": { __status: 400, error: noVatId.text, messages: [noVatId] },
    "POST /invoices/own/issue?id=NEW-3": answer,
  });
  const violations = await watchCsp(page);
  await page.addInitScript(() => localStorage.setItem("hivebdc-p2plus-company", "HO"));
  await page.goto("/invoices/");
  const zone = page.getByRole("region", { name: "Invoices from Excel" });
  await expect(page.getByRole("button", { name: "New invoice" })).toBeVisible();
  await expect(zone).toHaveCount(0); // the list itself has no upload
  await page.getByRole("button", { name: "New invoice" }).click();
  const data = await page.evaluateHandle(() => {
    const transfer = new DataTransfer();
    transfer.items.add(new File(["PK excel"], "Umlage November.xlsx"));
    return transfer;
  });
  await zone.locator(".drop-zone").dispatchEvent("drop", { dataTransfer: data });
  await expect(zone.getByText("New drafts: 2, already there: 2, errors: 1, skipped: 1")).toBeVisible();
  await expect(zone.getByText("Row 10 B2611/08 · Kunde X: The cell Netto holds an Excel error (#REF!).")).toBeVisible();
  await expect(zone.getByRole("row", { name: /B2611\/05/ }).getByText("the Excel file has other values", { exact: false })).toBeVisible();
  expect((await calls(request)).filter((c) => c.path === "/invoices/import")).toEqual([
    { method: "POST", path: "/invoices/import", body: "PK excel" },
  ]);

  page.on("dialog", (d) => void d.accept());
  await zone.getByRole("button", { name: "Issue all (3)" }).click();
  await expect(zone.getByRole("row", { name: /B2611\/03/ }).getByText("Issued", { exact: true })).toBeVisible();
  await expect(zone.getByRole("row", { name: /B2611\/04/ }).getByText("Not issued: Reverse charge needs", { exact: false })).toBeVisible();
  await expect(zone.getByRole("row", { name: /B2611\/05/ }).getByText("Issued", { exact: true })).toBeVisible();
  await expect(zone.getByRole("button", { name: "Issue all (1)" })).toBeVisible();
  // Another kind takes the drop away, not the result.
  await page.getByLabel("Kind").selectOption("correction");
  await expect(zone.locator(".drop-zone")).toHaveCount(0);
  await expect(zone.getByRole("row", { name: /B2611\/03/ })).toBeVisible();
  expect((await calls(request)).filter((c) => c.method === "POST" && c.path === "/invoices/own")).toEqual([]);
  expect(violations).toEqual([]);
});

test("a file that fits several imports asks which one, in German (X2)", async ({ page, request }) => {
  await mock(request, {
    "GET /invoices/companies": importing,
    "POST /invoices/import": { choose: ["Umlage", "Zinsen"] },
    "POST /invoices/import?company=HO&name=Umlage+November.xlsx&profile=Zinsen": importAnswer,
  });
  await page.addInitScript(() => {
    localStorage.setItem("hivebdc-p2plus-company", "HO");
    localStorage.setItem("hivebdc.language", "de");
  });
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "Neue Rechnung" }).click();
  await page.getByLabel("Excel-Datei", { exact: true }).setInputFiles(excel);
  await expect(page.getByText("Welche Rechnungen enthält Umlage November.xlsx?")).toBeVisible();
  const [zone, question] = [await page.locator(".drop-zone").boundingBox(), await page.locator(".invoice-import .notice").boundingBox()];
  expect(question!.y - zone!.y - zone!.height).toBeGreaterThanOrEqual(12);
  await page.getByRole("button", { name: "Zinsen" }).click();
  await expect(page.getByText("Neue Entwürfe: 2, schon vorhanden: 2, Fehler: 1, übersprungen: 1")).toBeVisible();
  // The long German note wraps inside the table instead of being cut off.
  const cut = await page.locator(".import-result .table-scroll").evaluate((n) => n.scrollWidth - n.clientWidth);
  expect(cut).toBeLessThanOrEqual(1);
});

test("a refused file shows its reason; no import area without an import or the write role", async ({ page, request }) => {
  await mock(request, {
    "GET /invoices/companies": importing,
    "POST /invoices/import": { __status: 422, code: "importColumns", error: "x", args: { columns: "Netto1" } },
  });
  await page.addInitScript(() => localStorage.setItem("hivebdc-p2plus-company", "HO"));
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "New invoice" }).click();
  await page.getByLabel("Excel file", { exact: true }).setInputFiles(excel);
  await expect(page.getByText("The file has no column Netto1; nothing was imported.")).toBeVisible();
  await mock(request, { "GET /invoices/me": { ...me, write: false } });
  await page.reload();
  await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  await expect(page.getByRole("region", { name: "Invoices from Excel" })).toHaveCount(0);
  await mock(request, { "GET /invoices/me": me, "GET /invoices/companies": companies });
  await page.reload();
  await page.getByRole("button", { name: "New invoice" }).click();
  await expect(page.getByRole("button", { name: "Create" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Invoices from Excel" })).toHaveCount(0);
});

test("only the kind Invoice takes an Excel file; Cancel closes the form", async ({ page, request }) => {
  await mock(request, { "GET /invoices/companies": importing });
  await page.addInitScript(() => localStorage.setItem("hivebdc-p2plus-company", "HO"));
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "New invoice" }).click();
  const drop = page.locator(".drop-zone");
  await expect(drop).toBeVisible();
  for (const kind of ["prepayment", "correction"]) {
    await page.getByLabel("Kind").selectOption(kind);
    await expect(drop).toHaveCount(0);
  }
  await page.getByLabel("Kind").selectOption("invoice");
  await expect(drop).toBeVisible();
  await page.getByRole("button", { name: "Cancel" }).click();
  await expect(drop).toHaveCount(0);
});

test("an imported draft shows its number, and the VAT ID settles its warning", async ({ page, request }) => {
  const draftAtZero = { ...draft, vatCategory: "AE", buyerVatId: "", positions: draft.positions.map((p) => ({ ...p, vatRate: 0, vat: 0 })) };
  const invoice = {
    ...own,
    assignedNumber: "B2611/09",
    import: { profile: "Umlage", fileName: "Umlage November.xlsx", row: 8, warnings: [noVatId] },
    draft: draftAtZero,
  };
  await mock(request, {
    "GET /invoices/own": { ...answer, company: { ...answer.company, numberPattern: "" }, invoice },
    "POST /invoices/own/recalculate": draftAtZero,
  });
  await page.goto("/invoices/own/?id=NEW-1");
  await expect(page.getByText("Issuing gives it the number B2611/09 from the Excel file.", { exact: false })).toBeVisible();
  await expect(page.getByRole("button", { name: "Issue" })).toBeEnabled();
  await expect(page.getByLabel("Reason for 0 % VAT")).toHaveValue("AE");
  await expect(page.getByText("Reverse charge needs the buyer's VAT ID", { exact: false })).toBeVisible();
  for (const label of ["Payment terms (printed)", "Service period from", "Service period to"]) await expect(page.getByLabel(label)).toBeVisible();
  await page.getByLabel("Buyer's VAT ID").fill("CHE123456789");
  await expect(page.getByText("Reverse charge needs the buyer's VAT ID", { exact: false })).toHaveCount(0);
});

test("a draft without its quantity says so; the typed quantity gives the unit price and keeps the amount", async ({ page, request }) => {
  const missing = { code: "quantityMissing", text: "Enter the quantity before issuing; the amount stays.", args: {} };
  const position = { ...draft.positions[0], quantity: 0, unit: "Std.", unitPrice: 0, fixedNet: 3000, total: 3000, vat: 570 };
  const waiting = { ...draft, positions: [position] };
  const invoice = { ...own, import: { profile: "Hours", fileName: "Stunden.xlsx", row: 4, warnings: [missing] }, draft: waiting };
  await mock(request, {
    "GET /invoices/own": { ...answer, invoice },
    "POST /invoices/own/recalculate": { ...waiting, positions: [{ ...position, quantity: 240, unitPrice: 12.5 }] },
  });
  await page.goto("/invoices/own/?id=NEW-1");
  const notice = page.getByText("Enter the quantity before issuing; the amount stays.");
  await expect(notice).toBeVisible();
  await page.getByLabel("Quantity").first().fill("240");
  await page.getByLabel("Quantity").first().press("Tab");
  await expect(notice).toHaveCount(0);
  await expect(page.getByLabel("Unit price").first()).toHaveValue("12,50");
  await expect(page.locator("td.num.nowrap.static").first()).toHaveText("3.000,00");
});

for (const theme of ["light", "dark"]) {
  test(`the import result passes the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    await mock(request, { "GET /invoices/companies": importing, "POST /invoices/import": importAnswer });
    await page.addInitScript((shown) => {
      localStorage.setItem("hivebdc-p2plus-company", "HO");
      localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de", theme: shown }));
    }, theme);
    await page.goto("/invoices/");
    await page.getByRole("button", { name: "New invoice" }).click();
    await page.getByLabel("Excel file", { exact: true }).setInputFiles(excel);
    await expect(page.getByText("Rows without an invoice")).toBeVisible();
    const result = await new AxeBuilder({ page }).analyze();
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
    await page.screenshot({ path: `test-results/import-${theme}.png`, fullPage: true });
  });
}

test("an imported draft has the header fields once, each with its BT field", async ({ page, request }) => {
  const invoice = { ...own, import: { profile: "Umlage", fileName: "Umlage November.xlsx", row: 8, warnings: [] } };
  await mock(request, { "GET /invoices/own": { ...answer, invoice }, "POST /invoices/own/terms": { terms: [] } });
  await page.goto("/invoices/own/?id=NEW-1");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  await headerNamesItsTerms(page);
});

for (const theme of ["light", "dark"]) {
  test(`the BT fields of a draft pass the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    const one = (term: string, level: string, value: string, more: object = {}) => ({
      term,
      level,
      value,
      filled: value !== "",
      rule: level === "optional" ? "" : "BR-01",
      source: "invoice",
      atIssue: false,
      ...more,
    });
    await mock(request, {
      "GET /invoices/own": { ...answer, invoice: own },
      "POST /invoices/own/terms": {
        terms: [
          one("BT-1", "always", "", { atIssue: true }),
          one("BT-44", "always", "Example GmbH"),
          one("BT-50", "optional", ""),
          one("BT-55", "always", ""),
          one("BT-10", "xrechnung", ""),
          one("BT-43", "xrechnung", "eva@example.test"),
          one("BT-27", "always", "", { source: "companies" }),
        ],
      },
    });
    await page.addInitScript((shown) => {
      localStorage.setItem("hivebdc.settings", JSON.stringify({ theme: shown }));
      localStorage.setItem("hivebdc-theme", shown);
      localStorage.setItem("hivebdc.showBt", "1");
    }, theme);
    await page.goto("/invoices/own/?id=NEW-1");
    await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
    const other = page.getByRole("region", { name: "Other BT fields" });
    await expect(other.getByRole("row", { name: /BT-1 .*given at issue/ })).toBeVisible();
    await expect(other.locator(".bt-missing")).toHaveText(["BT-27 *"]);
    const country = page.getByLabel(/^Country/);
    expect(await country.evaluate((el) => getComputedStyle(el).borderTopColor)).toBe("rgb(180, 35, 54)");
    expect(await page.getByLabel(/^Street/).evaluate((el) => getComputedStyle(el).borderTopColor)).not.toBe("rgb(180, 35, 54)");
    const axe = await new AxeBuilder({ page }).include("main").analyze();
    expect(axe.violations.map((v) => v.id)).toEqual([]);
  });
}

const version = {
  issue: 1,
  at: "2026-12-16T14:25:00Z",
  by: "clerk",
  reason: "",
  number: "B2612/01",
  zugferd: true,
  xrechnung: false,
  notes: "XRechnung was not made: x",
};
const issuedDraft = { ...draft, eInvoiceFormat: "zugferd", buyerReference: "", buyerEInvoiceAddress: "" };
const issuedAnswer = {
  ...answer,
  invoice: {
    ...own,
    status: "issued",
    number: "B2612/01",
    issue: 1,
    issuedBy: "clerk",
    issuedAt: "2026-12-16T14:25:00Z",
    version: 2,
    changes: [],
    draft: issuedDraft,
  },
  versions: [version],
  xrechnungNeeds: ["BT-10", "BT-49"],
};
const added = { issue: 1, by: "clerk", at: "2026-12-16T14:40:00Z", reason: "", added: { "BT-10": "991-12345-06", "BT-49": "invoice@example.test" } };
const madeAnswer = {
  ...issuedAnswer,
  invoice: {
    ...issuedAnswer.invoice,
    version: 3,
    changes: [added],
    draft: { ...issuedDraft, buyerReference: "991-12345-06", buyerEInvoiceAddress: "invoice@example.test" },
  },
  versions: [{ ...version, xrechnung: true, notes: "" }],
  xrechnungNeeds: [],
};

test("an issued invoice offers both formats; XRechnung opens only the fields it still needs", async ({ page, request }) => {
  await mock(request, { "GET /invoices/own": issuedAnswer, "POST /invoices/own/xrechnung": madeAnswer });
  await page.goto("/invoices/own/?id=NEW-1");
  await expect(page.getByRole("link", { name: "ZUGFeRD" }).first()).toBeVisible();
  await expect(page.getByText("XRechnung was not made", { exact: false })).toHaveCount(0);
  await expect(page.getByLabel("Leitweg-ID / buyer reference")).toBeDisabled();

  await page.getByRole("button", { name: "XRechnung", exact: true }).click();
  const box = page.getByRole("region", { name: "Make XRechnung" });
  await expect(box.getByRole("textbox")).toHaveCount(2);
  await expect(box.getByLabel("Leitweg-ID / buyer reference")).toBeFocused();
  const make = box.getByRole("button", { name: "Make XRechnung" });
  await box.getByLabel("Leitweg-ID / buyer reference").fill("991-12345-06");
  await expect(make).toBeDisabled();
  await box.getByLabel("Buyer e-invoice address").fill("invoice@example.test");
  await expect(page.locator("fieldset.own-form")).toHaveAttribute("disabled", "");
  const download = page.waitForEvent("download");
  await make.click();
  expect((await download).url()).toContain("/api/invoices/own/file?id=NEW-1&v=1&format=xrechnung");
  const sent = (await calls(request)).find((c) => c.path === "/invoices/own/xrechnung");
  expect(sent?.body).toEqual({ version: 2, fields: { "BT-10": "991-12345-06", "BT-49": "invoice@example.test" } });
  await expect(box).toHaveCount(0);
  await expect(page.getByText("The XRechnung is made and kept with the issued invoice.")).toBeVisible();
  await expect(page.getByRole("link", { name: "XRechnung" })).toHaveCount(2);
  await expect(page.getByText(/XRechnung added to version 1 by clerk on .*BT-10 991-12345-06, BT-49 invoice@example\.test/)).toBeVisible();
  await expect(page.getByText("Changed after issue", { exact: false })).toHaveCount(0);
});

test("a refused XRechnung says why inside the box and keeps what was typed", async ({ page, request }) => {
  const text = "The buyer's e-invoice address (BT-49) must be an e-mail address or a Leitweg-ID.";
  await mock(request, {
    "GET /invoices/own": { ...issuedAnswer, xrechnungNeeds: ["BT-49"] },
    "POST /invoices/own/xrechnung": { __status: 422, error: text, messages: [{ code: "xrechnungAddress", text, args: {} }] },
  });
  await page.addInitScript(() => localStorage.setItem("hivebdc.language", "de"));
  await page.goto("/invoices/own/?id=NEW-1");
  await page.getByRole("button", { name: "XRechnung", exact: true }).click();
  const box = page.getByRole("region", { name: "XRechnung erstellen" });
  await expect(box.getByRole("textbox")).toHaveCount(1);
  await box.getByLabel("E-Rechnungsadresse des Käufers").fill("Einkauf");
  await page.keyboard.press("Enter");
  await expect(box.getByText("muss eine E-Mail-Adresse oder eine Leitweg-ID sein", { exact: false })).toBeVisible();
  await expect(box.getByLabel("E-Rechnungsadresse des Käufers")).toHaveValue("Einkauf");
  const hint = (await box.getByText("Für die XRechnung fehlen noch diese Felder.", { exact: false }).boundingBox())!;
  expect((await box.getByText("E-Rechnungsadresse des Käufers", { exact: true }).boundingBox())!.y - hint.y - hint.height).toBeGreaterThanOrEqual(12);
  await box.getByRole("button", { name: "Abbrechen" }).click();
  await expect(box).toHaveCount(0);
});

test("who may not issue sees the XRechnung button and is told who can make it", async ({ page, request }) => {
  await mock(request, { "GET /invoices/own": { ...issuedAnswer, may: { write: true, issue: false, editIssued: false } } });
  await page.goto("/invoices/own/?id=NEW-1");
  await page.getByRole("button", { name: "XRechnung", exact: true }).click();
  const box = page.getByRole("region", { name: "Make XRechnung" });
  await expect(box.getByText("Someone who may issue invoices can make it.", { exact: false })).toBeVisible();
  await expect(box.getByRole("textbox")).toHaveCount(0);
  await expect(box.getByRole("button")).toHaveCount(1);
});

for (const theme of ["light", "dark"]) {
  test(`the XRechnung box passes the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    await mock(request, { "GET /invoices/own": issuedAnswer });
    await page.addInitScript((shown) => localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de", theme: shown })), theme);
    await page.goto("/invoices/own/?id=NEW-1");
    await page.getByRole("button", { name: "XRechnung", exact: true }).click();
    await expect(page.getByRole("region", { name: "Make XRechnung" })).toBeVisible();
    const result = await new AxeBuilder({ page }).analyze();
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
  });
}

test("choosing XRechnung asks for the terms again and marks its empty fields as mandatory", async ({ page, request }) => {
  const term = (level: string) => ({ term: "BT-10", level, value: "", filled: false, rule: "BR-DE-15", source: "invoice", atIssue: false });
  const mocked = { "GET /invoices/own": { ...answer, invoice: own }, "POST /invoices/own/recalculate": draft };
  await mock(request, { ...mocked, "POST /invoices/own/terms": { terms: [term("xrechnung")] } });
  await page.goto("/invoices/own/?id=NEW-1");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  const tag = page.locator(".bt-tag", { hasText: "BT-10" }).first();
  const legend = page.locator(".bt-legend");
  await expect(tag).toHaveClass("bt-tag bt-xrechnung bt-missing");
  await expect(legend).toContainText("Mandatory only for XRechnung");
  await mock(request, { ...mocked, "POST /invoices/own/terms": { terms: [term("always")] } });
  const asked = page.waitForRequest((r) => r.url().includes("/invoices/own/terms") && (r.postData() ?? "").includes('"eInvoiceFormat":"xrechnung"'));
  await page.getByLabel(/E-invoice as/).selectOption("xrechnung");
  await asked;
  await expect(tag).toHaveClass("bt-tag bt-always bt-missing");
  await expect(legend).not.toContainText("only for XRechnung");
});

// ---- created, changed and the Excel uploads (design 2026-12-16-created-changed-and-excel-uploads) ----

const row = {
  invoiceNo: "",
  numberPrinted: "B2611/03",
  kind: "invoice",
  date: "2026-11-01",
  customer: "Kunde AG",
  projectNo: "",
  gross: 119,
  hasDraft: false,
  company: "HO",
  source: "hive",
  id: "NEW-1",
  status: "draft",
  createdBy: "anna.berg@contoso.example",
  createdAt: "2026-12-16T08:05:00Z",
  modifiedBy: "otto@contoso.example",
  modifiedAt: "2026-12-16T09:30:00Z",
  uploadId: 7,
  uploadName: "Umlage_November_mit_einem_sehr_langen_Dateinamen_2026.xlsx",
};
const fromP2Plus = {
  ...row,
  invoiceNo: "M-2026-AR-00042",
  numberPrinted: "1700042",
  source: "p2plus",
  id: "",
  status: "",
  createdBy: "",
  createdAt: "2026-11-30",
  modifiedBy: "",
  modifiedAt: "",
  uploadId: 0,
  uploadName: "",
};
const uploads = [
  {
    id: 7,
    company: "HO",
    profile: "Umlage",
    name: row.uploadName,
    at: "2026-12-16T08:05:00Z",
    by: "anna.berg@contoso.example",
    drafts: 1,
    issued: 0,
  },
  {
    id: 6,
    company: "HO",
    profile: "Umlage",
    name: "Umlage_Oktober.xlsx",
    at: "2026-11-16T08:05:00Z",
    by: "otto@contoso.example",
    drafts: 0,
    issued: 12,
  },
];
const withImport = { ...companies, companies: companies.companies.map((c) => (c.code === "HO" ? { ...c, importNames: ["Umlage"] } : c)) };
const listOf = { "GET /invoices/companies": withImport, "GET /invoices": [row, fromP2Plus], "GET /invoices/uploads": uploads };
const inHolding = (page: import("@playwright/test").Page) => page.addInitScript(() => localStorage.setItem("hivebdc-p2plus-company", "HO"));

test("the list says who created and who changed an invoice, and P2Plus ones come from the service", async ({ page, request }) => {
  await mock(request, listOf);
  await inHolding(page);
  await page.goto("/invoices/");
  const own = page.getByRole("row", { name: /B2611\/03/ });
  // No row has a project, so that column is left out.
  await expect(page.getByRole("columnheader", { name: "Project" })).toHaveCount(0);
  await expect(own.getByRole("cell").nth(7)).toHaveText("16.12.2026 09:05anna.berg");
  await expect(own.getByRole("cell").nth(8)).toHaveText("16.12.2026 10:30otto");
  await expect(own.getByText("anna.berg", { exact: true })).toHaveAttribute("title", "anna.berg@contoso.example");
  const p2plus = page.getByRole("row", { name: /1700042/ });
  await expect(p2plus.getByRole("cell").nth(7)).toHaveText("30.11.2026Service");
  await expect(p2plus.getByRole("cell").nth(8)).toHaveText("");
  await expect(p2plus.locator(".excel-origin")).toHaveCount(0);
});

test("the Excel name in the list opens every invoice of that upload, and the original file", async ({ page, request }) => {
  await mock(request, listOf);
  await inHolding(page);
  await page.goto("/invoices/");
  const asked = page.waitForRequest((r) => new URL(r.url()).searchParams.get("upload") === "7" && r.url().includes("/api/invoices"));
  await page.getByRole("link", { name: row.uploadName.replace(".xlsx", ""), exact: true }).click();
  expect(new URL((await asked).url()).searchParams.has("company")).toBe(false);
  await expect(page).toHaveURL(/upload=7/);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText(`Invoices from ${row.uploadName}`);
  await expect(page.getByText("Umlage, uploaded 16.12.2026 09:05 by anna.berg@contoso.example")).toBeVisible();
  await expect(page.getByRole("link", { name: `Download ${row.uploadName}` })).toHaveAttribute("href", "/api/invoices/upload/file?id=7");
  await page.getByRole("link", { name: "All uploads" }).click();
  await expect(page).toHaveURL(/\/history\/\?source=excel$/);
});

test("Excel uploads opens the history with the Excel files of the company", async ({ page, request }) => {
  await mock(request, listOf);
  await inHolding(page);
  await page.goto("/invoices/");
  await page.getByRole("link", { name: "Excel uploads" }).click();
  await expect(page).toHaveURL(/\/history\/\?source=excel&company=HO$/);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Document history");
});

test("no Excel uploads button for a company without an import; an upload that is gone says so", async ({ page, request }) => {
  await mock(request, { "GET /invoices": [], "GET /invoices/uploads": [] });
  await inHolding(page);
  await page.goto("/invoices/");
  await expect(page.getByRole("button", { name: "New invoice" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Excel uploads" })).toHaveCount(0);
  await page.goto("/invoices/?upload=99");
  await expect(page.getByText("There is no such Excel upload.")).toBeVisible();
});

test("another company chosen while an upload is open goes back to the list", async ({ page, request }) => {
  await mock(request, listOf);
  await inHolding(page);
  await page.goto("/invoices/?upload=7");
  await expect(page.getByRole("heading", { level: 1 })).toContainText("Invoices from");
  await page
    .getByRole("button", { name: /Holding GmbH/ })
    .first()
    .click();
  await page.getByRole("menuitemradio", { name: "Muster Bau GmbH" }).click();
  await expect(page).not.toHaveURL(/upload=/);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Invoices of Muster Bau GmbH");
});

test("an invoice page says who created and changed it and which Excel row it is", async ({ page, request }) => {
  const imported = {
    ...own,
    createdBy: "anna",
    createdAt: "2026-12-16T08:05:00Z",
    modifiedBy: "",
    modifiedAt: "2026-12-16T09:30:00Z",
    import: { profile: "Umlage", fileName: "Umlage_November.xlsx", fileId: 7, row: 3, warnings: [] },
  };
  await mock(request, { "GET /invoices/own": { ...answer, invoice: imported } });
  await page.goto("/invoices/own/?id=NEW-1");
  const line = page.locator(".record-line");
  await expect(line).toContainText("Created 16.12.2026 09:05 by anna");
  await expect(line).toContainText("Changed 16.12.2026 10:30");
  await expect(line).not.toContainText("10:30 by");
  await expect(line).toContainText("Umlage_November.xlsx Row 3");
  await expect(line.getByRole("link")).toHaveAttribute("href", /\/invoices\/\?upload=7/);
});

for (const theme of ["light", "dark"] as const) {
  for (const path of ["/invoices/", "/invoices/?upload=7"]) {
    test(`${path} with who and when passes the accessibility check in the ${theme} theme and nothing runs over`, async ({ page, request }) => {
      await mock(request, listOf);
      await inHolding(page);
      await page.addInitScript((value) => localStorage.setItem("hivebdc-theme", value), theme);
      await page.emulateMedia({ colorScheme: theme });
      for (const width of [1280, 390]) {
        await page.setViewportSize({ width, height: 800 });
        await page.goto(path);
        await expect(page.getByRole("cell", { name: /09:05/ }).first()).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
        const spilled = await page.evaluate(() =>
          [...document.querySelectorAll(".editor-table td")].filter((td) => td.scrollWidth > td.clientWidth + 1).map((td) => td.textContent),
        );
        expect(spilled).toEqual([]);
      }
      expect((await new AxeBuilder({ page }).analyze()).violations.map((v) => v.id)).toEqual([]);
    });
  }
}

const annexes = [
  { id: "f1", name: "Annex 1.pdf", type: "application/pdf", size: 2048, description: "" },
  { id: "f2", name: "Site photo.png", type: "image/png", size: 4096, description: "Hall 1" },
  { id: "f3", name: "Hours.xlsx", type: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", size: 4096, description: "" },
];
const withFiles = (files: typeof annexes) => ({ ...answer, invoice: { ...own, draft: { ...own.draft, attachments: files } } });

test("the paperclip of a row opens the attachments, shown like the PDF, and only a table file is just a download", async ({ page, request }) => {
  const row = { ...rows.find((r) => r.id === "NEW-8")!, id: "NEW-1", invoiceNo: "B2612/01" };
  await mock(request, {
    "GET /invoices/companies": importing,
    "GET /invoices": [
      { ...row, attachments: annexes.map((f) => f.name) },
      { ...row, id: "NEW-2", invoiceNo: "B2612/02", attachments: [] },
    ],
    "GET /invoices/own": withFiles(annexes),
    "GET /invoices/attachments": { ok: true },
  });
  const violations = await watchCsp(page);
  await page.goto("/invoices/");
  await expect(page.getByRole("row", { name: /B2612\/02/ })).toBeVisible();
  const clip = page.getByRole("link", { name: "Attachments (3): Annex 1.pdf, Site photo.png, Hours.xlsx" });
  await expect(page.locator(".file-count")).toHaveCount(1);
  await clip.click();
  await expect(page.getByRole("tab", { name: "Attachments (3)" })).toHaveAttribute("aria-selected", "true");
  await expect(page.locator("iframe.pdf-frame")).toHaveAttribute("src", "/api/invoices/attachments?id=NEW-1&file=f1&show=1");
  await page.getByRole("button", { name: "Site photo.png" }).click();
  await expect(page.getByRole("img", { name: "Hall 1" })).toHaveAttribute("src", "/api/invoices/attachments?id=NEW-1&file=f2&show=1");
  await expect(page.locator("iframe.pdf-frame")).toHaveCount(0);
  await page.getByRole("button", { name: "Hours.xlsx" }).click();
  await expect(page.getByText("The browser cannot show Hours.xlsx.", { exact: false })).toBeVisible();
  await expect(page.getByRole("link", { name: "Download Hours.xlsx" })).toHaveAttribute("href", "/api/invoices/attachments?id=NEW-1&file=f3");
  expect(violations).toEqual([]);
});

test("a file name in the form opens its preview; without files there is no tab, and adding one stays in the form", async ({ page, request }) => {
  await mock(request, { "GET /invoices/own": withFiles(annexes), "GET /invoices/attachments": { ok: true } });
  await page.goto("/invoices/own/?id=NEW-1");
  const area = page.getByRole("region", { name: "Attachments" });
  await area.getByRole("link", { name: "Site photo.png", exact: true }).click();
  await expect(page.getByRole("img", { name: "Hall 1" })).toBeAttached();
  await page.getByRole("tab", { name: "Edit" }).click();
  for (const f of annexes) await area.getByRole("button", { name: `Remove ${f.name}` }).click();
  await expect(page.getByRole("tab", { name: /Attachments/ })).toHaveCount(0);

  await mock(request, { "GET /invoices/own": withFiles([]), "POST /invoices/attachments": annexes[0] });
  await page.goto("/invoices/own/?id=NEW-1&view=files");
  await area.getByLabel("Files to attach").setInputFiles({ name: "Annex 1.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.7") });
  await expect(page.getByRole("tab", { name: "Attachments (1)" })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Edit" })).toHaveAttribute("aria-selected", "true");
});

test("an attachment that is gone gives a message instead of an empty frame", async ({ page, request }) => {
  await mock(request, { "GET /invoices/own": withFiles(annexes), "GET /invoices/attachments": { __status: 404, error: "This file is no longer there." } });
  await page.goto("/invoices/own/?id=NEW-1&view=files");
  await expect(page.getByText("Annex 1.pdf could not be opened.", { exact: false })).toBeVisible();
  await expect(page.locator("iframe")).toHaveCount(0);
});

for (const theme of ["light", "dark"]) {
  test(`ten long file names fit the preview and pass the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    const many = Array.from({ length: 10 }, (_, i) => ({ ...annexes[2], id: `l${i}`, name: `${"Long_name_without_a_break_".repeat(4)}${i}.xlsx` }));
    await mock(request, { "GET /invoices/own": withFiles(many) });
    await page.addInitScript((shown) => localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de", theme: shown })), theme);
    await page.goto("/invoices/own/?id=NEW-1&view=files");
    await expect(page.getByRole("tab", { name: "Attachments (10)" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
    const result = await new AxeBuilder({ page }).analyze();
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
  });
}