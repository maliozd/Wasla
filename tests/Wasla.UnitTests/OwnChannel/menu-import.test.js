// The pages that fill the own channel's menu (WAS-425, WAS-426): what menu-import.js decides without a page.
const test = require("node:test");
const assert = require("node:assert/strict");
const menu = require("../../../src/Wasla.Web/wwwroot/js/own-channel/menu-import.js");

test("a category's box follows its products", () => {
  assert.deepEqual(menu.categoryState(3, 3), { checked: true, indeterminate: false });
  assert.deepEqual(menu.categoryState(1, 3), { checked: false, indeterminate: true });
  assert.deepEqual(menu.categoryState(0, 3), { checked: false, indeterminate: false });
  // A category without products is not "all selected".
  assert.deepEqual(menu.categoryState(0, 0), { checked: false, indeterminate: false });
});

test("a file up to the limit is sent, a larger one is not", () => {
  assert.equal(menu.fileFits(5, 5), true);
  assert.equal(menu.fileFits(6, 5), false);
  // Without a limit on the page the server decides.
  assert.equal(menu.fileFits(6, NaN), true);
});
