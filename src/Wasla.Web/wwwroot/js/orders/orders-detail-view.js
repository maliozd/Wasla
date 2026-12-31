// What the order-path page (orders-detail-page.js) and the side window of the Orders list (orders-window.js) share about
// an order's rendered details: the history's filter, the minutes since the order came, the courier's expected arrival (orders-courier-arrival.js), noticing that the receipt changed,
// and finding the focused control again in a fresh read. It decides nothing about the order. Load after orders-core.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  }

  const O = root && root.WaslaOrders;
  if (!O || typeof root.document === "undefined") return;

  const doc = root.document;

  // The markup is replaced after an action, so nothing binds to its elements.
  doc.addEventListener("click", function (ev) {
    const chip = ev.target && ev.target.closest ? ev.target.closest("[data-od-history-filter]") : null;
    if (chip) api.filterHistory(chip);
  });

  const clock = api.createElapsedClock({
    now: function () { return Date.now(); },
    setInterval: root.setInterval.bind(root),
    clearInterval: root.clearInterval.bind(root),
    getMessage: function (key) { return O.getMessage(key); }
  });

  let receiptStale = false;
  let receiptObserver = null;

  /**
   * Follows freshly rendered details: its minutes, and whether its receipt moves on from what the server rendered.
   * onReceiptChange, when given, hears of every such move; an open history is read again then.
   */
  function follow(scope, onReceiptChange) {
    unfollowReceipt();
    if (!scope) return;
    clock.follow(scope);
    if (O.courierArrival) O.courierArrival.adopt(scope);
    const printRoots = scope.querySelectorAll("[data-print-action-for]");
    if (!printRoots.length || typeof root.MutationObserver !== "function") return;
    const renderedVersion = api.shownVersion(printRoots);
    receiptObserver = new root.MutationObserver(function () {
      if (api.shownVersion(printRoots) === renderedVersion) return;
      receiptStale = true;
      // The time belonged to the receipt that was shown; a newer state has no time here until it is read again.
      const times = scope.querySelectorAll("[data-od-receipt-time]");
      for (let i = 0; i < times.length; i++) times[i].hidden = true;
      if (onReceiptChange) onReceiptChange();
    });
    for (let i = 0; i < printRoots.length; i++) {
      receiptObserver.observe(printRoots[i], { attributes: true, attributeFilter: ["data-print-version"] });
    }
  }

  function unfollow() {
    unfollowReceipt();
    clock.stop();
  }

  function unfollowReceipt() {
    if (receiptObserver) receiptObserver.disconnect();
    receiptObserver = null;
    receiptStale = false;
  }

  O.detailView = {
    follow: follow,
    unfollow: unfollow,
    /** The history was rendered before the receipt's present state. */
    isReceiptStale: function () { return receiptStale; },
    historyFilter: api.historyFilter,
    setHistoryFilter: api.setHistoryFilter,
    focusKey: api.focusKey,
    restoreFocus: api.restoreFocus,
    shownVersion: api.shownVersion,
    isUsable: api.isUsable
  };
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const TICK_MS = 15000;
  const MINUTE_MS = 60000;
  const FOCUS_ATTRIBUTES = ["data-order-action", "data-order-print", "data-od-history-open", "data-order-details-back",
    "data-od-history-filter", "data-od-history-close", "href"];

  /** Shows the history entries of one kind ("order", "receipt") or all of them. */
  function filterHistory(chip) {
    const body = chip.closest("[data-od-history-body]");
    if (!body) return;
    const kind = chip.getAttribute("data-od-history-filter");
    const chips = body.querySelectorAll("[data-od-history-filter]");
    for (let i = 0; i < chips.length; i++) chips[i].setAttribute("aria-pressed", chips[i] === chip ? "true" : "false");
    const entries = body.querySelectorAll("[data-od-history-kind]");
    for (let i = 0; i < entries.length; i++) {
      entries[i].hidden = kind !== "all" && entries[i].getAttribute("data-od-history-kind") !== kind;
    }
  }

  /** The kind the history shows, to keep it in a fresh read; "all" when there is none. */
  function historyFilter(scope) {
    const chip = scope.querySelector("[data-od-history-filter][aria-pressed='true']");
    return chip ? chip.getAttribute("data-od-history-filter") : "all";
  }

  function setHistoryFilter(scope, kind) {
    const chip = scope.querySelector("[data-od-history-filter='" + kind + "']");
    if (chip) filterHistory(chip);
  }

  /** The same words the server renders (OrderUiHelper.FormatElapsed). */
  function elapsedText(minutes, getMessage) {
    if (minutes < 60) return getMessage("elapsedMinutes").replace("{0}", String(minutes));
    return getMessage("elapsedHoursMinutes")
      .replace("{0}", String(Math.floor(minutes / 60)))
      .replace("{1}", String(minutes % 60));
  }

  /**
   * Keeps [data-od-elapsed] (the minutes at the server's read, present only while the order is open) going between reads.
   * It counts from the moment the markup arrived, so the browser's clock and time zone do not matter, and asks nothing.
   */
  function createElapsedClock(deps) {
    let timer = null;
    let shown = [];

    function tick() {
      shown.forEach(function (entry) {
        const minutes = entry.minutes + Math.max(0, Math.floor((deps.now() - entry.since) / MINUTE_MS));
        const text = elapsedText(minutes, deps.getMessage);
        if (entry.el.textContent !== text) entry.el.textContent = text;
      });
    }

    function stop() {
      if (timer !== null) deps.clearInterval(timer);
      timer = null;
      shown = [];
    }

    return {
      /** Follows the elements of the scope only; one it already follows goes on from where it is. */
      follow: function (scope) {
        const before = shown;
        stop();
        const elements = scope.querySelectorAll("[data-od-elapsed]");
        for (let i = 0; i < elements.length; i++) {
          const known = before.filter(function (entry) { return entry.el === elements[i]; })[0];
          const minutes = parseInt(elements[i].getAttribute("data-od-elapsed"), 10);
          if (known) shown.push(known);
          else if (isFinite(minutes)) shown.push({ el: elements[i], minutes: minutes, since: deps.now() });
        }
        if (shown.length) timer = deps.setInterval(tick, TICK_MS);
      },
      stop: stop
    };
  }

  /**
   * A stable description of the focused control inside the details, to find it again in a fresh read. Focus on the body
   * counts as lost from them: an action's button loses focus while it is disabled for the request. null: the focus is
   * somewhere else and stays there.
   * byItself: the read followed no action. Then a focus on the body stays, and one whose control is gone does not move to
   * the next action, which the next key would start.
   */
  function focusKey(active, scope, byItself) {
    if (byItself) {
      const key = active && active !== active.ownerDocument.body ? focusKey(active, scope) : null;
      return key && Object.assign(key, { byItself: true });
    }
    if (!scope) return null;
    if (!active || active === active.ownerDocument.body) return { attr: null };
    if (!scope.contains(active)) return null;
    for (let i = 0; i < FOCUS_ATTRIBUTES.length; i++) {
      if (active.hasAttribute(FOCUS_ATTRIBUTES[i])) {
        return { attr: FOCUS_ATTRIBUTES[i], value: active.getAttribute(FOCUS_ATTRIBUTES[i]) };
      }
    }
    return { attr: null };
  }

  /** On screen and able to take focus: the page holds the wide and the phone layout and shows one of them. */
  function isUsable(el) {
    return !!el && !el.disabled && el.getClientRects().length > 0;
  }

  function firstUsable(elements, matches) {
    for (let i = 0; i < elements.length; i++) {
      if ((!matches || matches(elements[i])) && isUsable(elements[i])) return elements[i];
    }
    return null;
  }

  /**
   * The same control again; when it is gone or done, the fallback, or without one the next action, otherwise the order's
   * heading.
   */
  function restoreFocus(scope, key, fallback) {
    if (!key) return;
    const target = (key.attr && firstUsable(scope.querySelectorAll("[" + key.attr + "]"), function (el) {
      return el.getAttribute(key.attr) === key.value;
    }))
      || (fallback && firstUsable(scope.querySelectorAll(fallback)))
      || (!key.byItself && firstUsable(scope.querySelectorAll("[data-order-details-actions] [data-order-action]")))
      || firstUsable(scope.querySelectorAll("[data-od-heading]"));
    if (target) target.focus({ preventScroll: true });
  }

  /** The newest receipt version among the print actions, -1 without one. */
  function shownVersion(printRoots) {
    let highest = -1;
    for (let i = 0; i < printRoots.length; i++) {
      const version = Number(printRoots[i].getAttribute("data-print-version"));
      if (isFinite(version) && version > highest) highest = version;
    }
    return highest;
  }

  return {
    TICK_MS: TICK_MS,
    filterHistory: filterHistory,
    historyFilter: historyFilter,
    setHistoryFilter: setHistoryFilter,
    elapsedText: elapsedText,
    createElapsedClock: createElapsedClock,
    focusKey: focusKey,
    restoreFocus: restoreFocus,
    shownVersion: shownVersion,
    isUsable: isUsable
  };
});
