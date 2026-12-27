// The Orders list read again after an action, with and without the side window over it (orders-table.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-table.js"), "utf8");

function flush() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

function harness(search) {
  const requests = [];
  const shown = [];
  const container = { innerHTML: "first", querySelectorAll: function () { return []; } };
  const O = {
    opts: { pageMode: "orders", tableUrl: "/orders/table" },
    getMessage: function (key) { return "msg:" + key; },
    isDebugEnabled: function () { return false; },
    debugLog: function () {},
    debugWarn: function () {},
    showOrdersWarning: function (key) { shown.push(key); }
  };
  const window = { WaslaOrders: O, location: { origin: "https://tenant.test", search: search || "" } };
  vm.runInNewContext(source, {
    window: window,
    document: {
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
  });
  return { O: O, window: window, requests: requests, shown: shown, container: container };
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
