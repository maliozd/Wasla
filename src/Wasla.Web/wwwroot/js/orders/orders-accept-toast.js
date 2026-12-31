// The Live Screen's toast for the order about to be cancelled because nobody accepted it (WAS-367; owner, 2026-12-27).
// The markup is in LiveDisplay.cshtml, the look in wasla-live-screen.css. orders-live-store.js says which orders are
// about to be lost and leads to one; this script fills, closes and places the one toast. It measures only itself and the
// bar above it, and only while it is shown.
(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.WaslaOrders) root.WaslaOrders.acceptToast = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const TOAST_ID = "ordersLiveAcceptToast";
  /** Room between this toast and the page's other toasts under it. */
  const GAP_PX = 10;
  /** The page's other toasts stand 1rem from the right edge and are at most 408 px wide (wasla-toast.css). */
  const SHARED_TOASTS_PX = 424;

  /**
   * One per page. Options: document, window, expiring() (what is about to be lost, the least time first: { id, phase,
   * inSight, code, platform, left }), moreWords(n), goTo(id) and focusOrders() (takes the keyboard focus the toast had).
   */
  function create(options) {
    const doc = options.document;
    // What the user closed: order id → the phase it was closed in. Closed at the warning, it comes back at two minutes.
    const closed = new Map();
    let watching = false;

    function element() {
      return doc.getElementById(TOAST_ID);
    }

    function set(toast, name, value) {
      const part = toast.querySelector("[data-accept-toast-" + name + "]");
      if (part && part.textContent !== value) part.textContent = value;
    }

    /**
     * Shows the order with the least time left, its number, platform and time, and how many more there are. It stays until
     * every order is answered or out of time, or until it is closed; then it comes back when an order reaches a phase it
     * was not closed in. An order that is in sight needs no toast.
     */
    function sync() {
      const toast = element();
      if (!toast) return;
      const all = options.expiring();
      closed.forEach(function (phase, id) {
        if (!all.some(function (order) { return order.id === id; })) closed.delete(id);
      });
      const orders = all.filter(function (order) { return !order.inSight; });
      if (!orders.some(function (order) { return closed.get(order.id) !== order.phase; })) {
        hide(toast);
        return;
      }
      const order = orders[0];
      const more = orders.length - 1;
      const icon = toast.querySelector("[data-accept-toast-icon]");
      const shared = options.window && options.window.WaslaToast;
      if (icon && !icon.firstElementChild && shared && typeof shared.icon === "function") icon.innerHTML = shared.icon("warning");
      if (toast.getAttribute("data-accept-phase") !== order.phase) toast.setAttribute("data-accept-phase", order.phase);
      toast.setAttribute("data-accept-toast-order", order.id);
      set(toast, "code", order.code);
      set(toast, "platform", order.platform);
      set(toast, "more", more ? "+" + more : "");
      set(toast, "more-words", more ? ", " + options.moreWords(more) : "");
      set(toast, "left", order.left);
      toast.hidden = false;
      watch(toast);
      place();
    }

    function hide(toast) {
      if (toast.hidden) return;
      const hadFocus = toast.contains(doc.activeElement);
      toast.hidden = true;
      toast.removeAttribute("data-accept-toast-order");
      place();
      if (hadFocus) options.focusOrders();
    }

    function close() {
      options.expiring().forEach(function (order) { closed.set(order.id, order.phase); });
      sync();
    }

    /** Whether the click was on the toast; it never reaches the order behind it. */
    function click(target) {
      const toast = target && target.closest ? target.closest("#" + TOAST_ID) : null;
      if (!toast) return false;
      if (target.closest("[data-accept-toast-go]")) options.goTo(toast.getAttribute("data-accept-toast-order"));
      else if (target.closest("[data-accept-toast-close]")) close();
      return true;
    }

    function bar(toast) {
      return toast.parentElement ? toast.parentElement.querySelector(".wasla-live-display-header") : null;
    }

    /** The bar grows and shrinks with what it says and with the window; so does the toast. */
    function watch(toast) {
      const Observer = options.window && options.window.ResizeObserver;
      if (watching || typeof Observer !== "function") return;
      watching = true;
      const observer = new Observer(place);
      if (bar(toast)) observer.observe(bar(toast));
      observer.observe(toast);
    }

    /**
     * Under the bar, whatever height that has; the page's other toasts (wasla-toast.js) stand under this one where they
     * would otherwise lie over it. In Arabic they keep their own corner, except where this one fills the width.
     */
    function place() {
      const toast = element();
      const root = doc.documentElement;
      if (!toast || !root || !root.style) return;
      if (toast.hidden) {
        root.style.removeProperty("--wasla-toast-top");
        return;
      }
      const above = bar(toast);
      if (above && above.offsetHeight) toast.parentElement.style.setProperty("--lv-bar-height", above.offsetHeight + "px");
      // Its own place and height, not where its opening animation has it at the moment.
      const top = parseFloat(options.window.getComputedStyle(toast).top);
      const high = toast.offsetHeight;
      if (high && isFinite(top) && toast.getBoundingClientRect().right > root.clientWidth - SHARED_TOASTS_PX) root.style.setProperty("--wasla-toast-top", Math.round(top + high + GAP_PX) + "px");
      else root.style.removeProperty("--wasla-toast-top");
    }

    function barBottom() {
      const toast = element();
      const above = toast ? bar(toast) : null;
      return above ? above.getBoundingClientRect().bottom : 0;
    }

    /** Where the part of the screen begins that neither the bar nor, over this box, the toast covers. */
    function clearTop(box) {
      const toast = element();
      if (!toast) return 0;
      const over = toast.hidden ? null : toast.getBoundingClientRect();
      return Math.max(
        barBottom(),
        over && over.left < box.right && over.right > box.left ? over.bottom + 6 : 0);
    }

    return { sync: sync, close: close, click: click, clearTop: clearTop, barBottom: barBottom };
  }

  return { create: create };
});
