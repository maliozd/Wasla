// A part of the page that a script replaces waits for the end of a press on it (wasla-press-hold.js, WAS-384).
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/wasla-press-hold.js"), "utf8");

function harness() {
  const listeners = {};
  const listen = function (type, handler) { listeners[type] = handler; };
  let now = 0;
  let timers = [];
  const window = {
    document: { addEventListener: listen },
    addEventListener: listen,
    setTimeout: function (run, ms) { const timer = { at: now + ms, run: run }; timers.push(timer); return timer; },
    clearTimeout: function (timer) { timers = timers.filter(function (t) { return t !== timer; }); }
  };
  vm.runInNewContext(source, { window: window });
  const hold = window.WaslaPressHold.on(function () { return { contains: function (el) { return el === "inside"; } }; });
  return {
    send: function (type, event) { listeners[type](event || {}); },
    // Whether something waiting since now would go on after this time.
    wait: function () {
      const state = { over: false };
      hold.ended().then(function () { state.over = true; });
      return state;
    },
    later: async function (ms) {
      now += ms;
      const due = timers.filter(function (t) { return t.at <= now; });
      timers = timers.filter(function (t) { return t.at > now; });
      due.forEach(function (t) { t.run(); });
      await new Promise(function (resolve) { setImmediate(resolve); });
    }
  };
}

test("without a press nothing waits", async function () {
  const h = harness();
  const waiting = h.wait();
  await h.later(0);
  assert.equal(waiting.over, true);
});

test("it waits for the end of the press and for its click", async function () {
  for (const end of ["pointerup", "pointercancel", "blur"]) {
    const h = harness();
    h.send("pointerdown", { button: 0, target: "inside" });
    const waiting = h.wait();
    await h.later(3000);
    assert.equal(waiting.over, false, "went on under the press");
    h.send(end);
    await h.later(99);
    assert.equal(waiting.over, false, "went on before the click that follows " + end);
    await h.later(1);
    assert.equal(waiting.over, true, "still waits after " + end);
  }
});

test("a second press right after the first is waited for too", async function () {
  const h = harness();
  h.send("pointerdown", { button: 0, target: "inside" });
  const waiting = h.wait();
  h.send("pointerup");
  await h.later(50);
  h.send("pointerdown", { button: 0, target: "inside" });
  await h.later(1000);
  assert.equal(waiting.over, false);
  h.send("pointerup");
  await h.later(100);
  assert.equal(waiting.over, true);
});

test("a press whose end is never seen holds for five seconds only", async function () {
  const h = harness();
  h.send("pointerdown", { button: 0, target: "inside" });
  const waiting = h.wait();
  await h.later(4999);
  assert.equal(waiting.over, false);
  await h.later(1);
  assert.equal(waiting.over, true);
  const next = h.wait();
  await h.later(0);
  assert.equal(next.over, true, "the forgotten press still holds");
});

test("a press elsewhere, or with another button, holds nothing", async function () {
  for (const event of [{ button: 0, target: "outside" }, { button: 2, target: "inside" }]) {
    const h = harness();
    h.send("pointerdown", event);
    const waiting = h.wait();
    await h.later(0);
    assert.equal(waiting.over, true);
  }
});
