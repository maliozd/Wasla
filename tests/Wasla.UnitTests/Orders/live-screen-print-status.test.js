// WAS-340: the Live Screen header tells the restaurant when receipts are not printing. The server sends counts and a
// Print Bridge state on each snapshot; the script only shows them, hides the warning when nothing is wrong, and keeps
// what it showed when a snapshot has no usable section.
const test = require("node:test");
const assert = require("node:assert/strict");
const status = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-print-status.js");

// Localized copy comes from the page's messages; the test uses markers so it never depends on a culture.
const MESSAGES = {
  printStatusPrintBridgeNotSeen: "[bridge not seen]",
  printStatusFailed: "[failed: {0}]",
  printStatusStuck: "[stuck: {0}]",
  printStatusWaiting: "[waiting: {0}]",
  printStatusWaitingOrder: "[order {0} waits]"
};
const message = (key) => MESSAGES[key] || "[generic error]";

function element(attributes) {
  const values = new Map(Object.entries(attributes || {}));
  const el = {
    hidden: false,
    textContent: "",
    children: {},
    writes: 0,
    setAttribute: (name, value) => values.set(name, String(value)),
    getAttribute: (name) => (values.has(name) ? values.get(name) : null),
    querySelector: (selector) => el.children[selector] || null
  };
  return el;
}

/** The header as LiveDisplay.cshtml renders it: a polite region holding a hidden, empty chip. */
function header() {
  const region = element({ id: "ordersLiveDisplayPrintStatus", "data-print-state": "pending", role: "status" });
  const chip = element();
  chip.hidden = true;
  let text = "";
  const words = {
    get textContent() { return text; },
    set textContent(value) { text = value; words.writes += 1; },
    writes: 0
  };
  region.children["[data-print-status-chip]"] = chip;
  region.children["[data-print-status-text]"] = words;
  const doc = { getElementById: (id) => (id === "ordersLiveDisplayPrintStatus" ? region : null) };
  return { doc, region, chip, words };
}

const CLEAN = { waitingReceipts: 0, stuckReceipts: 0, failedReceipts: 0, printBridge: "Seen" };

test("nothing wrong: no parts, and the warning stays hidden", () => {
  assert.deepEqual(status.parts(CLEAN, message), []);
  assert.deepEqual(status.parts({ ...CLEAN, printBridge: "NoDevice" }, message), []);
  // A device read that failed is not a warning: the page cannot tell.
  assert.deepEqual(status.parts({ ...CLEAN, printBridge: "Unknown" }, message), []);

  const h = header();
  assert.equal(status.apply(h.doc, CLEAN, message), true);
  assert.equal(h.chip.hidden, true);
  assert.equal(h.region.getAttribute("data-print-state"), "ok");
  assert.equal(h.words.textContent, "");
});

test("each problem has its own words with its count, the likely cause first", () => {
  const printing = { waitingReceipts: 3, stuckReceipts: 1, failedReceipts: 2, printBridge: "NotSeen" };
  assert.deepEqual(status.parts(printing, message), ["[bridge not seen]", "[failed: 2]", "[stuck: 1]", "[waiting: 3]"]);

  const h = header();
  status.apply(h.doc, printing, message);
  assert.equal(h.chip.hidden, false);
  assert.equal(h.region.getAttribute("data-print-state"), "problem");
  assert.equal(h.words.textContent, "[bridge not seen] · [failed: 2] · [stuck: 1] · [waiting: 3]");
});

test("Print Bridge not seen is a warning without any receipt", () => {
  assert.deepEqual(status.parts({ ...CLEAN, printBridge: "NotSeen" }, message), ["[bridge not seen]"]);
});

test("receipts waiting without any Print Bridge device are still a warning", () => {
  assert.deepEqual(status.parts({ ...CLEAN, waitingReceipts: 4, printBridge: "NoDevice" }, message), ["[waiting: 4]"]);
});

test("one waiting receipt is named by its order's number, and several are counted", () => {
  const one = { ...CLEAN, waitingReceipts: 1, waitingOrderNumber: 1064 };
  // The number is written as on the cards, never like a count (no digit grouping).
  assert.deepEqual(status.parts(one, message, (n) => "#" + n), ["[order 1064 waits]"]);
  assert.deepEqual(status.parts({ ...one, printBridge: "NotSeen" }, message), ["[bridge not seen]", "[order 1064 waits]"]);
  assert.deepEqual(status.parts({ ...one, waitingReceipts: 3, waitingOrderNumber: null }, message), ["[waiting: 3]"]);
  // A number never stands for several receipts, and an order without an own number is counted.
  assert.deepEqual(status.parts({ ...one, waitingReceipts: 3 }, message), ["[waiting: 3]"]);
  assert.deepEqual(status.parts({ ...one, waitingOrderNumber: null }, message), ["[waiting: 1]"]);
});

test("the warning clears on the first clean snapshot", () => {
  const h = header();
  status.apply(h.doc, { ...CLEAN, failedReceipts: 1 }, message);
  assert.equal(h.chip.hidden, false);

  status.apply(h.doc, CLEAN, message);
  assert.equal(h.chip.hidden, true);
  assert.equal(h.region.getAttribute("data-print-state"), "ok");
  assert.equal(h.words.textContent, "");
});

test("a snapshot without a usable section keeps what the warning showed", () => {
  const h = header();
  status.apply(h.doc, { ...CLEAN, waitingReceipts: 2 }, message);
  for (const missing of [null, undefined, "Seen", [], 7]) {
    assert.equal(status.apply(h.doc, missing, message), false);
    assert.equal(h.chip.hidden, false);
    assert.equal(h.words.textContent, "[waiting: 2]");
  }
});

test("the same reading is not written again, so the polite region announces a change once", () => {
  const h = header();
  const printing = { ...CLEAN, stuckReceipts: 1 };
  status.apply(h.doc, printing, message);
  status.apply(h.doc, printing, message);
  status.apply(h.doc, { ...printing }, message);
  assert.equal(h.words.writes, 1);

  status.apply(h.doc, { ...printing, stuckReceipts: 2 }, message);
  assert.equal(h.words.writes, 2);
  assert.equal(h.words.textContent, "[stuck: 2]");
});

test("odd counts are ignored rather than shown", () => {
  assert.deepEqual(status.parts({ waitingReceipts: -1, stuckReceipts: "3", failedReceipts: NaN, printBridge: "Other" }, message), []);
});

test("a page without the warning (another page) is left alone", () => {
  const doc = { getElementById: () => null };
  assert.equal(status.apply(doc, { ...CLEAN, failedReceipts: 1 }, message), false);
});

test("boot shows the section of each rendered snapshot", () => {
  const h = header();
  const listeners = {};
  h.doc.addEventListener = (name, fn) => { listeners[name] = fn; };
  status.boot(h.doc, { getMessage: message });

  listeners["wasla:live-rendered"]({ detail: { printing: { ...CLEAN, failedReceipts: 1 } } });
  assert.equal(h.words.textContent, "[failed: 1]");
  listeners["wasla:live-rendered"]({ detail: { printing: null } });
  assert.equal(h.words.textContent, "[failed: 1]");
  listeners["wasla:live-rendered"]({ detail: { printing: CLEAN } });
  assert.equal(h.chip.hidden, true);
});

// The order store: the per-order receipt marker (option B) travels on each order.
const store = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-store.js");

function snapshotWith(order) {
  return {
    serverTimeUtc: "2026-10-13T09:30:00Z",
    todayOrderCount: 1,
    cancelledOrderCount: 0,
    orders: [{
      id: "81000000-0000-4000-8000-0000000000a1",
      displayNumber: "YS-48211",
      platform: "Yemeksepeti",
      status: "Preparing",
      receivedAtUtc: "2026-10-13T09:20:00Z",
      customerName: "Test Customer",
      totalAmount: 100,
      items: [],
      ...order
    }]
  };
}

test("the store accepts an order's receipt problem as a word or null, and refuses anything else", () => {
  for (const value of [undefined, null, "Waiting", "Stuck", "Failed"]) {
    assert.deepEqual(store.validateSnapshot(snapshotWith({ receiptProblem: value })), { ok: true });
  }
  for (const value of [1, true, {}, []]) {
    assert.deepEqual(store.validateSnapshot(snapshotWith({ receiptProblem: value })), { ok: false, reason: "receiptProblem" });
  }
});

test("a receipt problem alone does not change the card's content, so the card and an open detail are not rebuilt", () => {
  const order = snapshotWith({}).orders[0];
  assert.equal(
    store.orderContentSignature({ ...order, receiptProblem: "Failed" }),
    store.orderContentSignature({ ...order, receiptProblem: null }));
});

test("counts are written in the page's culture, like the Live Screen's other counts", () => {
  const printing = { ...CLEAN, failedReceipts: 2, waitingReceipts: 12 };
  assert.deepEqual(status.parts(printing, message, (n) => "#" + n), ["[failed: #2]", "[waiting: #12]"]);
  assert.equal(status.numberFormatter("ar-SA")(3), new Intl.NumberFormat("ar-SA").format(3));
  assert.equal(status.numberFormatter("tr-TR")(3), "3");
  // An unusable culture falls back to plain digits rather than breaking the warning.
  assert.equal(status.numberFormatter("not a culture!")(3), "3");
});
