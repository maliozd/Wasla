// The clock behind "Kurye yaklaşık 8 dk sonra" (WAS-357, orders-courier-arrival.js): it counts on the server's time, only
// forward, by itself, and leaves nothing behind once the estimate is over. No browser and no waiting: the page's clock and
// its timers are the test's.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const courier = require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-courier-arrival.js"));

const MESSAGES = {
  courierExpected: "Kurye yaklaşık {0} sonra",
  courierExpectedShort: "Kurye ~{0}",
  courierSoon: "Kurye gelmek üzere",
  courierNotAssigned: "Kurye henüz atanmadı",
  courierNearby: "Kurye yaklaştı",
  courierAtRestaurant: "Kurye geldi",
  courierWaiting: "Kurye restoranda bekliyor",
  courierWaitingShort: "Kurye burada, bekliyor",
  elapsedMinutes: "{0} dk",
  elapsedHoursMinutes: "{0} sa {1} dk"
};
const SERVER = "2026-12-27T16:16:00Z";
const estimate = (from, to) => ({ state: "Estimated", earliestAtUtc: from, latestAtUtc: to });
const EIGHT = estimate("2026-12-27T16:24:00Z", "2026-12-27T16:29:00Z");

function element(attributes) {
  const attrs = Object.assign({}, attributes);
  const el = {
    hidden: false, textContent: "", className: "", isConnected: true, children: [], writes: 0,
    getAttribute: (name) => (name in attrs ? attrs[name] : null),
    setAttribute: (name, value) => { attrs[name] = String(value); el.writes += 1; },
    appendChild: (child) => { el.children.push(child); return child; },
    querySelector: (selector) => el.children.find((c) => c.getAttribute(selector.slice(1, -1)) !== null) || null
  };
  return el;
}

function page() {
  const state = { now: 1000, timer: null, timers: 0 };
  const clock = courier.createClock({
    now: () => state.now,
    setTimeout: (fn, ms) => { state.timers += 1; state.timer = { fn, at: state.now + ms, id: state.timers }; return state.timers; },
    clearTimeout: (id) => { if (state.timer && state.timer.id === id) state.timer = null; },
    getMessage: (key) => MESSAGES[key],
    document: { createElement: () => element() }
  });
  /** Lets the page's time run; its timer fires when it is due. */
  function pass(ms) {
    const until = state.now + ms;
    while (state.timer && state.timer.at <= until) {
      const due = state.timer;
      state.timer = null;
      state.now = Math.max(state.now, due.at);
      due.fn();
    }
    state.now = until;
  }
  return { clock, state, pass };
}

const text = (host) => host.querySelector("[data-courier-text]").textContent;
const times = (host) => host.querySelector("[data-courier-times]");

test("counts down to the earliest time by itself, says that the courier is about to arrive, and then says nothing", () => {
  const { clock, state, pass } = page();
  const host = element();
  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  assert.equal(text(host), "Kurye yaklaşık 8 dk sonra");
  assert.equal(times(host).textContent, "19:24-19:29");
  assert.equal(host.getAttribute("data-courier-arrival"), "expected");

  pass(59999);
  assert.equal(text(host), "Kurye yaklaşık 8 dk sonra");
  pass(1);
  assert.equal(text(host), "Kurye yaklaşık 7 dk sonra");
  pass(6 * 60000);
  assert.equal(text(host), "Kurye yaklaşık 1 dk sonra");
  pass(60000);
  assert.equal(text(host), "Kurye gelmek üzere");
  assert.equal(host.getAttribute("data-courier-arrival"), "soon");
  assert.equal(times(host).hidden, false);
  assert.equal(host.hidden, false);
  pass(5 * 60000);
  assert.equal(host.hidden, true);
  assert.equal(state.timer, null, "a finished estimate keeps a timer running");
});

test("no courier has no times and wakes the page for nothing; a later assignment replaces it", () => {
  const { clock, state, pass } = page();
  const host = element();
  clock.show(host, { state: "NotAssigned", earliestAtUtc: null, latestAtUtc: null }, SERVER, "", false);
  assert.equal(text(host), "Kurye henüz atanmadı");
  assert.equal(times(host).hidden, true);
  assert.equal(host.getAttribute("data-courier-arrival"), "unassigned");
  assert.equal(state.timer, null);
  pass(3600000);
  assert.equal(host.hidden, false);

  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  assert.equal(text(host), "Kurye yaklaşık 8 dk sonra");
  assert.equal(times(host).hidden, false);
});

test("a courier that is near, there or waiting replaces the estimate and stands without a time or a timer", () => {
  const { clock, state } = page();
  const host = element();
  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  for (const [name, phase, words] of [["Nearby", "nearby", "Kurye yaklaştı"], ["AtRestaurant", "arrived", "Kurye geldi"], ["Waiting", "waiting", "Kurye restoranda bekliyor"]]) {
    clock.show(host, { state: name, earliestAtUtc: null, latestAtUtc: null }, SERVER, "", false);
    assert.equal(text(host), words);
    assert.equal(host.getAttribute("data-courier-arrival"), phase);
    assert.equal(times(host).hidden, true);
    assert.equal(state.timer, null);
  }
});

test("the chip has the short words; an hour and more is written as the waiting time is", () => {
  const { clock } = page();
  const chip = element();
  clock.show(chip, EIGHT, SERVER, "19:24-19:29", true);
  assert.equal(text(chip), "Kurye ~8 dk");
  clock.show(chip, estimate("2026-12-27T17:21:00Z", "2026-12-27T17:30:00Z"), SERVER, "20:21-20:30", true);
  assert.equal(text(chip), "Kurye ~1 sa 5 dk");
  clock.show(chip, { state: "Waiting", earliestAtUtc: null, latestAtUtc: null }, SERVER, "", true);
  assert.equal(text(chip), "Kurye burada, bekliyor");
  clock.show(chip, { state: "Nearby", earliestAtUtc: null, latestAtUtc: null }, SERVER, "", true);
  assert.equal(text(chip), "Kurye yaklaştı");
});

test("the same estimate from a slower answer does not move a minute back; a new estimate does", () => {
  const { clock, pass } = page();
  const host = element();
  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  pass(60000);
  assert.equal(text(host), "Kurye yaklaşık 7 dk sonra");
  // This answer took 400 ms: its server time is that much behind the page.
  clock.show(host, EIGHT, "2026-12-27T16:16:59.600Z", "19:24-19:29", false);
  assert.equal(text(host), "Kurye yaklaşık 7 dk sonra");
  clock.show(host, estimate("2026-12-27T16:26:00Z", "2026-12-27T16:31:00Z"), "2026-12-27T16:17:00Z", "19:26-19:31", false);
  assert.equal(text(host), "Kurye yaklaşık 9 dk sonra");
  assert.equal(times(host).textContent, "19:26-19:31");
});

test("an order without a usable estimate has a hidden line, and an unchanged one is not written again", () => {
  const { clock } = page();
  const host = element();
  for (const arrival of [null, undefined, { state: "Unknown" }, { state: "Estimated", earliestAtUtc: "x", latestAtUtc: null }]) {
    host.hidden = false;
    clock.show(host, arrival, SERVER, "", false);
    assert.equal(host.hidden, true);
  }
  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  const writes = host.writes;
  clock.show(host, EIGHT, SERVER, "19:24-19:29", false);
  assert.equal(host.writes, writes);
});

test("goes on from the markup the server rendered, once, and forgets markup that was replaced", () => {
  const { clock, state, pass } = page();
  const host = element({ "data-courier-host": "", "data-courier-state": "Estimated", "data-courier-starts": "90000", "data-courier-ends": "150000" });
  const icon = element({ "data-courier-icon": "" });
  const words = element({ "data-courier-text": "" });
  const range = element({ "data-courier-times": "" });
  range.textContent = "19:24-19:25";
  [icon, words, range].forEach((part) => host.appendChild(part));
  const scope = { querySelectorAll: () => [host] };
  clock.adopt(scope);
  assert.equal(text(host), "Kurye yaklaşık 2 dk sonra");
  pass(30000);
  // The page follows its details again after an action: the line does not start over.
  clock.adopt(scope);
  assert.equal(text(host), "Kurye yaklaşık 1 dk sonra");
  assert.equal(range.textContent, "19:24-19:25");
  assert.equal(host.children.length, 3);
  host.isConnected = false;
  pass(60000);
  assert.equal(text(host), "Kurye yaklaşık 1 dk sonra");
  assert.equal(state.timer, null);
});
