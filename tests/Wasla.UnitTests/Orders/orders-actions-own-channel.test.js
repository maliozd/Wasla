// The words of the order actions for an order of the restaurant's own channel (WAS-414): orders-actions.js asks and answers
// without naming a platform for it, and as before for every other order. No browser and no server.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const source = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-actions.js"), "utf8");

function element(attributes, text) {
  const values = new Map(Object.entries(attributes));
  return {
    textContent: text || "",
    hidden: false,
    isConnected: false,
    getAttribute: name => (values.has(name) ? values.get(name) : null),
    hasAttribute: name => values.has(name),
    setAttribute: (name, value) => { values.set(name, String(value)); },
    removeAttribute: name => { values.delete(name); },
    addEventListener() { },
    removeEventListener() { },
    querySelector: () => null,
    querySelectorAll: () => [],
    closest() { return null; }
  };
}

function button(platform, action, variant) {
  const attributes = { "data-order-action": action, "data-order-id": "order-1", "data-order-platform": platform };
  if (variant) attributes["data-order-variant"] = variant;
  const self = element(attributes);
  self.closest = selector => (selector === ".modal" || selector === "[data-order-id]:not([data-order-action])" ? null : self);
  return self;
}

/** Loads the script; press() runs the page's click handler to its end. */
function load({ dialog, rowStatus, respond }) {
  const asked = [];
  const toasts = [];
  const listeners = {};
  const document = {
    addEventListener: (name, handler, capture) => { if (!capture) (listeners[name] = listeners[name] || []).push(handler); },
    removeEventListener() { },
    dispatchEvent() { },
    getElementById: () => null,
    querySelectorAll: () => [],
    querySelector: selector => {
      if (selector === "[data-order-reject-dialog]") return dialog ? dialog.element : null;
      return rowStatus && selector.startsWith("[data-order-status]") ? element({ "data-order-status": rowStatus }) : null;
    },
    createElement: () => ({ setAttribute() { } })
  };
  const toast = type => (message, options) => toasts.push([type, message, options.key]);
  const window = {
    WaslaOrders: {
      opts: {},
      table: { refreshOrdersTable: async () => true },
      getMessage: key => key,
      isDebugEnabled: () => false
    },
    WaslaConfirm: {
      isOpen: () => false,
      announce() { },
      renderIdentity() { },
      whenHidden: async target => { if (dialog && target === dialog.element) dialog.close(); return true; },
      ask: async question => { asked.push(question.body); return !!respond; }
    },
    WaslaToast: { success: toast("success"), error: toast("error"), warning: toast("warning") }
  };
  if (dialog) window.bootstrap = { Modal: { getOrCreateInstance: () => ({ show: () => dialog.show() }) } };
  new Function("window", "document", "fetch", "CustomEvent", source)(window, document, async () => respond(), class { });
  listeners.DOMContentLoaded.forEach(run => run());
  return {
    asked,
    toasts,
    async press(btn) {
      listeners.click.forEach(run => run({ target: btn, detail: 0, preventDefault() { } }));
      for (let i = 0; i < 20; i++) await new Promise(resolve => setImmediate(resolve));
    }
  };
}

test("an own-channel order's questions name no platform, and a platform order keeps its own", async () => {
  const page = load({});
  const steps = [["approve"], ["mark-ready"], ["hand-to-courier"], ["mark-delivered"], ["mark-delivered", "delivery"], ["mark-delivered", "delivery-in-wasla"]];
  for (const [action, variant] of steps) await page.press(button("OwnChannel", action, variant));
  assert.deepEqual(page.asked.splice(0), [
    "ordersOwnChannelApproveConfirmMessage",
    "ordersOwnChannelMarkReadyConfirmMessage",
    "ordersOwnChannelHandToCourierConfirmMessage",
    "ordersOwnChannelMarkDeliveredConfirmMessage",
    "ordersOwnChannelMarkDeliveredConfirmMessage",
    "ordersOwnChannelMarkDeliveredConfirmMessage"
  ]);

  for (const [action, variant] of steps) await page.press(button("TrendyolYemek", action, variant));
  assert.deepEqual(page.asked, [
    "ordersApproveConfirmMessage",
    "ordersMarkReadyConfirmMessage",
    "ordersHandToCourierConfirmMessage",
    "ordersMarkPickedUpConfirmMessage",
    "ordersMarkDeliveredConfirmMessage",
    "ordersMarkDeliveredInWaslaConfirmMessage"
  ]);
});

test("an answer that did not come sends nobody to a platform's panel for an own-channel order", async () => {
  for (const [platform, expected] of [["OwnChannel", "ordersOwnChannelActionStillWaiting"], ["Yemeksepeti", "ordersActionStillWaiting"]]) {
    const page = load({ rowStatus: "Preparing", respond: () => ({ ok: false, status: 500, json: async () => null }) });
    await page.press(button(platform, "mark-ready"));
    assert.deepEqual(page.toasts.map(t => t[1]), ["ordersActionChecking", expected]);
  }
});

test("a refusal without a message does not blame the connection for an own-channel order", async () => {
  for (const [platform, expected] of [["OwnChannel", "ordersActionFailed"], ["Yemeksepeti", "ordersOrderActionFailed"]]) {
    const page = load({ respond: () => ({ ok: false, status: 400, json: async () => null }) });
    await page.press(button(platform, "mark-ready"));
    assert.deepEqual(page.toasts.map(t => t[1]), [expected]);
  }
});

test("the reject dialog speaks of the customer for an own-channel order, and of the platform for the next one", async () => {
  const body = element({ "data-cancel-text": "cancel", "data-own-cancel-text": "own cancel" }, "reject");
  const hint = element({ "data-cancel-text": "", "data-own-reject-text": "own hint", "data-own-cancel-text": "own hint" }, "sent to the platform");
  const groups = ["TrendyolYemek", "OwnChannel"].map(platform => element({ "data-order-reject-reasons": platform }));
  const parts = new Map();
  const dialog = { element: element({}), show() { }, close() { } };
  const hidden = [];
  dialog.element.addEventListener = (name, handler) => { if (name === "hidden.bs.modal") hidden.push(handler); };
  dialog.show = () => hidden.splice(0).forEach(run => run());
  dialog.element.querySelectorAll = selector =>
    (selector === "[data-order-reject-reasons]" ? groups : selector === "[data-cancel-text]" ? [body, hint] : []);
  dialog.element.querySelector = selector => {
    if (!parts.has(selector)) parts.set(selector, element({}));
    return parts.get(selector);
  };
  const page = load({ dialog });
  const shown = async (platform, action) => {
    await page.press(button(platform, action));
    return [body.textContent, hint.textContent, groups.filter(g => !g.hidden).map(g => g.getAttribute("data-order-reject-reasons"))];
  };

  assert.deepEqual(await shown("OwnChannel", "reject"), ["reject", "own hint", ["OwnChannel"]]);
  assert.deepEqual(await shown("OwnChannel", "cancel"), ["own cancel", "own hint", ["OwnChannel"]]);
  assert.deepEqual(await shown("TrendyolYemek", "cancel"), ["cancel", "", ["TrendyolYemek"]]);
  assert.deepEqual(await shown("TrendyolYemek", "reject"), ["reject", "sent to the platform", ["TrendyolYemek"]]);
  assert.deepEqual(page.asked, [], "the reason dialog stands in the place of the question");
});
