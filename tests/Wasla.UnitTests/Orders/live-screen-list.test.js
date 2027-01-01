// The Live Screen's List, "Tabela" on the screen: the order of its lines, how heavy a waiting time looks and the few
// words on a line (orders-live-list.js). How the store draws it is in live-screen-coordinator.test.js.
const test = require("node:test");
const assert = require("node:assert/strict");
const list = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-list.js");
const tones = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-new-order-tones.js");

const NOW = "2026-12-31T16:40:00Z"; // 19:40 in Türkiye
const at = minutes => new Date(Date.parse(NOW) + minutes * 60000).toISOString();
const order = (id, minutesAgo, patch) => Object.assign({
  id: id, status: "Preparing", platform: "Yemeksepeti", placedAtUtc: at(-minutesAgo), receivedAtUtc: at(-minutesAgo), items: [], fulfillmentMode: null
}, patch);
const preOrder = (id, minutesAgo, requestedIn, patch) => order(id, minutesAgo, Object.assign({ isPreOrder: true, requestedTime: { atUtc: at(requestedIn), kind: "Delivery" } }, patch));
const sorted = (orders, expiring) => orders.slice().sort((a, b) => list.compare(a, b, o => (expiring || []).includes(o.id))).map(o => o.id);

test("the longest wait stands on top, and the order does not depend on the time of day", () => {
  assert.deepEqual(sorted([order("a", 3), order("b", 32), order("c", 12)]), ["b", "c", "a"]);
  // Two orders of the same moment keep their places at every refresh.
  assert.deepEqual(sorted([order("b", 5), order("a", 5)]), ["a", "b"]);
  assert.deepEqual(sorted([order("a", 5), order("b", 5)]), ["a", "b"]);
  // Without a platform time the arrival counts.
  assert.equal(list.waitsSince(order("a", 5, { placedAtUtc: null })), Date.parse(at(-5)));
});

test("orders about to be cancelled come first, the least time left on top", () => {
  const due = minutes => ({ status: "New", acceptDeadline: { dueAtUtc: at(minutes) } });
  assert.deepEqual(sorted([order("old", 25, { status: "New" }), order("four", 6, due(4)), order("two", 8, due(2)), order("fresh", 1, due(9))], ["four", "two"]),
    ["two", "four", "old", "fresh"]);
});

test("a pre-order stands last until 30 minutes before its time, and then its wait grows", () => {
  assert.equal(list.PRE_ORDER_MINUTES, 30);
  // Placed hours ago for 21:00: behind an order of one minute ago.
  assert.deepEqual(sorted([preOrder("pre", 300, 80), order("a", 1), order("b", 9)]), ["b", "a", "pre"]);
  // 18 minutes before its time it has waited 12: between the two.
  assert.deepEqual(sorted([preOrder("pre", 300, 18), order("a", 1), order("b", 20)]), ["b", "pre", "a"]);
  assert.deepEqual([31, 30, 21, 20, 11, 10, 1, 0, -5].map(left => list.waitWeight(preOrder("pre", 300, left), NOW)),
    ["", "", "", "ink", "ink", "bold", "bold", "dark", "dark"]);
  // A New one waits to be accepted from its arrival, as its deadline does.
  assert.equal(list.waitsSince(preOrder("pre", 300, 80, { status: "New", receivedAtUtc: at(-2) })), Date.parse(at(-2)));
});

test("a waiting time gets heavier at 10, 20 and 30 minutes, only while the restaurant works on the order", () => {
  assert.deepEqual(list.WAIT_MINUTES, { ink: 10, bold: 20, dark: 30 });
  const weights = status => [0, 9, 10, 19, 20, 29, 30, 200].map(minutes => list.waitWeight(order("a", minutes, { status }), NOW));
  const growing = ["", "", "ink", "ink", "bold", "bold", "dark", "dark"];
  assert.deepEqual(weights("Preparing"), growing);
  assert.deepEqual(weights("ReadyForPickup"), growing);
  assert.deepEqual(new Set(weights("New").concat(weights("OnTheWay"))), new Set([""]));
});

const words = { message: key => key, removedMark: " (çıkarıldı)", count: String, requestedTime: o => (o.requestedTime ? "21:00" : ""), requestedTimeMeaning: () => "for the customer 21:00" };
const marks = patch => {
  const found = list.marksOf(order("a", 5, patch), words);
  return { first: found.first && found.first.text, rest: found.rest.map(m => m.text), kitchen: found.kitchen.map(m => m.text) };
};

test("a left-out ingredient and a note always stand on the line", () => {
  assert.deepEqual(marks({}), { first: null, rest: [], kitchen: [] });
  assert.deepEqual(marks({ customerNote: "  " }).kitchen, []);
  assert.deepEqual(marks({ customerNote: "Kapıda" }).kitchen, ["itemNote"]);
  // Also of a product the line does not name.
  const items = [{ options: [] }, { options: ["Acılı"] }, { options: ["Soğan (çıkarıldı)", "Turşu (çıkarıldı)"], notes: "Az pişmiş" }];
  assert.deepEqual(marks({ items }).kitchen, ["\u2212 Soğan +1", "itemNote"]);
  // On the way there is nothing left to prepare.
  assert.deepEqual(marks({ items, customerNote: "Kapıda", status: "OnTheWay" }).kitchen, []);
});

test("of everything else the most urgent word stands on the line, and the rest is counted", () => {
  assert.deepEqual(marks({
    itemChange: { kind: "NotTold" }, receiptProblem: "Failed", courierArrival: { state: "Waiting" }, fulfillmentMode: "CustomerPickup", platform: "TrendyolYemek", customerNote: "x"
  }), { first: "itemChangeNotToldTrendyolYemek", rest: ["receiptProblemFailed", "courierWaitingShort", "fulfillmentPickup"], kitchen: ["itemNote"] });
  assert.equal(marks({ receiptProblem: "Waiting", courierArrival: { state: "NotAssigned" } }).first, "courierNotAssigned");
  assert.equal(marks({ itemChange: { kind: "Waiting" }, courierArrival: { state: "AtRestaurant" } }).first, "courierAtRestaurant");
});

test("every state the server can name has its words, and an estimate or an unknown value says nothing", () => {
  for (const kind of ["Waiting", "Checking", "NotDone", "NotTold", "Accepted", "Refused", "Unknown", "Changed", "ChangedWithoutAmounts"]) assert.ok(marks({ itemChange: { kind } }).first, kind);
  for (const receiptProblem of ["Waiting", "Stuck", "Failed"]) assert.ok(marks({ receiptProblem }).first, receiptProblem);
  for (const state of ["NotAssigned", "Nearby", "AtRestaurant", "Waiting"]) assert.ok(marks({ courierArrival: { state } }).first, state);
  for (const patch of [{ courierArrival: { state: "Estimated" } }, { itemChange: { kind: "toString" } }, { receiptProblem: "Fine" }, { fulfillmentMode: "RestaurantCourier" }])
    assert.equal(marks(patch).first, null, JSON.stringify(patch));
});

test("a New pre-order names its time, because its time column says how long it waits", () => {
  assert.equal(marks({ isPreOrder: true, requestedTime: { atUtc: at(80) }, status: "New" }).first, "preOrder 21:00");
  assert.equal(marks({ isPreOrder: true, requestedTime: { atUtc: at(80) } }).first, "preOrder");
  assert.equal(marks({ isPreOrder: true, requestedTime: null, status: "New" }).first, "preOrder");
  // Accepted, the time column shows the time, and the word's tooltip says whose it is.
  const title = patch => list.marksOf(order("a", 5, Object.assign({ isPreOrder: true, requestedTime: { atUtc: at(80) } }, patch)), words).first.title;
  assert.equal(title({}), "preOrder \u00b7 for the customer 21:00");
  assert.equal(title({ status: "New" }), "preOrder 21:00");
});

test("Gel Al names when the customer comes, once, and only a time the platform stated", () => {
  const pickup = patch => marks(Object.assign({ fulfillmentMode: "CustomerPickup", requestedTime: { atUtc: at(25), kind: "CustomerPickup" } }, patch));
  for (const status of ["New", "Preparing", "ReadyForPickup"]) assert.equal(pickup({ status }).first, "fulfillmentPickup 21:00", status);
  assert.equal(pickup({ requestedTime: null }).first, "fulfillmentPickup");
  assert.equal(pickup({ requestedTime: { atUtc: at(25), kind: "Delivery" } }).first, "fulfillmentPickup");
  // An accepted pre-order shows the time in its time column; a New one names it once.
  assert.deepEqual(pickup({ isPreOrder: true }), { first: "fulfillmentPickup", rest: ["preOrder"], kitchen: [] });
  assert.deepEqual(pickup({ isPreOrder: true, status: "New" }), { first: "fulfillmentPickup 21:00", rest: ["preOrder"], kitchen: [] });
});

test("the band leaves its words and Approve legible in every highlight colour", () => {
  const rgb = hex => [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16));
  const contrast = (a, b) => tones.contrastRatio(rgb(a), rgb(b));
  for (const color of ["orange", "blue", "green", "red", "#ffffff", "#000000", "#1e3a8a", "#ffff00", "#7f7f7f"]) {
    const { light, dark } = tones.newOrderTones(color);
    assert.ok(contrast(light.band, "#1d1d1b") >= 4.5, `${color}: words, light`);
    assert.ok(contrast(light.band, "#2e7a50") >= 3, `${color}: Approve, light`);
    assert.ok(contrast(dark.band, "#ffffff") >= 4.5, `${color}: words, dark`);
  }
  // The default amber, which the stylesheet draws.
  assert.ok(contrast("#f9dc91", "#1d1d1b") >= 4.5 && contrast("#f9dc91", "#2e7a50") >= 3);
});
