// The Live Screen's notice for refund requests that wait for an answer (WAS-379; owner, 2026-12-27: a small notice). Each
// accepted snapshot carries them with their times (refunds: answerByUtc, remindAtUtc); this script shows the one with the
// least time as a toast, without sound and without blinking. Closed or opened, it becomes a chip in the bar and
// comes back once, when the last hour starts. The toast for an order about to be cancelled (orders-accept-toast.js) always
// goes first: while it is shown, this one is the chip. In the List it is always the chip: a toast would lie over the
// buttons of the first orders. Load after orders-refund-time.js and orders-live-detail-modal.js.
(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document && root.WaslaOrders && root.WaslaRefundTime) {
    root.WaslaOrders.refundNotice = api.create({ document: root.document, window: root, orders: root.WaslaOrders, time: root.WaslaRefundTime });
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const STORAGE_KEY = "Wasla.liveScreen.refundsClosed";
  const GAP_PX = 10;
  /** The page's other toasts stand 1rem from the right edge and are at most 408 px wide (wasla-toast.css). */
  const SHARED_TOASTS_PX = 424;

  /**
   * The requests that can still be answered at the server's time, the least time first: { id, orderId, code, platform,
   * amount, leftMs, phase }. An entry that cannot be read is left out; the orders on the screen never depend on it.
   */
  function waiting(refunds, serverTimeUtc) {
    const now = Date.parse(serverTimeUtc);
    if (!Array.isArray(refunds) || !isFinite(now)) return [];
    return refunds.map(function (refund) {
      const answerBy = Date.parse(refund && refund.answerByUtc);
      const remindAt = Date.parse(refund && refund.remindAtUtc);
      if (!refund || !refund.id || typeof refund.orderCode !== "string" || !isFinite(answerBy) || !isFinite(remindAt) || answerBy <= now) return null;
      return {
        id: String(refund.id), orderId: refund.orderId ? String(refund.orderId) : null, code: refund.orderCode, platform: refund.platform,
        amount: typeof refund.amount === "number" ? refund.amount : null, leftMs: answerBy - now, phase: now >= remindAt ? "late" : "open"
      };
    }).filter(Boolean).sort(function (a, b) { return a.leftMs - b.leftMs; });
  }

  /** closed: request id → the phase it was closed in. What the toast shows and what the chip counts. */
  function view(list, closed, busy) {
    const open = busy ? [] : list.filter(function (refund) { return closed[refund.id] !== refund.phase; });
    return { toast: open[0] || null, more: Math.max(0, open.length - 1), chip: open.length || !list.length ? null : list[0], count: list.length };
  }

  function create(options) {
    const doc = options.document;
    const O = options.orders;
    let list = [];
    let closed = read();
    let announced = {};
    let watching = false;

    function read() {
      try { return JSON.parse(options.window.sessionStorage.getItem(STORAGE_KEY)) || {}; } catch (e) { return {}; }
    }

    function write() {
      try { options.window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify(closed)); } catch (e) { /* kept for this page only */ }
    }

    function byId(id) { return doc.getElementById(id); }

    function set(el, value) { if (el && el.textContent !== value) el.textContent = value; }

    function message(key, values) {
      return (values || []).reduce(function (text, value, i) { return text.replace("{" + i + "}", String(value)); }, String(O.getMessage(key)));
    }

    function leftOf(refund) {
      return options.time.leftText(options.time.minutesLeft(refund.leftMs), {
        hours: message("refundLeftHours"), minutes: message("refundLeftMinutes"), none: message("refundLeftNone")
      });
    }

    function platformOf(refund) {
      return refund.platform === "TrendyolYemek" ? message("refundPlatformTrendyolYemek") : refund.platform;
    }

    function titleOf(refund) {
      const amount = refund.amount === null || !O.formatLiveAmount ? "" : O.formatLiveAmount(refund.amount);
      return [refund.code, platformOf(refund), amount].filter(Boolean).join(" · ");
    }

    function acceptToast() { return byId("ordersLiveAcceptToast"); }

    function sync() {
      const toast = byId("ordersLiveRefundToast");
      const chip = byId("ordersLiveRefundChip");
      if (!toast || !chip) return;
      const accept = acceptToast();
      const inList = !!O.liveView && O.liveView.getView() === "list";
      const shown = view(list, closed, inList || !!accept && !accept.hidden);
      const hadFocus = toast.contains(doc.activeElement);
      if (shown.toast) {
        const refund = shown.toast;
        toast.setAttribute("data-refund-id", refund.id);
        toast.classList.toggle("is-late", refund.phase === "late");
        set(toast.querySelector("[data-refund-title]"), titleOf(refund));
        set(toast.querySelector("[data-refund-more]"), shown.more ? "+" + shown.more : "");
        set(toast.querySelector("[data-refund-more-words]"), shown.more ? message("refundMore", [shown.more]) : "");
        set(toast.querySelector("[data-refund-time]"), leftOf(refund));
        const missing = toast.querySelector("[data-refund-missing]");
        missing.hidden = !!refund.orderId;
        set(missing, refund.orderId ? "" : message("refundOrderMissing", [platformOf(refund)]));
        toast.querySelector("[data-refund-go]").hidden = !refund.orderId;
      }
      toast.hidden = !shown.toast;
      if (shown.chip) {
        chip.setAttribute("data-refund-id", shown.chip.id);
        chip.classList.toggle("is-late", shown.chip.phase === "late");
        set(chip.querySelector("[data-refund-chip-count]"), message("refundCount", [shown.count]));
        set(chip.querySelector("[data-refund-chip-left]"), leftOf(shown.chip));
      }
      chip.hidden = !shown.chip;
      if (hadFocus && toast.hidden && !chip.hidden) chip.focus({ preventScroll: true });
      announce(shown.toast || (inList ? shown.chip : null));
      watch(toast);
      place();
    }

    /** Read aloud once for a request and once more in its last hour; the minutes that pass are not. */
    function announce(refund) {
      const region = byId("ordersLiveRefundAnnouncement");
      if (!refund || !region || announced[refund.id] === refund.phase) return;
      announced[refund.id] = refund.phase;
      region.textContent = message("refundAnnouncement", [refund.code, leftOf(refund)]);
    }

    function close(id) {
      const refund = list.find(function (r) { return r.id === id; });
      if (!refund) return;
      closed[id] = refund.phase;
      write();
      sync();
    }

    /** The first of the waiting requests is the most pressing; one without an order in Wasla has nothing to open. */
    function openFrom(id, trigger) {
      const refund = list.find(function (r) { return r.id === id && r.orderId; }) || list.find(function (r) { return r.orderId; });
      if (refund && typeof O.openOrderDetail === "function") O.openOrderDetail(refund.orderId, trigger);
      else {
        // Nothing to open: the toast comes back and says where the request is.
        delete closed[id];
        write();
        sync();
      }
    }

    function onClick(ev) {
      const target = ev.target && ev.target.closest ? ev.target : null;
      if (!target) return;
      const toast = target.closest("#ordersLiveRefundToast");
      const chip = target.closest("#ordersLiveRefundChip");
      if (chip) openFrom(chip.getAttribute("data-refund-id"), chip);
      if (!toast) return;
      const id = toast.getAttribute("data-refund-id");
      if (target.closest("[data-refund-go]")) {
        openFrom(id, byId("ordersLiveRefundChip"));
        close(id);
      } else if (target.closest("[data-refund-close]")) close(id);
    }

    function watch(toast) {
      if (watching) return;
      watching = true;
      const bar = doc.querySelector(".wasla-live-display-header");
      if (typeof options.window.ResizeObserver === "function") {
        const sizes = new options.window.ResizeObserver(place);
        if (bar) sizes.observe(bar);
        sizes.observe(toast);
      }
      if (acceptToast() && typeof options.window.MutationObserver === "function") {
        new options.window.MutationObserver(sync).observe(acceptToast(), { attributes: true, attributeFilter: ["hidden"] });
      }
    }

    /** Under the bar, whatever height that has; the page's other toasts stand under this one where they would lie over it. */
    function place() {
      const toast = byId("ordersLiveRefundToast");
      const page = doc.documentElement;
      if (toast.hidden) {
        page.style.removeProperty("--wasla-toast-below");
        return;
      }
      const bar = doc.querySelector(".wasla-live-display-header");
      if (bar && bar.offsetHeight) toast.parentElement.style.setProperty("--lv-bar-height", bar.offsetHeight + "px");
      const box = toast.getBoundingClientRect();
      if (box.right > page.clientWidth - SHARED_TOASTS_PX) page.style.setProperty("--wasla-toast-below", Math.round(box.bottom + GAP_PX) + "px");
      else page.style.removeProperty("--wasla-toast-below");
    }

    doc.addEventListener("click", onClick);
    doc.addEventListener("wasla:live-rendered", function (ev) {
      const detail = ev && ev.detail ? ev.detail : {};
      // Null: the server could not read them. The notice keeps what it showed.
      if (!Array.isArray(detail.refunds)) return;
      list = waiting(detail.refunds, detail.serverTimeUtc);
      const known = {};
      list.forEach(function (refund) { if (closed[refund.id]) known[refund.id] = closed[refund.id]; });
      if (Object.keys(known).length !== Object.keys(closed).length) {
        closed = known;
        write();
      }
      sync();
    });

    return { sync: sync };
  }

  return { waiting: waiting, view: view, create: create };
});
