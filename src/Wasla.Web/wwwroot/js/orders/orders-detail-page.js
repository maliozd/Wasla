// The order-path page (Details.cshtml): reads itself again after a lifecycle action, and its history panel when it opens
// after the receipt changed. Lifecycle actions stay in orders-actions.js and printing in orders-print.js and
// orders-print-status.js. While the order waits for the platform's answer, orders-item-answer.js has the page read again when
// it came. Load after orders-core.js, orders-detail-view.js and orders-item-answer.js and before orders-actions.js, which
// re-reads the page through O.detailPage.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.detailView || !O.followItemAnswer || !O.opts || O.opts.pageMode !== "orderDetails") return;

  const doc = global.document;
  const view = O.detailView;
  const ROOT_SELECTOR = "[data-order-details-root]";
  let refreshSequence = 0;
  let latestRefresh = null;
  let historySequence = 0;
  const address = global.location.pathname + global.location.search;

  function pageRoot() {
    return doc.querySelector(ROOT_SELECTOR);
  }

  // Reads the same page again; null when it could not be read as this order's details (session ended, error).
  async function fetchPage() {
    const url = new URL(global.location.href);
    url.hash = "";
    try {
      const resp = await global.fetch(url.toString(), {
        method: "GET",
        credentials: "same-origin",
        cache: "no-store",
        headers: { "X-Requested-With": "XMLHttpRequest" }
      });
      if (!resp.ok || resp.redirected) return null;
      const parsed = new global.DOMParser().parseFromString(await resp.text(), "text/html");
      const current = pageRoot();
      const next = parsed.querySelector(ROOT_SELECTOR);
      if (!current || !next || next.getAttribute("data-order-id") !== current.getAttribute("data-order-id")) return null;
      return next;
    } catch (e) {
      if (O.isDebugEnabled()) O.debugWarn("order details read failed", e);
      return null;
    }
  }

  // What scrolls inside the page: the order's path, on a wide screen that is not high enough for it.
  function pathOf(page) {
    return page.querySelector("[data-od-path]") || {};
  }

  async function readAgain(sequence, byItself) {
    const next = await fetchPage();
    // An answer that arrives after a newer read began shows nothing: that read's result stands for both.
    if (sequence !== refreshSequence) return latestRefresh;
    const current = pageRoot();
    if (!next || !current) {
      O.showOrdersWarning("order-details-refresh", O.getMessage("orderDetailsRefreshFailed"));
      return false;
    }
    // Never replaced under an open history panel; that is read again when it opens next.
    if (openHistory()) return true;

    const focusKey = view.focusKey(doc.activeElement, current, byItself);
    const pathTop = pathOf(current).scrollTop;
    current.replaceWith(next);
    pathOf(next).scrollTop = pathTop;
    view.restoreFocus(next, focusKey);
    follow(next);
    // A notification that came while this read was under way changed only what it replaced.
    if (O.printStatus) O.printStatus.refresh(next.getAttribute("data-order-id"));
    return true;
  }

  function openHistory() {
    const current = pageRoot();
    return current ? current.querySelector(".wasla-od-history--panel.show") : null;
  }

  // An open history follows its receipt; a closed one is read again when it opens.
  function follow(page) {
    view.follow(page, function () { if (openHistory()) refreshHistory(); });
    answer.follow();
  }

  /**
   * Replaces the page's order with a fresh read after a lifecycle action. Focus returns to the same control or, when it
   * is gone, to the next action or the order's heading. byItself: nobody asked for it, so a focus that is not on a control
   * does not move to one. Resolves to false when the page could not be read.
   */
  function refresh(byItself) {
    refreshSequence += 1;
    latestRefresh = readAgain(refreshSequence, byItself === true);
    return latestRefresh;
  }

  const answer = O.followItemAnswer({
    details: pageRoot,
    isBlocked: function () { return !!openHistory(); },
    show: function () { return refresh(true); }
  });

  // The receipt changed: the history's entries and the receipt's time are read again.
  async function refreshHistory() {
    historySequence += 1;
    const sequence = historySequence;
    const next = await fetchPage();
    const current = pageRoot();
    if (!next || !current || sequence !== historySequence) return;
    const body = current.querySelector("[data-od-history-body]");
    const nextBody = next.querySelector("[data-od-history-body]");
    if (body && nextBody) {
      const focusKey = body.contains(doc.activeElement) ? view.focusKey(doc.activeElement, body) : null;
      view.setHistoryFilter(nextBody, view.historyFilter(body));
      body.replaceWith(nextBody);
      view.restoreFocus(nextBody, focusKey);
    }

    const statuses = current.querySelectorAll("[data-od-receipt-status]");
    const nextStatuses = next.querySelectorAll("[data-od-receipt-status]");
    const versionNow = String(view.shownVersion(current.querySelectorAll("[data-print-action-for]")));
    let timesAreCurrent = true;
    for (let i = 0; i < statuses.length; i++) {
      const nextTime = nextStatuses[i] ? nextStatuses[i].querySelector("[data-od-receipt-time]") : null;
      // Only when the fresh read describes the receipt the line shows now.
      if (!nextTime || nextTime.getAttribute("data-od-receipt-version") !== versionNow) {
        timesAreCurrent = false;
        continue;
      }
      const time = statuses[i].querySelector("[data-od-receipt-time]");
      if (time) time.replaceWith(nextTime);
      else statuses[i].appendChild(nextTime);
    }
    if (timesAreCurrent) follow(current);
  }

  doc.addEventListener("show.bs.offcanvas", function (ev) {
    if (!ev.target || !ev.target.closest || !ev.target.closest(ROOT_SELECTOR)) return;
    if (view.isReceiptStale()) refreshHistory();
  });

  // Reached by a reload of the Orders list's side window, this page shares its history with the list: Back changes only
  // the address, so the page at that address is loaded. A link within the page keeps the address.
  global.addEventListener("popstate", function () {
    if (global.location.pathname + global.location.search !== address) global.location.reload();
  });

  // Back while this page was still loading came before that listener: the address is then no longer this order's. The id is
  // compared and not the address the page was loaded from, which other scripts may have tidied (wasla-requests.js).
  const shownId = pageRoot() && pageRoot().getAttribute("data-order-id");
  if (shownId && !global.location.pathname.toLowerCase().includes(shownId.toLowerCase())) global.location.reload();

  O.detailPage = { refresh: function () { return refresh(); } };

  doc.addEventListener("DOMContentLoaded", function () { follow(pageRoot()); });
})(window);
