"use strict";

// The product form's plain question over the two stored numbers (WAS-427).
const assert = require("node:assert");
const test = require("node:test");
const path = require("node:path");

const scripts = path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/own-channel");
const rule = require(path.join(scripts, "choice-rule.js"));

const TEXTS = { one: "one", some: "some {0}", upTo: "up to {0}", exactly: "exactly {0}", between: "{0} to {1}" };

test("an answer changes the numbers only where it must", () => {
  assert.deepStrictEqual(rule.answer(true, 0, 3), { min: 1, max: 1 });
  assert.deepStrictEqual(rule.answer(true, 2, 3), { min: 2, max: 3 });
  assert.deepStrictEqual(rule.answer(false, 2, 3), { min: 0, max: 3 });
});

test("the words say the stored rule, also one that 'exactly one' would not", () => {
  assert.deepStrictEqual(rule.words(1, 1, TEXTS), { yes: "one", count: "exactly 1" });
  assert.deepStrictEqual(rule.words(0, 3, TEXTS), { yes: "one", count: "up to 3" });
  assert.deepStrictEqual(rule.words(1, 3, TEXTS), { yes: "some 1", count: "1 to 3" });
  assert.deepStrictEqual(rule.words(2, 2, TEXTS), { yes: "some 2", count: "exactly 2" });
});
