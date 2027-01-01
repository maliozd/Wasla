// Taking a sold-out product out of an order (WAS-375): what a choice in the dialog means (orders-item-removal.js), and how a
// Live Screen card lists the products of an order that changed (orders-item-change.js). No browser and no server.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const script = (name) => require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/", name));
const removal = script("orders-item-removal.js");
const change = script("orders-item-change.js");

const line = (quantity, unitPrice, units, linePrice) => ({ quantity, unitPrice, linePrice: linePrice || quantity * unitPrice, picked: units !== undefined, units: units || 0 });
const MESSAGES = {
  itemChangeItemOut: "Ürün çıkarıldı", itemChangeUnitsOut: "{0} adet çıkarıldı",
  itemChangeItemWaiting: "Cevap bekleniyor", itemChangeUnitsWaiting: "{0} adet için cevap bekleniyor",
  itemChangeItemChecking: "Kontrol ediliyor", itemChangeUnitsChecking: "{0} adet kontrol ediliyor",
  itemChangeItemUnknown: "Sonuç belli değil", itemChangeUnitsUnknown: "{0} adet için sonuç belli değil"
};
const words = (key) => MESSAGES[key] || key;
const shown = (order) => change.lines(order, words).map((l) =>
  (l.isOut ? "out " : "") + l.quantity + " " + l.productName + (l.marks || []).map((m) => " [" + m.tone + ": " + m.text + "]").join(""));

test("nothing, a missing number and everything are told apart, and one unit has to stay", () => {
  assert.equal(removal.evaluate([line(3, 90), line(1, 120)]).problem, "nothing");
  assert.equal(removal.evaluate([line(3, 90, 0), line(1, 120, 1)]).problem, "count");
  assert.equal(removal.evaluate([line(3, 90, 3), line(1, 120, 1)]).problem, "last");
  assert.equal(removal.evaluate([line(3, 90, 2), line(1, 120, 1)]).problem, null);
  assert.equal(removal.evaluate([line(3, 90, 3), line(1, 120)]).problem, null);
});

test("the amount that goes stays exact", () => {
  assert.equal(removal.evaluate([line(5, 0.1, 3), line(2, 0.2, 1), line(1, 1)]).amount, 0.5);
});

test("a whole line costs what it adds to the total, a part of it so many units", () => {
  // Two of 100 with an extra of 30 that counts once: 230, and one of the two leaves the extra behind.
  assert.equal(removal.evaluate([line(2, 100, 2, 230), line(1, 50)]).amount, 230);
  assert.equal(removal.evaluate([line(2, 100, 1, 230), line(1, 50)]).amount, 100);
  // Three for 100 are not three times 33,33.
  assert.equal(removal.evaluate([line(3, 33.33, 3, 100), line(1, 50)]).amount, 100);
  assert.equal(removal.evaluate([line(3, 33.33, 2, 100), line(1, 50)]).amount, 66.66);
});

test("an unchanged order keeps its own list", () => {
  const order = { items: [{ productName: "Ayran", quantity: 2 }] };
  assert.equal(change.lines(order, words), order.items);
  assert.equal(change.signature(order), "");
});

test("a product that is gone stands at its old place, and one with fewer units says how many", () => {
  assert.deepEqual(shown({
    items: [{ productName: "Lahmacun", quantity: 2 }, { productName: "Ayran", quantity: 2 }],
    removedItems: [
      { productName: "Çorba", quantity: 1, line: 0, isWholeLine: true },
      { productName: "Lahmacun", quantity: 1, line: 0, isWholeLine: false },
      { productName: "Künefe", quantity: 2, line: 1, isWholeLine: true },
      { productName: "Kola", quantity: 1, line: 2, isWholeLine: true }
    ]
  }), [
    "out 1 Çorba [out: Ürün çıkarıldı]",
    "2 Lahmacun [out: 1 adet çıkarıldı]",
    "out 2 Künefe [out: Ürün çıkarıldı]",
    "2 Ayran",
    "out 1 Kola [out: Ürün çıkarıldı]"
  ]);
});

test("a gone product is never lost, whatever place it names", () => {
  assert.deepEqual(shown({ items: [], removedItems: [{ productName: "Kola", quantity: 1, line: 4, isWholeLine: true }] }), ["out 1 Kola [out: Ürün çıkarıldı]"]);
});

test("an open request marks only the products it asks for, and a refused one marks none", () => {
  const items = [{ productName: "Lahmacun", quantity: 3 }, { productName: "Künefe", quantity: 1 }];
  const asked = [{ line: 0, productName: "Lahmacun", quantity: 1, of: 3 }, { line: 1, productName: "Künefe", quantity: 1, of: 1 }];
  assert.deepEqual(shown({ items, itemChange: { kind: "Waiting", asked } }),
    ["3 Lahmacun [wait: 1 adet için cevap bekleniyor]", "1 Künefe [wait: Cevap bekleniyor]"]);
  assert.deepEqual(shown({ items, itemChange: { kind: "Unknown", asked } }),
    ["3 Lahmacun [unknown: 1 adet için sonuç belli değil]", "1 Künefe [unknown: Sonuç belli değil]"]);
  assert.deepEqual(shown({ items, itemChange: { kind: "Checking", asked } }),
    ["3 Lahmacun [wait: 1 adet kontrol ediliyor]", "1 Künefe [wait: Kontrol ediliyor]"]);
  for (const kind of ["Refused", "NotDone", "NotTold"]) assert.deepEqual(shown({ items, itemChange: { kind, asked } }), ["3 Lahmacun", "1 Künefe"]);
  // Another product stands at that place by now.
  assert.deepEqual(shown({ items: [items[1]], itemChange: { kind: "Waiting", asked: [asked[0]] } }), ["1 Künefe"]);
});
