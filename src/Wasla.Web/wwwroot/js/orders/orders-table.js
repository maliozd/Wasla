// Orders table: fetch /orders/table partial, diff data-order-id, new-order UI only in default live view.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O) return;

  if (!O.table) {
    O.table = {
      knownOrderIds: new Set(),
      recentlyNewOrderIds: new Map(),
      hintShownForUnlock: false,
      NEW_ORDER_HIGHLIGHT_MS: 30000
    };
  }

  const T = O.table;

  function isLiveDisplayPage() {
    return O.opts.pageMode === "liveDisplay";
  }
  /** YYYY-MM-DD in local time (same as date input / server default-today). */
  function localDateYmd() {
    const d = new Date();
    return (
      d.getFullYear() +
      "-" +
      String(d.getMonth() + 1).padStart(2, "0") +
      "-" +
      String(d.getDate()).padStart(2, "0")
    );
  }

  /** Default live: page 1, orderedAt (order time, WAS-125) desc, and date range is "today" (incl. empty URL: server uses today). */
  function isDefaultLiveOrdersView() {
    if (isLiveDisplayPage()) return true;
    const p = new URLSearchParams(global.location.search);
    const sortBy = (p.get("sortBy") || p.get("sort") || "orderedAt").toLowerCase();
    const sortDirection = (p.get("sortDirection") || p.get("dir") || "desc").toLowerCase();
    const page = (p.get("page") || "1").trim();
    if (page !== "1" || sortBy !== "orderedat" || sortDirection !== "desc") return false;

    const s = p.get("startDate");
    const e = p.get("endDate");
    const ymd = localDateYmd();
    if (s && e) {
      if (s !== ymd || e !== ymd) return false;
    } else if (s || e) {
      return false;
    }
    return true;
  }

  T.isDefaultLiveOrdersView = isDefaultLiveOrdersView;

  function extractOrderIdsFromHtml(html) {
    const tmp = document.createElement("div");
    tmp.innerHTML = html;
    const ids = [];
    tmp.querySelectorAll("[data-order-id]").forEach(function (r) {
      const id = r.getAttribute("data-order-id");
      if (id) ids.push(id);
    });
    return { ids: ids, tmp: tmp };
  }

  function updateLastUpdatedTimestamps() {
    try {
      const text = new Date().toLocaleTimeString();
      ["ordersLastUpdated", "ordersLiveDisplayLastUpdated"].forEach(function (id) {
        const el = document.getElementById(id);
        if (el) el.textContent = text;
      });
    } catch (e) {      if (O.isDebugEnabled()) {
        O.debugWarn("updateLastUpdatedTimestamps failed", e);
      }
    }
  }

  function updateTotalCountFromTmp(tmp) {
    try {
      const el = document.getElementById("ordersTotalCount");
      if (!el || !tmp) return;
      const meta = tmp.querySelector(".orders-table-meta");
      if (!meta) return;
      const v = meta.getAttribute("data-total-count");
      if (v == null) return;
      const n = parseInt(String(v), 10);
      if (isNaN(n)) return;
      el.textContent = String(n);
    } catch (e) {
      if (O.isDebugEnabled()) {
        O.debugWarn("updateTotalCountFromTmp failed", e);
      }
    }
  }

  /** WAS-322: the Orders page's status chips take their counts from the refreshed fragment's meta element. */
  function updateStatusCountsFromTmp(tmp) {
    try {
      if (!tmp) return;
      const meta = tmp.querySelector(".orders-table-meta");
      if (!meta) return;
      const raw = meta.getAttribute("data-status-counts");
      const counts = raw ? JSON.parse(raw) : null;
      document.querySelectorAll("[data-status-count]").forEach(function (el) {
        const key = el.getAttribute("data-status-count");
        const value = counts && Object.prototype.hasOwnProperty.call(counts, key) ? counts[key] : null;
        if (typeof value === "number") {
          el.textContent = String(value);
          el.hidden = false;
        } else {
          el.textContent = "";
          el.hidden = true;
        }
      });
    } catch (e) {
      if (O.isDebugEnabled()) {
        O.debugWarn("updateStatusCountsFromTmp failed", e);
      }
    }
  }

  function detectNewOrderIds(incomingIds) {
    const newIds = [];
    for (let i = 0; i < incomingIds.length; i++) {
      const id = incomingIds[i];
      if (!T.knownOrderIds.has(id)) newIds.push(id);
    }
    return newIds;
  }

  function getRefreshContainer() {
    if (isLiveDisplayPage()) {
      return document.getElementById("ordersLiveScreenHost");
    }
    return document.getElementById("ordersTableHost") || document.getElementById("ordersTableContainer");
  }

  function captureKnownOrderIdsFromContainer() {
    const container = getRefreshContainer();
    if (!container) return;
    T.knownOrderIds = new Set();
    container.querySelectorAll("[data-order-id]").forEach(function (r) {
      const id = r.getAttribute("data-order-id");
      if (id) T.knownOrderIds.add(id);
    });
  }

  function getNewOrderHighlightDurationMs() {
    var st = O.state.notificationSettings;
    if (O.notificationSettings && typeof O.notificationSettings.mergeDefaultNotificationState === "function") {
      st = O.notificationSettings.mergeDefaultNotificationState(st || {});
    }
    if (!st) return T.NEW_ORDER_HIGHLIGHT_MS;
    var sec = parseInt(st.newOrderHighlightDurationSeconds, 10);
    if (isNaN(sec) || sec < 1) return T.NEW_ORDER_HIGHLIGHT_MS;
    return sec * 1000;
  }

  function behaviorToClass(b) {
    if (!b) return "fade";
    var s = String(b);
    if (s.toLowerCase() === "borderglow") return "border-glow";
    return s.toLowerCase();
  }

  function getHighlightColorName() {
    var st = O.state.notificationSettings;
    if (O.notificationSettings && typeof O.notificationSettings.mergeDefaultNotificationState === "function") {
      st = O.notificationSettings.mergeDefaultNotificationState(st || {});
    }
    var c = (st && st.newOrderHighlightColor) ? String(st.newOrderHighlightColor).trim() : "yellow";
    if (!c) c = "yellow";
    if (/^#[0-9a-fA-F]{6}$/.test(c)) return c.toLowerCase();
    c = c.toLowerCase();
    if (["orange", "blue", "green", "yellow", "red"].indexOf(c) < 0) c = "yellow";
    return c;
  }

  function getHighlightBehaviorName() {
    var st = O.state.notificationSettings;
    if (O.notificationSettings && typeof O.notificationSettings.mergeDefaultNotificationState === "function") {
      st = O.notificationSettings.mergeDefaultNotificationState(st || {});
    }
    var b = (st && st.newOrderHighlightBehavior) ? String(st.newOrderHighlightBehavior) : "fade";
    return behaviorToClass(b);
  }

  function applyHighlightClassesToRow(row) {
    var color = getHighlightColorName();
    var beh = getHighlightBehaviorName();
    var colorClass = "color-" + color;
    var behaviorClass = "behavior-" + beh;
    var customBg = "";
    var customBorder = "";
    if (color && String(color).indexOf("#") === 0) {
      var hex = String(color).replace("#", "");
      var red = parseInt(hex.substring(0, 2), 16);
      var green = parseInt(hex.substring(2, 4), 16);
      var blue = parseInt(hex.substring(4, 6), 16);
      colorClass = "color-custom";
      customBg = "rgba(" + red + "," + green + "," + blue + ",0.45)";
      customBorder = String(color);
    }
    // Re-applying the same classes removes and adds them, which restarts the
    // CSS animation. Leave an already-correct row untouched.
    var alreadyApplied = row.classList.contains("order-row-new")
      && row.classList.contains(colorClass)
      && row.classList.contains(behaviorClass);
    if (alreadyApplied && colorClass === "color-custom") {
      alreadyApplied = row.style.getPropertyValue("--new-order-highlight-bg") === customBg
        && row.style.getPropertyValue("--new-order-highlight-border") === customBorder;
    }
    if (alreadyApplied) return;

    row.classList.remove(
      "order-row-new",
      "order-row-new-flash",
      "color-orange", "color-blue", "color-green", "color-yellow", "color-red", "color-custom",
      "behavior-fade", "behavior-pulse", "behavior-blink", "behavior-border-glow", "behavior-none"
    );
    row.style.removeProperty("--new-order-highlight-bg");
    row.style.removeProperty("--new-order-highlight-border");

    if (colorClass === "color-custom") {
      row.style.setProperty("--new-order-highlight-bg", customBg);
      row.style.setProperty("--new-order-highlight-border", customBorder);
      row.classList.add("order-row-new", "color-custom", behaviorClass);
      return;
    }

    row.classList.add("order-row-new", colorClass, behaviorClass);
  }

  function markOrdersAsRecentlyNew(orderIds) {
    const expiresAt = Date.now() + getNewOrderHighlightDurationMs();
    orderIds.forEach(function (id) {
      T.recentlyNewOrderIds.set(id, expiresAt);
    });
  }

  function scheduleNewOrderHighlightCleanup() {
    if (!isLiveDisplayPage()) return;
    if (T._highlightCleanupTimer) {
      clearTimeout(T._highlightCleanupTimer);
      T._highlightCleanupTimer = null;
    }

    var nextExpiry = null;
    for (const entry of Array.from(T.recentlyNewOrderIds.entries())) {
      const exp = entry[1];
      if (nextExpiry === null || exp < nextExpiry) nextExpiry = exp;
    }
    if (nextExpiry === null) return;

    var delay = Math.max(0, nextExpiry - Date.now()) + 30;
    T._highlightCleanupTimer = setTimeout(function () {
      T._highlightCleanupTimer = null;
      applyNewOrderVisualState();
      scheduleNewOrderHighlightCleanup();
    }, delay);
  }

  function isFocusWorkingSurface(node) {
    return !!(node && node.closest && node.closest(".wasla-live-focus__panel"));
  }

  function findNewOrderHighlightHost(container, id) {
    const selector = "[data-order-id=\"" + id + "\"]";
    const focusEntry = container.querySelector(".wasla-live-focus-entry" + selector);
    if (focusEntry) return focusEntry;
    const detail = container.querySelector(".wasla-live-detail" + selector);
    if (detail && !isFocusWorkingSurface(detail)) return detail;
    const card = container.querySelector(".wasla-live-screen-card" + selector);
    if (card) return card;
    const fallback = container.querySelector(selector);
    if (fallback && isFocusWorkingSurface(fallback)) return null;
    return fallback;
  }

  function clearNewOrderHighlight(container, id, keep) {
    const nodes = container.querySelectorAll("[data-order-id=\"" + id + "\"]");
    for (let i = 0; i < nodes.length; i++) {
      const node = nodes[i];
      if (keep && node === keep) continue;
      node.classList.remove(
        "order-row-new",
        "order-row-new-flash",
        "color-orange", "color-blue", "color-green", "color-yellow", "color-red", "color-custom",
        "behavior-fade", "behavior-pulse", "behavior-blink", "behavior-border-glow", "behavior-none"
      );
      if (node.style && typeof node.style.removeProperty === "function") {
        node.style.removeProperty("--new-order-highlight-bg");
        node.style.removeProperty("--new-order-highlight-border");
      }
    }
  }

  function applyNewOrderVisualState() {
    const container = getRefreshContainer();
    if (!container) return;

    function setNewBadgeVisible(row, isVisible) {
      const badge = row.querySelector("[data-new-badge]");
      if (!badge) return;
      if (isVisible) badge.classList.remove("d-none");
      else badge.classList.add("d-none");
    }

    const now = Date.now();
    for (const entry of Array.from(T.recentlyNewOrderIds.entries())) {
      const id = entry[0];
      const exp = entry[1];
      // List and Board keep the card. Focus highlights the queue entry, not the working surface.
      const row = findNewOrderHighlightHost(container, id);
      if (exp <= now) {
        const nodes = container.querySelectorAll("[data-order-id=\"" + id + "\"]");
        for (let n = 0; n < nodes.length; n++) setNewBadgeVisible(nodes[n], false);
        clearNewOrderHighlight(container, id, null);
        T.recentlyNewOrderIds.delete(id);
        if (isLiveDisplayPage() && typeof T.onRowHighlightEnded === "function") {
          try {
            T.onRowHighlightEnded(id);
          } catch (error) {
            if (O.isDebugEnabled && O.isDebugEnabled()) O.debugWarn("onRowHighlightEnded", error);
          }
        }
        continue;
      }
      if (!row) continue;
      if (row.hasAttribute("data-wasla-demo")) {
        setNewBadgeVisible(row, false);
        clearNewOrderHighlight(container, id, null);
        continue;
      }
      clearNewOrderHighlight(container, id, row);
      applyHighlightClassesToRow(row);
      setNewBadgeVisible(row, true);
    }
  }

  function showSpeakerIndicators(orderIds) {
    const container = document.getElementById("ordersTableHost") || document.getElementById("ordersTableContainer");
    if (!container) return;
    orderIds.forEach(function (id) {
      const el = container.querySelector("[data-order-speaker=\"" + id + "\"]");
      if (!el) return;
      el.classList.remove("d-none");
      el.classList.add("is-playing");
    });
  }

  function hideSpeakerIndicators(orderIds) {
    const container = document.getElementById("ordersTableHost") || document.getElementById("ordersTableContainer");
    if (!container) return;
    orderIds.forEach(function (id) {
      const el = container.querySelector("[data-order-speaker=\"" + id + "\"]");
      if (!el) return;
      el.classList.remove("is-playing");
      el.classList.add("d-none");
    });
  }

  function buildPollUrl() {
    const u = new URL(global.location.origin + O.opts.tableUrl);
    // While the side window shows an order, the address is that order's and the window keeps the list's own search.
    u.search = (typeof T.listSearch === "string" ? T.listSearch : global.location.search) || "";
    return u;
  }

  // The Orders list (WAS-383): the browser makes a click only when the element that was pressed is still there at the end of
  // the press, so a list replaced in between would lose it. A replacement waits for the end of a press on the list.
  // CLICK_WAIT_MS leaves room for the click, which follows the end of a touch a moment later. After PRESS_LIMIT_MS the
  // list is replaced anyway: the end of a press can be missed.
  const CLICK_WAIT_MS = 100;
  const PRESS_LIMIT_MS = 5000;
  /** @type {{ ended: Promise<void>, end: () => void, timer: number }|null} */
  let press = null;

  function endPressIn(ms) {
    if (!press) {
      press = { ended: null, end: null, timer: 0 };
      press.ended = new Promise(function (resolve) { press.end = resolve; });
    }
    clearTimeout(press.timer);
    press.timer = setTimeout(function () {
      const over = press;
      press = null;
      over.end();
    }, ms);
  }

  function initPressHold() {
    document.addEventListener("pointerdown", function (ev) {
      const container = getRefreshContainer();
      if (ev.button === 0 && container && container.contains(ev.target)) endPressIn(PRESS_LIMIT_MS);
    }, true);
    const release = function () { if (press) endPressIn(CLICK_WAIT_MS); };
    document.addEventListener("pointerup", release, true);
    document.addEventListener("pointercancel", release, true);
    global.addEventListener("blur", release);
  }

  let refreshSequence = 0;
  let latestRefresh = null;

  /** Resolves to false when the Orders list could not be read and shown. */
  async function refreshOrdersTable() {
    if (isLiveDisplayPage()) {
      if (O.liveStore && typeof O.liveStore.requestRefresh === "function") {
        return O.liveStore.requestRefresh({ reason: "action" });
      }
      return;
    }

    refreshSequence += 1;
    latestRefresh = readOrdersTable(refreshSequence);
    return latestRefresh;
  }

  async function readOrdersTable(sequence) {
    // An answer that arrives after a newer read began shows nothing: that read's result stands for both.
    const isSuperseded = function () { return sequence !== refreshSequence; };
    const live = isDefaultLiveOrdersView();

    try {
      const u = buildPollUrl();
      u.searchParams.set("_", String(Date.now()));
      const resp = await fetch(u.toString(), {
        headers: { "X-Requested-With": "XMLHttpRequest" }
      });

      if (O.isDebugEnabled()) {
        O.debugLog("orders poll", { url: u.toString(), status: resp.status, defaultLive: live });
      }

      if (isSuperseded()) return latestRefresh;

      // Operators get a localized message; the status and other technical details stay in the debug log (WAS-129).
      if (!resp.ok) {
        O.showOrdersWarning("orders-table-failed", O.getMessage("tableRefreshFailed"));
        O.debugWarn("table refresh failed", resp.status);
        return false;
      }

      const html = await resp.text();
      if (isSuperseded()) return latestRefresh;

      if (html.indexOf("<html") >= 0 || html.indexOf("<!DOCTYPE") >= 0) {
        O.showOrdersWarning("orders-table-html", O.getMessage("tableReturnedFullPage"));
        if (O.isDebugEnabled()) {
          O.debugWarn("table returned full document");
        }
        return false;
      }

      while (press) await press.ended;
      if (isSuperseded()) return latestRefresh;

      const parsed = extractOrderIdsFromHtml(html);
      const ids = parsed.ids;
      const tmp = parsed.tmp;
      const newIds = detectNewOrderIds(ids);

      if (O.isDebugEnabled()) {
        O.debugLog("table diff", {
          incomingIdCount: ids.length,
          knownIdCount: T.knownOrderIds.size,
          newInTable: newIds.length,
          newIds: newIds.slice(0, 20),
          defaultLive: live
        });
      }

      const hasRows = tmp.querySelectorAll("tr").length > 0;
      const hasCards = tmp.querySelectorAll("[data-order-id]").length > 0;
      const hasDataOrderIds = hasCards;
      // A markup contract problem, not something an operator can act on: the table is still updated.
      if (hasRows && !hasDataOrderIds && !isLiveDisplayPage()) {
        O.debugWarn("rows without data-order-id");
      }

      const container = getRefreshContainer();
      if (!container) {
        O.showOrdersWarning("orders-table-target-missing", O.getMessage("tableRefreshException"));
        O.debugWarn("table refresh target missing");
        return false;
      }

      container.innerHTML = html;
      updateTotalCountFromTmp(tmp);
      updateStatusCountsFromTmp(tmp);
      updateLastUpdatedTimestamps();
      captureKnownOrderIdsFromContainer();
      if (O.orderWindow) O.orderWindow.onListRefreshed();

      if (O.isDebugEnabled() && live && newIds.length > 0) {
        O.debugLog("poll", {
          newInTable: newIds.length,
          defaultLive: true,
          liveDisplay: false
        });
      }
      return true;
    } catch (error) {
      if (isSuperseded()) return latestRefresh;
      O.showOrdersWarning("orders-table-exception", O.getMessage("tableRefreshException"));
      if (O.isDebugEnabled()) {
        O.debugWarn("refreshOrdersTable", error);
      }
      return false;
    }
  }

  function initPolling() {
    setInterval(function () {
      refreshOrdersTable();
    }, O.opts.pollingIntervalMs);
  }

  T.captureKnownOrderIdsFromContainer = captureKnownOrderIdsFromContainer;
  T.extractOrderIdsFromHtml = extractOrderIdsFromHtml;
  T.detectNewOrderIds = detectNewOrderIds;
  T.markOrdersAsRecentlyNew = markOrdersAsRecentlyNew;
  T.applyNewOrderVisualState = applyNewOrderVisualState;
  T.scheduleNewOrderHighlightCleanup = scheduleNewOrderHighlightCleanup;
  T.showSpeakerIndicators = showSpeakerIndicators;
  T.hideSpeakerIndicators = hideSpeakerIndicators;
  T.refreshOrdersTable = refreshOrdersTable;
  T.updateStatusCountsFromTmp = updateStatusCountsFromTmp;
  T.initPolling = initPolling;
  T.initPressHold = initPressHold;
})(window);
