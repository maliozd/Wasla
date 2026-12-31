const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const status = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-automation-status.js");

// Localized copy comes from the page's messages; the test uses markers so it never depends on a culture.
const MESSAGES = {
  automationStatusAutoApproveActive: "[approve on]",
  automationStatusAutoApproveDisabled: "[approve off]",
  automationStatusReceiptPrintingActive: "[receipt on]",
  automationStatusReceiptPrintingDisabled: "[receipt off]"
};
const message = (key) => MESSAGES[key];

function element(id, className) {
  const classes = new Set(className ? className.split(" ") : []);
  const attributes = new Map();
  return {
    id: id,
    textContent: "…",
    hidden: false,
    classList: {
      add: (...names) => names.forEach((name) => classes.add(name)),
      remove: (...names) => names.forEach((name) => classes.delete(name)),
      contains: (name) => classes.has(name)
    },
    classes: classes,
    setAttribute: (name, value) => attributes.set(name, String(value)),
    getAttribute: (name) => (attributes.has(name) ? attributes.get(name) : null),
    removeAttribute: (name) => attributes.delete(name)
  };
}

/** The settings menu as LiveDisplay.cshtml renders it: two muted indicators showing "…" and a hidden explanation. */
function settingsMenu() {
  const muted = "wasla-live-settings-menu__value wasla-orders-status-chip--muted";
  const els = {
    automationStatusAutoApprove: element("automationStatusAutoApprove", muted),
    automationStatusReceipt: element("automationStatusReceipt", muted)
  };
  const listeners = {};
  return {
    els: els,
    getElementById: (id) => els[id] || null,
    addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); },
    dispatch: (type, detail) => (listeners[type] || []).forEach((fn) => fn({ detail: detail }))
  };
}

const ALL_CLASSES = ["wasla-orders-status-chip--active", "wasla-orders-status-chip--muted"];
function chipClass(el) {
  return ALL_CLASSES.filter((name) => el.classes.has(name));
}

test("configured on and Live: Active, and the explanation goes away", () => {
  const doc = settingsMenu();
  status.apply(doc, { autoApprove: "Off", autoReceipt: "Off" }, message);
  const approve = doc.els.automationStatusAutoApprove;

  status.apply(doc, { autoApprove: "Active", autoReceipt: "Active" }, message);

  assert.equal(doc.els.automationStatusAutoApprove, approve, "the same element is updated, nothing is rebuilt");
  assert.equal(approve.textContent, "[approve on]");
  assert.deepEqual(chipClass(approve), ["wasla-orders-status-chip--active"]);
  assert.equal(approve.getAttribute("aria-describedby"), null);
  assert.equal(doc.els.automationStatusReceipt.textContent, "[receipt on]");
});

test("configured off: Off", () => {
  for (const mode of ["Setup", "Live"]) {
    const doc = settingsMenu();
    status.apply(doc, { autoApprove: "Off", autoReceipt: "Off" }, message);
    assert.equal(doc.els.automationStatusAutoApprove.textContent, "[approve off]", mode);
    assert.equal(doc.els.automationStatusReceipt.textContent, "[receipt off]", mode);
    for (const id of ["automationStatusAutoApprove", "automationStatusReceipt"])
      assert.deepEqual(chipClass(doc.els[id]), ["wasla-orders-status-chip--muted"], mode);
    }
});

test("a snapshot without an automation section (the status could not be read) changes nothing", () => {
  const doc = settingsMenu();
  assert.equal(status.apply(doc, null, message), false);
  assert.equal(status.apply(doc, undefined, message), false);
  for (const id of ["automationStatusAutoApprove", "automationStatusReceipt"]) {
    assert.equal(doc.els[id].textContent, "…");
    assert.deepEqual(chipClass(doc.els[id]), ["wasla-orders-status-chip--muted"]);
  }
});

test("an unknown state leaves that indicator as it is", () => {
  const doc = settingsMenu();
  status.apply(doc, { autoApprove: "Active", autoReceipt: "Active" }, message);
  status.apply(doc, { autoApprove: "", autoReceipt: 1 }, message);
  assert.equal(doc.els.automationStatusAutoApprove.textContent, "[approve on]");
  assert.equal(doc.els.automationStatusReceipt.textContent, "[receipt on]");
  assert.equal(status.stateView("Paused", { active: "a", off: "o" }), null);
});

test("each poll's rendered snapshot updates the indicators without a reload", () => {
  const doc = settingsMenu();
  status.boot(doc, { getMessage: message });
  doc.dispatch("wasla:live-rendered", { orders: [], automation: { autoApprove: "Off", autoReceipt: "Off" } });
  assert.equal(doc.els.automationStatusAutoApprove.textContent, "[approve off]");

  doc.dispatch("wasla:live-rendered", { orders: [], automation: { autoApprove: "Active", autoReceipt: "Active" } });
  assert.equal(doc.els.automationStatusAutoApprove.textContent, "[approve on]");
  assert.equal(doc.els.automationStatusReceipt.textContent, "[receipt on]");

  // A later snapshot without the section (a failed status read) keeps the last state.
  doc.dispatch("wasla:live-rendered", { orders: [], automation: null });
  assert.equal(doc.els.automationStatusAutoApprove.textContent, "[approve on]");
});

test("the indicator script only displays the server's answer: no request, no realtime transport, no page inference", () => {
  const source = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-automation-status.js"), "utf8");
  for (const forbidden of ["fetch(", "XMLHttpRequest", "WebSocket", "EventSource", "signalR", "HubConnection", "querySelector", "WaslaGuidedTraining", "localStorage"])
    assert.equal(source.includes(forbidden), false, forbidden);
});
