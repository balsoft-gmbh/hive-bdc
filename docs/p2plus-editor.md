# Invoice editor

`HiveBDC --editor` makes, issues and keeps invoices in the browser, per company, in English or German.

- **Invoices made in Hive BDC** (source tag "Invoice"): a draft until it is issued; issuing takes the next number of
  the company's range and keeps the PDF, ZUGFeRD and XRechnung of that version.
- **P2Plus** is a connector of a company, not a page of its own. A company with the connector also lists the
  invoices of a P2Plus database (source tag "P2Plus"), and a clerk reworks them instead of in Word: positions on or
  off, text, quantity and unit price, the deducted earlier invoices with the payments typed against them, and totals
  checked against the amount P2Plus booked. P2Plus is only read.

Drafts, reworks and issued invoices are kept in a local SQLite file next to the service's other data. It needs the
licence feature `p2plus`.

## Run it

The invoices are part of the one Hive BDC console: Invoices under WORK, Companies and Layout under SET UP, next to
Overview, Outbound, Inbound, Connections and Service. On a server the Windows service serves that console when
`HiveBDC:Console:Enabled` is true (`HiveBDC:Console:Port`; without it the port of the address counts, else 5090; `HiveBDC:Console:Root` for another console
folder), on 127.0.0.1 only. To reach it from other computers set `HiveBDC:Console:Address` to its https address (for example `https://server.example.local`, or with `:5090` for another port than 443; the port is the console port) and `HiveBDC:Console:CertificateThumbprint` to a certificate with private key in the machine store (LocalMachine\My); the console then answers over HTTPS on every address, accepts that host name besides 127.0.0.1 and localhost, and needs Entra sign-in (without it, or with a wrong address or certificate, it logs the reason and stays on 127.0.0.1). Add `{address}/signin` as a redirect URI of the app registration. On the Windows service these settings, the Entra sign-in and the Windows accounts per role are set in the Hive BDC dashboard on the server (SET UP, Web console and Users and roles), which also opens the port in the Windows firewall; the console shows them read only (see "Console address and certificate"). The invoice pages show when the licence has the feature `p2plus`. With Entra sign-in the
app roles Viewer, Operator and Administrator decide on the instance pages as on an Azure instance; without sign-in the
instance pages are read only (every user of a terminal server shares 127.0.0.1) and changes stay in the dashboard.
`--settings <file.json>` adds a settings file on top of `appsettings.json`, and `HIVEBDC_DATA_DIR` moves the ledger,
drafts and endpoint file (a dev instance on a Mac).

`HiveBDC --editor` below runs the invoice pages alone, without the instance pages.

### My settings

Each user sets their language, time zone, date and number format (`de` 31.12.2026 and 1.234,56, `en` 31/12/2026 and
1,234.56, `iso` 2026-12-31 and 1234.56; by default the format of the language), theme and start page under "My settings"
in the account menu (`/account/`). A signed-in user's settings are kept on the server and follow them to every
browser: `PUT /api/me/settings`, any role, only their own record (`user-settings.db` next to the ledger; a table
`{prefix}UserSettings` on an Azure instance). Without sign-in the console cannot tell who sits at the browser, so the
settings stay in that browser and the page says so. The time zone moves times of events (issued, versions, checks, logs);
an invoice date never moves, and the number range period stays the invoice date. Date fields take 31.12.2026,
31/12/2026 and 2026-12-31 in every format.

```
HIVEBDC_P2PLUS_CONNECTION='Server=...;Database=...;User ID=...;Password=...' \
  HiveBDC --editor [--port 5090] [--console <web/out>] [--drafts <file.db>] [--settings <file.json>] [--reference <dir>]
```

then open `http://127.0.0.1:5090/invoices/` (old `/p2plus/...` bookmarks go on to the new pages).

- The connection is needed only when a company has the P2Plus connector. Set it up in the console under `/setup/`,
  step 3 "Where Hive BDC reads", tile "Invoice database (P2Plus)": server, database, SQL login and password, and
  "Trust the server certificate" (off by default). "Test connection" opens the database read-only, counts the
  invoices in `RECHNUNG` and warns when the login could write them. Save stores it as connection `p2plus-database` of
  kind `sqlserver` in `HiveBDC:Connections` (the password protected like every connection secret and never sent
  back) and names it in `HiveBDC:P2Plus:Connection`; the invoice pages use it at once, without a restart. The
  connection is always encrypted and opened with `ApplicationIntent=ReadOnly`; the login only needs `SELECT`.
- Older installs keep working: the environment variable `HIVEBDC_P2PLUS_CONNECTION` wins, then
  `HiveBDC:P2Plus:ConnectionString`, then the connection saved in the set-up. Keep a password out of the command line.
- The editor listens on 127.0.0.1 only and answers nothing from another address. Sign-in and roles: below. The Host header must be `127.0.0.1`, `localhost` or `[::1]` with the editor's
  port, so a web page that points its own name at 127.0.0.1 gets 403 "unknown host". A save, delete or recalculation
  that carries an `Origin` other than the editor's own gets 403 "foreign origin"; calls without an `Origin` (curl,
  scripts) are served.
- `--console` points at the web console's static export (`web/out` after `npm run build`); an install carries it
  in `console/`.
- `--drafts` defaults to `p2plus-drafts.db` next to the export ledger.
- `--settings` adds a JSON settings file (for example the companies below) on top of `appsettings.json`; the Companies page writes the company list back into it.
- `--reference` is a folder of earlier printed invoices as PDF, named `{invoice}.pdf` or `{invoice}.{version}.pdf`
  (`M-2026-AR-21001.sent.pdf`). The editor shows each as a "Last printed" tab.

## Invoices made in Hive BDC

"New invoice" on the list makes a draft of the chosen company: invoice, prepayment or correction. "Copy as new" on a
P2Plus invoice (its saved rework when there is one) or an issued invoice starts from that one; "Correction" on an
issued invoice starts a correction that names it (BT-25, BT-26).

- **Buyer:** typed, or for a company with the P2Plus connector taken from a P2Plus customer and then edited. The
  e-invoice needs the name and the two-letter country (BR-11); XRechnung also needs postcode and city (BR-DE-8,
  BR-DE-9). The street is optional. A correction should name the invoice it corrects (XRechnung warns, BR-DE-26), but
  the issue does not stop without it.
- **Draft:** saved any time; it prints ENTWURF where the number goes and can be deleted, since it has no number yet.
- **Issue:** checks the buyer, the positions, the company's print and the e-invoice (the same checks as above), then
  takes the next number and keeps the PDF, the ZUGFeRD file and, when nothing is missing for it, the XRechnung. With
  "E-invoice as" on XRechnung a missing field stops the issue and is named; with ZUGFeRD or no choice the XRechnung can
  follow later. Nothing is issued and no number is used when a check fails. For a company with the P2Plus connector the
  number must not exist in P2Plus; P2Plus down means no issue (503).
- **After issue** the invoice is read only. A mistake is put right with a correction invoice. A user with the role
  `Invoices.EditIssued` can change it with a reason; that keeps a new version with its own files, and the list of
  versions shows who changed what and why.
- **XRechnung after issue:** both downloads are always offered. When the XRechnung is not there yet, its button opens only
  the fields it still needs (BT-10, BT-49, and BT-42 or BT-43 when the contact has none); everything else stays locked.
  Hive BDC makes the file from the issued ZUGFeRD file plus these fields, so a company changed in the meantime does not get
  into it. PDF and ZUGFeRD stay as issued; the history keeps who added which values. It needs the role `Invoices.Issue`.

### Invoices from an Excel file

A company that keeps its monthly invoices in Excel gets an import (`Imports` of the company in the settings file; the
Companies page keeps it but does not edit it). "New invoice" then takes an .xlsx next to "Create", dropped or chosen,
while the kind is Invoice: every row becomes a draft with the number, buyer, date and amount of the row, as in a Word
mail merge. No empty draft is made for it.

```json
"Imports": [ {
  "Name": "Monthly charge", "FileName": "*Charge*", "Sheet": "Sheet1", "Title": "Rechnung", "Text": "Umlage {Month}",
  "Initials": "mus", "DueDays": 14, "PaymentTerms": "14 Tage netto", "MonthIsPeriod": true,
  "Layout": "layout/charge.docx",
  "Contact": { "Name": "Eva Muster", "Phone": "+49 1234 5678", "Email": "eva@example.test" },
  "Columns": { "Buyer": "Firma", "Street": "Adresse", "Postcode": "PLZ", "City": "Ort", "CustomerNo": "KundenNr",
    "NumberStart": "Beleg-Nr.", "Number": "laufende BelegNr", "Date": "Datum", "Month": "Monat", "VatRate": "Prozent",
    "Net": "Netto", "Vat": "Steuer", "VatNote": "Text 1", "BuyerVatNote": "Ihre USt-IdNr.", "SellerVatNote": "Unsere USt-IdNr." } } ]
```

- `Columns` names the heading of each value; `NumberStart`, `Month`, `Vat` and the three notes are optional. A named
  heading that the file lacks refuses the file. `Sheet` empty is the first sheet, `Layout` empty the company's.
- `Text` is the position: its first line the text, the others the description. `{Month}` is the row's month and
  `{column heading}` the row's value there, `{heading:N2}` as 1.234,50, `{heading:EUR}` with the euro sign and
  `{heading:date}` as a date. A line whose columns are all empty in the row is left out, an empty line stays. `Subject`
  takes the same placeholders and prints above the positions.
- `"Positions": [ { "Net": "Wert 1", "Text": "{Text 1}" }, ... ]` makes one position per amount column; a column without
  an amount gives none. Their sum must be the `Net` column, otherwise the row is an error.
- `Unit` is the unit of the positions ("Std."). With `"AskQuantity": true` the file has no quantity and the clerk types it
  in the draft: the amount of the file stays, the unit price follows from the quantity (two to eight decimals, so that
  quantity times price gives the amount), and the invoice is not issued before. A typed unit price releases the amount.
  Without it the quantity is 1.
- `VatRate` beside `Columns` is a fixed rate, for a file without such a column.
- The import is found by file name and headings. When several or none fit, the page asks.
- Only stored values are read, no formula is run. The file may hold 5,000 rows and 100 MB unpacked.
- Refused as a whole: a file that is no .xlsx or has a password, and one whose rows name another company's VAT ID.
- A row without an amount is skipped, and so is one with a word in the number column, such as "repaid", which the list
  gives as the reason. A row with an Excel error, an unreadable amount, date or VAT rate, a negative
  amount, an amount without a number, or a number that is twice in the file is listed as an error; the other rows
  become drafts. Rows with neither a customer number nor a street are helper rows and are ignored.
- VAT is calculated from the net amount and the rate; a different VAT in the file is a warning on the draft.
- At 0 %, the note "Steuerschuldnerschaft des Leistungsempfängers" makes it reverse charge (BT-151 AE), a note that
  starts with "Steuerfrei" makes it exempt (E) with the note as the reason (BT-120). Any other 0 %
  row needs its reason chosen before the issue. Reverse charge needs the buyer's VAT ID (BT-48); one typed by a clerk is
  kept per company and customer number and fills the next import.
- Reverse charge prints its note and both VAT IDs also when the row has no such text. The note is the exemption reason
  in the XML (BT-120). A printed line that names another VAT ID than BT-48 stops the issue.
- `PaymentTerms` is printed by `{{PaymentTerms}}` and written as BT-20. With `MonthIsPeriod` the row's month is the
  service period (BT-73, BT-74), from its first to its last day; a month that cannot be read is a warning.
- The same file again changes nothing. A draft whose row changed is replaced only on request, an issued invoice never.
- "Issue all" issues the drafts one after the other; a refused one stays a draft with its reason.
- The drafts and the file itself (table `import_files`) are saved together or not at all.
- Every uploaded file is kept. The button "Excel uploads" opens the document history with the Excel files of the company (see
  below); a click shows the invoices of one file, and the original file can be downloaded. In the invoice list the file name
  stands under the invoice number. A draft replaced by a newer file belongs to the newer upload.

### Created and changed

Every invoice shows who created and who last changed it, and when: in the list, on its page, and through the list search
(the part of the user name before the `@`). The service sets these values; a client cannot.

| Invoice | Created | Changed |
|---|---|---|
| Made here | the user and the time | the user of the last save, issue, change of an issued invoice, or XRechnung added later |
| From Excel | the user who uploaded the file | the same, and whoever replaced the draft with a newer file |
| From P2Plus | "Service", with P2Plus's own entry date (`INSDATE`), which usually has no time | the user who last saved it in Hive BDC; empty until then |

For drafts saved by a version that did not keep the user yet, only the time is shown.

### Document history

One page for everything that came in from another system, the newest first, with search, sorting and a filter on source, company,
result and user. The search asks the service, so it also finds entries older than the newest 500 of each kind.

| Source | One line | Time and user | A click opens |
|---|---|---|---|
| Excel | per dropped file, also a refused one with its reason | the upload and who uploaded it | the invoices of the file; nothing for a refused one |
| P2Plus | when an invoice is saved in Hive BDC for the first time, and again after its changes were discarded | that save and who saved it | the invoice |
| ERP, or the document system of an inbound flow | per document, with its newest step | that step, user "Service" | all steps of the document |

- P2Plus invoices are read live from its database, so nothing is imported before the first save.
- A file that is not an .xlsx or is larger than 5 MB is refused in the browser; the service never sees it and there is no line.
- Single edits of an invoice are not in the history; the invoice itself shows who changed it last.
- People with assigned companies see the lines of their companies only. The technical log on the Service page names documents of
  every company, so they cannot read it.
- The lines of Excel and P2Plus are in the table `imports` of the invoice database. At the start the service adds what was stored
  before the table existed: the kept files, without the counts of that time, and the saved P2Plus invoices. An invoice that had been
  saved more than once then says that time and user are those of the last save.

### Number range

Each company has a `NumberPattern`: `{yyyy}` or `{yy}`, optionally `{MM}`, and one counter `{n}` to `{nnnnnnnnn}`
(its width), around letters, digits and `- / . _`. Example: `B{yy}{MM}/{nn}` gives B2612/01, B2612/02, and starts
again at 01 in January 2027. The period is the invoice date. Numbers are gapless per company and period: they are
taken inside the issue's transaction, so a failed issue gives its number back. The Companies page shows the next
number. A number is unique inside its company; two companies can use the same one. Without a range a company can issue
only invoices that have their number from an Excel file. Such a number moves the counter up when it fits the range, and
a draft that holds one keeps it from being given to another invoice.

A database from version 1.16 or older, where a number was unique for all companies, is converted at the first start.
When that fails the old table stays and the invoice pages are off, with the reason in the log.

## Sign-in and roles

Without `HiveBDC:P2Plus:SignIn` the editor uses the Windows account Hive BDC runs as (local mode). With it, every page and
call needs an Entra ID sign-in, and the app roles of the token decide. On the console of the Windows service, set it up
under `/setup/`, step 2 "Sign-in": the tenant ID and the client ID, "Check tenant" asks Entra for the tenant's OpenID
metadata, and Save writes the section below and turns sign-in on at once. The step lists what IT enters in the app
registration, with copy buttons. The same form sits on the Service page under "Sign-in", where an Administrator
changes it later and everyone else reads it. Until sign-in is on, anyone at the machine can save it there (as local mode allows
every other change); once it is on, only a signed-in Administrator changes it. On Azure, App Service signs people in
and the step only says so.

```json
{ "HiveBDC": { "P2Plus": { "SignIn": { "TenantId": "<tenant id>", "ClientId": "<app id>" } } } }
```

| App role | May |
|---|---|
| `Invoices.Read` | open and search invoices, see the PDF (every other invoice role includes it) |
| `Invoices.Write` | make, change, save and delete drafts and reworks |
| `Invoices.Issue` | issue an invoice |
| `Invoices.EditIssued` | change an issued invoice, with a reason |
| `Companies.Manage` | change companies, number ranges and letterheads |

IT gives people one of four business roles; each is a bundle of the permissions above and of the instance roles. The
permission values keep working on their own, so a registration made before the business roles needs no change.

| Business role | Display name | Includes |
|---|---|---|
| `Administrator` | Administrator | everything |
| `FinanceManager` | Finance manager | `Invoices.Read`, `Invoices.Write`, `Invoices.Issue`, `Invoices.EditIssued` and `Operator` |
| `FinanceUser` | Finance user | `Invoices.Read` and `Invoices.Write`; drafts only, no issue |
| `Viewer` | Viewer | read only |

The sign-in step lists the four roles with their values for IT to create in the app registration.

- The app registration is a public client (no secret) with the redirect URIs `http://127.0.0.1/signin` and
  `http://localhost/signin` under "Mobile and desktop applications" (Entra ignores the port of a loopback address), the
  five app roles above and, for the console of the Windows service, `Viewer`, `Operator` and `Administrator`; users or groups get them
  under Enterprise applications. The editor signs in with the authorization code flow and PKCE, takes the id_token
  from the token endpoint and checks issuer, audience, tenant, expiry and nonce.
- The session is an HttpOnly cookie, kept in memory for 8 hours; a restart signs everyone out. "Sign out" in the
  account menu opens a page whose button ends it (only a POST signs out). The sign-in answer counts only in the
  browser that started it (a short-lived cookie holds its state).
- Local mode: `HiveBDC:P2Plus:Roles` names the account per role (`{ "Invoices.Issue": [ "DOMAIN\\user" ] }`); a role
  without a list is everyone's, except `Invoices.EditIssued`, which nobody has until someone is named. The account
  is the one Hive BDC runs as, not the person at the browser: under the Windows service every caller gets the
  service account's roles. Use Entra sign-in as soon as more than one person works with the invoices. With Entra
  sign-in the lists are ignored. A business role works here too (`{ "FinanceUser": [ "DOMAIN\\user" ] }`).

### Console address and certificate

Without a name on the network the console answers on 127.0.0.1 only. On the Windows service the dashboard's Web console page
sets it, run as administrator on the server: on or off, the port, the name on the network and a certificate from the
machine store (LocalMachine\My, with a private key), and the Entra tenant and client ID. **Check** tests the draft in
the service: the port is free (or the console's own), the name is reachable over https, the certificate has its
private key, is valid and covers the name, and Entra knows the tenant; a name without sign-in is refused. **Save and
restart** gives the service's own SID (`NT SERVICE\HiveBDC`) read access to the certificate's key, whatever account the
service logs on with (nothing is saved when that fails), saves, sets the inbound firewall rule "Hive BDC console" for the port on the domain profile (removed while
the console is not on the network), restarts the service and shows where the console answers, or why it did not start.
The page proposes port 443; a console that already runs keeps its port after an update. With port 443 the address has no port (`https://bdc.example.com/`), also in the redirect URI.
The page lists the redirect URIs to register: `{address}/signin` for the console and the two loopback ones, which the
dashboard's own sign-in on Users and roles uses. The console's sign-in step shows these settings read only.

### Users and roles

SET UP, "Users and roles" shows an Administrator who has which role. With Entra sign-in the roles are managed in Entra:
the page only shows them and names the place where IT changes them (Enterprise applications > the app > Users and groups),
and the service refuses a role change with 403 `rolesInEntra`, also from an Administrator. It reads them through
Microsoft Graph with the Administrator's own delegated token: the first visit asks for consent to `User.ReadBasic.All`,
`Application.Read.All` and `GroupMember.ReadBasic.All`, the account itself needs at least the Entra role Directory Readers, and nothing is stored but the token in the session. A changed role counts from the person's next
sign-in. The companies below are given on this page.

A role can be assigned to a group instead of a person. Entra then puts it into the sign-in of every **direct** member, and
roles from several groups add up. The page lists the group and its members, each role with "through" and the group's name.
Entra does not pass a role on to a group inside the group, and assigning groups to an app needs Microsoft Entra ID P1 or P2.
When Entra does not show a group's members (no consent, hidden membership), the group stands alone; its members sign in all the same.

Without sign-in the page edits `HiveBDC:P2Plus:Roles` by Windows account: a role is given or taken by dragging it or with its
button, and nothing changes until Save. On the Windows service that list is set in the dashboard (SET UP, Users and
roles) and the console shows it read only. With sign-in the dashboard's page signs the administrator in to Entra in the
browser and shows the roles read only as the console does, with the same read permissions.

### Companies of a person

On the same page an Administrator gives a person companies, by dragging them or with the plus button. Until the first one
is given the person sees every company. From then on the person sees only the companies listed, and no company when the
last one is taken away. Hive BDC keeps the choice in its own settings, because Entra has no place for it:

```json
{ "HiveBDC": { "P2Plus": { "CompanyAccess": { "entra:<tenant id>:<object id>": { "Name": "Eva Muster", "Companies": [ "MB" ] } } } } }
```

- The service checks every request. The list, the Companies page and the company card show only these companies. An
  invoice, PDF, e-invoice, draft, preview, attachment or letterhead of another company answers 404, the same as one that
  does not exist. P2Plus invoices no company claims are shown only to people who see every company.
- A change counts from the person's next click, without a new sign-in.
- Administrators always see every company. Companies given to one count once the person has a smaller role.
- Companies are given to people, never to groups. The members of a group with a role are listed one by one.
- A company that was deleted or got another code is gone for the person too; it never opens the others.
- With `Companies.Manage` a person with given companies changes those; adding a company or changing a code needs someone
  who sees all of them. The service keeps the companies the page did not show.
- History and the service pages of the document exchange show every company to everyone with `Viewer`.
- In local mode the key is `windows:<account>`, which is the account Hive BDC runs as.

## Languages

The editor speaks English and German. It starts in the browser's language (else English); the account menu
switches it, and the choice is kept per browser. Amounts and dates of invoices stay in German notation (1.234,56 and
06.12.2026) in both, as the invoice prints them. Service errors carry a code that the console shows in the chosen
language; a message without a translation shows the English text.

A new language is one file in `web/src/i18n/` typed `Messages` (the typecheck names every missing key, and
`tests/i18n.test.ts` checks the placeholders) and one line in `LANGUAGES` in `web/src/i18n/index.ts`.

## What it reads (P2Plus connector)

One invoice is RECHNUNG with its RECHNUNGPOS lines, the order (AUFTRAG), the bill-to address (RECHNUNGADR, else
ADRESSE), the company's debtor account (FIRMA), the representative (VERTRETER) and the clerk (PERSONAL) with their
addresses, the project (PROJEKT) and the serial numbers. Every statement is a parameterized `SELECT` that runs on
SQL Server 2014 (compatibility level 100), so no `STRING_AGG`, `OPENJSON` or `TRIM`.

The printed header follows the Word invoices P2Plus produced:

| Printed | Source |
|---|---|
| Invoice number | AOWERK + AOZIELGRP + AOPRODGRP + last 5 digits for AR invoices, else the type letter + last 4 |
| Order | `{AOWERK}-{AOZIELGRP}{AOPRODGRP}-{AUFTRAG}` of the order |
| Purchase order no. | IHREBESTELLUNG + " vom " + BESTELLDATUM |
| Your reference | IHRTEXT |
| Serial numbers | serial numbers of the order with STATUS other than 4, first and last and the count |
| Delivery or acceptance date | PROJEKT.AO_ISTABNAHME when it is on or before the invoice date, else RECHNUNG.TERMIN (Liefertermin) by the same rule; a later date is a plan, not a delivery |
| On-site contact | VERTRETER.NAME "Last, First" as "First Last", phone and mail of its address: the seller's person, not the customer's |

## The proposed rework

- **R1:** a line with article `ANZUST` deducts an earlier invoice. It is not shown under the positions and becomes a
  deduction block. It never counts as a position, also in a draft saved earlier, and the service refuses a save that
  marks one as a position.
- **R3:** the deduction lines are grouped by the invoice number their TEXT starts with
  (`M-2025-AR-10001 1 3000000.0`). A block carries that invoice's printed number, kind and date, and the summed net
  and VAT of its lines (the VAT stored per line, not recalculated per rate). A number P2Plus does not know marks
  the block as not found; it is never dropped.
- **R4:** payments are typed into a block by the clerk; P2Plus has no payment receipts.
- **R10:** remaining gross = included positions minus included deductions. More than 0.01 away from BRUTTO shows a
  warning; it does not stop saving.

Totals are recalculated by the service on every change (decimal, rounded half away from zero), never in the
browser.

## Position texts and added positions

- Every position has a long text, printed under it and written to the e-invoice as the line description (BT-154).
  It is proposed from the P2Plus TEXT of the position; when that is empty, from the newest saved rework of another
  invoice of the same order, matched by the position text. So a building description typed once comes back on the
  next invoice of that order. When neither has a text, it comes from the long text (TEXT) of the order position the
  invoice position was billed from (RECHNUNGPOS.AUFTRAGPOS to AUFTRAGPOS.POSITION).
- "Position" adds an empty line; "Add from order" adds one of the order's positions (AUFTRAGPOS) that is not on the
  invoice yet. Added lines are recalculated from quantity and price and can be removed again. A P2Plus position can
  only be left out, not removed; the service refuses a save that names a P2Plus position the invoice does not have.
- The PDF prints empty fields empty (the template's placeholders are for Word users only).
- A long text read from P2Plus keeps its line alignment and tab stops (Word 2003 XML in TEXT) and its blank lines;
  an edited line keeps the format of the line it replaces. The letterhead prints it line by line in that format.
- Initials after the invoice date ("14.04.2026/abc") and the two contacts (on site, contact person) are proposed
  from P2Plus and can be changed per invoice.

## Companies

An installation can issue invoices for several companies. Each company has a code, a name, its number range, its
seller data (the BT terms below), optionally its letterhead, and its connectors. With the connector `p2plus`, `Match`
says which P2Plus invoices are its own: a printed-number prefix such as `17C`, `plant:{AOWERK}`, or `*` for every
P2Plus invoice no other company claims.

```json
{ "HiveBDC": { "P2Plus": { "Companies": [ {
  "Code": "MB", "Name": "Company GmbH", "Connectors": [ "p2plus" ], "Match": [ "17C", "plant:12" ],
  "NumberPattern": "R{yyyy}-{nnnn}", "Layout": "layout/letterhead.docx",
  "Seller": { "BT-27": "Company GmbH", "BT-35": "Street 1", "BT-38": "12345", "BT-37": "City", "BT-40": "DE" } } ] } } }
```

`Layout` is a .docx below the folder of the settings file, given as a relative path; a rooted path, `..` or another
extension is refused when the companies are saved. Pictures of a letterhead are shown only as PNG, JPEG or GIF.

- The sidebar shows one card: the company card on every page of a console with invoices; the server card only
  where there are no invoices (Azure). The language is set under My settings. The company card switches the company, as in Hive ERP; its menu lists the companies,
  "Unassigned" (only while a company has the P2Plus connector) and "Manage companies". The invoice list shows the
  chosen company's invoices. "Unassigned" lists the P2Plus invoices no company claims; they cannot be printed or
  exported until a company claims them.
- A company without the connector never asks P2Plus: its list holds its own invoices, it issues while P2Plus is
  down, and the P2Plus routes refuse it (400). `Match` counts only with the connector.
- A settings file from before connectors has no `Connectors`: a company with match rules then has P2Plus, one
  without has none. The Companies page writes `Connectors` on the next save.
- The Companies page lists the companies (number range with the next number, letterhead, P2Plus, state); a click opens
  the edit page of one company (`/invoices/companies/edit/?code=X`), "New company" an empty one. Save sends the whole
  list with that company changed and writes it back into the `--settings` file (every other setting stays). The
  list has no version check: when two people save at the same time, the last save wins. Two
  companies that claim the same invoices (`17C` and `17`, two `*`, the same plant) are refused, on the page and at
  start: the editor does not start with such a list.
- An old settings file with only `Sellers` becomes one company per entry (`*` matches all, a plant its plant).

## Letterhead

`Layout` names a Word file (.docx), relative to the settings file and kept with the customer, never in this repo. The
print fills it and draws it with Hive BDC's own renderer; without a `Layout` the generic template stays, but once any
company has a letterhead, a company without one cannot print.

- Fields `{{Name}}` in body, header and footer; `{{Title:spaced}}` prints "S C H L U S S R E C H N U N G",
  `{{Name:upper}}` upper case, `{{Name:rich}}` the words between two `**` in bold, `{{Position.Description:paragraphs}}` one paragraph per line in its P2Plus format.
- Blocks are a paragraph or table row that holds only the marker: `{{#Positions}}...{{/Positions}}` repeats per item,
  `{{?Name}}...{{/Name}}` prints when the value or list is not empty, `{{^Name}}...{{/Name}}` when it is. Inside a
  repeat, `Positions.First`, `Positions.Last` and `Positions.NotLast` are set, so a separator row can sit between
  items only.
- Fields: ArchiveNo, Number, Title, DebtorNo, PostingDate, InvoiceDate, Initials, InvoiceDateInitials, ProjectNo,
  CustomerNo, OnSiteName/Phone/Email, ContactName/Phone/Email, Recipient, OrderNo, YourOrder, YourReference,
  CustomerOrderNo, ContractNo, TenderNo, PeriodStart, PeriodEnd, CustomerContactName/Phone/Email,
  SerialRange, DeliveryDate, AcceptanceDate, Subject, DueDate, Net, Vat, Gross, RemainingGross, SellerName, PaymentTerms, VatNote, BuyerVatNote, SellerVatNote. Lists:
  Positions (Position.No, .Number, .Title, .Description, .Quantity, .Unit, .UnitPrice, .QuantityText, .UnitPriceExact, .Net, .VatRate), VatRates
  (VatRate.Rate "19,0", .RateExact "19,00", .RateShort "19", .Net, .Vat), Deductions (Deduction.Ordinal, .Kind, .Number, .Date, .PaymentDate, .Net, .VatRate,
  .Vat, .Gross). Amounts and dates print the German way.
- Position.QuantityText is the quantity with its unit ("240 Stück") and empty for a quantity of 1 or less, so a row
  `{{Position.QuantityText}} x {{Position.UnitPriceExact}} EUR` inside `{{?Position.QuantityText}}...{{/Position.QuantityText}}`
  prints only for more than one. Position.UnitPriceExact has two to four decimals, the unit price of the e-invoice (BT-146).
- BuyerReference (BT-10), EInvoiceTo (BT-49, else the customer contact's e-mail BT-58) and EInvoiceFormat ("XRechnung" or
  "ZUGFeRD", as chosen on the draft; the PDF inside a ZUGFeRD file always says ZUGFeRD). These and the other references
  are empty unless typed, so a letterhead puts label and value inside `{{?Name}}...{{/Name}}`.
- PaidNet, PaidVat, PaidVatRate and PaidGross are the sum of the deductions that count, the "Summe bereits gezahlter
  Beträge" (BT-113). PaidVatRate is empty when the deductions have different rates.
- Remark is the clerk's text for below the remaining amount, `{{Remark:rich}}` with its bold words. A letterhead without it
  gives a warning above the PDF. DueDateUnlessRemark is the due date, empty when the remark names that date, for a payment
  line that would say it twice.
- A field the editor does not know prints empty and shows as a warning above the PDF; a block without its end, an
  element the renderer cannot draw (floating shapes, text boxes), a missing file or a missing invoice number, date or
  recipient stop the print with the reason.
- The Layout page shows the chosen company's images (logo, badges) and fixed texts. An image is replaced by a PNG or
  JPEG up to 2 MB, at the same size and place. A fixed text is one piece of a line between breaks and tabs, so changing
  it keeps the layout; field results such as page numbers and paragraphs with a field are not offered. The whole
  file can be downloaded, changed in Word and uploaded again (up to 20 MB; refused when the renderer cannot draw
  it). Every change keeps the previous file as `{name}.{yyyyMMdd-HHmmss}.bak.docx` next to it.

## PDF, ZUGFeRD and XRechnung

The saved rework fills the company's letterhead or Hive BDC's own Word invoice template (`WordTemplateBuilder`), the
Word renderer draws the PDF (the ZUGFeRD file carries that same PDF),
and the Word input's reader and the e-invoice path (`InvoiceMapper`, `EInvoiceGenerator`) make the e-invoice. So the
editor applies exactly the checks the service applies to a Word file, and an invoice that fails them is not produced:
the reasons are listed above the tabs.

- Lines are the included positions. Deducted earlier invoices are the paid amount (BT-113), listed in the note
  with number, date, net, VAT, gross and the payments typed; the amount due is BT-115 = BT-112 minus BT-113. The page
  shows them as one line with net, VAT and gross, which opens to the single ones to leave one out or type its payments.
  A letterhead prints every deducted invoice (`{{#Deductions}}`), only their sum (PaidNet to PaidGross), or both.
- VAT is computed per rate from the line amounts, as EN 16931 requires; it can differ by a cent from the VAT P2Plus
  stored line by line.
- Type code: correction 384, an invoice that deducts earlier ones 877, prepayment 875, otherwise 380.
- A correction keeps the sign of every position, so a deducted position lowers the total as in the PDF. When the total of
  the finished e-invoice differs from the PDF's, or a correction has a negative total, no e-invoice is made and the reason
  is listed above the tabs.
- Corrected invoice (BT-25, BT-26): P2Plus names the original invoice in `AOURRECHNUNG`. Its printed number and
  date go into the e-invoice and the PDF prints them as "Korrektur zu Rechnung ... vom ..." (XRechnung BR-DE-26 wants
  this on every 384). When P2Plus does not have that invoice, its number is used without a date. The editor shows it
  as "Corrects" in the header.
- Purchase order no. (BT-13) is sent without a trailing " vom dd.MM.yyyy"; with only a date there is no BT-13. A
  letterhead prints the field as typed.
- Contract no. (BT-12), tender no. (BT-17), service period (BT-73, BT-74) and customer contact (BT-56 to BT-58) are not
  in P2Plus; the clerk types them. One date of the period is enough; a period that ends before it starts stops the
  issue and the e-invoice.
- The customer's order no. is a second number next to the purchase order. EN 16931 has no term for it (BT-14 is the
  seller's own order), so it is a line in the note (BT-22).
- The remark is the last part of the note (BT-22), without its `**`. A copy or a correction starts without it, because it
  names amounts and dates of one invoice.
- The due date (BT-9) of a new draft is the value date in P2Plus (VALUTADATUM), unless that is before the invoice date. A
  saved draft keeps its date; when P2Plus has another one, the page shows it under the field with a button to use it. A credit
  note asks for no payment, so its value date is not read. P2Plus is never written.
- The delivery or acceptance date is BT-72; without one the e-invoice has no BT-72 (no date is invented) and names the
  buyer as deliver-to party (BT-70), because CII has to write the delivery element and validators refuse an empty one
  (PEPPOL-EN16931-R008). An intra-community supply (K) needs BT-72 or the service period (BR-IC-11).
- Units: Stück H87, none LS (lump sum), others mapped where known, else C62.
- Buyer name (BT-44): the recipient lines that hold the P2Plus name (FIRMA1 and FIRMA2, so one or two), joined with
  a space; a clerk's edit of those lines wins. FIRMA2 is sometimes a department ("Rechnungsstelle"), which then
  follows the name; FIRMA3 is not part of it. The address (BT-50, BT-52, BT-53, BT-55) comes from P2Plus.
- Contact (BT-41 to BT-43): the one on the draft, as the PDF prints it, unless the company's seller data sets one. An empty
  contact stays empty; nothing is filled in from the template's sample data.
- Buyer reference (Leitweg-ID, BT-10) and the buyer's e-invoice address (BT-49) are not in P2Plus; the clerk types them.
  XRechnung needs both.
- The seller is not in P2Plus either. It comes from the invoice's company (above); the terms:

```json
{ "Seller": {
  "BT-27": "Company GmbH", "BT-35": "Street 1", "BT-38": "12345", "BT-37": "City", "BT-40": "DE",
  "BT-31": "DE123456789", "BT-32": "12/345/67890", "BT-84": "DE02120300000000202051", "BT-86": "BYLADEM1001",
  "BT-30": "HRB 12345", "BT-33": "Sitz City, Amtsgericht City HRB 12345, Geschäftsführer Name" } }
```

  BT-30 (commercial register) and BT-33 (registered office, register court, managing directors) are optional for
  the e-invoice but a GmbH has to print them (§ 35a GmbHG); when set, the PDF footer prints them and the e-invoice
  carries them. Validators such as Valitool warn when both are missing.

  Without seller data no e-invoice is made, and a company without a seller name cannot print. Hive BDC asks only for what
  the standards ask for: name (BT-27) and country (BT-40) always; the VAT ID (BT-31), or the tax number (BT-32) where the
  VAT category allows it (BR-S-02, BR-DE-16), with the VAT ID or the register number (BT-30) naming the seller (BR-CO-26);
  for an intra-community supply the VAT ID itself (BR-IC-02). XRechnung adds city (BT-37), postcode (BT-38) and the IBAN
  (BT-84), because its payment instructions are mandatory (BR-DE-1) and Hive BDC writes them as a bank transfer. The street
  (BT-35) is optional. Contact (BT-41 to BT-43) is the clerk P2Plus names on the invoice unless the entry sets it.

### Attachments

Every invoice has an area for files: drop them or choose them. Both e-invoices carry them as supporting documents
(BG-24: the file BT-125, its name as reference BT-122, the typed description BT-123); the plain PDF does not.

- Types: PDF, PNG, JPEG, CSV, XLSX and ODS, the ones EN 16931 allows. The content has to match the name.
- All files of an invoice have 10 MB together, because portals refuse larger mails. A second file of the same name is
  stored as "name (2).pdf": XRechnung wants every name once.
- The list shows a paperclip with the number of saved files; it opens the invoice on the tab "Attachments", which shows a PDF,
  PNG or JPEG like the invoice's own PDF, saved or not. XLSX, ODS and CSV are a download there.
- A file belongs to the invoice once the draft is saved. An upload that is never saved is deleted after a day; a file
  removed from the draft goes with the save, a deleted draft takes its files along.
- An issued invoice keeps its files; `Invoices.EditIssued` can change them with the new version. A copy starts without.
- The files are in the ledger database (table `attachments`). When one is missing there, save, issue and e-invoice stop
  and name it.

The e-invoice files are always made from the saved version; the buttons save first. The PDF tab shows the print of
the draft as it is on screen, saved or not, from the same renderer.

## BT fields on the draft

"Show BT fields" above the form of both draft pages marks every field with its EN 16931 term; the browser remembers the
choice. A gold tag with a star is mandatory, red is mandatory and empty, "XR" is mandatory for XRechnung only (dashed when
empty), grey is optional, and "print only" is not in the e-invoice. The tooltip has the term's name and the rule. Terms
without an input (seller, type code, totals) are listed below the form with their value. Once XRechnung is chosen
as the e-invoice format, its fields are mandatory like the others and the "XR" tags are gone.

`P2Plus/InvoiceTerms.cs` answers this from the content the export writes, so the page shows what the XML gets. Conditional
terms follow the draft: BT-48 at reverse charge and intra-community supply, BT-72 at intra-community supply without a
service period (BR-IC-11), BT-9 or BT-20 when an amount is due. The buyer needs a name and a country, and postcode and city
for XRechnung (BR-DE-8, BR-DE-9); street and BT-25 on a correction are optional.

## Search

The search box matches every column of the list, case-insensitive and as part of the value. "P2Plus" lists only the
P2Plus invoices; "Invoice" or "Rechnung", "Draft" or "Entwurf", "Issued" or "Ausgestellt" find the invoices made in
Hive BDC. The name of an attached file finds its invoice, and "Attachment", "Anlage" or "Anhang" (from three letters)
every invoice with one, in both kinds. For P2Plus invoices: invoice, printed number
(11CG0042, also typed with spaces or in lower case), kind (Prepayment, Invoice, Correction, from three letters), date
as shown (04.12.2026), customer over both name lines, project, gross as shown (302.647,58 or a part of it, compared by
its digits), "Saved" for the invoices with a saved draft, and the order number. The printed number is built in the
SQL the way the list builds it, so the database filters before the row limit.

The search stays in the address (`/invoices/?q=`), and the browser tab keeps it: "All invoices" on an invoice and the
return after deleting a draft open the list with the same search. Emptying the box shows all invoices again without
Search. A link opened in a new tab starts with the plain list.

## API (under `/api/`)

| Route | Role | |
|---|---|---|
| `GET /invoices?q=&top=&company=` | Read | the list (source `p2plus` or `hive`); `company=` empty lists the unassigned P2Plus ones |
| `GET /invoices?upload=` | Read | all invoices that came from one uploaded Excel file |
| `GET /invoices/me` | Read | the user, whether signed in with Entra, and what the roles allow |
| `GET /invoices/companies` | Read | the companies the user sees with their problems, `restricted` when that is not all; `PUT` (Companies.Manage) saves the list, 400 with the reasons |
| `PUT /users/companies` | Administrator | `{ principalId, name, companies }` gives a person companies, `{ principalId, name, all: true }` every company; `account` in place of `principalId` in local mode |
| `GET /invoices/layout?company=` | Read | the letterhead's images, fixed texts, fields and what the renderer cannot draw |
| `GET /invoices/layout/image?company=&id=` | Read | one image; `PUT` (Companies.Manage) with the PNG or JPEG replaces it |
| `PUT /invoices/layout/texts?company=` | Companies.Manage | `{ "id": "text" }` changes fixed texts |
| `GET /invoices/layout/file?company=` | Read | the letterhead .docx; `PUT` (Companies.Manage) with a .docx replaces it |
| `GET /invoices/preview?id=` | Read | a kept preview PDF |
| `POST /invoices/own` | Write | a new invoice: `{ company, kind, copyNo, copyId, correctsNo, correctsId }` |
| `POST /invoices/import?company=&name=&profile=&replace=` | Write | the .xlsx as the body: `{ profile, created, existing, skipped, errors }`, or `{ choose }` with the imports to pick from; `replace` lists the numbers of drafts to overwrite |
| `GET /invoices/imports?search=&limit=` | Read | the Excel and P2Plus lines of the document history: `{ more, imports }` |
| `GET /invoices/uploads?company=` | Read | the uploaded Excel files with time, user and the number of invoices; without `company` those of every company the user sees |
| `GET /invoices/upload/file?id=` | Read | the uploaded Excel file itself |
| `GET /invoices/own?id=` | Read | the invoice and its issued versions; `PUT` (Write) saves the draft, `DELETE` (Write) drops it |
| `POST /invoices/own/recalculate`, `/invoices/own/preview?id=` | Read | totals or the PDF of the invoice in the body, nothing saved |
| `POST /invoices/own/terms?id=` | Read | the BT fields of the invoice in the body, nothing saved |
| `POST /invoices/own/issue?id=` | Issue | saves and issues; 400 or 422 with `messages` (code, text, args) when a check fails |
| `POST /invoices/own/xrechnung?id=` | Issue | `{ version, fields }`: adds the XRechnung to an issued invoice that has none; `fields` are the terms in `xrechnungNeeds` of `GET /invoices/own`, any other term is refused |
| `PUT /invoices/own/issued?id=` | EditIssued | `{ invoice, reason }`: a new version of an issued invoice |
| `GET /invoices/own/file?id=&v=&format=pdf\|zugferd\|xrechnung` | Read | a kept file of an issued version |
| `POST /invoices/attachments?no=\|id=&name=&with=` | Write | the file as the body; `no` is a P2Plus invoice, `id` one made in Hive BDC (an issued one needs EditIssued), `with` the ids already on the draft; answers `{ id, name, type, size, description }` for the draft's `attachments`, 413 when the files are too large together |
| `GET /invoices/attachments?no=\|id=&file=&show=` | Read | one attached file as a download; `show=1` displays a PDF, PNG or JPEG |
| `GET /p2plus/status` | Read | licence and database state; `unused` when no company has the connector |
| `GET /p2plus/invoice?no=` | Read | printed invoice and the saved draft, or the proposed rework |
| `POST /p2plus/recalculate?no=` | Read | totals for an edited draft, nothing saved |
| `POST /p2plus/terms?no=` | Read | the BT fields of the draft in the body, nothing saved |
| `PUT /p2plus/draft?no=` | Write | save; 409 when another window saved first |
| `DELETE /p2plus/draft?no=` | Write | drop the saved draft |
| `GET /p2plus/pdf?no=` | Read | the saved rework as PDF (inline) |
| `POST /p2plus/preview?no=` | Read | the draft in the body as PDF, nothing saved; warnings in `X-Print-Warnings` (URI-escaped, one per line) |
| `GET /p2plus/check?no=` | Read | per format: ready, problems, warnings |
| `GET /p2plus/einvoice?no=&format=zugferd\|xrechnung` | Read | the e-invoice file (download); 422 with the reasons when a check fails |
| `GET /p2plus/reference?no=&which=` | Read | an earlier printed version from the reference folder |
| `GET /p2plus/customers?q=&company=` | Read | P2Plus customers for the buyer; 400 for a company without the connector |

Errors carry `error` (English), `code` and `args`, which the console translates. A refused list (a company list, positions,
a layout upload, an issue) carries `problems` (English sentences) and `messages` (code, text, args per problem); the company
list and an invoice made in Hive BDC carry their setup problems the same way. Rule texts of the e-invoice check stay as the
checker writes them. A new code needs a `msg.{code}` text in every language; `web/tests/i18n.test.ts` reads the service
source and fails on a code without one. Without the feature every route but
status answers 403; a missing role 403 with code `roleEntra` or `roleLocal`; with Entra sign-in and no session 401;
an unreachable database 503 with its reason.

## Not yet

Without a letterhead the PDF uses Hive BDC's generic template, where long amounts and references wrap in their narrow
columns.
