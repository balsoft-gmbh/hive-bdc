// npm test (tsx --test tests/*.test.ts)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { typedNumber, withAmounts, changedTexts, contactOf, inkOn, isCompanyColor, describeMatch, parseMatch, openWarnings, selectedCompany, setContact, sizeLabel, UNASSIGNED, type InvoiceView, type OwnInvoice } from '../src/lib/p2pluslogic';
import { btLook, btPanel, btValue, type BtTerm } from '../src/lib/p2pluslogic';
import { addPosition, changed, describePosition, editPosition, fileNameOf, orderPositionsToOffer, removePosition, referenceLabel, germanDay, money, paid, parseAmount, parseGermanDay, toggleBold, toggleDeduction, type ReworkDraft } from '../src/lib/p2pluslogic';

const draft = (): ReworkDraft => ({
  shape: 1, invoiceNo: 'M-2026-AR-21001', version: 0, title: 'Schlussrechnung', date: '2026-03-10', postingDate: null,
  acceptanceDate: null, yourOrder: '', yourReference: '', customerOrderNo: '', contractNo: '', tenderNo: '', periodStart: null, periodEnd: null, buyerReference: '', buyerEInvoiceAddress: '', dueDate: null, subject: [], recipient: [],
  initials: '', onSite: null, contact: null, customerContact: null,
  positions: [{ position: 1, text: 'Item', quantity: 1, unit: 'Stück', unitPrice: 100, total: 100, vatRate: 19, vat: 19, articleNo: 'A', description: '', source: 'p2plus', included: true, rule: null, edited: false }],
  deductions: [{ invoiceNo: 'M-2025-AR-20001', numberPrinted: '12C20001', kind: 'prepayment', date: null, net: 50, vat: 9.5, gross: 59.5, included: true, payments: [{ date: '2025-12-01', amount: 30 }, { date: null, amount: 29.5 }], unresolved: false }],
  totals: { positionsNet: 100, positionsVat: 19, deductionsNet: 50, deductionsVat: 9.5, deductionsGross: 59.5, remainingNet: 50, remainingVat: 9.5, remainingGross: 59.5, bookedGross: 59.5, difference: 0, warning: null },
});

test('one typed date of the service period settles the import warning about the month', () => {
  const warning = { code: 'importPeriod', text: 'The month x cannot be read; enter the service period.', args: {} };
  const open = (dates: Partial<ReworkDraft>) =>
    openWarnings({ draft: { ...draft(), ...dates }, buyer: { country: 'DE' }, import: { warnings: [warning] } } as unknown as OwnInvoice).length;
  assert.equal(open({}), 1);
  assert.equal(open({ periodStart: '2026-11-01' }), 0);
  assert.equal(open({ periodEnd: '2026-11-30' }), 0);
});

test('amounts print the German way', () => {
  assert.equal(money(1302736.74), '1.302.736,74');
  assert.equal(money(-0.03), '-0,03');
  assert.equal(money(null), '');
});

test('typed amounts are read in German and decimal-point form, garbage is refused', () => {
  assert.equal(parseAmount('1.234,56'), 1234.56);
  assert.equal(parseAmount('1234,5'), 1234.5);
  assert.equal(parseAmount('1234.56'), 1234.56);
  assert.equal(parseAmount('1.234'), 1234);
  assert.equal(parseAmount('-10.575,40 €'), -10575.4);
  assert.equal(parseAmount('12a'), null);
  assert.equal(parseAmount(''), null);
});

test('dates go both ways and impossible days are refused', () => {
  assert.equal(germanDay('2026-08-28'), '28.08.2026');
  assert.equal(germanDay(null), '');
  assert.equal(parseGermanDay('28.08.2026'), '2026-08-28');
  assert.equal(parseGermanDay('1.3.26'), '2026-03-01');
  assert.equal(parseGermanDay('31.02.2026'), null);
  assert.equal(parseGermanDay('2026-08-28'), '2026-08-28');
  assert.equal(parseGermanDay('28/08/2026'), '2026-08-28');
  assert.equal(parseGermanDay('2026-02-31'), null);
});

test('bold marks go around the selected words and away again', () => {
  const text = 'Davon war 5,00 EUR brutto fällig';
  const marked = toggleBold(text, 9, 26);
  assert.deepEqual(marked, { text: 'Davon war **5,00 EUR brutto** fällig', start: 12, end: 27 });
  assert.deepEqual(toggleBold(marked.text, marked.start, marked.end), { text, start: 10, end: 25 });
  assert.deepEqual(toggleBold(marked.text, 10, 29), { text, start: 10, end: 25 });
  assert.equal(toggleBold(marked.text, 0, marked.text.length).text, `**${text}**`);
  assert.equal(toggleBold(text, 5, 6).text, text);
  assert.equal(toggleBold(text, 4, 4).text, text);
});

test('an edited position is marked so the service recalculates it', () => {
  const d = editPosition(draft(), 0, { quantity: 2 });
  assert.equal(d.positions[0].edited, true);
  assert.equal(d.positions[0].quantity, 2);
  assert.equal(draft().positions[0].edited, false);
});

test('a typed unit price releases the fixed amount, a typed quantity keeps it', () => {
  const fixed = draft();
  fixed.positions[0].fixedNet = 3000;
  assert.equal(editPosition(fixed, 0, { quantity: 240 }).positions[0].fixedNet, 3000);
  assert.equal(editPosition(fixed, 0, { unit: 'h' }).positions[0].fixedNet, 3000);
  assert.equal(editPosition(fixed, 0, { unitPrice: 12.5 }).positions[0].fixedNet, null);
});

test('the notice about the quantity goes when every position has one', () => {
  const warning = { code: 'quantityMissing', text: 'Enter the quantity before issuing.' };
  const open = (...quantities: number[]) =>
    openWarnings({
      draft: { ...draft(), positions: quantities.map((quantity) => ({ ...draft().positions[0], included: true, quantity })) },
      buyer: { country: 'DE' },
      import: { warnings: [warning] },
    } as unknown as OwnInvoice).length;
  assert.equal(open(0), 1);
  assert.equal(open(5, 0), 1);
  assert.equal(open(5, 2.5), 0);
});

test('the unit price comes from the service only for a fixed amount', () => {
  const typed = { ...draft().positions[0], unitPrice: 70, fixedNet: null };
  const answer = { ...typed, unitPrice: 12.5, total: 3000, vat: 570 };
  assert.deepEqual([withAmounts(typed, answer).unitPrice, withAmounts(typed, answer).total], [70, 3000]);
  assert.equal(withAmounts({ ...typed, fixedNet: 3000 }, answer).unitPrice, 12.5);
  assert.equal(withAmounts(typed, undefined), typed);
});

test('a number field that was not typed in keeps its exact value', () => {
  assert.equal(typedNumber('66,93', '66,93', 66.93456789), undefined);
  assert.equal(typedNumber('12,50', '12,47', 12.46789123), 12.5);
  assert.equal(typedNumber('abc', '66,93', 66.93456789), null);
  assert.equal(typedNumber('5', '5,00', 5), undefined);
});

test('changes are found, totals and version alone are no change', () => {
  const a = draft();
  assert.equal(changed(a, { ...draft(), version: 3, totals: { ...a.totals, remainingNet: 1 } }), false);
  assert.equal(changed(a, toggleDeduction(a, 0)), true);
});

test('payments typed into a block add up to the cent', () => assert.equal(paid(draft().deductions[0]), 59.5));

test('the download keeps the name the service gives it', () => {
  assert.equal(fileNameOf(`attachment; filename="12C21001.xml"; filename*=UTF-8''12C21001.xml`, 'x'), '12C21001.xml');
  assert.equal(fileNameOf('attachment; filename="a b.pdf"', 'x'), 'a b.pdf');
  assert.equal(fileNameOf(null, 'fallback.pdf'), 'fallback.pdf');
  assert.equal(referenceLabel('sent'), 'As sent');
});

test('a long text changes no amount, and an added position comes after the highest number', () => {
  const d = describePosition(draft(), 0, 'zweigeschossig');
  assert.equal(d.positions[0].description, 'zweigeschossig');
  assert.equal(d.positions[0].edited, false);
  const added = addPosition(d);
  assert.deepEqual([added.positions[1].position, added.positions[1].source, added.positions[1].vatRate, added.positions[1].edited], [2, 'manual', 19, true]);
  const fromOrder = addPosition(added, { position: 7, text: 'N01 Küche', quantity: 1, unit: '', unitPrice: 6505.61, total: 6505.61, vatRate: 19, vat: 0, articleNo: '', reference: 'Gem. Nachtragsangebot' });
  assert.deepEqual([fromOrder.positions[2].position, fromOrder.positions[2].source, fromOrder.positions[2].description], [3, 'order', 'Gem. Nachtragsangebot']);
});

test('only added positions can be removed, and order positions already on the invoice are not offered again', () => {
  const d = addPosition(draft());
  assert.equal(removePosition(d, 0), d);
  assert.equal(removePosition(d, 1).positions.length, 1);
  const op = (text: string) => ({ position: 1, text, quantity: 1, unit: '', unitPrice: 0, total: 0, vatRate: 19, vat: 0, articleNo: '', reference: '' });
  const printed = { orderPositions: [op(' item '), op('N02'), op('  ')] } as unknown as Parameters<typeof orderPositionsToOffer>[0];
  assert.deepEqual(orderPositionsToOffer(printed, draft()).map((o) => o.text), ['N02']);
});

test('the switcher keeps a stored company while it exists, else takes the first, and Unassigned stays chosen', () => {
  const companies = [{ code: 'MB' }, { code: 'OT' }];
  assert.equal(selectedCompany('ot', companies), 'OT');
  assert.equal(selectedCompany('GONE', companies), 'MB');
  assert.equal(selectedCompany(null, companies), 'MB');
  assert.equal(selectedCompany(UNASSIGNED, companies), UNASSIGNED);
  assert.equal(selectedCompany('MB', []), UNASSIGNED);
});

test('the match list is read from what the user typed and described in words', () => {
  assert.deepEqual(parseMatch(' 17C, plant:12;17c,, * '), ['17C', 'plant:12', '*']);
  assert.deepEqual(parseMatch(''), []);
  assert.equal(describeMatch(['17C', 'plant:12', '*']), 'numbers 17C..., plant 12, every other invoice');
  assert.equal(describeMatch([]), 'No invoices');
});

test('only changed fixed texts are sent', () => {
  const before = [{ id: 'footer1/0', part: 'footer1', text: 'A' }, { id: 'footer1/1', part: 'footer1', text: 'B' }];
  assert.deepEqual(changedTexts(before, { 'footer1/0': 'A', 'footer1/1': 'B2', 'body/9': 'x' }), { 'footer1/1': 'B2' });
});

test('sizes read as the page shows them', () => {
  assert.equal(sizeLabel(512), '512 B');
  assert.equal(sizeLabel(4628), '5 KB');
  assert.equal(sizeLabel(2.5 * 1024 * 1024), '2,5 MB');
});

test('a contact edit starts from what P2Plus printed', () => {
  const printed = { onSite: { name: 'Erika', phone: '0123', email: 'e@x.de' }, contact: { name: 'Office', phone: '', email: '' } } as unknown as InvoiceView;
  const d = draft();
  assert.deepEqual(contactOf(d, printed, 'onSite'), { name: 'Erika', phone: '0123', email: 'e@x.de' });
  assert.deepEqual(contactOf(d, printed, 'customerContact'), { name: '', phone: '', email: '' });
  assert.deepEqual(setContact(d, printed, 'customerContact', { name: 'Petra' }).customerContact, { name: 'Petra', phone: '', email: '' });
  const edited = setContact(d, printed, 'onSite', { phone: '0999' });
  assert.deepEqual(edited.onSite, { name: 'Erika', phone: '0999', email: 'e@x.de' });
  assert.equal(edited.contact, null);
});

test('a company color is #RRGGBB and its text is dark on light colors and white on dark ones', () => {
  assert.equal(isCompanyColor('#1F6FB2'), true);
  assert.equal(isCompanyColor(' #e8a317 '), true);
  assert.equal(isCompanyColor('blue'), false);
  assert.equal(isCompanyColor('#fff'), false);
  assert.equal(inkOn('#FFD54F'), '#1b1b1b');
  assert.equal(inkOn('#FFFFFF'), '#1b1b1b');
  assert.equal(inkOn('#0B3D91'), '#ffffff');
  assert.equal(inkOn('#000000'), '#ffffff');
});

const term = (change: Partial<BtTerm>): BtTerm => ({ term: 'BT-9', level: 'always', rule: 'BR-CO-25', value: '', filled: false, source: 'invoice', atIssue: false, ...change });

test('a BT tag says mandatory, missing or given at issue, and nothing without an answer', () => {
  assert.equal(btLook(term({})).meaning, 'missing');
  assert.equal(btLook(term({ filled: true })).meaning, 'always');
  assert.equal(btLook(term({ level: 'xrechnung' })).meaning, 'xrechnungMissing');
  assert.equal(btLook(term({ level: 'optional' })).className, 'bt-tag bt-optional');
  assert.equal(btLook(term({ atIssue: true })).meaning, 'atIssue');
  assert.equal(btLook(undefined).meaning, null);
});

test('the BT panel lists what has no input, in the format of the user', () => {
  const terms = Object.fromEntries([term({ term: 'BT-3', value: '380' }), term({ term: 'BT-113' }), term({ term: 'BT-27', value: 'Muster' }), term({ term: 'BT-44' }), term({ term: 'BT-72', value: '2026-03-10' })].map((t) => [t.term, t]));
  assert.deepEqual(btPanel(terms, false).map((t) => t.term), ['BT-3', 'BT-27']);
  assert.deepEqual(btPanel(terms, true).map((t) => t.term), ['BT-27']);
  assert.equal(btValue(term({ term: 'BT-112', value: '1302736.74' })), '1.302.736,74');
  assert.equal(btValue(term({ term: 'BT-2', value: '2026-03-10' })), '10.03.2026');
});

test('the attachment limit and file types of the page are the ones of the service', async () => {
  const { readFileSync } = await import('node:fs');
  const { ATTACHMENT_LIMIT, ATTACHMENT_TYPES } = await import('../src/lib/p2pluslogic');
  const source = readFileSync(new URL('../../EInvoice/InvoiceMapper.Terms.cs', import.meta.url), 'utf8');
  const [, ...factors] = /MaxAttachmentBytes = (\d+) \* (\d+) \* (\d+);/.exec(source)!;
  assert.equal(factors.map(Number).reduce((a, b) => a * b), ATTACHMENT_LIMIT);
  const types = [.../MimeByExtension = [^{]*\{([^}]*)\}/.exec(source)![1].matchAll(/\["(\.\w+)"\]/g)].map((m) => m[1]);
  assert.deepEqual(types.sort(), ATTACHMENT_TYPES.split(',').sort());
});