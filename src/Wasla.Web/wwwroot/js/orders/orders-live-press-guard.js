// A press on the Live Screen never reaches another order than the one the user aimed at (owner, 2026-12-31). An order that
// arrives, leaves or changes its status moves the others, and a finger already on its way then lands on another order's
// button. For a moment after orders moved, a press counts only for an order that stood there before; one on an order that
// moved starts nothing. A press that ends on another order than it began on starts nothing either.
// orders-live-store.js draws each new snapshot through around(), after the end of a running press (wasla-press-hold.js);
// orders-actions.js asks holds() before anything else sees the click. Load before orders-live-store.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.WaslaOrders) root.WaslaOrders.createPressGuard = api.create;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  // Longer than it takes to see that something moved and to stop a finger, and too short to be noticed otherwise.
  const SETTLE_MS = 700;
  // Less than this is no other place: a line that grew by a border, a rounded pixel.
  const MOVED_PX = 8;

  /**
   * One per page. Options: document, now() (a clock in ms that only runs forward), orders() (the elements of the orders
   * on the screen, each with data-order-id; none where a press cannot act on another order) and settleMs().
   */
  function create(options) {
    let moves = []; // the last times orders moved: { at, places: order id → where it stood before }
    let press = null; // the running press or the last one: { id, until }

    function settleMs() {
      const ms = options.settleMs ? options.settleMs() : null;
      return typeof ms === "number" && ms >= 0 ? ms : SETTLE_MS;
    }

    function places() {
      const found = new Map();
      options.orders().forEach(function (order) {
        const box = order.getBoundingClientRect();
        found.set(order.getAttribute("data-order-id"), { top: box.top, left: box.left });
      });
      return found;
    }

    /** Draws the orders and remembers where they stood when that changed anything. draw returns the store's counts. */
    function around(draw) {
      const before = places();
      const result = draw();
      if (before.size && result && (result.added || result.removed || result.changed || result.moved)) {
        moves = recent().concat({ at: options.now(), places: before });
      }
      return result;
    }

    function recent() {
      const since = options.now() - settleMs();
      return moves.filter(function (move) { return move.at > since; });
    }

    function orderAt(target) {
      return target ? options.orders().filter(function (order) { return order.contains(target); })[0] || null : null;
    }

    /** Until when a press on this order is not meant for it; 0 when it stands where it stood. */
    function unsettledUntil(order) {
      const id = order.getAttribute("data-order-id");
      const box = order.getBoundingClientRect();
      return recent().reduce(function (until, move) {
        const was = move.places.get(id);
        const stayed = was && Math.abs(box.top - was.top) <= MOVED_PX && Math.abs(box.left - was.left) <= MOVED_PX;
        return stayed ? until : Math.max(until, move.at + settleMs());
      }, 0);
    }

    options.document.addEventListener("pointerdown", function (event) {
      if (event.button !== 0) return;
      const order = orderAt(event.target);
      press = { id: order ? order.getAttribute("data-order-id") : null, until: order ? unsettledUntil(order) : 0 };
    }, true);
    // Scrolling moves other orders there on purpose.
    const forget = function () { moves = []; };
    options.document.addEventListener("wheel", forget, { capture: true, passive: true });
    options.document.addEventListener("pointercancel", forget, true);

    /**
     * Until when this click must not act, on the guard's clock; 0 when it may. A click without a press (the keyboard, a
     * script, an assistive tool) names its target itself.
     */
    function holds(event) {
      if (!event.detail || !press) return 0;
      const order = orderAt(event.target);
      if (!order) return 0;
      return press.id === order.getAttribute("data-order-id") ? press.until : options.now() + settleMs();
    }

    return { around: around, holds: holds };
  }

  return { SETTLE_MS: SETTLE_MS, create: create };
});
