// WAS-358 Order settings script: the order numbering has its own save, which carries no other setting, and no other save
// carries it. The line that says when a changed choice starts comes from the server's answer.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(
  require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-order-settings.js"),
  "utf8"
);

function control(props) {
  const listeners = [];
  return Object.assign({
    attrs: {},
    addEventListener: function (name, fn) { listeners.push(fn); },
    change: function () { listeners.forEach(fn => fn({ target: this })); },
    setAttribute: function (name, value) { this.attrs[name] = value; },
    removeAttribute: function (name) { delete this.attrs[name]; }
  }, props);
}

function settle() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

/** The page after its first read; every POST is answered by <c>answer</c>. */
async function page(saved, answer) {
  const toggle = control({ checked: false });
  const keep = control({ name: "orderNumbering", value: "KeepCounting", checked: false });
  const daily = control({ name: "orderNumbering", value: "RestartDaily", checked: false });
  const choices = control({});
  const pendingText = { textContent: "" };
  const pending = { hidden: true, querySelector: function () { return pendingText; } };
  const byId = { autoApproveToggle: toggle, orderNumberingChoices: choices, orderNumberingPending: pending };
  const posts = [];
  const urls = [];
  const states = [];
  let ready = null;
  const document = {
    getElementById: function (id) { return byId[id] || null; },
    querySelector: function (selector) {
      return selector.indexOf("orderNumbering") >= 0 ? [keep, daily].find(r => r.checked) || null : null;
    },
    querySelectorAll: function (selector) { return selector.indexOf("orderNumbering") >= 0 ? [keep, daily] : []; },
    addEventListener: function (name, fn) { if (name === "DOMContentLoaded") ready = fn; }
  };
  const O = {
    opts: {},
    getMessage: function (key) { return key; },
    isDebugEnabled: function () { return false; },
    settingsRowFeedback: { show: function (el, state) { states.push(state); return true; } }
  };
  const fetch = function (url, options) {
    if (!options.method) return Promise.resolve({ ok: true, json: () => Promise.resolve(saved) });
    const body = Object.fromEntries(options.body);
    posts.push(body);
    urls.push(url);
    return Promise.resolve(answer(body));
  };
  vm.runInNewContext(source, { window: { WaslaOrders: O }, document: document, fetch: fetch, URLSearchParams: URLSearchParams });
  ready();
  await settle();
  return {
    toggle: toggle, choices: choices, pending: pending, pendingText: pendingText, posts: posts, urls: urls, states: states,
    choose: async function (value) {
      keep.checked = value === "KeepCounting";
      daily.checked = value === "RestartDaily";
      (keep.checked ? keep : daily).change();
      await settle();
      await settle();
    },
    chosen: function () { return keep.checked ? "KeepCounting" : daily.checked ? "RestartDaily" : null; }
  };
}

const counting = {
  autoApproveNewOrders: false, autoPrintReceiptOnAutoApprove: true, receiptCreationTiming: "OnAccepted",
  receiptPrintCopyCount: 2, orderNumbering: "KeepCounting", orderNumberingPending: null
};
const ok = body => ({ ok: true, json: () => Promise.resolve(body) });

test("choosing the daily numbers saves only the choice, and shows when it starts", async function () {
  const p = await page(counting, body => ok(Object.assign({}, counting, { orderNumbering: body.orderNumbering, orderNumberingPending: "from 05:00" })));
  assert.equal(p.chosen(), "KeepCounting");
  assert.equal(p.pending.hidden, true);

  await p.choose("RestartDaily");
  assert.deepEqual(p.posts, [{ orderNumbering: "RestartDaily" }]);
  assert.deepEqual(p.urls, ["/orders/order-settings/numbering"]);
  assert.equal(p.chosen(), "RestartDaily");
  assert.equal(p.pending.hidden, false);
  assert.equal(p.pendingText.textContent, "from 05:00");
  assert.deepEqual(p.states, ["saving", "saved"]);
  assert.equal("aria-busy" in p.choices.attrs, false);
});

test("a page opened before Auto Approve was turned off elsewhere does not turn it on again with the numbering", async function () {
  const opened = Object.assign({}, counting, { autoApproveNewOrders: true, receiptPrintCopyCount: 1 });
  // The server applies the numbering and answers with everything it has saved: Auto Approve is off by now.
  const p = await page(opened, body => ok(Object.assign({}, counting, { orderNumbering: body.orderNumbering, orderNumberingPending: "from 05:00" })));
  assert.equal(p.toggle.checked, true);

  await p.choose("RestartDaily");
  assert.deepEqual(Object.keys(p.posts[0]), ["orderNumbering"]);
  assert.equal(p.toggle.checked, false);

  // The next save of another setting starts from the answer, not from what the page showed when it was opened.
  p.toggle.checked = true;
  p.toggle.change();
  await settle();
  await settle();
  assert.deepEqual(p.posts[1], { autoApproveNewOrders: "true", autoPrintReceiptOnAutoApprove: "true", receiptPrintCopyCount: "2" });
  assert.equal(p.urls[1], "/orders/order-settings");
});

test("another switch does not send the numbering, and shows what is saved now", async function () {
  // Another tab chose the daily numbers after this page was opened.
  const p = await page(counting, () => ok(Object.assign({}, counting, { autoApproveNewOrders: true, orderNumbering: "RestartDaily", orderNumberingPending: "from 05:00" })));

  p.toggle.checked = true;
  p.toggle.change();
  await settle();
  await settle();
  assert.equal("orderNumbering" in p.posts[0], false);
  assert.equal(p.chosen(), "RestartDaily");
  assert.equal(p.pending.hidden, false);
});

test("a failed save returns to the saved choice", async function () {
  const p = await page(counting, () => ({ ok: false, status: 500, json: () => Promise.resolve({ message: "no" }) }));

  await p.choose("RestartDaily");
  assert.equal(p.chosen(), "KeepCounting");
  assert.equal(p.pending.hidden, true);
  assert.deepEqual(p.states, ["saving", "failed"]);
});
