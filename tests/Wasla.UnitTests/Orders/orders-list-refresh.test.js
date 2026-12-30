// The Orders list read again after an action, with and without the side window over it (orders-table.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const pressHoldSource = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/wasla-press-hold.js"), "utf8");
const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-table.js"), "utf8");

function flush() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

function harness(search) {
  const requests = [];
  const shown = [];
  const container = { innerHTML: "first", querySelectorAll: function () { return []; }, contains: function (el) { return el === "row"; } };
  const listeners = {};
  const listen = function (type, handler) { listeners[type] = handler; };
  // Timers run only when the test moves the time.
  let now = 0;
  let timers = [];
  const O = {
    opts: { pageMode: "orders", tableUrl: "/orders/table" },
    getMessage: function (key) { return "msg:" + key; },
    isDebugEnabled: function () { return false; },
    debugLog: function () {},
    debugWarn: function () {},
    showOrdersWarning: function (key) { shown.push(key); }
  };
  const window = { WaslaOrders: O, location: { origin: "https://tenant.test", search: search || "" }, addEventListener: listen };
  const context = {
    window: window,
    document: {
      addEventListener: listen,
      getElementById: function (id) { return id === "ordersTableHost" ? container : null; },
      createElement: function () { return { innerHTML: "", querySelector: function () { return null; }, querySelectorAll: function () { return []; } }; },
      querySelector: function () { return null; },
      querySelectorAll: function () { return []; }
    },
    fetch: function (url) {
      return new Promise(function (resolve, reject) {
        requests.push({
          url: new URL(url),
          answer: function (status, html) { resolve({ ok: status === 200, status: status, text: async function () { return html; } }); },
          fail: function () { reject(new TypeError("Failed to fetch")); }
        });
      });
    },
    URL: URL, URLSearchParams: URLSearchParams, Date: Date, console: console
  };
  window.document = context.document;
  window.setTimeout = function (run, ms) { const timer = { at: now + ms, run: run }; timers.push(timer); return timer; };
  window.clearTimeout = function (timer) { timers = timers.filter(function (t) { return t !== timer; }); };
  vm.createContext(context);
  vm.runInContext(pressHoldSource, context);
  vm.runInContext(source, context);
  O.table.initPressHold();
  return {
    O: O, window: window, requests: requests, shown: shown, container: container,
    send: function (type, event) { listeners[type](event || {}); },
    later: async function (ms) {
      now += ms;
      const due = timers.filter(function (t) { return t.at <= now; });
      timers = timers.filter(function (t) { return t.at > now; });
      due.forEach(function (t) { t.run(); });
      await flush();
    }
  };
}

test("a late answer never replaces a newer list, and both callers learn the newer result", async function () {
  const h = harness();
  const first = h.O.table.refreshOrdersTable();
  const second = h.O.table.refreshOrdersTable();
  h.requests[1].answer(200, "new list");
  await flush();
  assert.equal(h.container.innerHTML, "new list");

  h.requests[0].answer(200, "old list");
  assert.equal(await first, true);
  assert.equal(await second, true);
  assert.equal(h.container.innerHTML, "new list");
});

test("a late failure says nothing about a list that was read since", async function () {
  for (const late of ["answer", "fail"]) {
    const h = harness();
    const first = h.O.table.refreshOrdersTable();
    const second = h.O.table.refreshOrdersTable();
    h.requests[1].answer(200, "new list");
    await second;
    h.requests[0][late](500, "error");
    assert.equal(await first, true);
    assert.deepEqual(h.shown, []);
  }
});

test("while the side window shows an order the list keeps its own filters, not the address's", async function () {
  const h = harness("?returnUrl=%2Forders");
  h.O.table.listSearch = "?status=New&page=2";
  let marked = 0;
  h.O.orderWindow = { onListRefreshed: function () { marked += 1; } };

  const refresh = h.O.table.refreshOrdersTable();
  assert.equal(h.requests[0].url.searchParams.get("status"), "New");
  assert.equal(h.requests[0].url.searchParams.get("page"), "2");
  assert.equal(h.requests[0].url.searchParams.get("returnUrl"), null);
  h.requests[0].answer(200, "list");
  assert.equal(await refresh, true);
  assert.equal(marked, 1, "the open order's row is marked again");

  h.O.table.listSearch = null;
  h.window.location.search = "?page=3";
  h.O.table.refreshOrdersTable();
  assert.equal(h.requests[1].url.searchParams.get("page"), "3");
});

// A pressed row or button must still be there when the press ends, or the browser makes no click (WAS-383).
test("the list is not replaced under a press, and is right after it ends", async function () {
  for (const end of ["pointerup", "pointercancel", "blur"]) {
    const h = harness();
    const refresh = h.O.table.refreshOrdersTable();
    h.send("pointerdown", { button: 0, target: "row" });
    h.requests[0].answer(200, "new list");
    await flush();
    await h.later(2000);
    assert.equal(h.container.innerHTML, "first", "replaced under the press");

    h.send(end);
    await flush();
    assert.equal(h.container.innerHTML, "first", "replaced before the click that follows " + end);
    await h.later(100);
    assert.equal(h.container.innerHTML, "new list", "not replaced after " + end);
    assert.equal(await refresh, true);
  }
});

test("a press whose end is never seen holds the list for five seconds only", async function () {
  const h = harness();
  h.send("pointerdown", { button: 0, target: "row" });
  const refresh = h.O.table.refreshOrdersTable();
  h.requests[0].answer(200, "new list");
  await flush();
  await h.later(4999);
  assert.equal(h.container.innerHTML, "first");
  await h.later(1);
  assert.equal(h.container.innerHTML, "new list");
  assert.equal(await refresh, true);

  h.O.table.refreshOrdersTable();
  h.requests[1].answer(200, "newer list");
  await flush();
  assert.equal(h.container.innerHTML, "newer list", "the forgotten press still holds the list");
});

test("only the newest list is shown after a press", async function () {
  const h = harness();
  h.send("pointerdown", { button: 0, target: "row" });
  const first = h.O.table.refreshOrdersTable();
  h.requests[0].answer(200, "old list");
  await flush();
  const second = h.O.table.refreshOrdersTable();
  h.send("pointerup");
  await h.later(100);
  assert.equal(h.container.innerHTML, "first");
  h.requests[1].answer(200, "new list");
  assert.equal(await first, true);
  assert.equal(await second, true);
  assert.equal(h.container.innerHTML, "new list");
});

test("a press outside the list, or with another button, does not hold it", async function () {
  for (const event of [{ button: 0, target: "filter" }, { button: 2, target: "row" }]) {
    const h = harness();
    h.send("pointerdown", event);
    h.O.table.refreshOrdersTable();
    h.requests[0].answer(200, "new list");
    await flush();
    assert.equal(h.container.innerHTML, "new list");
  }
});
