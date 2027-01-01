// The cart of the restaurant's own order page (WAS-416): prices, choices, what stays when the menu changes, and what an answer
// means. No browser and no server.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { webcrypto } = require("node:crypto");
const Cart = require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/storefront/storefront-cart.js"));

const menu = () => ({
  isOpen: true, deliveryFee: 25.5, minimumDeliveryAmount: 100, maxLines: 3, maxQuantity: 5,
  products: [
    {
      id: "pizza", name: "Pizza", price: 100.1, groups: [
        { id: "size", name: "Boy", min: 1, max: 1, options: [{ id: "s", name: "Küçük", price: 0 }, { id: "l", name: "Büyük", price: 50.2 }] },
        { id: "extra", name: "Ek", min: 0, max: 2, options: [{ id: "c", name: "Peynir", price: 10 }, { id: "o", name: "Zeytin", price: 5 }, { id: "m", name: "Mantar", price: 5 }] }
      ]
    },
    { id: "ayran", name: "Ayran", price: 20, groups: [] }
  ]
});
const line = (productId, quantity = 1, optionIds = [], note = "") => ({ productId, quantity, optionIds, note });
const cartOf = (...lines) => Object.assign(Cart.emptyCart(webcrypto), { lines });

test("sums are exact, and only a delivery pays the fee and needs the least amount", () => {
  const cart = cartOf(line("pizza", 3, ["l", "c"]), line("ayran"));
  assert.deepEqual(Cart.totals(menu(), cart, "pickup"), { goods: 50090, fee: 0, total: 50090, missing: 0, count: 4 });
  assert.deepEqual(Cart.totals(menu(), cartOf(line("ayran")), "delivery"), { goods: 2000, fee: 2550, total: 4550, missing: 8000, count: 1 });
  assert.equal(Cart.totals(menu(), cart, "delivery").total / 100, 526.4);
});

test("a group's rule is found broken with too few or too many options", () => {
  const pizza = menu().products[0];
  assert.equal(Cart.brokenGroup(pizza, []).id, "size");
  assert.equal(Cart.brokenGroup(pizza, ["s", "l"]).id, "size");
  assert.equal(Cart.brokenGroup(pizza, ["s", "c", "o", "m"]).id, "extra");
  assert.equal(Cart.brokenGroup(pizza, ["s", "c"]), null);
});

test("the same choices share a line, other choices do not, and the limits hold", () => {
  const cart = cartOf();
  assert.ok(Cart.add(menu(), cart, line("pizza", 2, ["s", "c"])));
  assert.ok(Cart.add(menu(), cart, line("pizza", 3, ["c", "s"])));
  assert.equal(Cart.add(menu(), cart, line("pizza", 1, ["s", "c"])), false);
  assert.ok(Cart.add(menu(), cart, line("pizza", 1, ["s", "c"], "Az pişmiş")));
  assert.ok(Cart.add(menu(), cart, line("ayran")));
  assert.equal(Cart.add(menu(), cart, line("pizza", 1, ["l"])), false);
  assert.deepEqual(cart.lines.map((l) => l.quantity), [5, 1, 1]);

  Cart.setQuantity(menu(), cart, 0, 6);
  assert.equal(cart.lines[0].quantity, 5);
  Cart.setQuantity(menu(), cart, 0, 0);
  assert.equal(cart.lines.length, 2);
});

test("a product's amount counts all its lines, whatever was chosen", () => {
  const cart = cartOf(line("pizza", 2, ["s"]), line("ayran"), line("pizza", 1, ["l"]));
  assert.deepEqual(["pizza", "ayran", "gone"].map((id) => Cart.countOf(cart, id)), [3, 1, 0]);
});

test("a stored cart keeps what is still sold and says when something went", () => {
  const stored = cartOf(line("pizza", 1, ["s"]), line("gone"), line("pizza", 1, ["old"]), line("ayran", 99), line("ayran", 2));
  const { cart, dropped } = Cart.restore(menu(), stored, webcrypto);
  assert.equal(dropped, true);
  assert.equal(cart.key, stored.key);
  assert.deepEqual(cart.lines.map((l) => [l.productId, l.quantity]), [["pizza", 1], ["ayran", 2]]);
  for (const broken of [null, {}, { key: "x", lines: [] }, { key: stored.key }, "text"]) {
    const fresh = Cart.restore(menu(), broken, webcrypto);
    assert.deepEqual([fresh.cart.lines, fresh.cart.unsure, fresh.dropped], [[], false, false]);
    assert.match(fresh.cart.key, /^[0-9a-f]{32}$/);
  }
});

test("an unanswered order keeps its key and its lock", () => {
  const stored = Object.assign(cartOf(line("gone")), { unsure: true });
  const { cart } = Cart.restore(menu(), stored, webcrypto);
  assert.deepEqual([cart.key, cart.unsure, cart.lines], [stored.key, true, []]);
});

test("only a clear refusal lets the cart change again", () => {
  assert.equal(Cart.readAnswer(200, { statusUrl: "/order/status#a" }), "placed");
  for (const status of [400, 404, 409, 413, 429]) assert.equal(Cart.readAnswer(status, null), "refused");
  for (const status of [0, 408, 500, 502, 504]) assert.equal(Cart.readAnswer(status, null), "unsure");
  // A sign-in or error page in place of the answer says nothing about the order.
  assert.equal(Cart.readAnswer(200, null), "unsure");
});

test("after an unanswered order, only the order service's own refusal unlocks the cart", () => {
  for (const status of [0, 400, 404, 413, 429, 500]) assert.equal(Cart.readAnswer(status, null, true), "unsure");
  // The server could not read this attempt, so it did not look for the earlier order either.
  assert.equal(Cart.readAnswer(400, { code: "Invalid" }, true), "unsure");
  assert.equal(Cart.readAnswer(409, null, true), "unsure");
  assert.equal(Cart.readAnswer(409, { code: "MenuChanged" }, true), "refused");
  assert.equal(Cart.readAnswer(200, { statusUrl: "/order/status#a" }, true), "placed");
});
