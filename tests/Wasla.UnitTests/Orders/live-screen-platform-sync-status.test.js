const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const status = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-platform-sync-status.js");

// Localized copy comes from the page's messages; the test uses markers so it never depends on a culture.
const MESSAGES = {
  syncStatusLive: "[live]",
  syncStatusLiveWithLastOrder: "[live, last order {0}]",
  syncStatusNotConnected: "[not connected]",
  syncStatusSettingUp: "[{0}: setting up]",
  syncStatusIssue: "[issue]",
  syncStatusIssueWithPlatforms: "[issue: {0}]",
  platformYemeksepeti: "[Yemeksepeti]",
  platformTrendyolYemek: "[Trendyol]"
};
// As O.getMessage: an unknown key falls back to the generic error text.
const message = (key) => MESSAGES[key] || "[generic error]";
const OPTIONS = { culture: "en-US", timeZone: "Europe/Istanbul" };
const SERVER_NOW = "2026-10-13T09:30:00Z";

function element(id, className) {
  const classes = new Set(className ? className.split(" ") : []);
  const attributes = new Map();
  const el = {
    id: id,
    textContent: "",
    hidden: false,
    children: {},
    classList: {
      add: (...names) => names.forEach((name) => classes.add(name)),
      remove: (...names) => names.forEach((name) => classes.delete(name)),
      contains: (name) => classes.has(name)
    },
    get className() { return [...classes].join(" "); },
    set className(value) { classes.clear(); String(value).split(" ").filter(Boolean).forEach((name) => classes.add(name)); },
    classes: classes,
    setAttribute: (name, value) => attributes.set(name, String(value)),
    getAttribute: (name) => (attributes.has(name) ? attributes.get(name) : null),
    removeAttribute: (name) => attributes.delete(name),
    querySelector: (selector) => el.children[selector] || null
  };
  return el;
}

/** The header as LiveDisplay.cshtml renders it: a pending badge saying "Loading…" and a hidden last-sync item. */
function header() {
  const badge = element("ordersLiveDisplaySyncStatus", "wasla-live-display-status wasla-live-display-status--pending");
  badge.setAttribute("data-sync-state", "pending");
  badge.setAttribute("role", "status");
  const dot = element(null, "wasla-live-display-status__dot");
  const icon = element(null, "wasla-live-display-status__icon bi");
  icon.hidden = true;
  const text = element(null, "");
  text.textContent = "[loading]";
  badge.children[".wasla-live-display-status__dot"] = dot;
  badge.children[".wasla-live-display-status__icon"] = icon;
  badge.children["[data-sync-status-text]"] = text;

  const item = element("ordersLiveDisplayLastSyncItem", "wasla-live-display-last-sync");
  item.hidden = true;
  const time = element("ordersLiveDisplayLastSync", "");
  const els = { ordersLiveDisplaySyncStatus: badge, ordersLiveDisplayLastSyncItem: item, ordersLiveDisplayLastSync: time };
  const listeners = {};
  return {
    els: els,
    badge: badge,
    dot: dot,
    icon: icon,
    text: text,
    item: item,
    time: time,
    getElementById: (id) => els[id] || null,
    addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); },
    dispatch: (type, detail) => (listeners[type] || []).forEach((fn) => fn({ detail: detail }))
  };
}

const MODIFIERS = ["wasla-live-display-status--pending", "wasla-live-display-status--issue", "wasla-live-display-status--off"];
function modifiers(el) {
  return MODIFIERS.filter((name) => el.classes.has(name));
}

function apply(doc, sync) {
  return status.apply(doc, sync, SERVER_NOW, message, OPTIONS);
}

test("Live only when the server says so: the green look with the dot, and its own words", () => {
  const doc = header();
  assert.equal(apply(doc, { state: "Live", lastSuccessfulSyncUtc: "2026-10-13T09:29:20Z", platforms: [{ platform: "Yemeksepeti", state: "Live" }] }), true);

  assert.equal(doc.text.textContent, "[live]");
  assert.equal(doc.badge.getAttribute("data-sync-state"), "live");
  assert.deepEqual(modifiers(doc.badge), [], "the existing Live look");
  assert.equal(doc.dot.hidden, false);
  assert.equal(doc.icon.hidden, true);
  assert.equal(doc.item.hidden, false);
  assert.equal(doc.time.getAttribute("datetime"), "2026-10-13T09:29:20Z");
  assert.equal(doc.time.textContent, status.formatSyncTime("2026-10-13T09:29:20Z", SERVER_NOW, "en-US", "Europe/Istanbul"));
  assert.match(doc.time.textContent, /12:29/, "the time in the restaurant's time zone");
});

test("Live with the last order's time, when the server sends one: today only the time, earlier also the date (WAS-344)", () => {
  const doc = header();
  const live = (lastOrderUtc) => ({ state: "Live", lastOrderUtc: lastOrderUtc, lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "Live" }] });

  apply(doc, live("2026-10-13T08:32:00Z"));
  const time = status.formatSyncTime("2026-10-13T08:32:00Z", SERVER_NOW, "en-US", "Europe/Istanbul");
  assert.match(time, /^11:32/, "the time in the restaurant's time zone");
  assert.equal(doc.text.textContent, "[live, last order " + time + "]");
  assert.equal(doc.badge.getAttribute("data-sync-state"), "live");
  assert.deepEqual(modifiers(doc.badge), [], "the existing Live look, also hours after the last order");
  assert.equal(doc.dot.hidden, false);
  assert.equal(doc.item.hidden, true, "no last-sync line for a restaurant with Yemeksepeti only");

  // 22:30 UTC on the 12th is already the 13th in Istanbul; 20:30 UTC is still the 12th.
  apply(doc, live("2026-10-12T22:30:00Z"));
  assert.equal(doc.text.textContent, "[live, last order " + status.formatSyncTime("2026-10-12T22:30:00Z", SERVER_NOW, "en-US", "Europe/Istanbul") + "]");
  assert.equal(/12\/|13\//.test(doc.text.textContent), false, doc.text.textContent);
  apply(doc, live("2026-10-12T20:30:00Z"));
  assert.match(doc.text.textContent, /10\/12\/26/);

  for (const missing of [null, undefined, "", "not a date", 5]) {
    apply(doc, live(missing));
    assert.equal(doc.text.textContent, "[live]", String(missing));
  }
});

test("an issue never shows the last order's time, whatever the snapshot carries", () => {
  const doc = header();
  apply(doc, { state: "Issue", lastOrderUtc: "2026-10-13T08:32:00Z", lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "Issue" }] });
  assert.equal(doc.text.textContent, "[issue: [Yemeksepeti]]");
  assert.equal(doc.badge.getAttribute("data-sync-state"), "issue");
});

test("not connected: muted, with its own words and icon, never Live", () => {
  const cases = [
    [{ state: "NotConnected", lastSuccessfulSyncUtc: null, platforms: [] }, "[not connected]", "not-connected", "bi-plug"]
  ];
  for (const [sync, text, key, icon] of cases) {
    const doc = header();
    apply(doc, sync);
    assert.equal(doc.text.textContent, text, key);
    assert.equal(doc.badge.getAttribute("data-sync-state"), key);
    assert.deepEqual(modifiers(doc.badge), ["wasla-live-display-status--off"], key);
    assert.equal(doc.icon.hidden, false, key);
    assert.equal(doc.icon.classes.has(icon), true, key);
    assert.equal(doc.dot.hidden, true, key);
    assert.equal(doc.item.hidden, true, "no last successful sync to show");
  }
});

test("a setup under way: muted, with the platform's name, neither Live nor a warning", () => {
  const doc = header();
  apply(doc, { state: "SettingUp", lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "SettingUp" }] });
  assert.equal(doc.text.textContent, "[[Yemeksepeti]: setting up]");
  assert.equal(doc.badge.getAttribute("data-sync-state"), "setting-up");
  assert.deepEqual(modifiers(doc.badge), ["wasla-live-display-status--off"]);
  assert.equal(doc.icon.classes.has("bi-clock"), true);
  assert.equal(doc.dot.hidden, true);

  // Beside a live platform the server says Live; beside an issue only the affected platform is named.
  apply(doc, { state: "Live", lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "SettingUp" }, { platform: "TrendyolYemek", state: "Live" }] });
  assert.equal(doc.text.textContent, "[live]");
  apply(doc, { state: "Issue", lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "SettingUp" }, { platform: "TrendyolYemek", state: "Issue" }] });
  assert.equal(doc.text.textContent, "[issue: [Trendyol]]");
});

test("mixed health: an issue that names only the affected platforms, never an overall Live", () => {
  const doc = header();
  apply(doc, {
    state: "Issue",
    lastSuccessfulSyncUtc: "2026-10-13T06:30:00Z",
    platforms: [
      { platform: "Yemeksepeti", state: "Live" },
      { platform: "TrendyolYemek", state: "Issue" }
    ]
  });

  assert.equal(doc.text.textContent, "[issue: [Trendyol]]");
  assert.equal(doc.badge.getAttribute("data-sync-state"), "issue");
  assert.deepEqual(modifiers(doc.badge), ["wasla-live-display-status--issue"]);
  assert.equal(doc.icon.classes.has("bi-exclamation-triangle-fill"), true);
  assert.equal(doc.dot.hidden, true);
  assert.equal(doc.item.hidden, false, "the oldest last successful sync is still shown");

  apply(doc, { state: "Issue", lastSuccessfulSyncUtc: null, platforms: [{ platform: "TrendyolYemek", state: "Issue" }, { platform: "Yemeksepeti", state: "Issue" }] });
  assert.equal(doc.text.textContent, "[issue: [Trendyol], [Yemeksepeti]]");
  assert.equal(doc.item.hidden, true, "unknown while a platform has never synced");
});

test("an issue without a platform the page has words for falls back to the plain issue text", () => {
  const doc = header();
  apply(doc, { state: "Issue", lastSuccessfulSyncUtc: null, platforms: [{ platform: "SomeFuturePlatform", state: "Issue" }] });
  assert.equal(doc.text.textContent, "[issue]");
  assert.equal(doc.text.textContent.includes("[generic error]"), false);
});

test("a snapshot without a usable sync section is an issue, not a stale or invented Live", () => {
  for (const sync of [null, undefined, "Live", { state: "Paused" }, { state: 2 }]) {
    const doc = header();
    apply(doc, { state: "Live", lastSuccessfulSyncUtc: "2026-10-13T09:29:50Z", platforms: [] });
    apply(doc, sync);
    assert.equal(doc.text.textContent, "[issue]", JSON.stringify(sync));
    assert.equal(doc.badge.getAttribute("data-sync-state"), "issue");
  }
});

test("a failed poll turns Live into an issue; the next rendered snapshot shows the server's state again", () => {
  const doc = header();
  status.boot(doc, { getMessage: message, opts: { displayCulture: "en-US", timeZoneId: "Europe/Istanbul" } });
  const live = { state: "Live", lastSuccessfulSyncUtc: "2026-10-13T09:29:20Z", platforms: [{ platform: "Yemeksepeti", state: "Live" }] };

  doc.dispatch("wasla:live-rendered", { orders: [], automation: null, sync: live, serverTimeUtc: SERVER_NOW });
  assert.equal(doc.text.textContent, "[live]");

  for (const kind of ["stale", "session"]) {
    doc.dispatch("wasla:live-poll-status", { kind: kind });
    assert.equal(doc.text.textContent, "[issue]", kind);
    assert.equal(doc.badge.getAttribute("data-sync-state"), "issue", kind);
    assert.equal(doc.item.hidden, false, "the last known successful sync stays visible");
  }

  doc.dispatch("wasla:live-poll-status", { kind: "ok" });
  assert.equal(doc.text.textContent, "[issue]", "a successful request alone is no evidence");
  doc.dispatch("wasla:live-rendered", { orders: [], sync: live, serverTimeUtc: SERVER_NOW });
  assert.equal(doc.text.textContent, "[live]");
});

test("an unchanged state is not rewritten, so the polite status region announces a change once", () => {
  const doc = header();
  const sync = { state: "Issue", lastSuccessfulSyncUtc: null, platforms: [{ platform: "TrendyolYemek", state: "Issue" }] };
  apply(doc, sync);
  let writes = 0;
  let value = doc.text.textContent;
  Object.defineProperty(doc.text, "textContent", { get: () => value, set: (v) => { writes += 1; value = v; } });
  apply(doc, sync);
  apply(doc, sync);
  assert.equal(writes, 0);

  // Live with the last order: polls without a new order write nothing, a new order writes once.
  const live = (lastOrderUtc) => ({ state: "Live", lastOrderUtc: lastOrderUtc, lastSuccessfulSyncUtc: null, platforms: [{ platform: "Yemeksepeti", state: "Live" }] });
  apply(doc, live("2026-10-13T08:32:00Z"));
  assert.equal(writes, 1);
  apply(doc, live("2026-10-13T08:32:00Z"));
  apply(doc, live("2026-10-13T08:32:40Z"));
  assert.equal(writes, 1, "a second order in the same minute reads the same");
  apply(doc, live("2026-10-13T08:41:00Z"));
  assert.equal(writes, 2);
});

test("a sync on an earlier day shows its date too", () => {
  const sameDay = status.formatSyncTime("2026-10-13T05:00:00Z", SERVER_NOW, "en-US", "Europe/Istanbul");
  const earlier = status.formatSyncTime("2026-10-12T05:00:00Z", SERVER_NOW, "en-US", "Europe/Istanbul");
  assert.equal(/2026|26/.test(sameDay), false, sameDay);
  assert.match(earlier, /10\/12\/26|12\/10\/26|2026/, earlier);
  assert.equal(status.formatSyncTime("not a date", SERVER_NOW, "en-US", "Europe/Istanbul"), "");
});

test("the script only displays the server's answer: no request, no realtime transport, no page inference, no copy", () => {
  const source = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-platform-sync-status.js"), "utf8");
  for (const forbidden of ["fetch(", "XMLHttpRequest", "WebSocket", "EventSource", "signalR", "HubConnection", "localStorage", "querySelectorAll", "Date.now"])
    assert.equal(source.includes(forbidden), false, forbidden);
  for (const copy of ["Canlı", "Connection issue", "Bağlantı", "Sync off", "Not connected", "مباشر", "В эфире"])
    assert.equal(source.includes(copy), false, copy);
});

test("just after midnight in Türkiye, Turkish shows an order of the evening before with its short date, the day without a leading zero", () => {
  // 02:10 on 2 January; the order came at 23:10 on 1 January.
  assert.equal(status.formatSyncTime("2027-01-01T20:10:00Z", "2027-01-01T23:10:00Z", "tr-TR", "Europe/Istanbul"), "1.01.2027 23:10");
  assert.equal(status.formatSyncTime("2027-01-01T22:10:00Z", "2027-01-01T23:10:00Z", "tr-TR", "Europe/Istanbul"), "01:10");
});

test("sync times use the Gregorian calendar in every culture, chosen explicitly for Arabic (WAS-130)", () => {
  const original = Intl.DateTimeFormat;
  const requested = [];
  // Recent ICU data already defaults ar-SA to Gregorian, older data to Umm al-Qura: the page must not depend on either.
  Intl.DateTimeFormat = function (locales, options) {
    requested.push({ locales: locales, options: options });
    return new original(locales, options);
  };
  const shownByCulture = {};
  try {
    for (const culture of ["tr-TR", "en-US", "ar-SA", "ru-RU"]) {
      status.formatSyncTime("2026-10-13T05:00:00Z", SERVER_NOW, culture, "Europe/Istanbul");
      shownByCulture[culture] = status.formatSyncTime("2026-10-12T05:00:00Z", SERVER_NOW, culture, "Europe/Istanbul");
    }
  } finally {
    Intl.DateTimeFormat = original;
  }

  const shown = requested.filter(r => r.options && r.options.timeStyle);
  assert.equal(shown.length, 8);
  for (const r of shown)
    assert.equal(r.options.calendar, "gregory", String(r.locales));

  const at = new Date("2026-10-12T05:00:00Z");
  const options = { timeZone: "Europe/Istanbul", numberingSystem: "latn", dateStyle: "short", timeStyle: "short" };
  assert.equal(shownByCulture["ar-SA"], new Intl.DateTimeFormat("ar-SA", Object.assign({ calendar: "gregory" }, options)).format(at));
  assert.notEqual(shownByCulture["ar-SA"], new Intl.DateTimeFormat("ar-SA", Object.assign({ calendar: "islamic-umalqura" }, options)).format(at));
  for (const culture of ["tr-TR", "en-US", "ru-RU"])
    assert.match(shownByCulture[culture], /2026|\b26\b/, culture);
});
