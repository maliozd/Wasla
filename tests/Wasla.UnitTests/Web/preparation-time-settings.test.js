// WAS-356 Order settings script: the preparation time is saved alone, the value in use is always shown, and a save that is
// turned down puts the saved value back.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const { addRequests } = require("./wasla-requests-in-page.js");

const source = fs.readFileSync(
  require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-order-settings.js"),
  "utf8"
);

const settle = () => new Promise(resolve => setImmediate(resolve));

/** A select as a browser has it: a value that is no option shows nothing. */
function select(values) {
  const listeners = [];
  const options = values.map(v => ({ value: v }));
  let value = values[0];
  return {
    id: "preparationMinutesSelect",
    attrs: {},
    options: options,
    get value() { return value; },
    set value(v) { value = options.some(o => o.value === v) ? v : ""; },
    appendChild: function (option) { options.push(option); },
    addEventListener: function (name, fn) { listeners.push(fn); },
    setAttribute: function (name, v) { this.attrs[name] = v; },
    removeAttribute: function (name) { delete this.attrs[name]; },
    choose: async function (v) { this.value = v; listeners.forEach(fn => fn({ target: this })); await settle(); await settle(); }
  };
}

async function page(saved, answer) {
  const control = select(["15", "20", "25"]);
  const posts = [];
  const states = [];
  let ready = null;
  const document = {
    getElementById: id => id === control.id ? control : null,
    querySelector: () => null,
    querySelectorAll: () => [],
    createElement: () => ({}),
    addEventListener: function (name, fn) { if (name === "DOMContentLoaded") ready = fn; }
  };
  const O = {
    opts: {},
    getMessage: key => key === "preparationMinutes" ? "{0} dakika" : key,
    isDebugEnabled: () => false,
    settingsRowFeedback: { show: function (el, state) { states.push(state); return true; } }
  };
  const fetch = function (url, options) {
    if (!options.method) return Promise.resolve({ ok: true, json: () => Promise.resolve(saved) });
    posts.push([url, Object.fromEntries(options.body)]);
    return Promise.resolve(answer());
  };
  vm.runInNewContext(source, addRequests({ window: { WaslaOrders: O }, document: document, fetch: fetch, URLSearchParams: URLSearchParams }));
  ready();
  await settle();
  return { control: control, posts: posts, states: states };
}

const settings = minutes => ({
  autoApproveNewOrders: true, autoPrintReceiptOnAutoApprove: true, receiptCreationTiming: "OnAccepted", receiptPrintCopyCount: 2,
  orderNumbering: "KeepCounting", orderNumberingPending: null, trendyolGoPreparationMinutes: minutes
});

test("choosing a time saves that setting alone", async function () {
  const p = await page(settings(20), () => ({ ok: true, json: () => Promise.resolve(settings(25)) }));
  assert.equal(p.control.value, "20");

  await p.control.choose("25");
  assert.deepEqual(p.posts, [["/orders/order-settings", { trendyolGoPreparationMinutes: "25" }]]);
  assert.equal(p.control.value, "25");
  assert.deepEqual(p.states, ["saving", "saved"]);
  assert.equal("aria-busy" in p.control.attrs, false);
});

test("a saved time the list does not offer is added and shown", async function () {
  const p = await page(settings(17), null);
  assert.equal(p.control.value, "17");
  assert.equal(p.control.options.at(-1).textContent, "17 dakika");
});

test("a refused time goes back to the saved one", async function () {
  const p = await page(settings(20), () => ({ ok: false, status: 400, json: () => Promise.resolve({ message: "no" }) }));

  await p.control.choose("15");
  assert.equal(p.control.value, "20");
  assert.deepEqual(p.states, ["saving", "failed"]);
});
