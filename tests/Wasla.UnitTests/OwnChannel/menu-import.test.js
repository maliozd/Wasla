// The pages that fill the own channel's menu (WAS-425, WAS-426): what menu-import.js decides without a page.
const test = require("node:test");
const assert = require("node:assert/strict");
const menu = require("../../../src/Wasla.Web/wwwroot/js/own-channel/menu-import.js");

test("an amount is read as the server reads it", () => {
  assert.deepEqual(["150", "129,90", " 129.9 ", "0", "12٫50"].map(menu.amount), [150, 129.9, 129.9, 0, 12.5]);
  // "1.250" could be 1,250 or 1.25, so it is no answer.
  assert.deepEqual(["", "1.250", "-5", "bedava", "1,", "1.250,00"].map(menu.amount), [null, null, null, null, null, null]);
});

test("money looks like the server's", () => {
  assert.equal(menu.money(1250, "₺1.234,50"), "₺1.250,00");
  assert.equal(menu.money(99.9, "₺1,234.50"), "₺99.90");
  assert.equal(menu.money(1234567.5, "1\u00a0234,50 ₺"), "1\u00a0234\u00a0567,50 ₺");
});

test("the numbers of choices must be possible", () => {
  assert.equal(menu.choicesFit("0", "2", 2), true);
  assert.equal(menu.choicesFit("1", "1", 1), true);
  for (const [min, max, options] of [["2", "1", 3], ["0", "0", 3], ["1", "4", 3], ["", "1", 3], ["1", "x", 3]]) {
    assert.equal(menu.choicesFit(min, max, options), false);
  }
});

test("a file up to the limit is sent, a larger one is not", () => {
  assert.equal(menu.fileFits(5, 5), true);
  assert.equal(menu.fileFits(6, 5), false);
  // Without a limit on the page the server decides.
  assert.equal(menu.fileFits(6, NaN), true);
});
