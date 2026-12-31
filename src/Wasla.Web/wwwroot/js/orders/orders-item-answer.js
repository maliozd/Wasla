// An order whose products were asked to be taken out says that it waits for the platform (_OrderItemChange.cshtml). The order
// page and the side window learn the end of it here by themselves (WAS-399): taken out, not taken out, or no answer in time.
// Only an order that waits is looked at: when the live connection says that it changed, and every few seconds, because a page
// may have no connection, a notice can be lost, and that no answer came in time is known only when the order is read. What was
// read is never shown. When it says something else than the screen, the screen reads its order again in its own way, so a slow
// answer cannot bring an older state back. The Live Screen follows its snapshot instead (orders-item-change.js).
// Load after orders-core.js and before orders-detail-page.js and orders-window.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  const O = root && root.WaslaOrders;
  if (O && typeof root.document !== "undefined") {
    O.followItemAnswer = function (screen) { return api.attach(root, O, screen); };
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const LOOK_EVERY_MS = 10000;
  // Ten minutes. The server ends every wait after five (OrderItemRemovals.WaitsFor); this ends the reading when it cannot say so.
  const MOST_LOOKS = 60;
  const READ_TIMEOUT_MS = 15000;
  const SIGNED_OUT = "signed-out";

  /** OrderItemChangeKind: the answer is on its way. */
  const WAITING = ["Waiting", "Checking", "Accepted"];
  /** No answer came in time. One may still come, but nothing is read for it without a notice. */
  const UNANSWERED = "Unknown";

  /**
   * What rendered details say about their order: an element with data-order-id and data-order-status, or null. The products
   * count too: the platform may take out another one while the answer about the first is still to come.
   */
  function stateOf(details) {
    if (!details) return null;
    const orderId = details.getAttribute("data-order-id");
    const notice = details.querySelector("[data-item-change]");
    const kind = notice ? notice.getAttribute("data-item-change") : "";
    const items = details.querySelector("[data-order-items]");
    return {
      orderId: orderId,
      key: [orderId, details.getAttribute("data-order-status"), kind, notice ? notice.getAttribute("data-item-change-at") : "",
        items ? items.textContent.replace(/\s+/g, " ") : ""].join("|"),
      isWaiting: WAITING.indexOf(kind) >= 0,
      isOpen: WAITING.indexOf(kind) >= 0 || kind === UNANSWERED
    };
  }

  /**
   * deps: shown() -> stateOf what is on screen; read(orderId) -> Promise of the server's state, null when it could not be
   * read, or SIGNED_OUT; show() reads the screen's order again; isBusy(orderId): the user is doing something there;
   * pressEnded(); signedOut(); isHidden(); setTimeout; clearTimeout.
   */
  function createAnswerWatch(deps) {
    let timer = null;
    let followed = "";
    let looksLeft = 0;
    let looking = false;
    let lookAgain = false;

    function stopTimer() {
      if (timer !== null) deps.clearTimeout(timer);
      timer = null;
    }

    /** Sets the next look, or none. Call it whenever the screen shows something else. */
    function follow() {
      stopTimer();
      const now = deps.shown();
      if (!now || !now.isWaiting || deps.isHidden()) return;
      if (now.key !== followed) {
        followed = now.key;
        looksLeft = MOST_LOOKS;
      }
      if (looksLeft <= 0) return;
      timer = deps.setTimeout(function () {
        timer = null;
        looksLeft -= 1;
        look();
      }, LOOK_EVERY_MS);
    }

    async function look() {
      const before = deps.shown();
      if (!before || !before.isOpen) return;
      if (looking) {
        lookAgain = true;
        return;
      }
      if (deps.isHidden() || deps.isBusy(before.orderId)) {
        follow();
        return;
      }

      looking = true;
      stopTimer();
      try {
        const read = await deps.read(before.orderId);
        if (read === SIGNED_OUT) {
          // Reading on is of no use; coming back to the page looks again.
          looksLeft = 0;
          deps.signedOut();
        } else if (read) {
          await deps.pressEnded();
          const now = deps.shown();
          // Meanwhile the user may have opened a dialog, or the screen another order: then this says nothing about it.
          if (now && now.key === before.key && read.key !== now.key && !deps.isBusy(now.orderId)) await deps.show();
        }
      } catch (_) {
        // The next look tries again.
      }
      looking = false;
      if (lookAgain) {
        lookAgain = false;
        look();
      } else {
        follow();
      }
    }

    return {
      follow: follow,
      look: look,
      /** The live connection says that an order changed. */
      changed: function (orderId) {
        const now = deps.shown();
        if (now && String(now.orderId).toLowerCase() === String(orderId).toLowerCase()) look();
      }
    };
  }

  /**
   * screen: details() -> the element with the order on screen, or null; isBlocked(): what is open there must not be replaced
   * now; show() -> Promise, reads the order again and leaves the user's place alone. Returns { follow }, to call after every
   * drawing and when the order leaves the screen. Call this while the page loads: the live connection's script comes later.
   */
  function attach(global, O, screen) {
    const document = global.document;
    const hold = global.WaslaPressHold ? global.WaslaPressHold.on(screen.details) : null;

    async function read(orderId) {
      const controller = new AbortController();
      const timeout = global.setTimeout(function () { controller.abort(); }, READ_TIMEOUT_MS);
      try {
        // The window's markup: its products read as on the page.
        const response = await global.fetch("/orders/" + encodeURIComponent(orderId) + "/detail-panel?view=window", {
          headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store", signal: controller.signal
        });
        // A redirect is the sign-in page answering for an ended session.
        if (response.status === 401 || response.redirected) return SIGNED_OUT;
        if (!response.ok) return null;
        return stateOf(new global.DOMParser().parseFromString(await response.text(), "text/html").querySelector("[data-od-sheet]"));
      } catch (_) {
        return null;
      } finally {
        global.clearTimeout(timeout);
      }
    }

    const watch = createAnswerWatch({
      shown: function () { return stateOf(screen.details()); },
      read: read,
      show: async function () {
        await screen.show();
        // No message says it as after an action, so the notice's title is announced.
        const title = screen.details() && screen.details().querySelector("[data-item-change] .wasla-item-change__title");
        if (title && global.WaslaConfirm) global.WaslaConfirm.announce(title.textContent);
      },
      isBusy: function (orderId) {
        return screen.isBlocked() || !!document.querySelector(".modal.show")
          || !!(O.orderActions && O.orderActions.isBusy(orderId)) || !!(O.print && O.print.isBusy(orderId));
      },
      pressEnded: function () { return hold ? hold.ended() : Promise.resolve(); },
      signedOut: function () { O.showOrdersWarning("order-details-refresh", O.getMessage("ordersActionSessionExpired")); },
      isHidden: function () { return document.visibilityState === "hidden"; },
      setTimeout: global.setTimeout.bind(global),
      clearTimeout: global.clearTimeout.bind(global)
    });

    document.addEventListener("visibilitychange", watch.look);
    // What was open over the order may have held the answer back. A question gives the order free just after it has closed.
    const lookAfterClosing = function () { global.setTimeout(watch.look, 0); };
    document.addEventListener("hidden.bs.modal", lookAfterClosing);
    document.addEventListener("hidden.bs.offcanvas", lookAfterClosing);
    document.addEventListener("DOMContentLoaded", function () {
      // The page's one connection, started for the receipt (orders-print-status.js). A user who may not print has none here.
      const realtime = O.opts.realtimeHubUrl && global.WaslaRealtime ? global.WaslaRealtime.get(O.opts.realtimeHubUrl) : null;
      if (realtime) realtime.on("OrderChanged", function (message) { watch.changed(message.orderId); });
    });

    return { follow: watch.follow };
  }

  return { LOOK_EVERY_MS: LOOK_EVERY_MS, MOST_LOOKS: MOST_LOOKS, SIGNED_OUT: SIGNED_OUT, stateOf: stateOf, createAnswerWatch: createAnswerWatch, attach: attach };
});
