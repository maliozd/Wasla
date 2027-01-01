"use strict";

// The product form's plain question over the two stored numbers, and its preview of the order page's row (WAS-427).
const assert = require("node:assert");
const test = require("node:test");
const path = require("node:path");

const scripts = path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/own-channel");
const rule = require(path.join(scripts, "choice-rule.js"));
const preview = require(path.join(scripts, "product-preview.js"));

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

test("the preview writes a price as the order page does", () => {
  assert.strictEqual(preview.price("1250,5", "₺0,00", ",", "."), "₺1.250,50");
  assert.strictEqual(preview.price(" 100000 ₺", "₺0.00", ".", ","), "₺100,000.00");
  assert.strictEqual(preview.price("129.90", "0,00 ₺", ",", " "), "129,90 ₺");
});

test("what the server refuses has no price in the preview", () => {
  for (const typed of ["", "1.250", "-5", "abc", "1.250,00"]) assert.strictEqual(preview.price(typed, "₺0,00", ",", "."), null, typed);
});

// The parts of the frame's page that the preview touches. Taken out of the page, the picture is no longer found in it.
function framePage(readyState) {
  const words = {};
  const photo = { isConnected: true, remove() { this.isConnected = false; } };
  words.after = (picture) => { picture.isConnected = true; };
  const main = { style: {} };
  const parts = { ".sf-product__words": words, "h3 bdi": {}, ".sf-product__description bdi": { parentElement: {} }, ".sf-product__foot span": {} };
  const item = {
    parentElement: { getBoundingClientRect: () => ({ height: 100 }) },
    querySelector: (selector) => selector === ".sf-product__photo" ? (page.parsed && photo.isConnected ? photo : null) : (page.parsed && parts[selector]) || null
  };
  const page = { readyState, parsed: true, photo, name: parts["h3 bdi"], fonts: { ready: Promise.resolve() }, querySelector: (selector) => selector === ".sf-product" ? item : main };
  return page;
}

function productForm(page) {
  const heard = {};
  const fields = { Name: { value: "Humus" }, Description: { value: "" }, Price: { value: "110" } };
  const form = { elements: { namedItem: (name) => fields[name] }, addEventListener: (name, action) => { heard[name] = action; } };
  const settings = { name: "Product", zero: "₺0,00", decimal: ",", group: ".", edge: 16 };
  const frame = {
    contentDocument: page, style: {}, offsetHeight: 152, clientHeight: 150, closest: () => form, getAttribute: () => JSON.stringify(settings),
    addEventListener: (name, action) => { heard[name] = action; }
  };
  globalThis.addEventListener = () => {};
  preview.bind({ querySelector: () => frame });
  return { frame, load: () => heard.load(), choose: (photo) => heard.productphoto({ detail: photo }) };
}

test("a photo chosen later shows, also when the frame's styles came after the form's script", () => {
  const page = framePage("interactive");
  const form = productForm(page);
  assert.strictEqual(page.photo.isConnected, false);
  page.readyState = "complete";
  form.load();
  assert.strictEqual(page.photo.isConnected, false);
  form.choose("blob:chosen");
  assert.deepStrictEqual([page.photo.isConnected, page.photo.src], [true, "blob:chosen"]);
  // The row, the room above and below it, and the frame's own border.
  assert.strictEqual(form.frame.style.height, "134px");
});

test("the preview waits for a page that is still being read, and fills the next page in the frame", () => {
  const page = framePage("loading");
  page.parsed = false;
  const form = productForm(page);
  form.choose("blob:chosen");
  assert.strictEqual(page.name.textContent, undefined);
  Object.assign(page, { parsed: true, readyState: "complete" });
  form.load();
  assert.deepStrictEqual([page.name.textContent, page.photo.src], ["Humus", "blob:chosen"]);

  const next = form.frame.contentDocument = framePage("complete");
  form.load();
  assert.deepStrictEqual([next.name.textContent, next.photo.src], ["Humus", "blob:chosen"]);
});
