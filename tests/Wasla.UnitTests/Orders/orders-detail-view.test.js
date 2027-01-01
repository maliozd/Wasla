// What the order-path page and the side window of the Orders list share about rendered details (orders-detail-view.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const view = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-detail-view.js");

const MINUTE = 60000;
const messages = { elapsedMinutes: "{0} dk", elapsedHoursMinutes: "{0} sa {1} dk" };
const getMessage = function (key) { return messages[key]; };

function element(attributes, options) {
  const el = Object.assign({
    attributes: Object.assign({}, attributes),
    textContent: "",
    hidden: false,
    disabled: false,
    shown: true,
    focused: 0,
    getAttribute: function (name) { return name in el.attributes ? el.attributes[name] : null; },
    setAttribute: function (name, value) { el.attributes[name] = String(value); },
    hasAttribute: function (name) { return name in el.attributes; },
    getClientRects: function () { return el.shown ? [{}] : []; },
    focus: function () { el.focused += 1; }
  }, options || {});
  return el;
}

/** A scope that answers the selectors of the module with the given elements. */
function scope(answers, inside) {
  return {
    querySelectorAll: function (selector) { return answers[selector] || []; },
    contains: function (el) { return (inside || []).indexOf(el) >= 0; }
  };
}

function clockHarness() {
  const h = { now: 0, timers: new Map(), seq: 0 };
  h.clock = view.createElapsedClock({
    now: function () { return h.now; },
    setInterval: function (fn) { h.seq += 1; h.timers.set(h.seq, fn); return h.seq; },
    clearInterval: function (id) { h.timers.delete(id); },
    getMessage: getMessage
  });
  h.advance = function (ms) { h.now += ms; h.timers.forEach(function (fn) { fn(); }); };
  return h;
}

test("the elapsed time is minutes up to an hour, then hours and minutes", function () {
  assert.equal(view.elapsedText(0, getMessage), "0 dk");
  assert.equal(view.elapsedText(59, getMessage), "59 dk");
  assert.equal(view.elapsedText(60, getMessage), "1 sa 0 dk");
  assert.equal(view.elapsedText(125, getMessage), "2 sa 5 dk");
});

test("the clock counts on from the server's minutes, whatever the browser's own time is", function () {
  const h = clockHarness();
  h.now = 987654321;
  const el = element({ "data-od-elapsed": "58" });
  h.clock.follow(scope({ "[data-od-elapsed]": [el] }));

  h.advance(MINUTE - 1);
  assert.equal(el.textContent, "58 dk");
  h.advance(1);
  assert.equal(el.textContent, "59 dk");
  h.advance(MINUTE);
  assert.equal(el.textContent, "1 sa 0 dk");
});

test("following the same markup again keeps its minutes; a fresh read starts from its own", function () {
  const h = clockHarness();
  const el = element({ "data-od-elapsed": "5" });
  h.clock.follow(scope({ "[data-od-elapsed]": [el] }));
  h.advance(3 * MINUTE);
  h.clock.follow(scope({ "[data-od-elapsed]": [el] }));
  h.advance(MINUTE);
  assert.equal(el.textContent, "9 dk");

  const fresh = element({ "data-od-elapsed": "9" });
  h.clock.follow(scope({ "[data-od-elapsed]": [fresh] }));
  h.advance(MINUTE);
  assert.equal(fresh.textContent, "10 dk");
  assert.equal(el.textContent, "9 dk", "markup that is gone is no longer written");
});

test("only one timer runs, and none for an ended order or after stop", function () {
  const h = clockHarness();
  const answers = { "[data-od-elapsed]": [element({ "data-od-elapsed": "1" })] };
  h.clock.follow(scope(answers));
  h.clock.follow(scope(answers));
  assert.equal(h.timers.size, 1);
  h.clock.follow(scope({}));
  assert.equal(h.timers.size, 0);
  h.clock.follow(scope(answers));
  h.clock.stop();
  assert.equal(h.timers.size, 0);
});

test("the history shows one kind of entry, or all again", function () {
  const order = element({ "data-od-history-kind": "order" });
  const receipt = element({ "data-od-history-kind": "receipt" });
  const chips = ["all", "order", "receipt"].map(function (kind) { return element({ "data-od-history-filter": kind }); });
  const body = scope({ "[data-od-history-filter]": chips, "[data-od-history-kind]": [order, receipt] });
  chips.forEach(function (chip) { chip.closest = function () { return body; }; });

  view.filterHistory(chips[2]);
  assert.deepEqual([order.hidden, receipt.hidden], [true, false]);
  assert.deepEqual(chips.map(function (chip) { return chip.getAttribute("aria-pressed"); }), ["false", "false", "true"]);

  view.filterHistory(chips[0]);
  assert.deepEqual([order.hidden, receipt.hidden], [false, false]);
});

test("a fresh read of the history keeps the kind that was chosen", function () {
  const chip = element({ "data-od-history-filter": "receipt", "aria-pressed": "true" });
  assert.equal(view.historyFilter({ querySelector: function () { return chip; } }), "receipt");
  assert.equal(view.historyFilter({ querySelector: function () { return null; } }), "all");

  const fresh = element({ "data-od-history-filter": "receipt", "aria-pressed": "false" });
  const order = element({ "data-od-history-kind": "order" });
  const body = scope({ "[data-od-history-filter]": [fresh], "[data-od-history-kind]": [order] });
  fresh.closest = function () { return body; };
  view.setHistoryFilter({ querySelector: function (selector) { return selector.indexOf("receipt") > 0 ? fresh : null; } }, "receipt");
  assert.deepEqual([fresh.getAttribute("aria-pressed"), order.hidden], ["true", true]);
});

test("the focused control is described for a fresh read; focus elsewhere is left alone", function () {
  const doc = { body: {} };
  const approve = element({ "data-order-action": "approve" }, { ownerDocument: doc });
  const heading = element({}, { ownerDocument: doc });
  const outside = element({}, { ownerDocument: doc });
  const details = scope({}, [approve, heading]);
  doc.body.ownerDocument = doc;

  assert.deepEqual(view.focusKey(approve, details), { attr: "data-order-action", value: "approve" });
  assert.deepEqual(view.focusKey(heading, details), { attr: null });
  // A button that is disabled for its request loses the focus to the body.
  assert.deepEqual(view.focusKey(doc.body, details), { attr: null });
  assert.equal(view.focusKey(outside, details), null);
});

test("focus returns to the same control, else to the next action, else to the heading, and only to a shown one", function () {
  const NEXT = "[data-order-details-actions] [data-order-action]";
  const hiddenPrint = element({ "data-order-print": "1" }, { shown: false });
  const print = element({ "data-order-print": "1" });
  const next = element({ "data-order-action": "mark-ready" });
  const heading = element({});

  view.restoreFocus(scope({ "[data-order-print]": [hiddenPrint, print], [NEXT]: [next] }), { attr: "data-order-print", value: "1" });
  assert.deepEqual([hiddenPrint.focused, print.focused, next.focused], [0, 1, 0]);

  view.restoreFocus(scope({ [NEXT]: [next], "[data-od-heading]": [heading] }), { attr: "data-order-action", value: "approve" });
  assert.deepEqual([next.focused, heading.focused], [1, 0]);

  view.restoreFocus(scope({ "[data-od-heading]": [heading] }), { attr: null });
  assert.equal(heading.focused, 1);

  view.restoreFocus(scope({ "[data-od-heading]": [heading] }), null);
  assert.equal(heading.focused, 1, "focus outside the details stays where it is");

  // In the open history the title stands in for a control that is gone, not the order's next action.
  const title = element({});
  view.restoreFocus(scope({ "#title": [title], [NEXT]: [next] }), { attr: null }, "#title");
  assert.deepEqual([title.focused, next.focused], [1, 1]);
});

test("a read that followed no action moves the focus to no other control", function () {
  const NEXT = "[data-order-details-actions] [data-order-action]";
  const doc = { body: {} };
  doc.body.ownerDocument = doc;
  const print = element({ "data-order-print": "1" }, { ownerDocument: doc });
  const phone = element({ href: "tel:1" }, { ownerDocument: doc });
  const heading = element({}, { ownerDocument: doc });
  const next = element({ "data-order-action": "mark-ready" });
  const old = scope({}, [print, phone, heading]);
  const again = function (active, fresh) { view.restoreFocus(scope(Object.assign({ [NEXT]: [next], "[data-od-heading]": [heading] }, fresh)), view.focusKey(active, old, true)); };

  again(doc.body);
  assert.deepEqual([next.focused, heading.focused], [0, 0], "the focus was on nothing and stays there");

  again(print, { "[data-order-print]": [print] });
  again(phone, { "[href]": [phone] });
  assert.deepEqual([print.focused, phone.focused, next.focused, heading.focused], [1, 1, 0, 0]);

  again(heading);
  again(print);
  assert.deepEqual([next.focused, heading.focused], [0, 2], "without its control it goes to the order's heading");
});

test("the receipt's version is the newest shown one", function () {
  const versions = function (values) { return values.map(function (v) { return element({ "data-print-version": v }); }); };
  assert.equal(view.shownVersion([]), -1);
  assert.equal(view.shownVersion(versions(["3", "7", "x"])), 7);
});
