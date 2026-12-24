// The order's details page (WAS-348): its collapsible sections below xl, the history panel's filter, and reading the
// page again after a lifecycle action. Lifecycle actions stay in orders-actions.js and printing in orders-print.js and
// orders-print-status.js; this file decides nothing about the order. Load after orders-core.js and before
// orders-actions.js, which re-reads the page through O.detailPage.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  }

  const O = root && root.WaslaOrders;
  if (!O || typeof root.document === "undefined") return;
  if (!O.opts || O.opts.pageMode !== "orderDetails") return;

  const doc = root.document;
  const ROOT_SELECTOR = "[data-order-details-root]";

  function pageRoot() {
    return doc.querySelector(ROOT_SELECTOR);
  }

  function warn(key) {
    if (typeof O.showOrdersWarning === "function") O.showOrdersWarning("order-details-refresh", O.getMessage(key));
  }

  // Reads the same page again; null when it could not be read as this order's details (session ended, error).
  async function fetchPage() {
    const url = new URL(root.location.href);
    url.hash = "";
    const resp = await root.fetch(url.toString(), {
      method: "GET",
      credentials: "same-origin",
      cache: "no-store",
      headers: { "X-Requested-With": "XMLHttpRequest" }
    });
    if (!resp.ok || resp.redirected) return null;
    const parsed = new root.DOMParser().parseFromString(await resp.text(), "text/html");
    const current = pageRoot();
    const next = parsed.querySelector(ROOT_SELECTOR);
    if (!current || !next || next.getAttribute("data-order-id") !== current.getAttribute("data-order-id")) return null;
    return next;
  }

  /**
   * Replaces the page's order with a fresh read after a lifecycle action. The sections the user opened stay open, and
   * focus returns to the same control or, when it is gone, to the next action or the order's heading.
   * Resolves to false when the page could not be read.
   */
  async function refresh() {
    let next = null;
    try {
      next = await fetchPage();
    } catch (e) {
      if (O.isDebugEnabled()) O.debugWarn("order details refresh failed", e);
    }
    const current = pageRoot();
    if (!next || !current) {
      warn("orderDetailsRefreshFailed");
      return false;
    }

    const focusKey = api.focusKey(doc.activeElement, current);
    const openSections = api.openSections(current);
    const panelOpen = !!current.querySelector(".wasla-od-history.show");
    if (panelOpen) return true; // never replaced under an open panel; it is read again when it opens next

    current.replaceWith(next);
    api.restoreSections(next, openSections);
    api.restoreFocus(doc, next, focusKey);
    watchReceipt(next);
    return true;
  }

  // --- History panel: re-read when it opens after the receipt state changed. ---------------------------------------

  let receiptStale = false;
  let receiptObserver = null;

  function watchReceipt(scope) {
    if (receiptObserver) receiptObserver.disconnect();
    receiptStale = false;
    const printRoots = scope.querySelectorAll("[data-print-action-for]");
    if (!printRoots.length || typeof root.MutationObserver !== "function") return;
    const renderedVersion = api.shownVersion(printRoots);
    receiptObserver = new root.MutationObserver(function () {
      if (!api.receiptChanged(printRoots, renderedVersion)) return;
      receiptStale = true;
      // The time belonged to the receipt that was shown; a newer state has no time here until the page is read again.
      const shownTime = scope.querySelector("[data-od-receipt-time]");
      if (shownTime) shownTime.hidden = true;
    });
    for (let i = 0; i < printRoots.length; i++) {
      receiptObserver.observe(printRoots[i], { attributes: true, attributeFilter: ["data-print-version"] });
    }
  }

  async function refreshHistory() {
    let next = null;
    try {
      next = await fetchPage();
    } catch (e) {
      if (O.isDebugEnabled()) O.debugWarn("order history refresh failed", e);
    }
    const current = pageRoot();
    if (!next || !current) return;
    const body = current.querySelector("[data-od-history-body]");
    const nextBody = next.querySelector("[data-od-history-body]");
    if (body && nextBody) body.replaceWith(nextBody);
    const time = current.querySelector("[data-od-receipt-time]");
    const nextTime = next.querySelector("[data-od-receipt-time]");
    // Only when the fresh read describes the receipt the line shows now.
    const versionNow = api.shownVersion(current.querySelectorAll("[data-print-action-for]"));
    if (nextTime && String(versionNow) === nextTime.getAttribute("data-od-receipt-version")) {
      if (time) time.replaceWith(nextTime);
      else {
        const status = current.querySelector(".wasla-od-receipt__status");
        if (status) status.appendChild(nextTime);
      }
      watchReceipt(current);
    }
  }

  // --- Delegated controls (the page's markup is replaced after an action, so nothing binds to elements). ----------

  doc.addEventListener("click", function (ev) {
    const target = ev.target;
    if (!target || !target.closest) return;

    const toggle = target.closest("[data-od-section-toggle]");
    if (toggle && toggle.closest(ROOT_SELECTOR)) {
      api.toggleSection(toggle);
      return;
    }

    const chip = target.closest("[data-od-history-filter]");
    if (chip && chip.closest(ROOT_SELECTOR)) api.filterHistory(chip);
  });

  doc.addEventListener("show.bs.offcanvas", function (ev) {
    if (!ev.target || !ev.target.closest || !ev.target.closest(ROOT_SELECTOR)) return;
    if (receiptStale) refreshHistory();
  });

  O.detailPage = { refresh: refresh };

  doc.addEventListener("DOMContentLoaded", function () {
    const scope = pageRoot();
    if (scope) watchReceipt(scope);
  });
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  function sectionOf(toggle) {
    return toggle.closest("[data-od-section]");
  }

  /** Opens or closes a collapsible section below xl; from xl up the sections are always open and the toggle hidden. */
  function toggleSection(toggle) {
    const section = sectionOf(toggle);
    if (!section) return;
    const open = toggle.getAttribute("aria-expanded") !== "true";
    toggle.setAttribute("aria-expanded", open ? "true" : "false");
    section.classList.toggle("is-collapsed", !open);
  }

  function openSections(scope) {
    const names = [];
    const toggles = scope.querySelectorAll("[data-od-section-toggle]");
    for (let i = 0; i < toggles.length; i++) {
      const section = sectionOf(toggles[i]);
      if (section && toggles[i].getAttribute("aria-expanded") === "true") names.push(section.getAttribute("data-od-section"));
    }
    return names;
  }

  function restoreSections(scope, names) {
    const toggles = scope.querySelectorAll("[data-od-section-toggle]");
    for (let i = 0; i < toggles.length; i++) {
      const section = sectionOf(toggles[i]);
      if (!section) continue;
      const open = names.indexOf(section.getAttribute("data-od-section")) >= 0;
      toggles[i].setAttribute("aria-expanded", open ? "true" : "false");
      section.classList.toggle("is-collapsed", !open);
    }
  }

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

  /**
   * A stable description of the focused control inside the page, to find it again in a fresh read. Focus on the body
   * counts as lost from the page: an action's button loses focus while it is disabled for the request.
   */
  function focusKey(active, scope) {
    if (!scope) return null;
    if (!active || active === active.ownerDocument.body) return { attr: null };
    if (!scope.contains(active)) return null;
    const attrs = ["data-order-action", "data-order-print", "data-od-section-toggle", "data-od-history-open", "data-order-details-back"];
    for (let i = 0; i < attrs.length; i++) {
      if (active.hasAttribute(attrs[i])) {
        const section = active.closest("[data-od-section]");
        return { attr: attrs[i], value: active.getAttribute(attrs[i]), section: section ? section.getAttribute("data-od-section") : null };
      }
    }
    return { attr: null };
  }

  function isUsable(el) {
    return !!el && !el.disabled && el.getClientRects().length > 0;
  }

  function restoreFocus(doc, scope, key) {
    if (!key) return;
    let target = null;
    if (key.attr) {
      const candidates = scope.querySelectorAll("[" + key.attr + "]");
      for (let i = 0; i < candidates.length && !target; i++) {
        const c = candidates[i];
        const section = c.closest("[data-od-section]");
        if (c.getAttribute(key.attr) === key.value
            && (section ? section.getAttribute("data-od-section") : null) === key.section
            && isUsable(c)) target = c;
      }
    }
    if (!target) {
      // The action that had focus is done: the next one, otherwise the order's heading.
      const next = scope.querySelectorAll("[data-order-details-actions] [data-order-action]");
      for (let i = 0; i < next.length && !target; i++) if (isUsable(next[i])) target = next[i];
    }
    if (!target) target = scope.querySelector("#orderDetailsCode");
    if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
  }

  function shownVersion(printRoots) {
    let highest = -1;
    for (let i = 0; i < printRoots.length; i++) {
      const v = Number(printRoots[i].getAttribute("data-print-version"));
      if (isFinite(v) && v > highest) highest = v;
    }
    return highest;
  }

  /** Whether the shown receipt state moved away from the one the page was rendered with. */
  function receiptChanged(printRoots, renderedVersion) {
    return shownVersion(printRoots) !== renderedVersion;
  }

  return {
    toggleSection: toggleSection,
    openSections: openSections,
    restoreSections: restoreSections,
    filterHistory: filterHistory,
    focusKey: focusKey,
    restoreFocus: restoreFocus,
    shownVersion: shownVersion,
    receiptChanged: receiptChanged
  };
});
