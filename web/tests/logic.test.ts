// npm test (tsx --test tests/*.test.ts)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { attentionRows, boardChanges, boardOf, companyBoardOf, companyChanges, dropOnBoard, giveCompany, takeCompany, leaveRole, changeLine, conflictView, dayLine, germanDate, greeting, initials, licenceLine, newestFirst, rowsOfCompany, stepLabel, themeShown, topRole, typeLabel } from '../src/lib/logic';

test('the highest role wins and unknown roles are ignored', () => {
  assert.equal(topRole(['viewer', 'Administrator']), 'Administrator');
  assert.equal(topRole(['Operator', 'Viewer']), 'Operator');
  assert.equal(topRole(['Guest']), '');
  assert.equal(topRole(undefined), '');
});

test('initials come from a name or a mail address', () => {
  assert.equal(initials('Ertugrul Balveren'), 'EB');
  assert.equal(initials('anna.weber@contoso.example'), 'AW');
  assert.equal(initials('anna@contoso.example'), 'A');
  assert.equal(initials(''), '?');
});

test('steps read as plain words, unknown steps stay as they are', () => {
  assert.equal(stepLabel('produced'), 'Made');
  assert.equal(stepLabel('DELIVERED'), 'Delivered');
  assert.equal(stepLabel('custom'), 'custom');
});

test('one attention row per document, newest event first, finished documents left out', () => {
  const rows = attentionRows([
    { id: 1, documentId: 'A', step: 'failed', state: 'error', target: 'docuware', message: 'refused', documentNumber: 'RE-1', dataAreaId: '1000' },
    { id: 3, documentId: 'A', step: 'failed', state: 'error', target: 'docuware', message: 'refused again', documentNumber: 'RE-1', dataAreaId: '1000' },
    { id: 2, documentId: 'B', step: 'waiting', state: 'waiting', message: 'PDF not there yet', dataAreaId: 'DEMF' },
    { id: 4, documentId: 'C', step: 'failed', state: 'error', message: 'x' },
    { id: 5, documentId: 'C', step: 'done', state: 'ok', message: 'finished' },
    { id: 6, step: 'failed', message: 'no document id' },
  ]);
  assert.deepEqual(rows.map((r) => r.documentId), ['A', 'B']);
  assert.equal(rows[0].message, 'refused again');
  assert.equal(rows[0].number, 'RE-1');
  assert.equal(rows[0].waiting, false);
  assert.equal(rows[1].number, 'B');
  assert.equal(rows[1].waiting, true);
});

test('the licence line names the date or what is wrong', () => {
  assert.deepEqual(licenceLine({ state: 'Valid', expires: '2027-09-30' }), { ok: true, text: 'Licence valid until 30.09.2027' });
  assert.equal(licenceLine({ state: 'Warning', expires: '2026-12-01' }).ok, false);
  assert.deepEqual(licenceLine({ state: 'Missing' }), { ok: false, text: 'No licence yet' });
  assert.deepEqual(licenceLine({ state: 'Invalid', message: 'Issued for another tenant.' }), { ok: false, text: 'Issued for another tenant.' });
  assert.equal(licenceLine(null).ok, false);
  assert.equal(germanDate('not a date'), 'not a date');
});

test('history shows the newest event first and leaves the input alone', () => {
  const events = [{ id: 1 }, { id: 3 }, { id: 2 }];
  assert.deepEqual(newestFirst(events).map((e) => e.id), [3, 2, 1]);
  assert.deepEqual(events.map((e) => e.id), [1, 3, 2]);
  assert.deepEqual(newestFirst(undefined), []);
});

test('a change reads as a sentence, with added and removed named', () => {
  assert.equal(changeLine({ path: 'SalesInvoice › company 1000 › SharePoint › Folder', before: '{yyyy}', after: '{yyyy}/{MM}' }),
    'SalesInvoice › company 1000 › SharePoint › Folder: {yyyy} is now {yyyy}/{MM}');
  assert.equal(changeLine({ path: 'SalesInvoice › company 2000', before: '(none)', after: 'added' }), 'SalesInvoice › company 2000: added');
  assert.equal(changeLine({ path: 'connection dw', before: 'present', after: '(none)' }), 'connection dw: removed');
});

test('the refusal offers Save both only when nothing overlaps and the start is known', () => {
  const base = {
    baseKnown: true, savedBy: 'anna@contoso.example', savedAt: '2026-11-18T09:44:00Z', overlaps: [],
    theirChanges: [{ path: 'PollSeconds', before: '30', after: '45' }],
    yourChanges: [{ path: 'SalesInvoice › company 1000 › docuware dw Datapool › Enabled', before: 'false', after: 'true' }],
  };
  const view = conflictView(base, 'Europe/Berlin');
  assert.equal(view.title, 'Not saved: anna@contoso.example saved these settings at 10:44, after you opened them');
  assert.equal(view.canSaveBoth, true);
  assert.deepEqual(view.theirs, ['PollSeconds: 30 is now 45']);
  assert.equal(view.yours.length, 1);

  const overlap = conflictView({ ...base, overlaps: ['PollSeconds'] }, 'Europe/Berlin');
  assert.equal(overlap.canSaveBoth, false);
  assert.match(overlap.note, /same setting/);

  const unknown = conflictView({ baseKnown: false, savedBy: '', savedAt: '' });
  assert.equal(unknown.canSaveBoth, false);
  assert.equal(unknown.title, 'Not saved: Someone else saved these settings after you opened them');
  assert.match(unknown.note, /Load the settings again/);
});

test('the overview greets by first name only when the sign-in name gives one', () => {
  assert.equal(greeting(9, 'Ertugrul Balveren'), 'Good morning, Ertugrul');
  assert.equal(greeting(15, 'anna.berger@contoso.example'), 'Good afternoon, Anna');
  assert.equal(greeting(15, 'x@contoso.example'), 'Good afternoon');
  assert.equal(greeting(20, ''), 'Good evening');
  assert.equal(greeting(11, 'Anna'), 'Good morning, Anna');
  assert.equal(greeting(12, 'Anna'), 'Good afternoon, Anna');
  assert.equal(greeting(18, 'Anna'), 'Good evening, Anna');
});

test('the overview names the weekday and the German date', () => {
  assert.equal(dayLine(new Date(2026, 10, 18, 16, 24)), 'WEDNESDAY 18.11.2026');
  assert.equal(dayLine(new Date(2027, 0, 3)), 'SUNDAY 03.01.2027');
});

test('a document type is named as in the Windows app: its name, else its ID', () => {
  assert.equal(typeLabel({ id: 'SalesInvoice', displayName: 'Sales invoice' }), 'Sales invoice');
  assert.equal(typeLabel({ id: 'SalesInvoice', displayName: '  ' }), 'SalesInvoice');
  assert.equal(typeLabel({ id: 'SalesInvoice' }), 'SalesInvoice');
});

test("the console is light unless dark is chosen, and follows the system only when asked to", () => {
  assert.equal(themeShown(undefined, true), "light");
  assert.equal(themeShown("light", true), "light");
  assert.equal(themeShown("dark", false), "dark");
  assert.equal(themeShown("system", true), "dark");
  assert.equal(themeShown("system", false), "light");
});

test('Overview lists the attention rows of the chosen company by its code or name, Unassigned the rest', () => {
  const companies = [{ code: 'A-SB', name: 'Alpha Bau GmbH' }, { code: 'A-HOLD', name: 'Alpha Holding' }];
  const rows = [{ company: 'Alpha Bau GmbH' }, { company: 'a-hold' }, { company: 'DEMF' }];
  assert.deepEqual(rowsOfCompany(rows, 'A-SB', companies), [rows[0]]);
  assert.deepEqual(rowsOfCompany(rows, 'A-HOLD', companies), [rows[1]]);
  assert.deepEqual(rowsOfCompany(rows, '', companies), [rows[2]]);
  assert.equal(rowsOfCompany(rows, null, companies).length, 3);
});

test('the role board moves a person between roles, adds from the directory, and Save sends only the difference', () => {
  const roles = ['Administrator', 'FinanceManager', 'FinanceUser', 'Viewer'];
  const saved = boardOf([{ id: 'eva', roles: [{ role: 'FinanceUser' }] }, { id: 'max', roles: [{ role: 'Viewer' }, { role: 'Ghost' }] }], roles);
  assert.deepEqual(saved, { Administrator: [], FinanceManager: [], FinanceUser: ['eva'], Viewer: ['max'] });
  let draft = dropOnBoard(saved, 'eva', 'FinanceUser', 'FinanceManager');
  assert.deepEqual(draft.FinanceUser, []);
  assert.deepEqual(draft.FinanceManager, ['eva']);
  assert.deepEqual(saved.FinanceUser, ['eva']);
  draft = dropOnBoard(draft, 'ana', null, 'Viewer');
  draft = dropOnBoard(draft, 'ana', null, 'Viewer');
  assert.deepEqual(draft.Viewer, ['max', 'ana']);
  draft = leaveRole(draft, 'max', 'Viewer');
  assert.deepEqual(boardChanges(saved, draft), {
    add: [{ person: 'eva', role: 'FinanceManager' }, { person: 'ana', role: 'Viewer' }],
    remove: [{ person: 'eva', role: 'FinanceUser' }, { person: 'max', role: 'Viewer' }],
  });
  assert.deepEqual(boardChanges(saved, dropOnBoard(saved, 'eva', 'FinanceUser', 'FinanceUser')), { add: [], remove: [] });
  assert.equal(dropOnBoard(saved, 'eva', null, 'Nope'), saved);
});

test('the first company ends "every company", the last one taken leaves none, and Save sends only who changed', () => {
  const saved = companyBoardOf([{ id: 'eva', companies: null }, { id: 'max', companies: ['MB', 'XY'] }, { id: 'ana' }]);
  assert.deepEqual(saved, { eva: null, max: ['MB', 'XY'], ana: null });
  let draft = giveCompany(saved, 'eva', 'MB');
  assert.deepEqual(draft.eva, ['MB']);
  assert.equal(giveCompany(draft, 'eva', 'MB'), draft);
  draft = takeCompany(draft, 'eva', 'MB');
  assert.deepEqual(draft.eva, []);
  draft = giveCompany(draft, 'new', 'XY');
  draft = giveCompany(takeCompany(draft, 'max', 'MB'), 'max', 'MB');
  assert.deepEqual(draft.max, ['XY', 'MB']);
  assert.deepEqual(companyChanges(saved, draft), [{ person: 'eva', companies: [] }, { person: 'new', companies: ['XY'] }]);
  assert.deepEqual(companyChanges(saved, giveCompany(draft, 'max', null)).find((c) => c.person === 'max'), { person: 'max', companies: null });
  assert.deepEqual(companyChanges(saved, saved), []);
});