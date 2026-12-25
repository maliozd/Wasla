// WAS-322: the Orders page's status chips show counts, and a lifecycle action's table refresh updates them from the
// refreshed fragment (data-status-counts), or hides them when the fragment carries none.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-table.js"), "utf8");

function chip(key, text, hidden) {
  return {
    textContent: text,
    hidden: hidden,
    getAttribute: function (name) { return name === "data-status-count" ? key : null; }
  };
}

function load(chips) {
  const O = { opts: { pageMode: "orders" }, isDebugEnabled: function () { return false; }, debugWarn: function () {} };
  const window = { WaslaOrders: O, location: { origin: "https://tenant.test", search: "" } };
  const context = {
    window: window,
    document: { querySelectorAll: function (selector) { return selector === "[data-status-count]" ? chips : []; } },
    URL: URL,
    URLSearchParams: URLSearchParams,
    console: console
  };
  vm.runInNewContext(source, context);
  return O.table;
}

function fragment(countsJson) {
  return {
    querySelector: function (selector) {
      if (selector !== ".orders-table-meta") return null;
      return { getAttribute: function (name) { return name === "data-status-counts" ? countsJson : null; } };
    }
  };
}

test("a refresh writes each chip's new count and shows it", function () {
  const all = chip("All", "8", false);
  const fresh = chip("New", "1", false);
  const failed = chip("Failed", "", true);
  const table = load([all, fresh, failed]);

  table.updateStatusCountsFromTmp(fragment('{"All":7,"New":0,"Failed":2}'));

  assert.equal(all.textContent, "7");
  assert.equal(fresh.textContent, "0");
  assert.equal(failed.textContent, "2");
  assert.equal(failed.hidden, false);
});

test("a fragment without counts hides every chip count", function () {
  const all = chip("All", "8", false);
  const fresh = chip("New", "1", false);
  const table = load([all, fresh]);

  table.updateStatusCountsFromTmp(fragment(null));

  assert.equal(all.hidden, true);
  assert.equal(all.textContent, "");
  assert.equal(fresh.hidden, true);
});

test("a fragment without its meta element leaves the chips alone", function () {
  const all = chip("All", "8", false);
  const table = load([all]);

  table.updateStatusCountsFromTmp({ querySelector: function () { return null; } });

  assert.equal(all.textContent, "8");
  assert.equal(all.hidden, false);
});
