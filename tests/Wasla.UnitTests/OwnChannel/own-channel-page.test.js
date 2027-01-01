// The own order channel's panel pages (WAS-412, WAS-415): what own-channel-page.js and product-form.js decide without a page.
const test = require("node:test");
const assert = require("node:assert/strict");
const page = require("../../../src/Wasla.Web/wwwroot/js/own-channel/own-channel-page.js");
const form = require("../../../src/Wasla.Web/wwwroot/js/own-channel/product-form.js");

test("a day says when it ends on the next one or never", () => {
  assert.equal(page.hoursNote("11:00", "23:30"), null);
  assert.equal(page.hoursNote("11:00", "02:00"), "nextDay");
  assert.equal(page.hoursNote("11:00", "00:00"), "nextDay");
  assert.equal(page.hoursNote("00:00", "00:00"), "allDay");
  assert.equal(page.hoursNote("09:00", "09:00"), "allDay");
  // Half a time is no time yet.
  assert.equal(page.hoursNote("", "23:30"), null);
  assert.equal(page.hoursNote("11:00", ""), null);
});

test("an entry that reached an end hands the focus to its opposite button", () => {
  assert.equal(page.oppositeKey("product-1-up"), "product-1-down");
  assert.equal(page.oppositeKey("category-1-down"), "category-1-up");
  assert.equal(page.oppositeKey("product-1-sold-out"), null);
});

test("a new option takes its group's key and its own, everywhere in its markup", () => {
  const html = "<input name=\"Groups[__group__].Options.Index\" value=\"__option__\"><input id=\"group-__group__-option-__option__-name\" name=\"Groups[__group__].Options[__option__].Name\">";
  assert.equal(form.fill(html, "n1", "n2"),
    "<input name=\"Groups[n1].Options.Index\" value=\"n2\"><input id=\"group-n1-option-n2-name\" name=\"Groups[n1].Options[n2].Name\">");
});

test("after a removal the focus stays in place, or goes to the last entry left", () => {
  assert.equal(form.afterRemoval(["b", "c"], 0), "b");
  assert.equal(form.afterRemoval(["a", "b"], 2), "b");
  assert.equal(form.afterRemoval([], 0), null);
});
