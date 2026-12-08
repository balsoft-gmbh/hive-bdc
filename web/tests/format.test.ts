// npm test: dates, times and amounts follow the user's format and time zone (design 2026-12-06-user-settings.md, cases 6 and 8).
import { test } from "node:test";
import assert from "node:assert/strict";
import { amountText, clock, day, knownZone, moment, moneyText, setFormatting } from "../src/lib/format";

test("a calendar date never moves with the time zone, a moment does (case 6)", () => {
  setFormatting("de", "America/New_York");
  assert.equal(day("2026-12-07"), "07.12.2026");
  assert.equal(moment("2026-12-06T23:30:00Z"), "06.12.2026 18:30");
  setFormatting("de", "Europe/Berlin");
  assert.equal(moment("2026-12-06T23:30:00Z"), "07.12.2026 00:30");
  assert.equal(clock("2026-12-06T23:30:04Z", true), "00:30:04");
});

test("the three formats for dates and amounts (case 8: the format, not the language)", () => {
  setFormatting("en", "Europe/Berlin");
  assert.equal(day("2026-12-31"), "31/12/2026");
  assert.equal(moneyText(1234.5), "1,234.50");
  assert.equal(amountText(0.5), "0.5");
  setFormatting("iso", "Europe/Berlin");
  assert.equal(day("2026-12-31"), "2026-12-31");
  assert.equal(moneyText(1234.5), "1234.50");
  assert.equal(moment("2026-12-06T11:05:00Z"), "2026-12-06 12:05");
  setFormatting("de", "Europe/Berlin");
  assert.equal(moneyText(1234.5), "1.234,50");
  assert.equal(amountText(0.5), "0,5");
  assert.equal(moneyText(null), "");
  assert.equal(day("nonsense"), "");
});

test("an unknown time zone falls back to Europe/Berlin", () => {
  assert.equal(knownZone("Mars/Olympus"), false);
  assert.equal(knownZone("+01:00"), false);
  assert.equal(knownZone("America/New_York"), true);
  setFormatting("de", "Mars/Olympus");
  assert.equal(moment("2026-12-06T23:30:00Z"), "07.12.2026 00:30");
});

test("amounts typed in the en and iso formats read back (case 8)", async () => {
  const { parseAmount } = await import("../src/lib/p2pluslogic");
  assert.equal(parseAmount("1,234.56", "en"), 1234.56);
  assert.equal(parseAmount("1234.56", "iso"), 1234.56);
  assert.equal(parseAmount("1.234,56", "de"), 1234.56);
  assert.equal(parseAmount("12,5", "de"), 12.5);
});
