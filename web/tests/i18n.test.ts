import { test } from "node:test";
import assert from "node:assert/strict";
import { en } from "../src/i18n/en";
import { de } from "../src/i18n/de";
import { apiMessage, kindKey, LANGUAGES, pickLanguage, placeholders, translate } from "../src/i18n/index";
import { hasP2Plus, usesP2Plus, withP2Plus, type Company } from "../src/lib/p2pluslogic";

test("every language has every key of English with the same placeholders, and no empty text", () => {
  for (const language of LANGUAGES) {
    const messages = language.messages as Record<string, string>;
    assert.deepEqual(Object.keys(messages).sort(), Object.keys(en).sort(), language.code);
    for (const [key, text] of Object.entries(en)) {
      assert.ok(messages[key].trim().length > 0, `${language.code} ${key} is empty`);
      assert.deepEqual(placeholders(messages[key]), placeholders(text), `${language.code} ${key}`);
    }
  }
});

test("no dashes as pauses and no typographic quotes in the texts", () => {
  for (const [code, messages] of [
    ["en", en],
    ["de", de],
  ] as const) {
    for (const [key, text] of Object.entries(messages)) {
      assert.ok(!/[–—]| - /.test(text), `${code} ${key} has a dash`);
      assert.ok(!/[“”„‘’]/.test(text), `${code} ${key} has typographic quotes`);
    }
  }
});

test("the saved language wins, then the browser's languages in order, then English", () => {
  assert.equal(pickLanguage("de", ["en-US"]), "de");
  assert.equal(pickLanguage(null, ["fr-FR", "de-AT", "en"]), "de");
  assert.equal(pickLanguage("xx", ["fr"]), "en");
  assert.equal(pickLanguage(undefined, undefined), "en");
});

test("placeholders are filled, and one without a value stays", () => {
  assert.equal(translate("de", "list.titleCompany", { company: "MB" }), "Rechnungen von MB");
  assert.equal(translate("en", "companies.rangeBad"), en["companies.rangeBad"]);
  assert.ok(translate("de", "layout.description").includes("{{Number}}"));
});

test("an API error reads in the language by its code, else the server's text", () => {
  assert.equal(apiMessage("de", { code: "noConnector", error: "x", args: { company: "GS" } }, "f"), "Firma GS hat keinen P2Plus-Connector.");
  assert.equal(apiMessage("de", { code: "unknownCode", error: "Server text" }, "f"), "Server text");
  assert.equal(apiMessage("en", null, "fallback"), "fallback");
});

test("an unknown kind reads as an invoice", () => {
  assert.equal(kindKey("prepayment"), "kind.prepayment");
  assert.equal(kindKey("odd"), "kind.invoice");
});

const company = (c: Partial<Company>): Company => ({ code: "X", name: "X", match: [], seller: {}, layout: "", ...c });

test("the P2Plus connector: legacy companies by their match rules, new ones by the switch", () => {
  assert.equal(hasP2Plus(company({ match: ["17C"] })), true);
  assert.equal(hasP2Plus(company({ match: [] })), false);
  assert.equal(hasP2Plus(company({ match: ["*"], connectors: [] })), false);
  assert.equal(hasP2Plus(company({ connectors: ["p2plus"] })), true);
  assert.equal(usesP2Plus([]), true);
  assert.equal(usesP2Plus([company({ connectors: [] })]), false);
  assert.deepEqual(withP2Plus(company({ match: ["17C"] }), false).connectors, []);
  assert.deepEqual(withP2Plus(company({ connectors: ["other"] }), true).connectors, ["other", "p2plus"]);
});

test("every message code the service sends has a text in every language", async () => {
  const { readFileSync, readdirSync } = await import("node:fs");
  const folder = new URL("../../P2Plus/", import.meta.url);
  const source = readdirSync(folder)
    .filter((f) => f.endsWith(".cs"))
    .map((f) => readFileSync(new URL(f, folder), "utf8"))
    .join("\n");
  const codes = new Set([
    ...[...source.matchAll(/Fail\(call, \d+, "(\w+)"/g)].map((m) => m[1]),
    ...[...source.matchAll(/new(?: EditorMessage)?\("(\w+)", /g)].map((m) => m[1]),
    ...[...source.matchAll(/\(\d{3}, "(\w+)", "/g)].map((m) => m[1]),
  ]);
  assert.ok(codes.size > 30, `only ${codes.size} codes found; the pattern no longer matches the service`);
  for (const code of codes) assert.ok(`msg.${code}` in en, `msg.${code} is missing`);
});

test("a list of problems comes back in the user's language, one sentence each", () => {
  const body = {
    error: "Position 3: the text is longer than 4000 characters. Position number 2 is used twice.",
    messages: [
      { code: "positionTooLong", text: "Position 3: the text is longer than 4000 characters.", args: { position: "3", max: "4000" } },
      { code: "notKnownYet", text: "A sentence only the server knows." },
    ],
  };
  const text = apiMessage("de", body, "x");
  assert.ok(text.includes("Position 3") && text.includes("4000") && !text.includes("the text is longer"), text);
  assert.ok(text.endsWith("A sentence only the server knows."), text);
});
