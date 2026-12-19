// WAS-301 Order settings page script: the summary of the saved notification settings and the result line of a switch.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(
  require.resolve("../../../src/Wasla.Web/wwwroot/js/settings/order-settings-page.js"),
  "utf8"
);

const messages = {
  notificationSummarySoundOn: "Zil sesi: Açık, {0} tekrar",
  notificationSummarySoundOff: "Zil sesi: Kapalı",
  notificationSummaryBrowserOn: "Tarayıcı bildirimi: Açık",
  notificationSummaryBrowserOff: "Tarayıcı bildirimi: Kapalı",
  notificationSummaryHighlight: "Vurgu: {0}, {1}",
  "highlightColor.yellow": "Sarı",
  "highlightColor.red": "Kırmızı",
  "highlightColor.custom": "Özel",
  "highlightBehavior.fade": "Yavaşça sönsün",
  "highlightBehavior.borderGlow": "Kenar parlasın"
};

function page() {
  const listeners = {};
  const items = {
    sound: { textContent: "" },
    browser: { textContent: "" },
    highlight: { textContent: "" }
  };
  const summary = {
    hidden: true,
    querySelector: function (selector) {
      const name = /data-notification-summary="([a-z]+)"/.exec(selector)[1];
      return items[name];
    }
  };
  const document = {
    documentElement: { getAttribute: function (name) { return name === "lang" ? "tr" : null; } },
    getElementById: function (id) { return id === "notificationSettingsSummary" ? summary : null; },
    addEventListener: function (name, fn) { listeners[name] = fn; }
  };
  const O = {
    notificationSettings: { load: function () {}, show: function () {} },
    getMessage: function (key) { return messages[key]; }
  };
  vm.runInNewContext(source, { window: { WaslaOrders: O }, document: document });
  return {
    O: O,
    summary: summary,
    texts: function () { return [items.sound.textContent, items.browser.textContent, items.highlight.textContent]; },
    apply: function (settings) { listeners["wasla:notification-settings-applied"]({ detail: { settings: settings } }); }
  };
}

test("the summary shows the saved sound, browser notification and highlight, once they are applied", function () {
  const p = page();
  assert.equal(p.summary.hidden, true);

  p.apply({ newOrderSoundEnabled: true, newOrderSoundRepeatCount: 3, showBrowserNotification: false, newOrderHighlightColor: "yellow", newOrderHighlightBehavior: "fade" });
  assert.equal(p.summary.hidden, false);
  assert.deepEqual(p.texts(), ["Zil sesi: Açık, 3 tekrar", "Tarayıcı bildirimi: Kapalı", "Vurgu: Sarı, yavaşça sönsün"]);

  // A custom colour is named as such; sound off drops the repeat count.
  p.apply({ newOrderSoundEnabled: false, newOrderSoundRepeatCount: 5, showBrowserNotification: true, newOrderHighlightColor: "#12ab34", newOrderHighlightBehavior: "borderGlow" });
  assert.deepEqual(p.texts(), ["Zil sesi: Kapalı", "Tarayıcı bildirimi: Açık", "Vurgu: Özel, kenar parlasın"]);
});

test("a switch's result goes to its own row, and a control without a result line is left to the caller", function () {
  const p = page();
  const line = {
    hidden: true,
    textContent: "",
    attrs: { "data-label-saving": "Kaydediliyor…", "data-label-saved": "Kaydedildi", "data-label-failed": "Kaydedilemedi. Ayar değişmedi." },
    getAttribute: function (name) { return this.attrs[name] || null; },
    setAttribute: function (name, value) { this.attrs[name] = value; }
  };
  const row = { querySelector: function () { return line; } };
  const control = { closest: function () { return row; } };

  assert.equal(p.O.settingsRowFeedback.show(control, "saving"), true);
  assert.equal(line.textContent, "Kaydediliyor…");
  assert.equal(line.attrs["data-state"], "saving");
  assert.equal(line.hidden, false);

  p.O.settingsRowFeedback.show(control, "saved");
  assert.equal(line.textContent, "Kaydedildi");
  assert.equal(line.attrs["data-state"], "saved");

  p.O.settingsRowFeedback.show(control, "");
  assert.equal(line.hidden, true);

  // The Receipt and printer settings page has no result lines: its toasts stay.
  assert.equal(p.O.settingsRowFeedback.show({ closest: function () { return null; } }, "saved"), false);
  assert.equal(p.O.settingsRowFeedback.show(null, "saved"), false);
});
