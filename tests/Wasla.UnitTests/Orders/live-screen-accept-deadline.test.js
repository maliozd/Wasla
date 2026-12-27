// WAS-367: the warning and the bell before a platform cancels a new order nobody accepted. The clock is moved by hand.
const test = require("node:test");
const assert = require("node:assert/strict");
const deadline = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-accept-deadline.js");

const MINUTE = 60000;
const SERVER = Date.parse("2026-12-27T12:00:00Z");
const id = n => "00000000-0000-4000-8000-" + String(n).padStart(12, "0");
const utc = ms => new Date(ms).toISOString();

function flush() { return new Promise(resolve => setImmediate(resolve)); }

/** Runs its timers one after the other, each at its own time. start is far from 0, as a page's running time may be. */
function clock(start) {
  let now = start;
  let seq = 0;
  let timers = [];
  return {
    now: () => now,
    setTimeout: (fn, ms) => { timers.push({ id: ++seq, fn, at: now + ms }); return seq; },
    clearTimeout: which => { timers = timers.filter(t => t.id !== which); },
    waiting: () => timers.length,
    advance: async ms => {
      const end = now + ms;
      for (;;) {
        const next = timers.filter(t => t.at <= end).sort((a, b) => a.at - b.at || a.id - b.id)[0];
        if (!next) break;
        timers = timers.filter(t => t !== next);
        now = Math.max(now, next.at);
        next.fn();
        await flush();
      }
      now = end;
      await flush();
    }
  };
}

function storage(initial) {
  const values = Object.assign({}, initial);
  return { values, getItem: key => (key in values ? values[key] : null), setItem: (key, value) => { values[key] = String(value); }, removeItem: key => { delete values[key]; } };
}

/**
 * A page over a small server: orders is id → ms left at the start, the server's clock runs with the page's, and every
 * read gives the page what the server has then. answer replaces the outcome of a read (an error, a pending action).
 */
function page(left, options) {
  const o = options || {};
  const time = o.time || clock(123456.75);
  const startedAt = time.now();
  const serverNow = () => (o.server || SERVER) + (time.now() - startedAt);
  const orders = new Map();
  const place = (n, ms) => {
    const due = serverNow() + ms;
    orders.set(id(n), { id: id(n), status: "New", acceptDeadline: { dueAtUtc: utc(due), warnAtUtc: utc(due - 4 * MINUTE), ringAtUtc: utc(due - 2 * MINUTE) } });
  };
  Object.keys(left).forEach(n => place(n, left[n]));
  const log = { rings: [], announced: [], changes: 0, reads: 0 };
  const known = new Set();
  let answer = o.answer || null;
  const read = first => {
    const list = Array.from(orders.values());
    const body = { serverTimeUtc: utc(serverNow()), orders: list };
    const fresh = !first && list.some(order => !known.has(order.id));
    list.forEach(order => known.add(order.id));
    controller.take(body);
    controller.settle(body.serverTimeUtc, fresh);
    return { applied: true };
  };
  const controller = deadline.createController({
    now: time.now,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    refresh: () => { log.reads += 1; return answer ? answer(read) : Promise.resolve(read()); },
    ring: () => { log.rings.push(Math.round((time.now() - startedAt) / 1000)); },
    changed: () => { log.changes += 1; },
    announce: ids => { log.announced.push(ids.slice()); },
    storage: "storage" in o ? o.storage : storage()
  });
  read(true);
  return { time, log, orders, place, controller, read, answerWith: fn => { answer = fn; }, view: n => controller.viewOf(id(n)) };
}

test("the warning starts with a bell at the sixth minute, and a second bell rings at the eighth", async () => {
  const p = page({ 1: 10 * MINUTE });
  assert.deepEqual(p.view(1), { phase: "waiting", minutes: 10 });
  await p.time.advance(6 * MINUTE - 1000);
  assert.equal(p.view(1).phase, "waiting");
  assert.equal(p.log.changes, 0, "nothing is drawn again before the warning");
  await p.time.advance(1001);
  assert.deepEqual(p.view(1), { phase: "warning", minutes: 4 });
  assert.equal(p.log.changes, 1);
  assert.deepEqual(p.log.announced, [[id(1)]]);
  assert.deepEqual(p.log.rings, [6 * 60]);
  await p.time.advance(MINUTE);
  assert.deepEqual(p.view(1), { phase: "warning", minutes: 3 }, "the number counts down by itself");
  assert.equal(p.log.rings.length, 1);
  await p.time.advance(MINUTE);
  assert.deepEqual(p.view(1), { phase: "urgent", minutes: 2 });
  assert.deepEqual(p.log.rings, [6 * 60, 8 * 60]);
  await p.time.advance(MINUTE);
  assert.deepEqual(p.view(1), { phase: "urgent", minutes: 1 });
  p.read();
  await p.time.advance(20 * MINUTE);
  assert.deepEqual(p.log.rings, [6 * 60, 8 * 60], "each once, however often the page reads again");
  assert.equal(p.log.announced.length, 1, "said once, not with every minute");
});

test("without time left the order says so: never below one minute, and no bell", async () => {
  const p = page({ 1: 3 * MINUTE, 2: -40 * MINUTE });
  assert.deepEqual(p.view(2), { phase: "over", minutes: 1 });
  await p.time.advance(3 * MINUTE + 10);
  assert.deepEqual(p.view(1), { phase: "over", minutes: 1 });
  await p.time.advance(60 * MINUTE);
  assert.equal(p.log.rings.length, 1);
  assert.equal(p.time.waiting(), 0, "an order whose time is up needs no timer");
});

test("the page's own time of day does not matter, and a slower answer never gives an order more time", async () => {
  // The page's clock starts anywhere; only the server's two times are compared.
  const p = page({ 1: 5 * MINUTE }, { time: clock(9e9) });
  assert.equal(p.view(1).phase, "waiting");
  const order = p.orders.get(id(1));
  // An answer that took 30 seconds: its serverTimeUtc is old when it arrives.
  await p.time.advance(30000);
  p.controller.take({ serverTimeUtc: utc(SERVER), orders: [order] });
  await p.time.advance(30000);
  assert.equal(p.view(1).phase, "warning");
  // The page slept and its running time stood still: the next answer moves the deadline forward.
  p.controller.take({ serverTimeUtc: utc(SERVER + 3 * MINUTE + 1000), orders: [order] });
  assert.deepEqual(p.view(1), { phase: "urgent", minutes: 2 });
});

test("an order answered between its two bells rings only the first", async () => {
  const p = page({ 1: 5 * MINUTE });
  await p.time.advance(2 * MINUTE);
  assert.deepEqual(p.log.rings, [60]);
  p.orders.clear();
  await p.time.advance(5 * MINUTE);
  assert.deepEqual(p.log.rings, [60]);
  assert.equal(p.log.reads, 2, "the page read again before each bell");
});

test("an order approved, rejected or cancelled in between does not ring", async () => {
  const p = page({ 1: 3 * MINUTE });
  await p.time.advance(50000);
  // On another device; this page has not read it yet.
  p.orders.get(id(1)).status = "Preparing";
  p.orders.get(id(1)).acceptDeadline = null;
  await p.time.advance(5 * MINUTE);
  assert.equal(p.log.reads, 1, "the page reads again before the bell");
  assert.deepEqual(p.log.rings, []);
  assert.equal(p.view(1), null);

  const cancelled = page({ 1: 3 * MINUTE });
  cancelled.orders.clear();
  await cancelled.time.advance(5 * MINUTE);
  assert.deepEqual(cancelled.log.rings, []);
});

test("an order that is approved automatically or has no deadline never warns", async () => {
  const p = page({});
  for (const order of [
    { id: id(1), status: "Preparing", acceptDeadline: null },
    { id: id(2), status: "New", acceptDeadline: null },
    { id: id(3), status: "New" },
    // A practice order never warns, whatever it carries.
    { id: id(4), status: "New", isDemo: true, acceptDeadline: { dueAtUtc: utc(SERVER + MINUTE), warnAtUtc: utc(SERVER), ringAtUtc: utc(SERVER) } }
  ]) p.orders.set(order.id, order);
  p.read();
  await p.time.advance(20 * MINUTE);
  for (const n of [1, 2, 3, 4]) assert.equal(p.view(n), null);
  assert.deepEqual([p.log.rings, p.log.announced, p.log.changes], [[], [], 0]);
});

test("orders due at the same moment ring once, and orders apart ring one after the other", async () => {
  const together = page({ 1: 3 * MINUTE, 2: 3 * MINUTE + 4000 });
  await together.time.advance(2 * MINUTE);
  assert.deepEqual(together.log.rings, [60]);
  const apart = page({ 1: 3 * MINUTE, 2: 4 * MINUTE });
  await apart.time.advance(3 * MINUTE);
  assert.deepEqual(apart.log.rings, [60, 120]);
});

test("a new order's sound and the bell in the same read are one sound", async () => {
  const p = page({ 1: 3 * MINUTE });
  await p.time.advance(59000);
  // The read before the bell brings a new order, whose own sound plays.
  p.place(2, 10 * MINUTE);
  await p.time.advance(30000);
  assert.deepEqual(p.log.rings, []);
  await p.time.advance(9 * MINUTE);
  assert.equal(p.log.rings.length, 2, "the new order still has its own two bells later");
});

test("an order Wasla received late: its arrival is its sound, and the marks are there at once", async () => {
  const p = page({});
  p.place(1, 90000);
  p.read();
  assert.deepEqual(p.view(1), { phase: "urgent", minutes: 2 });
  assert.deepEqual(p.log.announced, [[id(1)]]);
  p.place(2, 3 * MINUTE);
  p.read();
  assert.equal(p.view(2).phase, "warning");
  await p.time.advance(10 * MINUTE);
  assert.deepEqual(p.log.rings, [60], "only the order that still had more than two minutes rings");
});

test("a reload rings no second time, and loses no bell that came due meanwhile", async () => {
  const tab = storage();
  const time = clock(0);
  const first = page({ 1: 3 * MINUTE, 2: 5 * MINUTE }, { storage: tab, time });
  await time.advance(70000);
  assert.deepEqual(first.log.rings, [60]);

  const reloaded = page({ 1: 3 * MINUTE - 70000, 2: 5 * MINUTE - 70000 }, { storage: tab, time: clock(0), server: SERVER + 70000 });
  await reloaded.time.advance(1000);
  assert.deepEqual(reloaded.log.rings, [], "the first order rang before the reload");

  // The page was loading while the second order's bell came due.
  const again = page({ 2: 110000 }, { storage: tab, time: clock(0), server: SERVER + 5 * MINUTE - 110000 });
  assert.deepEqual(again.log.rings, [0]);

  // The same for the first bell.
  const warned = storage();
  page({ 3: 5 * MINUTE }, { storage: warned, time: clock(0) });
  const late = page({ 3: 230000 }, { storage: warned, time: clock(0), server: SERVER + 70000 });
  assert.deepEqual(late.log.rings, [0]);
  await late.time.advance(4 * MINUTE);
  assert.equal(late.log.rings.length, 2);

  // Another tab, opened now: like the orders that were there when a page opens, it is silent.
  const other = page({ 2: 100000 }, { server: SERVER + 5 * MINUTE - 100000 });
  await other.time.advance(MINUTE);
  assert.deepEqual(other.log.rings, []);
  assert.equal(other.view(2).phase, "urgent");
});

test("what the tab remembers goes with the order's time, and a tab without storage works", async () => {
  const tab = storage({ [deadline.STORAGE_KEY]: "not json" });
  const p = page({ 1: 3 * MINUTE }, { storage: tab });
  assert.deepEqual(Object.keys(JSON.parse(tab.values[deadline.STORAGE_KEY])), [id(1)]);
  await p.time.advance(4 * MINUTE);
  p.read();
  assert.equal(tab.values[deadline.STORAGE_KEY], "{}");

  // An outage can leave thousands of old New orders: nothing is kept or timed for them.
  const old = {};
  for (let n = 1; n <= 3000; n++) old[n] = -n * MINUTE;
  const many = page(old, { storage: storage() });
  assert.equal(many.time.waiting(), 0);
  assert.deepEqual(many.controller.expiringIds(), []);

  const blocked = { getItem() { throw new Error("blocked"); }, setItem() { throw new Error("blocked"); } };
  for (const store of [null, blocked]) {
    const quiet = page({ 1: 3 * MINUTE }, { storage: store });
    await quiet.time.advance(2 * MINUTE);
    assert.deepEqual(quiet.log.rings, [60]);
  }
});

test("without a fresh answer the bell rings on what the page knows", async () => {
  const failed = page({ 1: 3 * MINUTE }, { answer: () => Promise.resolve({ applied: false, reason: "error" }) });
  await failed.time.advance(62000);
  assert.deepEqual(failed.log.rings, [60]);

  const rejected = page({ 1: 3 * MINUTE }, { answer: () => Promise.reject(new Error("offline")) });
  await rejected.time.advance(62000);
  assert.deepEqual(rejected.log.rings, [60]);

  const silent = page({ 1: 3 * MINUTE }, { answer: () => new Promise(() => {}) });
  await silent.time.advance(70000);
  assert.deepEqual(silent.log.rings, [60 + deadline.CONFIRM_TIMEOUT_MS / 1000]);
  assert.equal(silent.log.reads, 1);
});

test("the bell waits for an action that is being sent, and a signed-out page stays silent", async () => {
  const p = page({ 1: 3 * MINUTE }, { answer: () => Promise.resolve({ applied: false, reason: "pending-mutation" }) });
  await p.time.advance(65000);
  assert.deepEqual(p.log.rings, [], "Approve was pressed just before the bell");
  // The action ended and the order moved on.
  p.orders.clear();
  p.answerWith(null);
  await p.time.advance(10000);
  assert.deepEqual(p.log.rings, []);

  // The action failed: the order still waits, so it rings.
  const again = page({ 1: 3 * MINUTE }, { answer: () => Promise.resolve({ applied: false, reason: "stale" }) });
  await again.time.advance(65000);
  again.answerWith(null);
  await again.time.advance(5000);
  assert.equal(again.log.rings.length, 1);

  const out = page({ 1: 3 * MINUTE }, { answer: () => Promise.resolve({ applied: false, reason: "session" }) });
  await out.time.advance(10 * MINUTE);
  assert.deepEqual(out.log.rings, []);
});

test("the script knows no platform and no limit: both come from the server", () => {
  const source = require("fs").readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-accept-deadline.js"), "utf8");
  const code = source.replace(/\/\*[\s\S]*?\*\/|\/\/.*$/gm, "");
  assert.equal(/yemeksepeti|trendyol/i.test(code), false);
  // Another pair of values from the server: warned with 6 minutes left, rung with 1.
  const entry = deadline.plan({ id: id(1), status: "New", acceptDeadline: { dueAtUtc: utc(SERVER + 7 * MINUTE), warnAtUtc: utc(SERVER + MINUTE), ringAtUtc: utc(SERVER + 6 * MINUTE) } }, utc(SERVER), 0);
  assert.deepEqual([0, 1, 5.99, 6, 7].map(m => deadline.phaseAt(entry, m * MINUTE)), ["waiting", "warning", "warning", "urgent", "over"]);
  assert.equal(deadline.plan({ id: id(1), status: "New", acceptDeadline: { dueAtUtc: "soon", warnAtUtc: "", ringAtUtc: null } }, utc(SERVER), 0), null);
});
