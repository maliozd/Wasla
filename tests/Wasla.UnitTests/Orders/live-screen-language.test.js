// WAS-405: the Live Screen's own rules for following a language change: it goes on ringing, keeps its place, and an order
// that arrives while it loads again is announced.
const test = require("node:test");
const assert = require("node:assert/strict");
const live = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-language.js");
const store = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-store.js");

function page(options) {
  const o = Object.assign({ sound: true, hidden: false, chromium: true, storage: new Map(), now: 5000, view: "focus", order: "b" }, options);
  const listeners = [];
  const it = { shown: {}, did: [], holds: null, leave: null };
  const document = {
    hidden: o.hidden,
    querySelector: function (selector) { return it.shown[selector] ? { hidden: false } : null; },
    addEventListener: function (type, fn, how) { listeners.push({ type: type, fn: fn, once: !!(how && how.once) }); }
  };
  const window = {
    document: document,
    navigator: o.chromium ? { userAgentData: {} } : {},
    Date: { now: function () { return o.now; } },
    scrollY: 340,
    scrollTo: function (to) { it.did.push("scroll " + to.top); },
    sessionStorage: {
      getItem: function (key) { return o.storage.has(key) ? o.storage.get(key) : null; },
      setItem: function (key, value) { o.storage.set(key, value); },
      removeItem: function (key) { o.storage.delete(key); }
    },
    WaslaLanguage: {
      holdWhile: function (fn) { it.holds = fn; },
      beforeReload: function (fn) { it.leave = fn; }
    }
  };
  const O = {
    state: { notificationSettings: o.sound === null ? null : { newOrderSoundEnabled: o.sound } },
    liveView: {
      getView: function () { return o.view; },
      setView: function (view, how) { it.did.push("view " + view + (how.persist === false ? "" : " saved")); }
    },
    liveStore: {
      getSelectedOrderId: function () { return o.order; },
      selectOrder: function (id) { it.did.push("select " + id); }
    }
  };
  it.document = document;
  it.fire = function (type, detail) {
    listeners.filter(function (l) { return l.type === type; }).forEach(function (l) {
      if (l.once) listeners.splice(listeners.indexOf(l), 1);
      l.fn({ detail: detail });
    });
  };
  it.handover = live.create(window, O);
  return it;
}

const orders = function () { return { orders: Array.prototype.map.call(arguments, function (id) { return { id: id }; }) }; };

test("with the sound on it follows only while it is shown and in a browser that keeps the sound", function () {
  assert.equal(page().holds(), false);
  assert.equal(page({ hidden: true }).holds(), true);
  assert.equal(page({ chromium: false }).holds(), true);
  // Settings that are not known yet count as on.
  assert.equal(page({ sound: null, hidden: true }).holds(), true);
  // Nothing to lose without the sound.
  assert.equal(page({ sound: false, hidden: true, chromium: false }).holds(), false);
});

test("a hidden screen follows when it is shown", function () {
  const screen = page({ hidden: true });
  assert.equal(screen.holds(), true);
  screen.document.hidden = false;
  assert.equal(screen.holds(), false);
});

test("it stays while it rings and while an order fills a phone's screen", function () {
  for (const selector of ["#ordersLiveDisplayStopSound", ".wasla-live-focus--show-detail"]) {
    const screen = page();
    screen.shown[selector] = true;
    assert.equal(screen.holds(), true, selector);
  }
});

test("the next page opens in the same view, at the same order and place, once", function () {
  const storage = new Map();
  const before = page({ storage: storage });
  before.fire("wasla:live-rendered", orders("a", "b"));
  before.leave();

  const after = page({ storage: storage, now: 6500 });
  assert.deepEqual(after.handover.knownOrders(), ["a", "b"]);
  after.fire("DOMContentLoaded");
  after.fire("wasla:live-rendered", orders("a", "b"));
  after.fire("wasla:live-rendered", orders("a", "b"));
  assert.deepEqual(after.did, ["view focus", "select b", "scroll 340"]);

  // A later reload by the user opens as always.
  const later = page({ storage: storage, now: 9000 });
  later.fire("DOMContentLoaded");
  assert.equal(later.handover.knownOrders(), null);
  assert.deepEqual(later.did, []);
});

test("an old handover, whose page never came, is not used", function () {
  const storage = new Map();
  const before = page({ storage: storage });
  before.fire("wasla:live-rendered", orders("a"));
  before.leave();
  assert.equal(page({ storage: storage, now: 5000 + 61000 }).handover.knownOrders(), null);
});

function firstRead(knownOrders, ids) {
  const announced = [];
  const coordinator = store.createRefreshCoordinator({
    knownOrders: knownOrders,
    setTimeout: function () { return 0; },
    clearTimeout: function () {},
    createAbortController: function () { return { signal: {}, abort: function () {} }; },
    fetchSnapshot: function () {
      return Promise.resolve({
        kind: "ok",
        snapshot: {
          serverTimeUtc: "2027-01-01T10:00:00Z", todayOrderCount: 0, cancelledOrderCount: 0,
          orders: ids.map(function (id) {
            return {
              id: id, displayNumber: id, platform: "Trendyol", status: "New", receivedAtUtc: "2027-01-01T09:59:00Z",
              customerName: "", totalAmount: 1, changeVersion: 1, items: []
            };
          })
        }
      });
    },
    onStatus: function () {},
    onAccepted: function () { return { accepted: true }; },
    onNotify: function (_, meta) { announced.push(meta.newIds); }
  });
  return coordinator.start().then(function () {
    return new Promise(function (resolve) { setImmediate(function () { resolve(announced); }); });
  });
}

test("an order that arrived while the page loaded again is announced; the ones known before are not", async function () {
  const [first, second, late] = [1, 2, 3].map(function (n) { return "8a1f0c6e-0000-4000-8000-00000000000" + n; });
  assert.deepEqual(await firstRead([first, second], [first, second, late]), [[late]]);
  assert.deepEqual(await firstRead([first, second], [second]), []);
  // The restaurant had no order when the page left.
  assert.deepEqual(await firstRead([], [late]), [[late]]);
  // Any other load: what is there is the baseline.
  assert.deepEqual(await firstRead(null, [first, late]), []);
});
