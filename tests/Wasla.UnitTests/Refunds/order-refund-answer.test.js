// The choices of a refund request's answer (WAS-379): what is still missing, what goes back to the customer, and what the
// request to the server carries. No browser: orders-refund-answer.js exports plain functions.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const answer = require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-refund-answer.js"));

const item = (id, amount, choice, reason) => ({ id: id, name: "Product " + id, amount: amount, answer: choice || null, reason: reason || "" });

test("every product needs a choice, and every rejection a reason, before anything can be sent", () => {
  assert.deepEqual(answer.evaluate([], false).missing, { what: "choice" });
  assert.deepEqual(answer.evaluate([item("a", 120, "accept"), item("b", 35)], false).missing, { what: "choice" });
  // A missing choice is said before a missing reason.
  assert.deepEqual(answer.evaluate([item("a", 120, "reject"), item("b", 35)], false).missing, { what: "choice" });
  assert.deepEqual(answer.evaluate([item("a", 120, "accept"), item("b", 35, "reject")], false).missing, { what: "reason", name: "Product b" });
  assert.equal(answer.evaluate([item("a", 120, "accept"), item("b", 35, "reject", "5003")], false).missing, null);
});

test("only accepted products go back, exactly, and never a part of an unknown sum", () => {
  assert.equal(answer.evaluate([item("a", 0.1, "accept"), item("b", 0.2, "accept"), item("c", 35, "reject", "5003")], false).amount, 0.3);
  assert.equal(answer.evaluate([item("a", 120, "accept"), item("b", null, "accept")], false).amount, null);
  assert.equal(answer.evaluate([item("a", 120, "accept"), item("b", null, "reject", "5003")], false).amount, 120);
  assert.equal(answer.evaluate([item("a", 120, "reject", "5003")], false).amount, null);
  // The product is sent again: no money.
  assert.equal(answer.evaluate([item("a", 120, "accept")], true).amount, null);
});

test("the question knows whether it accepts, rejects or both", () => {
  assert.equal(answer.evaluate([item("a", 1, "accept")], false).kind, "accept");
  assert.equal(answer.evaluate([item("a", 1, "reject", "5003")], false).kind, "reject");
  assert.equal(answer.evaluate([item("a", 1, "accept"), item("b", 1, "reject", "5003")], false).kind, "both");
});

test("the request names every product once, each rejection with its reason, and the amount that was shown", () => {
  const items = [item("a", 120, "accept"), item("b", 35, "reject", "5003"), item("c", 35, "reject", "5005")];
  assert.equal(answer.bodyOf(items, "Two people checked it", 120).toString(), "accept=a&reject=b&reasons=5003&reject=c&reasons=5005&note=Two+people+checked+it&amount=120.00");
  assert.equal(answer.bodyOf([items[1]], "", null).toString(), "reject=b&reasons=5003");
});
