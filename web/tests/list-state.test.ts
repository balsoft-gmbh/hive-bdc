// npm test (tsx --test tests/*.test.ts)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isRecord, isText, listHref, readStored, writeStored } from '../src/lib/list-state';

const memory = () => {
  const items = new Map<string, string>();
  return { getItem: (k: string) => items.get(k) ?? null, setItem: (k: string, v: string) => void items.set(k, v), items };
};
const broken = { getItem: () => { throw new Error('blocked'); }, setItem: () => { throw new Error('full'); } };

test('a list is found again with its search, a new tab gets the plain list', () => {
  const s = memory();
  assert.equal(listHref(s, 'invoices', '/invoices/'), '/invoices/');
  writeStored(s, 'href.invoices', '/invoices/?q=12C2');
  assert.equal(listHref(s, 'invoices', '/invoices/'), '/invoices/?q=12C2');
});

test('a stored address of another page or junk is never followed', () => {
  const s = memory();
  for (const stored of ['"/history/?search=x"', '"https://example.com/invoices/"', '"/invoices/own/?id=1"', '{', '42']) {
    s.items.set('hivebdc.list.href.invoices', stored);
    assert.equal(listHref(s, 'invoices', '/invoices/'), '/invoices/', stored);
  }
});

test('a blocked or full storage costs only the remembered state', () => {
  assert.equal(readStored(broken, 'companies.search', isText), undefined);
  assert.doesNotThrow(() => writeStored(broken, 'companies.search', 'Mu'));
  assert.equal(listHref(null, 'invoices', '/invoices/'), '/invoices/');
});

test('a stored value of the wrong shape is ignored', () => {
  const s = memory();
  writeStored(s, 'companies.filters', ['code']);
  assert.equal(readStored(s, 'companies.filters', isRecord), undefined);
  writeStored(s, 'companies.filters', { code: 'MB' });
  assert.deepEqual(readStored(s, 'companies.filters', isRecord), { code: 'MB' });
  writeStored(s, 'companies.sort', null);
  assert.equal(readStored(s, 'companies.sort', isText), undefined);
});