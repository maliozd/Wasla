// The Live Screen's warning before a platform cancels a new order nobody accepted (WAS-367). The server decides which
// orders have a deadline and sends its three times in the snapshot (acceptDeadline: warnAtUtc, ringAtUtc, dueAtUtc;
// OrderAcceptDeadline), so this script knows no platform and no number of minutes. It measures them against the
// snapshot's serverTimeUtc on a clock that only runs forward, so the browser's own time of day never decides; it wakes
// up when something on the screen changes, not every second. orders-live-store.js draws what viewOf answers.
(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.WaslaOrders) root.WaslaOrders.acceptDeadline = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const MINUTE_MS = 60000;
  /** Orders whose bell is due within this time ring together, and with a new order's sound that is playing anyway. */
  const RING_TOGETHER_MS = 5000;
  /** How long the bell waits for the fresh snapshot that shows whether the order still needs it. */
  const CONFIRM_TIMEOUT_MS = 3000;
  const CONFIRM_RETRY_MS = 1000;
  /** Far below what a browser's timer can hold, whatever time a platform sends. */
  const LONGEST_WAIT_MS = 60 * MINUTE_MS;
  const STORAGE_KEY = "Wasla.liveScreen.acceptBells";

  /** The order's deadline on this page's clock, or null for an order without one. */
  function plan(order, serverTimeUtc, nowMs) {
    const deadline = order && !order.isDemo && order.status === "New" ? order.acceptDeadline : null;
    if (!deadline) return null;
    const server = Date.parse(serverTimeUtc);
    const due = Date.parse(deadline.dueAtUtc);
    const at = function (utc) { return nowMs + (Date.parse(utc) - server); };
    const entry = { id: String(order.id), dueUtcMs: due, warnAt: at(deadline.warnAtUtc), ringAt: at(deadline.ringAtUtc), dueAt: at(deadline.dueAtUtc) };
    return isFinite(entry.warnAt) && isFinite(entry.ringAt) && isFinite(entry.dueAt) ? entry : null;
  }

  /** "waiting" before the warning, then "warning", "urgent" from the bell on, and "over" once the time has run out. */
  function phaseAt(entry, nowMs) {
    if (nowMs >= entry.dueAt) return "over";
    if (nowMs >= entry.ringAt) return "urgent";
    return nowMs >= entry.warnAt ? "warning" : "waiting";
  }

  /** Whole minutes left, rounded up: 4 from the fourth-last minute on, and 1 in the last one. Never below 1. */
  function minutesLeft(entry, nowMs) {
    return Math.max(1, Math.ceil((entry.dueAt - nowMs) / MINUTE_MS));
  }

  /** The next moment something about the order changes on the screen; Infinity when nothing will. */
  function nextChange(entry, nowMs) {
    if (nowMs >= entry.dueAt) return Infinity;
    if (nowMs < entry.warnAt) return entry.warnAt;
    const minute = entry.dueAt - (minutesLeft(entry, nowMs) - 1) * MINUTE_MS;
    return nowMs < entry.ringAt ? Math.min(minute, entry.ringAt) : minute;
  }

  /** The order's two bells: when its warning starts and when little time is left. */
  function bellTimes(entry) {
    return [entry.warnAt, entry.ringAt];
  }

  /** How many of them have come by then. */
  function bellsBy(entry, nowMs) {
    return bellTimes(entry).filter(function (at) { return at <= nowMs; }).length;
  }

  /**
   * One per page. Options: now() (a clock in ms that only runs forward), setTimeout, clearTimeout, refresh() (the
   * store's read; a promise of its result), ring(), changed() (draw the orders again), announce(ids) and storage (this
   * tab's sessionStorage, or null).
   *
   * The bells. The page counts how many of an order's two bells have rung, and rings the next one when its time comes. A
   * bell whose time was over when the page first saw the order counts as rung: the order's own new-order sound has just
   * played, or it was there when the page opened, like the orders that make no new-order sound then. The tab's session
   * keeps the count, so a reload neither rings again nor loses a bell that came due while the page was loading.
   */
  function createController(options) {
    let entries = new Map();
    const bells = readBells();
    const announced = new Set();
    let timer = null;
    let confirming = false;
    let confirmAt = 0;

    function readBells() {
      const saved = new Map();
      try {
        const raw = options.storage ? JSON.parse(options.storage.getItem(STORAGE_KEY)) : null;
        if (raw && typeof raw === "object" && !Array.isArray(raw)) {
          Object.keys(raw).forEach(function (id) {
            const bell = raw[id];
            if (bell && typeof bell.due === "number" && typeof bell.rung === "number") saved.set(id, { rung: bell.rung, due: bell.due });
          });
        }
      } catch (e) {
        // Storage unavailable or unreadable: this page view remembers for itself.
      }
      return saved;
    }

    function writeBells() {
      if (!options.storage) return;
      try {
        const saved = {};
        bells.forEach(function (bell, id) { saved[id] = bell; });
        options.storage.setItem(STORAGE_KEY, JSON.stringify(saved));
      } catch (e) {
        // As above.
      }
    }

    /** Takes a snapshot's deadlines, before it is drawn. A slower answer never moves an order's deadline back. */
    function take(snapshot) {
      const now = options.now();
      const next = new Map();
      const orders = snapshot && Array.isArray(snapshot.orders) ? snapshot.orders : [];
      for (let i = 0; i < orders.length; i++) {
        const entry = plan(orders[i], snapshot.serverTimeUtc, now);
        if (!entry) continue;
        const known = entries.get(entry.id);
        next.set(entry.id, known && known.dueUtcMs === entry.dueUtcMs && known.dueAt < entry.dueAt ? known : entry);
      }
      entries = next;
    }

    /**
     * After a fresh snapshot has been drawn: rings what is due, says what is new and waits for the next change.
     * newOrderSound: the snapshot brought a new order, whose own sound plays now.
     */
    function settle(serverTimeUtc, newOrderSound) {
      const now = options.now();
      const server = Date.parse(serverTimeUtc);
      let changed = false;
      bells.forEach(function (bell, id) {
        // Past its time an order never rings, so nothing has to be remembered about it.
        if (bell.due <= server) changed = bells.delete(id) || changed;
      });
      entries.forEach(function (entry) {
        if (bells.has(entry.id) || now >= entry.dueAt) return;
        bells.set(entry.id, { rung: bellsBy(entry, now), due: entry.dueUtcMs });
        changed = true;
      });
      if (newOrderSound) changed = markRung(now + RING_TOGETHER_MS) || changed;
      if (changed) writeBells();
      ringDue();
      sayNew();
      schedule();
    }

    /** When the order's next bell is due; Infinity once both have rung. */
    function nextBellAt(entry) {
      const bell = bells.get(entry.id);
      const at = bell ? bellTimes(entry)[bell.rung] : undefined;
      return at === undefined ? Infinity : at;
    }

    /** Counts every bell due until then as rung; whether there was one. */
    function markRung(untilMs) {
      let any = false;
      entries.forEach(function (entry) {
        if (nextBellAt(entry) > untilMs) return;
        bells.get(entry.id).rung = bellsBy(entry, untilMs);
        any = true;
      });
      return any;
    }

    function isBellDue() {
      const now = options.now();
      let due = false;
      entries.forEach(function (entry) { if (now < entry.dueAt && nextBellAt(entry) <= now) due = true; });
      return due;
    }

    function ringDue() {
      if (!isBellDue()) return;
      markRung(options.now() + RING_TOGETHER_MS);
      writeBells();
      options.ring();
    }

    /**
     * The bell is due on what the page last read, which may be some seconds old: it reads again first, so an order that
     * was approved, rejected or cancelled in between does not ring. A fresh snapshot rings in settle. While an action is
     * being sent the answer waits for it; without an answer from the server the bell rings on what is known.
     */
    function confirmBell() {
      confirming = true;
      let timeout = null;
      const answer = Promise.resolve().then(options.refresh).catch(function () { return null; });
      const late = new Promise(function (resolve) { timeout = options.setTimeout(function () { resolve(null); }, CONFIRM_TIMEOUT_MS); });
      return Promise.race([answer, late]).then(function (result) {
        options.clearTimeout(timeout);
        confirming = false;
        const reason = result && !result.applied ? result.reason : "";
        if (reason === "pending-mutation" || reason === "stale") confirmAt = options.now() + CONFIRM_RETRY_MS;
        // The page is signed out or leaving: it announces nothing any more, a new order included.
        else if (reason === "session" || reason === "stopped" || reason === "handed-over") markRung(options.now());
        else ringDue();
        schedule();
      });
    }

    function sayNew() {
      const ids = expiringIds().filter(function (id) { return !announced.has(id); });
      ids.forEach(function (id) { announced.add(id); });
      if (ids.length) options.announce(ids);
    }

    function schedule() {
      if (timer !== null) options.clearTimeout(timer);
      timer = null;
      const now = options.now();
      let at = Infinity;
      entries.forEach(function (entry) { at = Math.min(at, nextChange(entry, now)); });
      if (!confirming && isBellDue()) at = Math.min(at, Math.max(now, confirmAt));
      if (at === Infinity) return;
      timer = options.setTimeout(tick, Math.min(LONGEST_WAIT_MS, Math.max(0, Math.ceil(at - now))));
    }

    function tick() {
      timer = null;
      options.changed();
      sayNew();
      if (!confirming && options.now() >= confirmAt && isBellDue()) confirmBell();
      schedule();
    }

    /** What to show for an order: null without a deadline, otherwise its phase and the minutes left. */
    function viewOf(orderId) {
      const entry = entries.get(String(orderId));
      if (!entry) return null;
      const now = options.now();
      return { phase: phaseAt(entry, now), minutes: minutesLeft(entry, now) };
    }

    /** The orders about to be lost, the one with the least time first: from the warning until their time has run out. */
    function expiringIds() {
      const now = options.now();
      const expiring = [];
      entries.forEach(function (entry) {
        const phase = phaseAt(entry, now);
        if (phase === "warning" || phase === "urgent") expiring.push(entry);
      });
      return expiring.sort(function (a, b) { return a.dueAt - b.dueAt; }).map(function (entry) { return entry.id; });
    }

    return { take: take, settle: settle, viewOf: viewOf, expiringIds: expiringIds };
  }

  return {
    RING_TOGETHER_MS: RING_TOGETHER_MS,
    CONFIRM_TIMEOUT_MS: CONFIRM_TIMEOUT_MS,
    STORAGE_KEY: STORAGE_KEY,
    plan: plan,
    bellsBy: bellsBy,
    phaseAt: phaseAt,
    minutesLeft: minutesLeft,
    nextChange: nextChange,
    createController: createController
  };
});
