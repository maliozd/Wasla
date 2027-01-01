// The Live Screen's own rules for following a language change (WAS-405, wasla-language.js). It has to go on ringing, and
// it keeps its place in memory only.
// - With the new-order sound on it never loads again while it is hidden: Chrome keeps the sound of a tab that was loaded
//   in the background waiting until the tab is shown. The hidden page goes on ringing as it is and follows when it is shown.
// - With the sound on it follows only in Chrome and Edge, where a page that loads itself again keeps the permission to play
//   sound. Firefox takes it back until the next click, and no other browser says that it keeps it.
// - It hands the next page its view, its selected order, its scroll position and the orders it knows, so an order that
//   arrives in between is announced like any other. Load before orders-live-store.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document && root.WaslaOrders) root.WaslaOrders.liveHandover = api.create(root, root.WaslaOrders);
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const STORAGE_KEY = "Wasla.liveScreen.handover";
  // Read by the page that follows at once; anything older belongs to a page that never came.
  const VALID_MS = 60000;

  function create(win, O) {
    const doc = win.document;
    let known = null;

    function soundIsOn() {
      const settings = O.state && O.state.notificationSettings;
      return !settings || !!settings.newOrderSoundEnabled;
    }

    function isShown(selector) {
      const element = doc.querySelector(selector);
      return !!element && !element.hidden;
    }

    function mustStay() {
      if (soundIsOn() && (doc.hidden || !win.navigator.userAgentData)) return true;
      // Ringing now; or, on a phone, an order that fills the screen.
      return isShown("#ordersLiveDisplayStopSound") || isShown(".wasla-live-focus--show-detail");
    }

    function take() {
      try {
        const kept = JSON.parse(win.sessionStorage.getItem(STORAGE_KEY));
        win.sessionStorage.removeItem(STORAGE_KEY);
        return kept && Math.abs(win.Date.now() - kept.at) < VALID_MS ? kept : null;
      } catch (_) {
        return null;
      }
    }

    function leave() {
      try {
        win.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({
          at: win.Date.now(),
          view: O.liveView.getView(),
          order: O.liveStore.getSelectedOrderId(),
          top: win.scrollY || 0,
          known: known
        }));
      } catch (_) { /* storage blocked: the page opens as after any reload */ }
    }

    const kept = take();

    doc.addEventListener("wasla:live-rendered", function (event) {
      known = event.detail.orders.map(function (order) { return String(order.id); });
    });
    if (win.WaslaLanguage) {
      win.WaslaLanguage.holdWhile(mustStay);
      win.WaslaLanguage.beforeReload(leave);
    }
    if (kept) {
      doc.addEventListener("DOMContentLoaded", function () { O.liveView.setView(kept.view, { persist: false }); });
      doc.addEventListener("wasla:live-rendered", function () {
        if (kept.order && kept.view === "focus") O.liveStore.selectOrder(kept.order);
        win.scrollTo({ left: 0, top: kept.top, behavior: "instant" });
      }, { once: true });
    }

    return {
      /** The orders the page before this one had shown, when it handed over; otherwise null. */
      knownOrders: function () { return kept && kept.known; }
    };
  }

  return { STORAGE_KEY: STORAGE_KEY, create: create };
});
