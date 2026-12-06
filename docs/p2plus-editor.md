# P2Plus invoice editor

`HiveBDC --editor` reads invoices from a P2Plus database and lets a clerk rework them in the browser instead of
in Word: positions on or off, text, quantity and unit price, the deducted earlier invoices with the payments typed
against them, and totals checked against the amount P2Plus booked. P2Plus is only read. The reworked invoice is
kept in a local SQLite file next to the service's other data.

It needs the licence feature `p2plus`.

## Run it

```
HIVEBDC_P2PLUS_CONNECTION='Server=...;Database=...;User ID=...;Password=...' \
  HiveBDC --editor [--port 5090] [--console <web/out>] [--drafts <file.db>] [--settings <file.json>] [--reference <dir>]
```

then open `http://127.0.0.1:5090/p2plus/`.

- The connection comes from the environment variable `HIVEBDC_P2PLUS_CONNECTION`, or from
  `HiveBDC:P2Plus:ConnectionString` in `appsettings.json`. The variable wins. Keep the password out of the command
  line; every connection is opened with `ApplicationIntent=ReadOnly`, and the login only needs `SELECT`.
- The editor listens on 127.0.0.1 only and answers nothing from another address. There is no sign-in: only the
  person at this machine can reach it. The Host header must be `127.0.0.1`, `localhost` or `[::1]` with the editor's
  port, so a web page that points its own name at 127.0.0.1 gets 403 "unknown host". A save, delete or recalculation
  that carries an `Origin` other than the editor's own gets 403 "foreign origin"; calls without an `Origin` (curl,
  scripts) are served.
- `--console` points at the web console's static export (`web/out` after `npm run build`); an install carries it
  in `console/`.
- `--drafts` defaults to `p2plus-drafts.db` next to the export ledger.
- `--settings` adds a JSON settings file (for example the seller data below) on top of `appsettings.json`.
- `--reference` is a folder of earlier printed invoices as PDF, named `{invoice}.pdf` or `{invoice}.{version}.pdf`
  (`M-2026-AR-21001.sent.pdf`). The editor shows each as a "Last printed" tab.

## What it reads

One invoice is RECHNUNG with its RECHNUNGPOS lines, the order (AUFTRAG), the bill-to address (RECHNUNGADR, else
ADRESSE), the company's debtor account (FIRMA), the representative (VERTRETER) and the clerk (PERSONAL) with their
addresses, the project (PROJEKT) and the serial numbers. Every statement is a parameterized `SELECT` that runs on
SQL Server 2014 (compatibility level 100), so no `STRING_AGG`, `OPENJSON` or `TRIM`.

The printed header follows the Word invoices P2Plus produced:

| Printed | Source |
|---|---|
| Invoice number | AOWERK + AOZIELGRP + AOPRODGRP + last 5 digits for AR invoices, else the type letter + last 4 |
| Order | `{AOWERK}-{AOZIELGRP}{AOPRODGRP}-{AUFTRAG}` of the order |
| Your order | IHREBESTELLUNG + " vom " + BESTELLDATUM |
| Serial numbers | serial numbers of the order with STATUS other than 4, first and last and the count |
| Acceptance | PROJEKT.AO_ISTABNAHME when it is on or before the invoice date |
| On site | VERTRETER.NAME "Last, First" as "First Last", phone and mail of its address |

## The proposed rework

- **R1:** a line with article `ANZUST` deducts an earlier invoice. It leaves the positions (shown greyed out) and
  becomes a deduction block.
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
  next invoice of that order.
- "Position" adds an empty line; "Add from order" adds one of the order's positions (AUFTRAGPOS) that is not on the
  invoice yet. Added lines are recalculated from quantity and price and can be removed again. A P2Plus position can
  only be left out, not removed; the service refuses a save that names a P2Plus position the invoice does not have.
- The PDF prints empty fields empty (the template's placeholders are for Word users only).

## PDF, ZUGFeRD and XRechnung

The saved rework fills Hive BDC's own Word invoice template (`WordTemplateBuilder`), the Word renderer draws the PDF,
and the Word input's reader and the e-invoice path (`InvoiceMapper`, `EInvoiceGenerator`) make the e-invoice. So the
editor applies exactly the checks the service applies to a Word file, and an invoice that fails them is not produced:
the reasons are listed above the tabs.

- Lines are the included positions. Deducted earlier invoices are the paid amount (BT-113), listed in the note
  with number, date, net, VAT, gross and the payments typed; the amount due is BT-115 = BT-112 minus BT-113.
- VAT is computed per rate from the line amounts, as EN 16931 requires; it can differ by a cent from the VAT P2Plus
  stored line by line.
- Type code: correction 384, an invoice that deducts earlier ones 877, prepayment 875, otherwise 380.
- Corrected invoice (BT-25, BT-26): P2Plus names the original invoice in `AOURRECHNUNG`. Its printed number and
  date go into the e-invoice and the PDF prints them as "Korrektur zu Rechnung ... vom ..." (XRechnung BR-DE-26 wants
  this on every 384). When P2Plus does not have that invoice, its number is used without a date. The editor shows it
  as "Corrects" in the header.
- Units: Stück H87, none LS (lump sum), others mapped where known, else C62.
- Buyer name (BT-44): the recipient lines that hold the P2Plus name (FIRMA1 and FIRMA2, so one or two), joined with
  a space; a clerk's edit of those lines wins. FIRMA2 is sometimes a department ("Rechnungsstelle"), which then
  follows the name; FIRMA3 is not part of it. The address (BT-50, BT-52, BT-53, BT-55) comes from P2Plus.
- Buyer reference (Leitweg-ID, BT-10), the buyer's e-invoice address (BT-49) and the payment due date (BT-9) are not
  in P2Plus; the clerk types them. XRechnung needs the first two.
- The seller is not in P2Plus either. It comes from the settings, per plant (AOWERK) or `*` for all plants:

```json
{ "HiveBDC": { "P2Plus": { "Sellers": { "*": {
  "BT-27": "Company GmbH", "BT-35": "Street 1", "BT-38": "12345", "BT-37": "City", "BT-40": "DE",
  "BT-31": "DE123456789", "BT-32": "12/345/67890", "BT-84": "DE02120300000000202051", "BT-86": "BYLADEM1001",
  "BT-30": "HRB 12345", "BT-33": "Sitz City, Amtsgericht City HRB 12345, Geschäftsführer Name" } } } } }
```

  BT-30 (commercial register) and BT-33 (registered office, register court, managing directors) are optional for
  the e-invoice but a GmbH has to print them (§ 35a GmbHG); when set, the PDF footer prints them and the e-invoice
  carries them. Validators such as Valitool warn when both are missing.

  Without an entry the PDF says the seller is missing and no e-invoice is made. Contact (BT-41 to BT-43) is the
  clerk P2Plus names on the invoice unless the entry sets it.

The files are always made from the saved version; the buttons save first.

## API (under `/api/`)

| Route | |
|---|---|
| `GET /p2plus/status` | licence and database state |
| `GET /p2plus/invoices?q=&top=` | search by invoice, project, order or customer |
| `GET /p2plus/invoice?no=` | printed invoice and the saved draft, or the proposed rework |
| `POST /p2plus/recalculate?no=` | totals for an edited draft, nothing saved |
| `PUT /p2plus/draft?no=` | save; 409 when another window saved first |
| `DELETE /p2plus/draft?no=` | drop the saved draft |
| `GET /p2plus/pdf?no=` | the saved rework as PDF (inline) |
| `GET /p2plus/check?no=` | per format: ready, problems, warnings |
| `GET /p2plus/einvoice?no=&format=zugferd\|xrechnung` | the e-invoice file (download); 422 with the reasons when a check fails |
| `GET /p2plus/reference?no=&which=` | an earlier printed version from the reference folder |

Without the feature every route but status answers 403; an unreachable database answers 503 with its reason.

## Not yet

The PDF uses Hive BDC's generic template, where long amounts and references wrap in their narrow columns. The customer's
own template (letterhead, layout, its buttons) replaces it once it is available; the content controls stay the same.
