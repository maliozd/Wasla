// A press on the Live Screen counts only for the order that stood under the finger before the orders moved
// (orders-live-press-guard.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const guards = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-press-guard.js");

const DREW = { added: 1, removed: 0, changed: 0, moved: 0 };
const NOTHING = { added: 0, removed: 0, changed: 0, moved: 0, unchanged: 3 };

function harness(options) {
  const listeners = {};
  let now = 1000;
  let orders = [];
  const guard = guards.create(Object.assign({
    document: { addEventListener: function (type, handler) { listeners[type] = handler; } },
    now: function () { return now; },
    orders: function () { return orders; }
  }, options));

  /** One order per 50 px, from the top, named by its id; its button is the string "<id> button". */
  function place(ids, left) {
    orders = ids.map(function (id, index) {
      return {
        getAttribute: function () { return id; },
        getBoundingClientRect: function () { return { top: index * 50, left: left || 0 }; },
        contains: function (target) { return target === id + " button"; }
      };
    });
  }

  return {
    guard: guard,
    place: place,
    draw: function (ids, result, left) { return guard.around(function () { place(ids, left); return result || DREW; }); },
    later: function (ms) { now += ms; },
    now: function () { return now; },
    send: function (type, event) { listeners[type](event || {}); },
    press: function (id) { listeners.pointerdown({ button: 0, target: id + " button" }); },
    click: function (id, detail) { return guard.holds({ target: id + " button", detail: detail === undefined ? 1 : detail }); },
    tap: function (id) { this.press(id); return this.click(id); }
  };
}

test("an order that moved takes no press for a moment, and then it does", function () {
  const h = harness();
  h.place(["a", "b"]);
  h.draw(["new", "a", "b"]);
  h.later(guards.SETTLE_MS - 1);
  assert.equal(h.tap("a"), h.now() + 1, "it says until when");
  assert.ok(h.tap("new"), "the order that has just arrived was not aimed at either");
  h.later(1);
  assert.equal(h.tap("a"), 0);
  assert.equal(h.tap("new"), 0);
});

test("an order that stayed where it was takes the press at once", function () {
  const h = harness();
  h.place(["a", "b", "c"]);
  h.draw(["a", "new", "b", "c"]);
  assert.equal(h.tap("a"), 0);
  assert.ok(h.tap("b"));
  // To the side counts as well: a card that went to the next column.
  h.later(5000);
  h.draw(["a", "new", "b", "c"], DREW, 300);
  assert.ok(h.tap("a"));
});

test("a refresh that changes nothing holds nothing back", function () {
  const h = harness();
  h.place(["a"]);
  assert.equal(h.draw(["a"], NOTHING), NOTHING, "the store gets its own counts");
  assert.equal(h.tap("a"), 0);
});

test("the first orders on an empty screen hold nothing back", function () {
  const h = harness();
  h.draw(["a", "b"]);
  assert.equal(h.tap("b"), 0);
});

test("a second refresh right after does not make the first one forgotten", function () {
  const h = harness();
  h.place(["a", "b"]);
  h.draw(["new", "a", "b"]);
  h.later(400);
  h.draw(["new", "a", "b"], { added: 0, removed: 0, changed: 1, moved: 0 });
  assert.ok(h.tap("a"));
  h.later(300);
  assert.equal(h.tap("a"), 0);
});

test("what counts is when the press began, not when it ended", function () {
  const h = harness();
  h.place(["a", "b"]);
  h.draw(["new", "a", "b"]);
  h.press("a");
  h.later(2000);
  assert.ok(h.click("a"));
  assert.equal(h.tap("a"), 0);
});

test("a press that ends on another order starts nothing", function () {
  const h = harness();
  h.place(["a", "b"]);
  h.press("a");
  assert.ok(h.click("b"));
  // Nor does one that began beside the orders, on something that is gone.
  h.press("a toast");
  assert.ok(h.click("a"));
});

test("scrolling ends it: it brings other orders there on purpose", function () {
  for (const type of ["wheel", "pointercancel"]) {
    const h = harness();
    h.place(["a", "b"]);
    h.draw(["new", "a", "b"]);
    h.send(type);
    assert.equal(h.tap("b"), 0, type);
  }
});

test("a click without a press, or beside the orders, is never held back", function () {
  const h = harness();
  h.place(["a", "b"]);
  h.draw(["new", "a", "b"]);
  assert.equal(h.click("a"), 0, "before any press");
  h.press("a");
  assert.equal(h.click("a", 0), 0, "from the keyboard");
  assert.equal(h.tap("settings"), 0);
});

test("the page can set the moment", function () {
  let ms = 5000;
  const h = harness({ settleMs: function () { return ms; } });
  h.place(["a", "b"]);
  h.draw(["new", "a", "b"]);
  h.later(4000);
  assert.ok(h.tap("a"));
  ms = undefined;
  assert.equal(h.tap("a"), 0);
});
