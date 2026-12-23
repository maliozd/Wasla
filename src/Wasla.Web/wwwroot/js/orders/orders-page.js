// Orders management page bootstrap: filters and debug badge.
// Orders is a search/history page: no live polling, sound, highlight, or browser notifications.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.table) {
    return;
  }

  function initFilters() {
    const platformSelect = document.getElementById("platformSelect");
    if (platformSelect) {
      platformSelect.addEventListener("change", function () {
        const url = new URL(global.location.href);
        if (platformSelect.value) url.searchParams.set("platform", platformSelect.value);
        else url.searchParams.delete("platform");
        url.searchParams.set("page", "1");
        url.hash = "";
        global.location.href = url.toString();
      });
    }

    // Status is a row of chip links (Index.cshtml); they keep every other filter, so no script is needed.

    // The page size sits under the table, inside the refreshed fragment, so the listener is delegated.
    document.addEventListener("change", function (event) {
      const target = event.target;
      if (!target || target.id !== "ordersPageSize") return;
      const url = new URL(global.location.href);
      url.searchParams.set("pageSize", target.value);
      url.searchParams.set("page", "1");
      url.hash = "";
      global.location.href = url.toString();
    });
  }

  // Back from an order's details, the list opens at that order's row (#order-{id}); keyboard focus goes to its link,
  // so the next Tab continues from the order the user came from. The browser's own scroll to the fragment resets focus
  // after the document is parsed, so the focus waits for the page to finish loading.
  function focusReturnedRow() {
    const hash = global.location.hash || "";
    if (!/^#order-[0-9a-f-]{36}$/i.test(hash)) return;

    function focusLink() {
      const row = document.getElementById(hash.slice(1));
      const link = row && row.querySelector(".wasla-orders-row__link");
      if (link && document.activeElement === document.body) link.focus({ preventScroll: true });
    }

    if (document.readyState === "complete") global.setTimeout(focusLink, 0);
    else global.addEventListener("load", function () { global.setTimeout(focusLink, 0); }, { once: true });
  }

  function initDebugBadge() {
    if (!O.isDebugEnabled()) return;
    const badge = document.createElement("div");
    badge.textContent = O.getMessage("debugBadgeEnabled");
    badge.style.position = "fixed";
    badge.style.bottom = "12px";
    badge.style.right = "12px";
    badge.style.zIndex = "1080";
    badge.style.padding = "6px 10px";
    badge.style.borderRadius = "999px";
    badge.style.fontSize = "12px";
    badge.style.background = "rgba(13, 110, 253, 0.95)";
    badge.style.color = "#fff";
    badge.style.boxShadow = "0 2px 10px rgba(0,0,0,.15)";
    document.body.appendChild(badge);
    O.debugLog("Orders debug mode enabled");
  }

  function initOrdersPage() {
    initFilters();
    focusReturnedRow();
    initDebugBadge();
  }

  document.addEventListener("DOMContentLoaded", function () {
    try {
      initOrdersPage();
    } catch (error) {
      O.showOrdersWarning("orders-init-failed", O.getMessage("pageInitFailed"));
      O.debugWarn("initOrdersPage failed", error);
    }
  });
})(window);
