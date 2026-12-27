// When the platform's courier is expected at the restaurant (WAS-357): "Kurye yaklaşık 8 dk sonra 19:24-19:29", "Kurye
// gelmek üzere" between the two times, "Kurye henüz atanmadı", and nothing once the latest time has passed. The server
// decides which orders have it (OrderCourierArrival). This script measures the times against the server's own time on a
// clock that only runs forward, so the browser's time of day never decides; it wakes up when a text changes and asks the
// server nothing. "Kurye yaklaştı", "Kurye geldi" and "Kurye restoranda bekliyor" (WAS-376) replace the estimate and
// stand until the server says something else. It makes no sound and changes nothing else. orders-live-store.js gives it
// the Live Screen's orders, and orders-detail-view.js the line that _OrderCourierArrival.cshtml rendered. Load after
// orders-core.js and before both.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;

  const O = root && root.WaslaOrders;
  if (!O || typeof root.document === "undefined") return;
  O.courierArrival = api.createClock({
    now: function () { return root.performance && root.performance.now ? root.performance.now() : Date.now(); },
    setTimeout: function (fn, ms) { return root.setTimeout(fn, ms); },
    clearTimeout: function (id) { root.clearTimeout(id); },
    getMessage: function (key) { return O.getMessage(key); },
    document: root.document
  });
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const MINUTE_MS = 60000;
  /** What is said without a time, and its message; short: the List's chip, where one language needs fewer words. */
  const STANDING = {
    NotAssigned: { phase: "unassigned", message: "courierNotAssigned" },
    Nearby: { phase: "nearby", message: "courierNearby" },
    AtRestaurant: { phase: "arrived", message: "courierAtRestaurant" },
    Waiting: { phase: "waiting", message: "courierWaiting", short: "courierWaitingShort" }
  };

  /** Far below what a browser's timer can hold, whatever time a platform sends. */
  const LONGEST_WAIT_MS = 60 * MINUTE_MS;

  /** The estimate on this page's clock; null when there is none to show. */
  function plan(state, startsInMs, endsInMs, nowMs) {
    if (Object.prototype.hasOwnProperty.call(STANDING, state)) return { state: state, standing: STANDING[state] };
    if (state !== "Estimated" || !isFinite(startsInMs) || !isFinite(endsInMs)) return null;
    return { state: state, earliestAt: nowMs + startsInMs, latestAt: nowMs + endsInMs };
  }

  /** A standing phase, "expected" with whole minutes rounded up, "soon" from the earliest time on; null after the latest. */
  function viewAt(entry, nowMs) {
    if (!entry) return null;
    if (entry.standing) return entry.standing;
    if (nowMs >= entry.latestAt) return null;
    if (nowMs >= entry.earliestAt) return { phase: "soon" };
    return { phase: "expected", minutes: Math.ceil((entry.earliestAt - nowMs) / MINUTE_MS) };
  }

  /** The next moment the text changes; Infinity when it will not. */
  function nextChange(entry, nowMs) {
    const view = viewAt(entry, nowMs);
    if (!view || entry.standing) return Infinity;
    return view.phase === "soon" ? entry.latestAt : entry.earliestAt - (view.minutes - 1) * MINUTE_MS;
  }

  function fill(template, value) {
    return String(template || "").replace("{0}", value);
  }

  /** "8 dk", from an hour on "1 sa 5 dk": the words of the waiting time (OrderUiHelper.FormatMinutes). */
  function duration(minutes, getMessage) {
    if (minutes < 60) return fill(getMessage("elapsedMinutes"), String(minutes));
    return fill(getMessage("elapsedHoursMinutes"), String(Math.floor(minutes / 60))).replace("{1}", String(minutes % 60));
  }

  /** The same words the server renders (OrderUiHelper.CourierArrivalText); short for the List's chip. */
  function textOf(view, getMessage, short) {
    if (view.message) return getMessage((short && view.short) || view.message);
    if (view.phase === "soon") return getMessage("courierSoon");
    return fill(getMessage(short ? "courierExpectedShort" : "courierExpected"), duration(view.minutes, getMessage));
  }

  /**
   * One per page. A host is the element of one line; it is hidden while there is nothing to say, so it takes no room. Its
   * icon, words and times are built here or were rendered by the server.
   */
  function createClock(deps) {
    const shown = new Map(); // host -> { entry, short }
    let timer = null;

    function part(host, name, tag) {
      let el = host.querySelector("[data-courier-" + name + "]");
      if (!el) {
        el = deps.document.createElement(tag);
        el.className = "wasla-courier-arrival__" + name;
        el.setAttribute("data-courier-" + name, "");
        host.appendChild(el);
      }
      return el;
    }

    function build(host) {
      part(host, "icon", "span").setAttribute("aria-hidden", "true");
      part(host, "text", "span");
      part(host, "times", "bdi");
    }

    function draw(host, item) {
      const view = viewAt(item.entry, deps.now());
      if (host.hidden !== !view) host.hidden = !view;
      if (!view) return;
      if (host.getAttribute("data-courier-arrival") !== view.phase) host.setAttribute("data-courier-arrival", view.phase);
      const text = part(host, "text", "span");
      const words = textOf(view, deps.getMessage, item.short);
      if (text.textContent !== words) text.textContent = words;
      const times = part(host, "times", "bdi");
      const noTimes = !!item.entry.standing;
      if (times.hidden !== noTimes) times.hidden = noTimes;
    }

    function schedule() {
      if (timer !== null) deps.clearTimeout(timer);
      timer = null;
      const now = deps.now();
      let at = Infinity;
      shown.forEach(function (item) { at = Math.min(at, nextChange(item.entry, now)); });
      if (at !== Infinity) timer = deps.setTimeout(tick, Math.min(LONGEST_WAIT_MS, Math.max(0, Math.ceil(at - now))));
    }

    function tick() {
      timer = null;
      shown.forEach(function (item, host) {
        // The line of an order that left the screen, or of markup that was replaced.
        if (host.isConnected === false) shown.delete(host);
        else draw(host, item);
      });
      schedule();
    }

    function hide(host) {
      shown.delete(host);
      if (!host.hidden) host.hidden = true;
    }

    /** Two answers with the same estimate: the slower one must not move it back, or its minute would flicker. */
    function settled(host, key, entry) {
      const known = shown.get(host);
      return known && known.key === key && known.entry.earliestAt < entry.earliestAt ? known.entry : entry;
    }

    /**
     * Shows a snapshot's estimate (courierArrival) in the host, or hides the host without one. times: the two times as the
     * page writes them; short: the List's chip.
     */
    function show(host, arrival, serverTimeUtc, times, short) {
      const server = Date.parse(serverTimeUtc);
      const entry = arrival
        ? plan(arrival.state, Date.parse(arrival.earliestAtUtc) - server, Date.parse(arrival.latestAtUtc) - server, deps.now())
        : null;
      if (!entry) hide(host);
      else {
        build(host);
        const key = [arrival.state, arrival.earliestAtUtc, arrival.latestAtUtc].join("|");
        const written = part(host, "times", "bdi");
        if (written.textContent !== times) written.textContent = times;
        shown.set(host, { key: key, entry: settled(host, key, entry), short: !!short });
        draw(host, shown.get(host));
      }
      schedule();
    }

    /** Follows the lines the server rendered in the scope, from the moment they arrived. */
    function adopt(scope) {
      const hosts = scope.querySelectorAll("[data-courier-host][data-courier-state]");
      for (let i = 0; i < hosts.length; i++) {
        const host = hosts[i];
        if (shown.has(host)) continue;
        const ms = function (name) { return parseFloat(host.getAttribute(name)); };
        const entry = plan(host.getAttribute("data-courier-state"), ms("data-courier-starts"), ms("data-courier-ends"), deps.now());
        if (!entry) continue;
        shown.set(host, { key: "", entry: entry, short: false });
        draw(host, shown.get(host));
      }
      schedule();
    }

    return { show: show, hide: hide, adopt: adopt };
  }

  return { plan: plan, viewAt: viewAt, nextChange: nextChange, textOf: textOf, createClock: createClock };
});
