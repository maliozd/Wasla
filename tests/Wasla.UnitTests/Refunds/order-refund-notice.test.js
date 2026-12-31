// The Live Screen's notice for refund requests (WAS-379): which request it shows, when it stays closed and when it comes
// back, and how the time left is worded. No browser: orders-refund-notice.js and orders-refund-time.js are plain functions here.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");

const scripts = path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders");
const notice = require(path.join(scripts, "orders-refund-notice.js"));
const time = require(path.join(scripts, "orders-refund-time.js"));

const SERVER = "2026-12-28T11:00:00Z";
const refund = (id, answerBy, remindAt, more) => Object.assign({ id: id, orderId: "order-" + id, orderCode: id, platform: "TrendyolYemek", amount: 155, answerByUtc: answerBy, remindAtUtc: remindAt }, more);
const EARLY = refund("early", "2026-12-28T14:00:00Z", "2026-12-28T13:00:00Z");
const LATE = refund("late", "2026-12-28T11:48:00Z", "2026-12-28T10:48:00Z");

test("the least time comes first, and the last hour is a phase of its own", () => {
  assert.deepEqual(notice.waiting([EARLY, LATE], SERVER).map((r) => [r.id, r.phase, r.leftMs / 60000]), [["late", "late", 48], ["early", "open", 180]]);
  // The moment itself belongs to the last hour, and the end is over.
  assert.equal(notice.waiting([EARLY], "2026-12-28T13:00:00Z")[0].phase, "late");
  assert.deepEqual(notice.waiting([EARLY], "2026-12-28T14:00:00Z"), []);
});

test("an entry that cannot be read is left out and hides no other", () => {
  const odd = [null, 7, {}, refund("x", "soon", "2026-12-28T13:00:00Z"), refund("y", "2026-12-28T14:00:00Z", null), Object.assign({}, EARLY, { orderCode: 5 }), EARLY];
  assert.deepEqual(notice.waiting(odd, SERVER).map((r) => r.id), ["early"]);
  assert.deepEqual(notice.waiting({ not: "a list" }, SERVER), []);
  assert.deepEqual(notice.waiting([EARLY], "no time"), []);
  assert.equal(notice.waiting([refund("z", EARLY.answerByUtc, EARLY.remindAtUtc, { amount: "155" })], SERVER)[0].amount, null);
});

test("closed, a request stays the chip until its last hour, and then comes back once", () => {
  const early = notice.waiting([EARLY], SERVER);
  assert.equal(notice.view(early, {}, false).toast.id, "early");
  assert.deepEqual([notice.view(early, { early: "open" }, false).toast, notice.view(early, { early: "open" }, false).chip.id], [null, "early"]);
  const lastHour = notice.waiting([EARLY], "2026-12-28T13:10:00Z");
  assert.equal(notice.view(lastHour, { early: "open" }, false).toast.id, "early");
  assert.equal(notice.view(lastHour, { early: "late" }, false).toast, null);
});

test("a new request is shown although a more pressing one was closed, and the chip counts all of them", () => {
  const both = notice.waiting([EARLY, LATE], SERVER);
  assert.deepEqual([notice.view(both, {}, false).toast.id, notice.view(both, {}, false).more], ["late", 1]);
  const next = notice.view(both, { late: "late" }, false);
  assert.deepEqual([next.toast.id, next.more, next.chip], ["early", 0, null]);
  const closed = notice.view(both, { late: "late", early: "open" }, false);
  assert.deepEqual([closed.toast, closed.chip.id, closed.count], [null, "late", 2]);
});

test("while an order is about to be cancelled the refund request waits as the chip", () => {
  const list = notice.waiting([EARLY], SERVER);
  assert.deepEqual([notice.view(list, {}, true).toast, notice.view(list, {}, true).chip.id], [null, "early"]);
  assert.deepEqual([notice.view([], {}, false).toast, notice.view([], {}, false).chip], [null, null]);
});

test("the time left never promises a minute that is not there", () => {
  const texts = { hours: "{0} sa {1} dk kaldı", minutes: "{0} dk kaldı", none: "Süre doldu" };
  const words = (minutes) => time.leftText(time.minutesLeft(minutes * 60000), texts);
  assert.deepEqual([words(222.9), words(60), words(59.9), words(0.2), words(0), words(-5)], ["3 sa 42 dk kaldı", "1 sa 0 dk kaldı", "59 dk kaldı", "1 dk kaldı", "Süre doldu", "Süre doldu"]);
});

test("the countdown runs from the seconds the server named, whatever the computer's clock says", () => {
  let now = 5000000;
  const classes = new Set();
  const text = { textContent: "" };
  const attributes = { "data-refund-left": "3720", "data-refund-late": "3600", "data-text-hours": "{0} sa {1} dk", "data-text-minutes": "{0} dk", "data-text-none": "doldu" };
  const element = {
    getAttribute: (name) => attributes[name], querySelector: () => text,
    classList: { toggle: (name, on) => (on ? classes.add(name) : classes.delete(name)) }
  };
  const clock = time.createClock({ document: { querySelectorAll: () => [element] }, now: () => now });
  clock.tick();
  assert.deepEqual([text.textContent, classes.has("is-late")], ["1 sa 2 dk", false]);
  now += 3 * 60000;
  clock.tick();
  assert.deepEqual([text.textContent, classes.has("is-late")], ["59 dk", true]);
  now += 60 * 60000;
  clock.tick();
  assert.equal(text.textContent, "doldu");
});
