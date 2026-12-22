import { expect, test, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { calls, headerNamesItsTerms, mock, watchCsp } from "./helpers";

// The P2Plus invoice editor (design 2026-12-04-p2plus-editor.md, failure cases 1, 6, 8, 10) against the mocked API.
// Synthetic data only.

const contact = { name: "Erika Mustermann", phone: "0123", email: "e@example.com" };
const position = (n: number, total: number, included = true, rule: string | null = null) => ({
  position: n,
  text: `Item ${n}`,
  quantity: 1,
  unit: "Stück",
  unitPrice: total,
  total,
  vatRate: 19,
  vat: Math.round(total * 19) / 100,
  articleNo: included ? "ART" : "ANZUST",
  description: "",
  source: "p2plus",
  included,
  rule,
  edited: false,
});
const totals = (deducted: number) => ({
  positionsNet: 1500,
  positionsVat: 285,
  deductionsNet: deducted,
  deductionsVat: deducted * 0.19,
  deductionsGross: deducted * 1.19,
  remainingNet: 1500 - deducted,
  remainingVat: (1500 - deducted) * 0.19,
  remainingGross: (1500 - deducted) * 1.19,
  bookedGross: 714,
  difference: (1500 - deducted) * 1.19 - 714,
  warning: deducted === 900 ? null : "The remaining amount differs from the P2Plus booking.",
});
const draft = {
  shape: 1,
  invoiceNo: "X-2026-AR-21001",
  version: 0,
  title: "Schlussrechnung",
  date: "2026-03-10",
  postingDate: "2026-03-31",
  acceptanceDate: null,
  yourOrder: "PO 7 vom 02.11.2025",
  yourReference: "",
  buyerReference: "",
  buyerEInvoiceAddress: "",
  dueDate: null,
  subject: ["Line one"],
  recipient: ["Example GmbH", "Weg 1"],
  positions: [position(1, 1000), position(2, 500), position(3, -900, false, "R1")],
  deductions: [
    {
      invoiceNo: "X-2025-AR-20001",
      numberPrinted: "12C20001",
      kind: "prepayment",
      date: "2025-12-01",
      net: 900,
      vat: 171,
      gross: 1071,
      included: true,
      payments: [],
      unresolved: false,
    },
  ],
  totals: totals(900),
};
const printed = {
  invoiceNo: "X-2026-AR-21001",
  numberPrinted: "12C21001",
  plant: "1",
  kind: "invoice",
  date: "2026-03-10",
  postingDate: "2026-03-31",
  projectNo: "P-1",
  customerNo: "K100",
  orderNo: "1-1CM-X-2025-AB-10001",
  yourOrder: "PO 7 vom 02.11.2025",
  serialRange: "S-1 - S-2 (2)",
  yourReference: "",
  deliveryDate: null,
  acceptanceDate: null,
  debtorNo: "30001",
  net: 600,
  vat: 114,
  gross: 714,
  subject: ["Line one"],
  recipient: ["Example GmbH", "Weg 1"],
  buyerAddress: { name: "Example GmbH", street: "Weg 1", postcode: "12345", city: "Stadt", country: "DE" },
  onSite: contact,
  contact,
  positions: [],
  orderKey: "X-2025-AB-10001",
  orderPositions: [
    { position: 1, text: "Item 1", quantity: 1, unit: "Stück", unitPrice: 1000, total: 1000, vatRate: 19, vat: 190, articleNo: "", reference: "" },
    {
      position: 2,
      text: "N01 Zusatzleistung",
      quantity: 1,
      unit: "",
      unitPrice: 250,
      total: 250,
      vatRate: 19,
      vat: 47.5,
      articleNo: "",
      reference: "",
    },
  ],
};
const seller = {
  "BT-27": "Muster Bau GmbH",
  "BT-35": "Musterweg 1",
  "BT-38": "12345",
  "BT-37": "Musterstadt",
  "BT-40": "DE",
  "BT-31": "DE123456789",
};
const companies = {
  editable: true,
  problems: [],
  companies: [
    { code: "MB", name: "Muster Bau GmbH", match: ["12C"], seller, layout: "layout/mb.docx", layoutFound: true, problems: [] },
    { code: "OT", name: "Other GmbH", match: ["plant:9"], seller: { "BT-27": "Other GmbH" }, layout: "", layoutFound: false, problems: [] },
  ],
};
const layout = {
  company: "MB",
  file: "mb.docx",
  unsupported: [],
  placeholders: ["Number", "#Positions"],
  images: [{ id: "header1/rId1", part: "header1", contentType: "image/png", bytes: 4628 }],
  texts: [
    { id: "footer1/0/0", part: "footer1", text: "Musterbank" },
    { id: "footer1/0/1", part: "footer1", text: "IBAN DE00 1234" },
  ],
};
const open = {
  "GET /p2plus/invoice": {
    printed,
    draft,
    saved: false,
    savedAt: null,
    warning: null,
    sellerMissing: false,
    references: ["sent"],
    company: { code: "MB", name: "Muster Bau GmbH" },
    companyProblem: null,
  },
};

const bt = (term: string, level: string, value: string, more: object = {}) => ({
  term,
  level,
  value,
  filled: value !== "",
  rule: level === "optional" ? "" : "BR-01",
  source: "invoice",
  atIssue: false,
  ...more,
});
const isTag = (term: string) => new RegExp(`^${term}( \\*| XR)?$`);

test.beforeEach(async ({ request, page }) => {
  // These tests read amounts and dates as the invoice prints them: the German format, whatever the language.
  await page.addInitScript(() => localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de" })));
  await request.post("/__mock/reset");
  await mock(request, {
    "GET /me": { name: "Clerk", roles: [], canRetry: false, canChange: false, version: "9.9.9", mode: "editor" },
    "GET /p2plus/status": { licensed: true, database: "reachable", problem: null },
    "GET /invoices": [
      {
        invoiceNo: "X-2026-AR-21001",
        numberPrinted: "12C21001",
        kind: "invoice",
        date: "2026-03-10",
        customer: "Example GmbH",
        projectNo: "P-1",
        gross: 1302736.74,
        hasDraft: true,
        company: "MB",
      },
    ],
    "GET /invoices/companies": companies,
    ...open,
  });
});

test("the list opens without the instance's status and shows German amounts", async ({ page, request }) => {
  const violations = await watchCsp(page);
  const asked: string[] = [];
  page.on("request", (r) => asked.push(new URL(r.url()).pathname));
  await page.goto("/invoices/");
  await expect(page.getByRole("link", { name: "X-2026-AR-21001" })).toBeVisible();
  await expect(page.getByRole("cell", { name: "1.302.736,74" })).toBeVisible();
  await expect(page.getByText("Saved", { exact: true })).toBeVisible();
  expect(asked.filter((p) => p === "/api/status" || p === "/api/config")).toEqual([]);
  expect(violations).toEqual([]);
  expect((await calls(request)).length).toBe(0);
});

test("without the licence feature the list says so", async ({ page, request }) => {
  await mock(request, {
    "GET /p2plus/status": { licensed: false, database: "unchecked", problem: null },
    "GET /invoices": { __status: 403, error: "The licence does not include the P2Plus editor (feature p2plus)." },
  });
  await page.goto("/invoices/");
  await expect(page.getByText("The licence of this installation does not include the invoice editor.")).toBeVisible();
});

test("a deduction left out is recalculated by the service and saved", async ({ page, request }) => {
  const changedDraft = { ...draft, deductions: [{ ...draft.deductions[0], included: false }], totals: totals(0) };
  await mock(request, { "POST /p2plus/recalculate": changedDraft, "PUT /p2plus/draft": { ...changedDraft, version: 1 } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("heading", { name: "Schlussrechnung 12C21001" })).toBeVisible();
  await expect(page.getByText("The remaining amount matches the P2Plus booking.")).toBeVisible();
  await expect(page.getByRole("button", { name: "No changes" })).toBeDisabled();
  await page.locator(".deductions > summary").click();
  await page.getByRole("checkbox", { name: "Deduct X-2025-AR-20001" }).uncheck();
  await expect(page.getByText("The remaining amount differs from the P2Plus booking.")).toBeVisible();
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Saved.")).toBeVisible();
  const sent = (await calls(request)).filter((c) => c.method === "PUT");
  expect(sent).toHaveLength(1);
  expect(sent[0].body.deductions[0].included).toBe(false);
});

test("an Anzahlung line shows only as its deduction block, not under the positions", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("heading", { name: "Schlussrechnung 12C21001" })).toBeVisible();
  await expect(page.getByRole("textbox", { name: "Text of position 1", exact: true })).toBeVisible();
  await expect(page.getByRole("textbox", { name: "Text of position 2", exact: true })).toBeVisible();
  await expect(page.getByRole("textbox", { name: "Text of position 3", exact: true })).toHaveCount(0);
  await page.locator(".deductions > summary").click();
  await expect(page.getByRole("checkbox", { name: "Deduct X-2025-AR-20001" })).toBeChecked();
});

test("the references, the service period and the customer contact are sent with the save", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/recalculate": draft, "PUT /p2plus/draft": { ...draft, version: 1 } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByLabel("Purchase order no.")).toHaveValue("PO 7 vom 02.11.2025");
  await expect(page.getByLabel("Customer contact", { exact: true })).toHaveValue("");
  await expect(page.getByLabel("On-site contact", { exact: true })).toHaveValue(contact.name);
  await page.getByLabel("Customer's order no.").fill("A-3");
  await page.getByLabel("Contract no.").fill("V-1");
  await page.getByLabel("Tender no.").fill("T-2");
  for (const [label, day] of [
    ["Service period from", "01.01.2026"],
    ["Service period to", "31.03.2026"],
  ]) {
    await page.getByRole("textbox", { name: label }).fill(day);
    await page.getByRole("textbox", { name: label }).blur();
  }
  await page.getByLabel("Customer contact", { exact: true }).fill("Petra Kunde");
  await page.getByRole("button", { name: "Save", exact: true }).click();
  await expect.poll(async () => (await calls(request)).filter((c) => c.method === "PUT").length).toBe(1);
  const put = (await calls(request)).find((c) => c.method === "PUT")!;
  expect(put.body).toMatchObject({
    customerOrderNo: "A-3",
    contractNo: "V-1",
    tenderNo: "T-2",
    periodStart: "2026-01-01",
    periodEnd: "2026-03-31",
    customerContact: { name: "Petra Kunde", phone: "", email: "" },
  });
});

const attached = { id: "f1", name: "Aufmass.pdf", type: "application/pdf", size: 1536 * 1024, description: "" };
const me = { user: "clerk", signedIn: false, read: true, write: true, issue: true, editIssued: false, manageCompanies: true, p2plus: true };
const dropped = (page: Page, names: string[]) =>
  page.evaluateHandle((list) => {
    const transfer = new DataTransfer();
    for (const name of list) transfer.items.add(new File(["%PDF-1.7"], name));
    return transfer;
  }, names);

test("all deductions show as one line, the paid amount BT-113, that opens to the single ones", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/terms": { terms: [bt("BT-113", "optional", "1071.00", { source: "calculated" })] } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  const sum = page.locator(".deduction-total");
  await expect(sum).toHaveCount(1);
  await expect(sum).toHaveText("Paid amount BT-1131 of 1 invoicesnet 900,00 · VAT 171,00 · gross 1.071,00");
  const single = page.getByRole("checkbox", { name: "Deduct X-2025-AR-20001" });
  await expect(single).toBeHidden();
  await sum.focus();
  await page.keyboard.press("Enter");
  await expect(single).toBeVisible();
});

test("a deducted invoice that was not found is open from the start", async ({ page, request }) => {
  const missing = { ...draft, deductions: [{ ...draft.deductions[0], unresolved: true }] };
  await mock(request, { "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], draft: missing } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("checkbox", { name: "Deduct X-2025-AR-20001" })).toBeVisible();
});

test("a dropped file goes to the service, what is typed meanwhile stays, and the save names both", async ({ page, request }) => {
  await mock(request, { "POST /invoices/attachments": attached, "POST /p2plus/recalculate": draft, "PUT /p2plus/draft": { ...draft, version: 1 } });
  let release = () => {};
  const gate = new Promise<void>((resolve) => (release = resolve));
  await page.route("**/api/invoices/attachments?**", async (route) => {
    await gate;
    await route.continue();
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const area = page.getByRole("region", { name: "Attachments" });
  const sent = page.waitForRequest("**/api/invoices/attachments?**");
  await area.locator(".drop-zone").dispatchEvent("drop", { dataTransfer: await dropped(page, ["Aufmass.pdf"]) });
  expect(new URL((await sent).url()).search).toBe("?no=X-2026-AR-21001&name=Aufmass.pdf&with=");
  await expect(area.getByText("Uploading Aufmass.pdf...")).toBeVisible();
  await page.getByLabel("Contract no.").fill("V-1");
  release();
  const link = area.getByRole("link", { name: "Download Aufmass.pdf" });
  await expect(link).toHaveAttribute("href", "/api/invoices/attachments?no=X-2026-AR-21001&file=f1");
  await expect(page.getByLabel("Contract no.")).toHaveValue("V-1");
  await area.getByLabel("Description of Aufmass.pdf").fill("Hall 1");
  await expect(area.getByText("1,5 MB of 10,0 MB used", { exact: false })).toBeVisible();
  await page.getByLabel("E-invoice as").selectOption("xrechnung");
  await page.getByRole("button", { name: "Save", exact: true }).click();
  await expect.poll(async () => (await calls(request)).filter((c) => c.method === "PUT").length).toBe(1);
  const all = await calls(request);
  expect(all.find((c) => c.path === "/invoices/attachments")!.body).toBe("%PDF-1.7");
  expect(all.find((c) => c.method === "PUT")!.body).toMatchObject({
    contractNo: "V-1",
    eInvoiceFormat: "xrechnung",
    attachments: [{ id: "f1", name: "Aufmass.pdf", description: "Hall 1" }],
  });
});

test("of several files each refused one says why, the others are attached and can go again", async ({ page, request }) => {
  await page.route("**/api/invoices/attachments?**", async (route) => {
    const query = new URL(route.request().url()).searchParams;
    const name = query.get("name")!;
    if (name.endsWith(".docx")) await route.fulfill({ status: 400, json: { error: "x", code: "attachmentType", args: { name } } });
    else await route.fulfill({ json: { ...attached, id: name, name, description: query.get("with") } });
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const area = page.getByRole("region", { name: "Attachments" });
  await area.getByLabel("Files to attach").setInputFiles([
    { name: "a.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.7") },
    { name: "plan.docx", mimeType: "application/octet-stream", buffer: Buffer.from("PK") },
    { name: "big.pdf", mimeType: "application/pdf", buffer: Buffer.alloc(9 * 1024 * 1024) },
    { name: "b.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.7") },
  ]);
  await expect(area.locator("a:not([download])")).toHaveText(["a.pdf", "b.pdf"]);
  await expect(area.getByLabel("Description of b.pdf")).toHaveValue("a.pdf"); // sent beside a.pdf
  await expect(area.getByText("plan.docx cannot be attached: an e-invoice takes PDF, PNG, JPEG, CSV, XLSX and ODS files.")).toBeVisible();
  await expect(area.getByText("big.pdf does not fit: all attachments of an invoice may have 10,0 MB together.")).toBeVisible();
  await area.getByRole("button", { name: "Remove a.pdf" }).click();
  await expect(area.locator("a:not([download])")).toHaveText(["b.pdf"]);
  await expect(page.getByRole("button", { name: "Save", exact: true })).toBeEnabled();
  expect((await calls(request)).filter((c) => c.method === "PUT")).toEqual([]);
});

test("a file dropped beside the area does not replace the page", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("region", { name: "Attachments" })).toBeVisible();
  const prevented = await page.evaluate(() => {
    const transfer = new DataTransfer();
    transfer.items.add(new File(["x"], "a.pdf"));
    const drop = new DragEvent("drop", { bubbles: true, cancelable: true, dataTransfer: transfer });
    return !document.querySelector("h1")!.dispatchEvent(drop);
  });
  expect(prevented).toBe(true);
});

test("a reader sees and downloads the files but gets no drop area", async ({ page, request }) => {
  await mock(request, {
    "GET /invoices/me": { ...me, write: false },
    "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], draft: { ...draft, attachments: [attached] } },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const area = page.getByRole("region", { name: "Attachments" });
  await expect(area.getByRole("link", { name: "Aufmass.pdf", exact: true })).toBeVisible();
  await expect(area.locator(".drop-zone")).toHaveCount(0);
  await expect(area.getByRole("button")).toHaveCount(0);
  await expect(area.getByLabel("Description of Aufmass.pdf")).toBeDisabled();
});

for (const theme of ["light", "dark"]) {
  test(`deductions and attachments pass the accessibility check in the ${theme} theme`, async ({ page, request }) => {
    await page.addInitScript((shown) => localStorage.setItem("hivebdc.settings", JSON.stringify({ format: "de", theme: shown })), theme);
    await mock(request, {
      "GET /p2plus/invoice": {
        ...open["GET /p2plus/invoice"],
        draft: { ...draft, attachments: [attached, { ...attached, id: "f2", name: "Ein sehr langer Dateiname ".repeat(4) + ".xlsx" }] },
      },
    });
    await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
    await page.locator(".deductions > summary").click();
    const area = page.getByRole("region", { name: "Attachments" });
    await area.locator(".drop-zone").dispatchEvent("drop", { dataTransfer: await dropped(page, ["c.pdf"]) });
    await expect(area.getByRole("alert")).toBeVisible();
    const result = await new AxeBuilder({ page }).analyze();
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
    const cut = await area.locator(".table-scroll").evaluate((n) => n.scrollWidth - n.clientWidth);
    expect(cut).toBeLessThanOrEqual(1);
  });
}

test("a save another window made first is reported, not overwritten", async ({ page, request }) => {
  await mock(request, {
    "POST /p2plus/recalculate": draft,
    "PUT /p2plus/draft": { __status: 409, error: "This invoice was saved in another window. Reload it to see that version.", version: 2 },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByLabel("Title").fill("Schlussrechnung neu");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("This invoice was saved in another window.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Reload" })).toBeVisible();
});

test("a number that is no number is marked and not sent", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/recalculate": draft });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const quantity = page.getByLabel("Quantity of position 1");
  await quantity.fill("zwei");
  await quantity.blur();
  await expect(quantity).toHaveAttribute("aria-invalid", "true");
  await page.waitForTimeout(500);
  expect((await calls(request)).filter((c) => c.method === "POST")).toHaveLength(0);
});

test("the editor has no accessibility violations", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("heading", { name: "Schlussrechnung 12C21001" })).toBeVisible();
  const result = await new AxeBuilder({ page }).analyze();
  expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`)).toEqual([]);
});

test("an e-invoice is made from the saved version, and a refusal shows its reason", async ({ page, request }) => {
  await mock(request, {
    "POST /p2plus/recalculate": draft,
    "PUT /p2plus/draft": { ...draft, version: 1, buyerReference: "991-1" },
    "GET /p2plus/check": {
      zugferd: { ok: true, problems: [], warnings: [] },
      xrechnung: { ok: false, problems: ["XRechnung needs BT-49."], warnings: [] },
    },
    "GET /p2plus/einvoice": { __status: 422, error: "XRechnung needs BT-49.", problems: ["XRechnung needs BT-49."], warnings: [] },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByLabel("Leitweg-ID / buyer reference").fill("991-1");
  await page.getByRole("button", { name: "XRechnung" }).click();
  await expect(page.getByRole("alert").filter({ hasText: "XRechnung needs BT-49." })).toBeVisible();
  const sent = await calls(request);
  expect(sent.filter((c) => c.method === "PUT")).toHaveLength(1);
  await expect(page.getByText("ZUGFeRD: ready")).toBeVisible();
  await expect(page.getByText("XRechnung: not ready")).toBeVisible();
});

test("a P2Plus invoice says the service created it, and after a save who changed it", async ({ page, request }) => {
  const by = { savedBy: "anna@contoso.example", savedAt: "2026-12-16T09:30:00Z" };
  await mock(request, {
    "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], printed: { ...printed, createdAt: "2026-04-03" } },
    "POST /p2plus/recalculate": draft,
    "PUT /p2plus/draft": { ...draft, version: 1, ...by },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const line = page.locator(".record-line");
  await expect(line).toHaveText("Created 03.04.2026 by Service");
  await page.getByLabel("Long text of position 1").fill("neu");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(line).toHaveText("Created 03.04.2026 by ServiceChanged 16.12.2026 10:30 by anna@contoso.example");
  await page.getByLabel("Long text of position 1").fill("noch neuer");
  await page.getByRole("button", { name: "Save" }).click();
  const put = (await calls(request)).filter((c) => c.method === "PUT").at(-1)!;
  expect(Object.keys(typeof put.body === "string" ? JSON.parse(put.body) : put.body)).not.toContain("savedBy");
});

test("the last printed version opens in its own tab", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByRole("tab", { name: "Last printed: As sent" }).click();
  await expect(page.locator("iframe.pdf-frame")).toHaveAttribute("src", /reference\?no=X-2026-AR-21001&which=sent/);
});

test("a long text, a position from the order and a free one are sent with the save; an added one can go again", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/recalculate": draft, "PUT /p2plus/draft": { ...draft, version: 1 } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByLabel("Long text of position 1").fill("zweigeschossig\nBruttofläche: 3.031 m²");
  await page.getByLabel("Add a position from the order").selectOption({ label: "2. N01 Zusatzleistung (250,00)" });
  await expect(page.getByLabel("Text of position 4", { exact: true })).toHaveValue("N01 Zusatzleistung");
  await expect(page.getByLabel("Add a position from the order")).toHaveCount(0);
  await page.getByRole("button", { name: "Position", exact: true }).click();
  await page.getByLabel("Text of position 5", { exact: true }).fill("Regiearbeiten");
  await page.getByRole("button", { name: "Remove position 4" }).click();
  await expect(page.getByLabel("Text of position 4", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Remove position 1" })).toHaveCount(0);
  await page.getByRole("button", { name: "Save" }).click();
  const put = (await calls(request)).filter((c) => c.method === "PUT").at(-1)!;
  const sent = typeof put.body === "string" ? JSON.parse(put.body) : put.body;
  expect(sent.positions[0].description).toBe("zweigeschossig\nBruttofläche: 3.031 m²");
  expect(sent.positions.map((p: { position: number; source: string }) => `${p.position}:${p.source}`)).toEqual([
    "1:p2plus",
    "2:p2plus",
    "3:p2plus",
    "5:manual",
  ]);
});

for (const theme of ["light", "dark"]) {
  test(`every drop-down of the editor shows one arrow in the ${theme} theme`, async ({ page }) => {
    await page.addInitScript((t) => localStorage.setItem("hivebdc-theme", t), theme);
    await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
    await expect(page.getByRole("combobox", { name: "Add a position from the order" })).toBeVisible();
    await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
    const looks = await page.locator("select").evaluateAll((all) =>
      all.map((s) => {
        const c = getComputedStyle(s);
        return {
          name: s.getAttribute("aria-label"),
          image: c.backgroundImage !== "none",
          repeat: c.backgroundRepeat,
          padRight: parseFloat(c.paddingRight),
        };
      }),
    );
    expect(looks.length).toBeGreaterThan(0);
    for (const l of looks) expect(l, l.name ?? "select").toMatchObject({ image: true, repeat: "no-repeat" });
    for (const l of looks) expect(l.padRight, l.name ?? "select").toBeGreaterThanOrEqual(38);
  });
}
test("the subtitle names the buyer with both P2Plus name lines", async ({ page, request }) => {
  const twoLines = {
    ...printed,
    recipient: ["Musteramt für", "Liegenschaftsverwaltung", "Weg 1"],
    buyerAddress: { ...printed.buyerAddress, name: "Musteramt für Liegenschaftsverwaltung" },
  };
  await mock(request, { "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], printed: twoLines } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByText("X-2026-AR-21001 of 10.03.2026 · Musteramt für Liegenschaftsverwaltung")).toBeVisible();
});

for (const theme of ["light", "dark"]) {
  test(`the plain values of a position row line up with its inputs in the ${theme} theme`, async ({ page }) => {
    await page.addInitScript((t) => localStorage.setItem("hivebdc-theme", t), theme);
    await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
    const price = page.getByRole("textbox", { name: "Unit price of position 1" });
    await expect(price).toBeVisible();
    const box = (await price.boundingBox())!;
    const inputMiddle = box.y + box.height / 2;
    const row = page.locator("tr", { has: price });
    const middles = await row.locator("td.static").evaluateAll((cells) =>
      cells.map((td) => {
        const box = td.querySelector("input");
        const r = document.createRange();
        if (!box) r.selectNodeContents(td.firstChild!);
        const b = box ? box.getBoundingClientRect() : r.getBoundingClientRect();
        return { text: box ? "checkbox" : td.textContent, middle: b.y + b.height / 2 };
      }),
    );
    expect(middles.length).toBe(4);
    for (const m of middles) expect(Math.abs(m.middle - inputMiddle), m.text ?? "").toBeLessThanOrEqual(2);
  });
}
for (const theme of ["light", "dark"]) {
  test(`a correction shows the invoice it corrects in the ${theme} theme`, async ({ page, request }) => {
    const correction = { ...printed, kind: "correction", correctedInvoiceNo: "12C20001", correctedInvoiceDate: "2025-12-01" };
    await mock(request, { "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], printed: correction } });
    await page.addInitScript((t) => localStorage.setItem("hivebdc-theme", t), theme);
    await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
    const fact = page.locator(".editor-fact", { hasText: "Corrects" });
    await expect(fact).toContainText("12C20001 of 01.12.2025");
    const [label, value] = await fact.evaluate((el) =>
      [el.querySelector("span")!, el.querySelector("strong")!].map((n) => getComputedStyle(n).color),
    );
    expect(label).not.toBe(value);
  });
}

test("an invoice without a corrected one shows no Corrects line", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByRole("heading", { name: "Schlussrechnung 12C21001" })).toBeVisible();
  await expect(page.locator(".editor-fact", { hasText: "Corrects" })).toHaveCount(0);
});

test("the list follows the company chosen in the header, and Unassigned says why it cannot print", async ({ page }) => {
  const asked: string[] = [];
  page.on("request", (r) => r.url().includes("/api/invoices") && asked.push(new URL(r.url()).search));
  await page.goto("/invoices/");
  await expect(page.getByRole("heading", { name: "Invoices of Muster Bau GmbH" })).toBeVisible();
  await expect.poll(() => asked.at(-1)).toContain("company=MB");
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await expect(page.getByRole("menuitemradio", { name: "Muster Bau GmbH" })).toHaveAttribute("aria-checked", "true");
  await expect(page.getByRole("menuitemradio", { name: "Other GmbH" })).toBeVisible();
  await page.getByRole("menuitemradio", { name: "Unassigned" }).click();
  await expect(page.getByRole("heading", { name: "Unassigned invoices" })).toBeVisible();
  await expect(page.getByText("These P2Plus invoices belong to no company")).toBeVisible();
  await expect.poll(() => asked.at(-1)).toMatch(/company=(&|$)/);
  await page.reload();
  await expect(page.getByRole("button", { name: "Company: Unassigned" })).toBeVisible();
});

test("the company card's menu leads to the Companies page, and a company without invoices says so", async ({ page }) => {
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await page.getByRole("menuitem", { name: "Manage companies" }).click();
  await expect(page.getByRole("heading", { name: "Companies", exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Other GmbH" })).toBeVisible();
});

test("without the company list the invoices still open, unfiltered", async ({ page, request }) => {
  await mock(request, { "GET /invoices/companies": { __status: 404, error: "No such route." } });
  await page.goto("/invoices/");
  await expect(page.getByRole("link", { name: "X-2026-AR-21001" })).toBeVisible();
});

test("the Companies page saves the list with the typed invoice prefixes, and a refused list shows its reasons", async ({ page, request }) => {
  await mock(request, {
    "PUT /invoices/companies": { __status: 400, error: "x", problems: ["Muster Bau GmbH (12C) and Other GmbH (12) claim the same invoices."] },
  });
  await page.goto("/invoices/companies/edit/?code=OT");
  await page.getByLabel("Invoices (number prefix, plant:N or *)").fill("12, plant:9");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("claim the same invoices")).toBeVisible();
  const put = (await calls(request)).filter((c: { method: string; path: string }) => c.method === "PUT" && c.path === "/invoices/companies");
  expect(put.at(-1)!.body[1].match).toEqual(["12", "plant:9"]);
  await expect(page.getByLabel("Invoices (number prefix, plant:N or *)")).toHaveValue("12, plant:9");
  expect(put.at(-1)!.body[1]).not.toHaveProperty("matchText");
});

test("the Layout page sends only the changed fixed text", async ({ page, request }) => {
  await mock(request, { "GET /invoices/layout": layout, "PUT /invoices/layout/texts": { ...layout, backup: "mb.20261206-140000.bak.docx" } });
  await page.goto("/invoices/layout/");
  await expect(page.getByRole("heading", { name: "Letterhead of Muster Bau GmbH" })).toBeVisible();
  await page.getByLabel("Footer 1 text footer1/0/1").fill("IBAN DE99 9999");
  await page.getByRole("button", { name: "Save 1 text" }).click();
  await expect(page.getByText("The previous letterhead is kept as mb.20261206-140000.bak.docx.")).toBeVisible();
  const put = (await calls(request)).find((c: { path: string }) => c.path === "/invoices/layout/texts");
  expect(put!.body).toEqual({ "footer1/0/1": "IBAN DE99 9999" });
});

test("the PDF tab prints the draft on screen without saving it", async ({ page, request }) => {
  await mock(request, {
    "POST /p2plus/preview?no=X-2026-AR-21001&keep=1": { __status: 422, error: "The layout of company MB is missing: layout/mb.docx." },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByLabel("Initials after the date").fill("abc");
  await page.getByRole("tab", { name: "PDF (unsaved)" }).click();
  await expect(page.getByText("The layout of company MB is missing")).toBeVisible();
  const sent = await calls(request);
  expect(sent.some((c: { method: string; path: string }) => c.method === "PUT" && c.path === "/p2plus/draft")).toBe(false);
  expect(sent.find((c: { path: string }) => c.path === "/p2plus/preview")!.body.initials).toBe("abc");
});

test("an invoice no company claims says it cannot be printed", async ({ page, request }) => {
  await mock(request, {
    "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], company: null, companyProblem: "No company issues invoice 12C21001." },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByText("No company issues invoice 12C21001. The invoice cannot be printed")).toBeVisible();
});

test("a company that claims no invoices yet says how to give it some", async ({ page, request }) => {
  const empty = {
    code: "EG",
    name: "Empty GmbH",
    match: [],
    connectors: ["p2plus"],
    seller: { "BT-27": "Empty GmbH" },
    layout: "",
    layoutFound: false,
    problems: [],
  };
  await mock(request, { "GET /invoices/companies": { ...companies, companies: [...companies.companies, empty] } });
  await page.goto("/invoices/");
  await page.getByRole("button", { name: "Company: Muster Bau GmbH" }).click();
  await page.getByRole("menuitemradio", { name: "Empty GmbH" }).click();
  await expect(page.getByText("No P2Plus invoices belong to Empty GmbH yet.")).toBeVisible();
});

test("the editor uses only the P2Plus invoice date and shows no posting date", async ({ page }) => {
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await expect(page.getByLabel("Invoice date", { exact: true }).first()).toHaveValue(/10\.03\.2026|2026-03-10/);
  await expect(page.locator(".editor-fact").filter({ hasText: "Posting date" })).toHaveCount(0);
  await expect(page.locator(".editor-fact").filter({ hasText: "Invoice date in P2Plus" })).toHaveCount(0);
});

test("the BT fields are shown on demand, mandatory ones by level, and follow the draft", async ({ page, request }) => {
  const violations = await watchCsp(page);
  const terms = [
    bt("BT-2", "always", "2026-03-10"),
    bt("BT-9", "always", ""),
    bt("BT-10", "xrechnung", ""),
    bt("BT-13", "optional", ""),
    bt("BT-27", "always", "Muster Bau GmbH", { source: "companies" }),
    bt("BT-112", "always", "1302736.74", { source: "calculated" }),
  ];
  await mock(request, { "POST /p2plus/terms": { terms }, "POST /p2plus/recalculate": draft });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const button = page.getByRole("button", { name: "Show BT fields" });
  await expect(button).toBeVisible();
  await expect(page.locator(".bt-tag")).toHaveCount(0);
  expect((await calls(request)).filter((c) => c.path === "/p2plus/terms")).toHaveLength(0);
  await button.click();
  const main = page.locator(".editor-panel");
  await expect(main.getByText(isTag("BT-2"))).toHaveClass("bt-tag bt-always");
  await expect(main.getByText(isTag("BT-9"))).toHaveClass("bt-tag bt-always bt-missing");
  await expect(main.getByText(isTag("BT-10"))).toHaveClass("bt-tag bt-xrechnung bt-missing");
  await expect(main.getByText(isTag("BT-13"))).toHaveClass("bt-tag bt-optional");
  const other = page.getByRole("region", { name: "Other BT fields" });
  await expect(other.getByRole("row", { name: /BT-112 .*1\.302\.736,74 Calculated/ })).toBeVisible();
  await expect(other.getByRole("row", { name: /BT-27 .*Muster Bau GmbH Companies/ })).toBeVisible();
  await mock(request, { "POST /p2plus/terms": { terms: terms.map((one) => (one.term === "BT-9" ? bt("BT-9", "always", "2026-04-10") : one)) } });
  await page.getByLabel(/^Payment due/).fill("10.04.2026");
  await page.getByLabel(/^Payment due/).press("Enter");
  await expect(main.getByText(isTag("BT-9"))).toHaveClass("bt-tag bt-always");
  const sent = (await calls(request)).filter((c) => c.path === "/p2plus/terms");
  expect(sent[sent.length - 1].body.dueDate).toBe("2026-04-10");
  await page.reload();
  await page.getByRole("button", { name: "Hide BT fields" }).click();
  await expect(page.locator(".bt-tag")).toHaveCount(0);
  expect(violations).toEqual([]);
});

test("the remark is saved with its bold words and the P2Plus value date goes into the payment due field", async ({ page, request }) => {
  const opened = { printed: { ...printed, valueDate: "2026-04-09" }, draft: { ...draft, dueDate: "2026-04-01" } };
  await mock(request, { "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], ...opened }, "POST /p2plus/recalculate": draft });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  const hint = page.getByText("Value date in P2Plus: 09.04.2026");
  await expect(page.getByLabel(/^Payment due/)).toHaveValue("01.04.2026");
  await expect(hint).toBeVisible();
  await page.getByRole("button", { name: "Use it" }).click();
  await expect(page.getByLabel(/^Payment due/)).toHaveValue("09.04.2026");
  await expect(hint).toHaveCount(0);

  const area = page.getByRole("region", { name: "Remark" });
  const text = area.getByRole("textbox");
  await text.fill("The rest of 5,00 EUR is due");
  await text.evaluate((e: HTMLTextAreaElement) => e.setSelectionRange(12, 20));
  await area.getByRole("button", { name: "Bold" }).click();
  await expect(text).toHaveValue("The rest of **5,00 EUR** is due");
  await page.getByRole("button", { name: /^Save/ }).click();
  await expect.poll(async () => (await calls(request)).filter((c) => c.method === "PUT").length).toBeGreaterThan(0);
  const saved = (await calls(request)).filter((c) => c.method === "PUT").at(-1)!;
  expect([saved.body.remark, saved.body.dueDate]).toEqual(["The rest of **5,00 EUR** is due", "2026-04-09"]);
});

test("the references, the period and the customer contact name their BT fields", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/terms": { terms: [bt("BT-72", "optional", ""), bt("BT-73", "optional", "")] } });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  await headerNamesItsTerms(page);
  await expect(page.getByRole("region", { name: "Other BT fields" })).toHaveCount(0);
});

test("without an answer about the BT fields the form stays usable", async ({ page, request }) => {
  await mock(request, { "POST /p2plus/terms": { __status: 500, error: "Broken." }, "POST /p2plus/recalculate": draft });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  await expect(page.getByText("The service did not say which fields are mandatory", { exact: false })).toBeVisible();
  await expect(page.locator(".bt-missing")).toHaveCount(2);
  await page.getByLabel(/^Title/).fill("Neu");
  await expect(page.getByRole("button", { name: "Save" })).toBeEnabled();
});

test("a correction names the corrected invoice as BT-25 and BT-26", async ({ page, request }) => {
  const correction = { ...printed, kind: "correction", correctedInvoiceNo: "12C20001", correctedInvoiceDate: "2025-12-01" };
  await mock(request, {
    "GET /p2plus/invoice": { ...open["GET /p2plus/invoice"], printed: correction },
    "POST /p2plus/terms": { terms: [bt("BT-25", "always", "12C20001"), bt("BT-26", "optional", "2025-12-01")] },
  });
  await page.goto("/invoices/p2plus/?no=X-2026-AR-21001");
  await page.getByRole("button", { name: "Show BT fields" }).click();
  const fact = page.locator(".editor-fact", { hasText: "Corrects invoice" });
  await expect(fact.locator(".bt-tag")).toHaveText(["BT-25 *", "BT-26"]);
});