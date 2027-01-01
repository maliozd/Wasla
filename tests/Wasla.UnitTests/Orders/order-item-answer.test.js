// An order that waits for the platform's answer to a removal (WAS-399): when the order page and the side window look whether
// it came, and when they do not (orders-item-answer.js). No browser and no server.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const answer = require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-item-answer.js"));

const EVERY = answer.LOOK_EVERY_MS;

/** Rendered details as the script reads them. */
function details(orderId, kind, options) {
  const o = Object.assign({ at: "1000", status: "Preparing", items: "2 Ayran 1 Kebap" }, options);
  const attributes = (values) => ({ getAttribute: (name) => (name in values ? values[name] : null) });
  return Object.assign(attributes({ "data-order-id": orderId, "data-order-status": o.status }), {
    querySelector: (selector) => {
      if (selector === "[data-order-items]") return { textContent: o.items };
      return selector === "[data-item-change]" && kind ? attributes({ "data-item-change": kind, "data-item-change-at": o.at }) : null;
    }
  });
}

/** A screen and a server that each hold one order's details, and a clock that is moved by hand. */
function screenWith(kind, options) {
  const h = {
    now: 0, timers: new Map(), seq: 0, reads: 0, shows: 0, signedOut: 0, busy: false, hidden: false, held: null, press: Promise.resolve(),
    onScreen: details("a1", kind, options), onServer: details("a1", kind, options), failing: null
  };
  h.watch = answer.createAnswerWatch({
    shown: () => answer.stateOf(h.onScreen),
    read: async () => {
      h.reads += 1;
      const state = answer.stateOf(h.onServer);
      if (h.held) await h.held;
      return h.failing === "signed-out" ? answer.SIGNED_OUT : h.failing ? null : state;
    },
    show: async () => {
      h.shows += 1;
      h.onScreen = h.onServer;
      h.watch.follow();
    },
    isBusy: () => h.busy,
    pressEnded: () => h.press,
    signedOut: () => { h.signedOut += 1; },
    isHidden: () => h.hidden,
    setTimeout: (fn, ms) => { h.seq += 1; h.timers.set(h.seq, { at: h.now + ms, fn }); return h.seq; },
    clearTimeout: (id) => { h.timers.delete(id); }
  });
  h.settled = () => new Promise((resolve) => setImmediate(resolve));
  h.pass = async (ms) => {
    for (const end = h.now + ms; ;) {
      const due = [...h.timers].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!due) { h.now = end; break; }
      h.timers.delete(due[0]);
      h.now = due[1].at;
      due[1].fn();
      await h.settled();
    }
  };
  h.watch.follow();
  return h;
}

for (const kind of ["Waiting", "Checking", "Accepted"]) {
  for (const end of ["Changed", "ChangedWithoutAmounts", "Refused", "NotDone", "Unknown"]) {
    test(`${kind}: ${end} comes to the screen by itself, once, and then nothing is read any more`, async () => {
      const h = screenWith(kind);
      await h.pass(3 * EVERY);
      assert.deepEqual([h.reads, h.shows], [3, 0], "nothing new is not drawn again");

      h.onServer = details("a1", end, { at: "2000" });
      await h.pass(EVERY);
      assert.deepEqual([h.reads, h.shows], [4, 1]);
      await h.pass(100 * EVERY);
      assert.deepEqual([h.reads, h.shows, h.timers.size], [4, 1, 0]);
    });
  }
}

test("an order that waits for nothing is never read", async () => {
  for (const kind of [null, "Changed", "ChangedWithoutAmounts", "Refused", "NotDone", "NotTold"]) {
    const h = screenWith(kind);
    h.watch.changed("a1");
    h.watch.look();
    await h.pass(20 * EVERY);
    assert.deepEqual([h.reads, h.timers.size], [0, 0], String(kind));
  }
});

test("the live connection brings the answer at once, and only for the order on screen", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", "Changed", { at: "2000" });
  h.watch.changed("b2");
  await h.settled();
  assert.equal(h.reads, 0);
  h.watch.changed("A1");
  await h.settled();
  assert.deepEqual([h.reads, h.shows, h.now], [1, 1, 0]);
});

test("after no answer came in time nothing is read, but a notice still brings a late one", async () => {
  const h = screenWith("Unknown");
  await h.pass(20 * EVERY);
  assert.equal(h.reads, 0);
  h.onServer = details("a1", "Changed", { at: "2000" });
  h.watch.changed("a1");
  await h.settled();
  assert.deepEqual([h.reads, h.shows], [1, 1]);
});

test("another product that went meanwhile is shown, and the answer is still waited for", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", "Waiting", { items: "2 Ayran" });
  await h.pass(EVERY);
  assert.deepEqual([h.reads, h.shows, h.timers.size], [1, 1, 1]);
  h.onServer = details("a1", "Waiting", { items: "\n 2   Ayran".trim() });
  await h.pass(EVERY);
  assert.deepEqual([h.reads, h.shows], [2, 1], "the same words with other spaces are the same");
});

test("the end of the order is an end too", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", null, { status: "Cancelled" });
  await h.pass(EVERY);
  assert.equal(h.shows, 1);
});

test("while the user is doing something the answer waits, and comes when they are done", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", "Changed", { at: "2000" });
  h.busy = true;
  h.watch.changed("a1");
  await h.pass(3 * EVERY);
  assert.deepEqual([h.reads, h.shows], [0, 0]);
  h.busy = false;
  h.watch.look();
  await h.settled();
  assert.equal(h.shows, 1);
});

test("a dialog that opens during the read, or at the end of a press, keeps the answer back", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", "Changed", { at: "2000" });
  let release;
  h.press = new Promise((resolve) => { release = resolve; });
  h.watch.changed("a1");
  await h.settled();
  assert.deepEqual([h.reads, h.shows], [1, 0], "the pressed button is still under the pointer");
  h.busy = true;
  release();
  await h.settled();
  assert.equal(h.shows, 0);
  h.busy = false;
  await h.pass(EVERY);
  assert.equal(h.shows, 1);
});

test("a slow answer about an older state, or about another order, changes nothing", async () => {
  for (const later of [details("a1", "Changed", { at: "2000" }), details("b2", null)]) {
    const h = screenWith("Waiting");
    h.onServer = details("a1", "Checking");
    let release;
    h.held = new Promise((resolve) => { release = resolve; });
    h.watch.look();
    await h.settled();
    // An action, or another order, has drawn the screen meanwhile.
    h.onScreen = later;
    h.watch.follow();
    release();
    await h.settled();
    assert.deepEqual([h.reads, h.shows, h.timers.size], [1, 0, 0]);
    assert.equal(h.onScreen, later);
  }
});

test("one read at a time; what is said meanwhile gets one more", async () => {
  const h = screenWith("Waiting");
  let release;
  h.held = new Promise((resolve) => { release = resolve; });
  h.watch.changed("a1");
  h.watch.changed("a1");
  h.watch.changed("a1");
  await h.settled();
  assert.equal(h.reads, 1);
  h.onServer = details("a1", "Changed", { at: "2000" });
  h.held = null;
  release();
  await h.settled();
  assert.deepEqual([h.reads, h.shows], [2, 1]);
});

test("a hidden page reads nothing, and looks when it is back", async () => {
  const h = screenWith("Waiting");
  h.onServer = details("a1", "Changed", { at: "2000" });
  h.hidden = true;
  h.watch.look();
  h.watch.changed("a1");
  await h.pass(20 * EVERY);
  assert.deepEqual([h.reads, h.timers.size], [0, 0]);
  h.hidden = false;
  h.watch.look();
  await h.settled();
  assert.deepEqual([h.reads, h.shows], [1, 1]);
});

test("a window that was closed reads nothing", async () => {
  const h = screenWith("Waiting");
  h.onScreen = null;
  h.watch.follow();
  assert.equal(h.timers.size, 0);
  h.watch.changed("a1");
  await h.pass(20 * EVERY);
  assert.equal(h.reads, 0);
});

test("a read that fails is tried again, and the reading ends some time; a new request starts it again", async () => {
  const h = screenWith("Waiting");
  h.failing = "no answer";
  await h.pass(1000 * EVERY);
  assert.deepEqual([h.reads, h.shows, h.timers.size], [answer.MOST_LOOKS, 0, 0]);
  h.onScreen = h.onServer = details("a1", "Waiting", { at: "3000" });
  h.failing = null;
  h.watch.follow();
  await h.pass(2 * EVERY);
  assert.equal(h.reads, answer.MOST_LOOKS + 2);
});

test("with an ended session it is said once and nothing more is read", async () => {
  const h = screenWith("Waiting");
  h.failing = "signed-out";
  await h.pass(20 * EVERY);
  assert.deepEqual([h.reads, h.signedOut, h.shows, h.timers.size], [1, 1, 0, 0]);
});
