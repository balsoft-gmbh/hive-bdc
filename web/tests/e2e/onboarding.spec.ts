import { expect, test, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { connectionKinds, freshConfig, licensed, noLicence, targets } from "./fixtures-setup";
import { calls, mock, noSideScroll, onePrimaryAtMost } from "./helpers";

// The onboarding wizard on the Windows service (design 2026-12-08-onboarding-wizard.md): sign-in, the invoice database,
// a folder, the companies and the test print; afterwards the same forms on the Service, Connections, Outbound and
// Users and roles pages, editable by an Administrator and read-only for everyone else.

const TENANT = "7f3c2a10-1b2c-4d5e-8f90-a1b2c3d4e5f6";
const CLIENT = "0d1e2f30-4a5b-4c6d-9e8f-102132435465";
const ROLES = [
  { value: "Administrator", displayName: "Administrator", description: "" },
  { value: "FinanceManager", displayName: "Finance manager", description: "" },
  { value: "FinanceUser", displayName: "Finance user", description: "" },
  { value: "Viewer", displayName: "Viewer", description: "" },
];
const REDIRECTS = ["http://127.0.0.1/signin", "http://localhost/signin"];

const me = (over: Record<string, unknown>) => ({
  name: "Anna Weber", roles: ["Administrator"], canRetry: true, canChange: true, version: "1.16.0", mode: "service", signIn: "entra",
  features: { instance: true, invoices: true }, ...over,
});
const admin = me({});
const local = me({ name: "EXAMPLE\\svc", roles: [], canRetry: false, canChange: false, signIn: "local" });
const viewer = me({ name: "Vera Viewer", roles: ["Viewer"], canRetry: false, canChange: false });

const signInState = (over: Record<string, unknown> = {}) => ({ tenantId: "", clientId: "", active: false, canEdit: true, redirectUris: REDIRECTS, roles: ROLES, ...over });

const database = { id: "p2plus-database", kind: "sqlserver", settings: { Server: "sql01", Database: "Invoices", UserName: "reader", TrustServerCertificate: "false" }, hasSecret: true };
const dbConfig = (companies = 0) => ({ ...freshConfig(), version: "v2", connections: [database], p2plus: { connection: "p2plus-database", signIn: true, companies, readingCompanies: companies } });

const kinds = () => {
  const k = connectionKinds();
  k.kinds.push({
    kind: "sqlserver", name: "Invoice database (SQL Server)", description: "Read invoices from SQL Server with a read-only login.",
    secretLabel: "Password", secretHint: "Stored encrypted on this machine and never shown again.",
    settings: [
      { key: "Server", label: "Server", required: true, hint: "" },
      { key: "Database", label: "Database", required: true, hint: "" },
      { key: "UserName", label: "SQL login", required: true, hint: "" },
      { key: "TrustServerCertificate", label: "Trust the server certificate", required: false, hint: "" },
    ],
  });
  return k;
};

async function section(page: Page, name: string) {
  await expect(page.getByRole("heading", { level: 2, name, exact: true })).toBeVisible();
}

test.beforeEach(async ({ request }) => {
  await request.post("/__mock/reset");
  await mock(request, { "GET /targets": targets(), "GET /connections/kinds": kinds(), "POST /config": { ok: true } });
});

test("sign-in opens before the licence on a fresh machine, checks the tenant and turns sign-in on", async ({ page, request }) => {
  await mock(request, {
    "GET /me": local, "GET /status": noLicence(), "GET /config": freshConfig(), "GET /setup/sign-in": signInState(),
    "POST /setup/sign-in/check": { ok: true, code: "signInTenantOk" }, "PUT /setup/sign-in": { ok: true, code: "signInSaved", active: true },
  });
  await page.goto("/setup/?step=2");
  await section(page, "Microsoft Entra sign-in");
  await expect(page.getByText("Until sign-in is on, everyone at this machine can change the settings.")).toBeVisible();
  for (const uri of REDIRECTS) await expect(page.getByRole("button", { name: `Copy the redirect URI ${uri}` })).toBeVisible();
  for (const role of ["Administrator", "Finance manager", "Finance user", "Viewer"]) await expect(page.locator(".setup-roles")).toContainText(role);
  await page.getByLabel("Tenant ID").fill(TENANT);
  await page.getByLabel("Application (client) ID").fill(CLIENT);
  await page.getByRole("button", { name: "Check tenant" }).click();
  await expect(page.getByText("Microsoft Entra knows this tenant.")).toBeVisible();
  await page.getByRole("button", { name: "Save and turn on sign-in" }).click();
  await expect(page.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/signin?return=%2Fsetup%2F%3Fstep%3D2");
  expect(await calls(request)).toEqual([
    { method: "POST", path: "/setup/sign-in/check", body: { tenantId: TENANT } },
    { method: "PUT", path: "/setup/sign-in", body: { tenantId: TENANT, clientId: CLIENT } },
  ]);
  await onePrimaryAtMost(page);
});

test("a console address with a certificate of this machine is checked, sent with the save, and changes the redirect URI for IT", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": freshConfig(), "GET /setup/sign-in": signInState({ tenantId: TENANT, clientId: CLIENT, active: true }),
    "GET /setup/certificates": [{ thumbprint: "AB12", subject: "CN=bdc.example.test", dnsNames: ["bdc.example.test"], expires: "2027-12-01T00:00:00Z" }],
    "POST /setup/console/check": { ok: true, code: "consoleOk" }, "PUT /setup/sign-in": { ok: true, code: "signInSaved", active: true },
  });
  await page.goto("/setup/?step=2");
  await section(page, "Console address");
  await expect(page.getByRole("combobox", { name: "Certificate" })).toBeDisabled();
  await page.getByRole("textbox", { name: "Console address" }).fill("https://bdc.example.test:5443/");
  await page.getByRole("combobox", { name: "Certificate" }).selectOption("AB12");
  await expect(page.getByRole("button", { name: "Copy the redirect URI https://bdc.example.test:5443/signin" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Copy the redirect URI http://127.0.0.1/signin" })).toHaveCount(0);
  await page.getByRole("button", { name: "Check address" }).click();
  await expect(page.getByText("The certificate covers this name and is valid.")).toBeVisible();
  await expect(page.getByText("The new address takes effect when the service restarts.")).toBeVisible();
  await page.getByRole("button", { name: "Save and turn on sign-in" }).click();
  const network = { address: "https://bdc.example.test:5443", certificateThumbprint: "AB12" };
  expect(await calls(request)).toEqual([
    { method: "POST", path: "/setup/console/check", body: network },
    { method: "PUT", path: "/setup/sign-in", body: { tenantId: TENANT, clientId: CLIENT, ...network } },
  ]);
});

test("a tenant Entra does not know is named and nothing turns on", async ({ page, request }) => {
  await mock(request, {
    "GET /me": local, "GET /status": licensed(), "GET /config": freshConfig(), "GET /setup/sign-in": signInState(),
    "PUT /setup/sign-in": { __status: 400, ok: false, code: "signInTenantUnknown" },
  });
  await page.goto("/setup/?step=2");
  await page.getByLabel("Tenant ID").fill(TENANT);
  await page.getByLabel("Application (client) ID").fill(CLIENT);
  await page.getByRole("button", { name: "Save and turn on sign-in" }).click();
  await expect(page.getByText(`Microsoft Entra does not know tenant ${TENANT}.`)).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in" })).toHaveCount(0);
});

test("the invoice database is tested read-only, warns about a login that can write, and is saved", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": freshConfig(),
    "POST /setup/check-database": { ok: true, code: "dbOk", invoices: 29083, canWrite: true, certificate: false },
    "POST /setup/database": { ok: true, code: "dbSaved" }, "GET /invoices/companies": { companies: [] },
  });
  await page.goto("/setup/");
  await section(page, "Invoice database");
  await expect(page.getByRole("radio", { name: /Invoice database \(P2Plus\)/ })).toBeChecked();
  await page.getByRole("textbox", { name: "Server" }).fill("sql01\\P2PLUS");
  await page.getByLabel("Database", { exact: true }).fill("Invoices");
  await page.getByLabel("SQL login").fill("reader");
  await page.getByLabel("Password").fill("pw-example");
  await page.getByRole("button", { name: "Test connection" }).click();
  await expect(page.getByText("Connected. The database has 29,083 invoices.")).toBeVisible();
  await expect(page.getByText("This login may change the invoices.", { exact: false })).toBeVisible();
  await mock(request, { "GET /config": dbConfig() });
  await page.getByRole("button", { name: "Save the database" }).click();
  await expect(page).toHaveURL(/\/setup\/\?step=4$/);
  await section(page, "Companies");
  await expect(page.getByText("No company reads the invoice database yet.", { exact: false })).toBeVisible();
  const sent = await calls(request);
  const body = { server: "sql01\\P2PLUS", database: "Invoices", userName: "reader", password: "pw-example", trustServerCertificate: false };
  expect(sent).toEqual([
    { method: "POST", path: "/setup/check-database", body },
    { method: "POST", path: "/setup/database", body },
  ]);
});

test("a refused certificate names the switch and its risk", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(),
    "POST /setup/check-database": { ok: false, code: "dbCertificate", invoices: 0, canWrite: false, certificate: true },
  });
  await page.goto("/setup/?step=3");
  await expect(page.getByText("A password is stored. Leave it empty to keep it.")).toBeVisible();
  await page.getByRole("button", { name: "Test connection" }).click();
  await expect(page.getByText("turn on Trust the server certificate", { exact: false })).toBeVisible();
  await page.getByText("Trust the server certificate", { exact: true }).click();
  await expect(page.getByText("Hive BDC no longer checks who answers", { exact: false })).toBeVisible();
});

test("a folder is checked as the service account and saved as the input of each company", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": freshConfig(),
    "POST /setup/check-folder": {
      ok: true, code: "folderOk", account: "NT AUTHORITY\\SYSTEM", path: "D:\\Exports",
      files: [{ name: "RE-7.xml", size: 2048, modified: "2026-12-07T08:00:00Z" }],
    },
  });
  await page.goto("/setup/");
  await page.getByRole("radio", { name: /^Folder/ }).check();
  await section(page, "Folder");
  await page.getByRole("textbox", { name: "Folder or share" }).fill("D:\\Exports");
  await page.getByLabel("Companies").fill("1000, DEMF");
  await page.getByRole("button", { name: "Check folder" }).click();
  await expect(page.getByText("Hive BDC can read and write this folder.")).toBeVisible();
  await expect(page.getByText("Checked as NT AUTHORITY\\SYSTEM.")).toBeVisible();
  await expect(page.locator(".setup-files code")).toHaveText("RE-7.xml");
  await page.getByRole("button", { name: "Save the folder" }).click();
  const saved = (await calls(request)).find((c) => c.path === "/config");
  const companies = saved!.body.documentTypes[0].companies;
  expect(companies.map((c: any) => [c.dataAreaId, c.input, c.source])).toEqual([
    ["1000", "D:\\Exports", undefined],
    ["DEMF", "D:\\Exports", undefined],
  ]);
});

test("the companies of the database open on the Companies and Layout pages, and the test run prints the newest invoice", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1),
    "GET /invoices/companies": { companies: [{ code: "MB", name: "Muster Bau GmbH", connectors: ["p2plus"], numberPattern: "", layoutFound: true }] },
    "GET /invoices?top=1&q=P2Plus": [{ invoiceNo: "21001", numberPrinted: "X-2026-AR-21001", source: "p2plus" }],
    "GET /p2plus/invoice?no=21001": { draft: { positions: [] } },
    "POST /p2plus/preview?no=21001&keep=1": { id: "k1", warnings: [] },
    "GET /invoices/preview?id=k1": { pdf: true },
  });
  await page.goto("/setup/?step=4");
  await expect(page.locator(".setup-company-list")).toContainText("Muster Bau GmbH");
  await expect(page.locator(".setup-company-list")).toContainText("Reads the database");
  await expect(page.getByRole("link", { name: "Edit" })).toHaveAttribute("href", "/invoices/companies/edit/?code=MB");
  await page.getByRole("link", { name: "Next" }).click();
  await expect(page).toHaveURL(/step=6$/);
  await page.getByRole("button", { name: "Open and print" }).click();
  await expect(page.getByText("Invoice X-2026-AR-21001 is printed.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Open the invoice" })).toHaveAttribute("href", "/invoices/p2plus/?no=21001");
});

test("an Administrator changes the sign-in on the Service page; a viewer sees it read-only", async ({ page, request }) => {
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /setup/sign-in": signInState({ tenantId: TENANT, clientId: CLIENT, active: true }) });
  await page.goto("/service/?tab=signin");
  await expect(page.getByText(`Sign-in is on for tenant ${TENANT}.`)).toBeVisible();
  await expect(page.getByLabel("Tenant ID")).toBeEnabled();
  await expect(page.getByRole("button", { name: "Save and turn on sign-in" })).toBeVisible();

  await mock(request, { "GET /me": viewer, "GET /setup/sign-in": signInState({ tenantId: TENANT, clientId: CLIENT, active: true, canEdit: false }) });
  await page.goto("/service/?tab=signin");
  await expect(page.getByText("Sign-in is on. Only an Administrator changes it.")).toBeVisible();
  await expect(page.getByLabel("Tenant ID")).toBeDisabled();
  await expect(page.getByRole("button", { name: "Save and turn on sign-in" })).toHaveCount(0);
});

test("the invoice database shows on the Connections page as used by the invoice pages; a viewer cannot change it", async ({ page, request }) => {
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": { ...dbConfig(1), setupOpen: false, paused: false } });
  await page.goto("/connections/");
  const row = page.getByRole("row", { name: /p2plus-database/ });
  await expect(row).toContainText("Invoice database (SQL Server)");
  await expect(row).toContainText("1");
  await expect(page.getByRole("button", { name: /New connection/ })).toBeVisible();
  await mock(request, { "GET /me": viewer });
  await page.goto("/connections/");
  await expect(page.getByRole("row", { name: /p2plus-database/ })).toBeVisible();
  await expect(page.getByRole("button", { name: /New connection/ })).toHaveCount(0);
});

test("a folder source shows under Outbound, editable for an Administrator and read-only for a viewer", async ({ page, request }) => {
  const c = freshConfig();
  c.setupOpen = false;
  c.paused = false;
  c.documentTypes[0].companies = [
    { dataAreaId: "1000", input: "D:\\Exports", inputFormat: "Json", output: "", enabled: true, mail: false, sharePoint: { enabled: false, siteUrl: "", library: "", folder: "", fields: {} }, targets: [] },
  ];
  const type = c.documentTypes[0].id;
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": c, "GET /setup/identity": { inputRoot: "C:\\HiveBDC\\in" } });
  await page.goto(`/outbound/type/?id=${type}&company=1000&tab=from`);
  await expect(page.getByRole("radio", { name: /^Folder/ })).toBeChecked();
  await expect(page.getByRole("textbox", { name: "Folder or share" })).toHaveValue("D:\\Exports");
  await expect(page.getByRole("button", { name: "Check folder" })).toBeVisible();
  await mock(request, { "GET /me": viewer });
  await page.goto(`/outbound/type/?id=${type}&company=1000&tab=from`);
  await expect(page.getByRole("textbox", { name: "Folder or share" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Check folder" })).toHaveCount(0);
});

const people = {
  mode: "entra", needsConsent: false, canEdit: false, roles: ROLES.map((r) => r.value),
  people: [{ id: "u1", name: "Eva Muster", mail: "eva@example.test", roles: [{ role: "FinanceUser" }] }],
};
// Without sign-in the roles name Windows accounts and are edited here.
const accounts = { ...people, mode: "local", canEdit: true, people: [{ id: "EXAMPLE\\eva", name: "Eva Muster", mail: "", roles: [{ role: "FinanceUser" }] }] };

test("Users and roles asks for consent first", async ({ page, request }) => {
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": { mode: "entra", needsConsent: true, consentUrl: "/signin/graph?return=%2Fusers%2F", roles: [] } });
  await page.goto("/users/");
  await expect(page.getByRole("link", { name: "Allow access" })).toHaveAttribute("href", "/signin/graph?return=%2Fusers%2F");
});

test("without sign-in roles are dragged onto people and saved once", async ({ page, request }) => {
  await mock(request, {
    "GET /me": local, "GET /status": licensed(), "GET /config": dbConfig(1),
    "GET /users": accounts, "DELETE /users/roles": { ok: true }, "POST /users/roles": { ok: true },
  });
  await page.goto("/users/");
  const list = page.getByRole("region", { name: /^People/ });
  await expect(list.getByRole("button", { name: /Eva Muster/ })).toContainText("Finance user");
  await expect(page.getByRole("heading", { name: "Eva Muster", exact: true })).toBeVisible();
  await expect(page.getByText("Make and save draft invoices")).toBeVisible();
  await expect(page.getByText("Roles are managed in Microsoft Entra", { exact: false })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Save" })).toBeDisabled();

  const palette = page.getByRole("region", { name: "Roles to give" });
  await palette.locator(".role-source strong").filter({ hasText: "Finance manager" }).dragTo(page.getByRole("list", { name: "Drop a role on Eva Muster" }));
  await expect(page.getByRole("region", { name: "Roles of Eva Muster" }).getByText("Finance manager")).toBeVisible();
  await page.getByRole("button", { name: "Take Finance user from Eva Muster" }).click();
  await expect(page.getByText("Taken away on Save")).toBeVisible();

  await page.getByLabel("Windows account").fill("EXAMPLE\\max");
  await page.getByRole("button", { name: "Add EXAMPLE\\max" }).click();
  const max = list.locator(".user-row").filter({ hasText: "EXAMPLE\\max" });
  await expect(max).toContainText("No role");
  await list.getByRole("button", { name: /Eva Muster/ }).click();
  await palette.locator(".role-source strong").filter({ hasText: "Viewer" }).dragTo(max);
  await expect(max).toContainText("Viewer");
  await expect(page.getByText("3 changes not saved")).toBeVisible();
  expect((await calls(request)).filter((c) => c.method !== "GET")).toEqual([]);

  const deletes: string[] = [];
  page.on("request", (r) => r.method() === "DELETE" && deletes.push(new URL(r.url()).search));
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("The changes are saved.")).toBeVisible();
  const sent = (await calls(request)).filter((c) => c.method !== "GET");
  expect(deletes).toEqual(["?account=EXAMPLE%5Ceva&role=FinanceUser"]);
  expect(sent.filter((c) => c.method === "POST").map((c) => c.body)).toEqual([
    { account: "EXAMPLE\\eva", role: "FinanceManager" },
    { account: "EXAMPLE\\max", role: "Viewer" },
  ]);
});

test("the members of a group are listed with the role they have through it", async ({ page, request }) => {
  const group = { id: "g1", name: "Accounting", mail: "", group: true, roles: [{ role: "Viewer" }] };
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1),
    "GET /users": { ...people, people: [
      { id: "u1", name: "Eva Muster", mail: "eva@example.test", roles: [{ role: "FinanceUser", groups: [] }, { role: "Viewer", groups: ["Accounting", "Office"] }] },
      group,
      { ...group, id: "g2", name: "Hidden", membersUnread: true },
    ] },
  });
  await page.goto("/users/");
  const roles = page.getByRole("region", { name: "Roles of Eva Muster" });
  await expect(roles.locator(".role-chip")).toHaveText(["Finance user", "Viewerthrough group Accounting, Office"]);
  const list = page.getByRole("region", { name: /^People/ });
  await list.getByRole("button", { name: /Accounting/ }).click();
  await expect(page.getByText("Every direct member has the roles of this group", { exact: false })).toBeVisible();
  await list.getByRole("button", { name: /Hidden/ }).click();
  await expect(page.getByText("did not show the members of this group", { exact: false })).toBeVisible();
});

const COMPANIES = [{ code: "MB", name: "Muster Bau GmbH", color: "#1F6FB2" }, { code: "MH", name: "Muster Holding GmbH", color: "" }];
const withCompanies = {
  ...people, companies: COMPANIES,
  people: [
    { ...people.people[0], companies: null },
    { id: "u3", name: "Ada Admin", mail: "ada@example.test", roles: [{ role: "Administrator" }], companies: ["MH"] },
    { id: "g1", name: "Accounting", mail: "", group: true, roles: [{ role: "Viewer" }], companies: null },
  ],
};

test("with Entra roles companies are still dragged onto a person, also onto one found by search, and saved", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": withCompanies, "PUT /users/companies": { ok: true },
    "GET /users/search?q=Max": [{ id: "u2", name: "Max Kaufmann", mail: "max@example.test" }],
  });
  await page.goto("/users/");
  const list = page.getByRole("region", { name: /^People/ });
  const eva = list.locator(".user-row").filter({ hasText: "Eva Muster" });
  await expect(eva).toContainText("All companies");
  const sees = page.getByRole("list", { name: "Drop a company on Eva Muster" });
  await expect(sees).toContainText("All companies");

  const palette = page.getByRole("region", { name: "Companies to give" });
  await palette.locator(".role-source").filter({ hasText: "Muster Holding GmbH" }).locator("strong").dragTo(sees);
  await expect(sees).toContainText("Muster Holding GmbH");
  await expect(sees).not.toContainText("All companies");
  await expect(eva).toContainText("MH");
  await page.getByRole("button", { name: "Take Muster Holding GmbH from Eva Muster" }).click();
  await expect(sees).toContainText("No company: this person sees no invoices.");
  await page.getByRole("button", { name: "Give All companies to Eva Muster" }).click();
  await expect(page.getByRole("region", { name: "Save the changes" })).toContainText("No changes");
  await palette.locator(".role-source").filter({ hasText: "Muster Bau GmbH" }).locator("strong").dragTo(eva);

  await page.getByLabel("Name or mail").fill("Max");
  await page.getByRole("button", { name: "Add Max Kaufmann" }).click();
  await expect(page.getByRole("button", { name: /^Give Viewer/ })).toHaveCount(0);
  await page.getByRole("button", { name: "Give Muster Holding GmbH to Max Kaufmann" }).click();
  await expect(page.getByText("2 changes not saved")).toBeVisible();
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("The changes are saved.")).toBeVisible();
  expect((await calls(request)).filter((c) => c.method !== "GET").map((c) => c.body)).toEqual([
    { principalId: "u1", name: "Eva Muster", companies: ["MB"] },
    { principalId: "u2", name: "Max Kaufmann", companies: ["MH"] },
  ]);
});

test("an administrator's companies wait for a smaller role, a group gets none, and every company is said on its own", async ({ page, request }) => {
  await mock(request, {
    "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": withCompanies, "PUT /users/companies": { ok: true },
  });
  await page.goto("/users/");
  const list = page.getByRole("region", { name: /^People/ });
  await expect(list.locator(".user-row").filter({ hasText: "Ada Admin" })).toContainText("All companies");
  await list.getByRole("button", { name: /Ada Admin/ }).click();
  await expect(page.getByText("An Administrator always sees all companies.", { exact: false })).toBeVisible();
  await list.getByRole("button", { name: /Accounting/ }).click();
  await expect(page.getByText("This is a group.", { exact: false })).toBeVisible();
  await expect(page.getByRole("region", { name: "Companies to give" })).toHaveCount(0);

  // The roles are managed in Entra; the companies are Hive BDC's own and stay editable.
  await list.getByRole("button", { name: /Ada Admin/ }).click();
  await expect(page.getByRole("button", { name: /^Give Viewer/ })).toHaveCount(0);
  await page.getByRole("button", { name: "Give All companies to Ada Admin" }).click();
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("The changes are saved.")).toBeVisible();
  expect((await calls(request)).filter((c) => c.method === "PUT").map((c) => c.body)).toEqual([{ principalId: "u3", name: "Ada Admin", all: true }]);
});

test("a refused company change says why", async ({ page, request }) => {
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": withCompanies });
  await page.route("**/api/users/companies", (route) => route.fulfill({ status: 400, contentType: "application/json", body: JSON.stringify({ code: "companyUnknown", error: "x" }) }));
  await page.goto("/users/");
  await page.getByRole("button", { name: "Give Muster Bau GmbH to Eva Muster" }).click();
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("1 changes were not saved: One of the companies no longer exists. Reload the page.")).toBeVisible();
});

test("Discard puts the roles back without a call", async ({ page, request }) => {
  await mock(request, { "GET /me": local, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": accounts });
  await page.goto("/users/");
  await page.getByRole("button", { name: "Take Finance user from Eva Muster" }).click();
  await expect(page.getByText("1 changes not saved")).toBeVisible();
  await page.getByRole("button", { name: "Discard" }).click();
  await expect(page.getByRole("region", { name: "Roles of Eva Muster" }).getByText("Finance user")).toBeVisible();
  expect((await calls(request)).filter((c) => c.method !== "GET")).toEqual([]);
});

test("an Administrator sees the roles of Entra with a note where they are changed, and a viewer has no such page", async ({ page, request }) => {
  await mock(request, { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": people });
  await page.goto("/users/");
  await expect(page.getByText("Roles are managed in Microsoft Entra and only shown here.", { exact: false })).toBeVisible();
  await expect(page.getByRole("region", { name: "Roles of Eva Muster" }).getByText("Finance user")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Eva Muster", exact: true })).toBeVisible();
  await expect(page.locator('.role-source[draggable="true"]')).toHaveCount(0);
  await expect(page.getByRole("button", { name: /^Take / })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
  await expect(page.getByLabel("Name or mail")).toHaveCount(0);
  await mock(request, { "GET /me": viewer });
  await page.goto("/");
  await expect(page.getByRole("link", { name: "Users and roles" })).toHaveCount(0);
});

test("without sign-in Users and roles edits the Windows accounts of the settings", async ({ page, request }) => {
  await mock(request, {
    "GET /me": local, "GET /status": licensed(), "GET /config": dbConfig(1), "POST /users/roles": { ok: true },
    "GET /users": { mode: "local", needsConsent: false, canEdit: true, roles: ROLES.map((r) => r.value), people: [] },
  });
  await page.goto("/users/");
  await expect(page.getByText("the roles name Windows accounts of this machine", { exact: false })).toBeVisible();
  await page.getByLabel("Windows account").fill("EXAMPLE\\eva");
  await page.getByRole("button", { name: "Add EXAMPLE\\eva" }).click();
  await expect(page.getByText("Windows account on this machine")).toBeVisible();
  await page.getByRole("button", { name: "Give Finance manager to EXAMPLE\\eva" }).click();
  await page.getByRole("button", { name: "Save" }).click();
  await expect.poll(async () => (await calls(request)).map((c) => c.body)).toContainEqual({ account: "EXAMPLE\\eva", role: "FinanceManager" });
});

const screens: { name: string; path: string; answers: Record<string, unknown> }[] = [
  { name: "sign-in", path: "/setup/?step=2", answers: { "GET /me": local, "GET /status": licensed(), "GET /config": freshConfig(), "GET /setup/sign-in": signInState() } },
  { name: "database", path: "/setup/?step=3", answers: { "GET /me": admin, "GET /status": licensed(), "GET /config": freshConfig() } },
  { name: "companies", path: "/setup/?step=4", answers: { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /invoices/companies": { companies: [{ code: "MB", name: "Muster Bau GmbH", connectors: ["p2plus"], numberPattern: "", layoutFound: true }] } } },
  { name: "test run", path: "/setup/?step=6", answers: { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1) } },
  { name: "users without sign-in", path: "/users/", answers: { "GET /me": local, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": accounts } },
  { name: "users", path: "/users/", answers: { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": people } },
  { name: "users with companies", path: "/users/", answers: { "GET /me": admin, "GET /status": licensed(), "GET /config": dbConfig(1), "GET /users": withCompanies } },
];

for (const theme of ["light", "dark"]) {
  for (const screen of screens) {
    test(`${screen.name} passes the accessibility check in the ${theme} theme and fits 390 px`, async ({ page, request }) => {
      await page.addInitScript((t) => localStorage.setItem("hivebdc-theme", t), theme);
      await mock(request, screen.answers);
      await page.goto(screen.path);
      await expect(page.locator("main h1").first()).toBeVisible();
      await expect(page.locator("main h2").first()).toBeVisible();
      const axe = new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa"]);
      const result = await (theme === "dark" ? axe.include("main") : axe).analyze();
      expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`)).toEqual([]);
      await page.setViewportSize({ width: 390, height: 844 });
      await noSideScroll(page);
    });
  }
}