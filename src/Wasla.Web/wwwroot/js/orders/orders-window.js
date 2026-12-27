// The side window of the Orders list: a plain click on an order opens its details beside the list (on a phone over it)
// and the list keeps its filters, page and scroll. While it is open the address is the order's own page, so a reload or
// a copied address shows that page, and Back closes the window. The row's link stays a link: a new tab, a middle click
// or a missing script opens the page.
// The markup is GET /orders/{id}/detail-panel?view=window through the shared detail client. Lifecycle actions stay in
// orders-actions.js, which reads the window again through O.orderWindow, and printing in orders-print.js and
// orders-print-status.js. Load after orders-table.js, orders-detail-view.js and orders-live-detail-modal.js, and before
// orders-actions.js.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.table || !O.detailView || typeof O.createDetailClient !== "function") return;

  const doc = global.document;
  const history = global.history;
  const view = O.detailView;
  const ROW_LINK = "a.wasla-orders-row__link";
  const STATE_KEY = "waslaOrderWindow";
  // history.back() answers with popstate; a browser that skipped the entry must not leave the list without its window.
  const RETURN_TIMEOUT_MS = 1000;

  let panel = null;
  let content = null;
  let instance = null;
  let client = null;

  // wanted is the order the window should show ({ id, href }), or null; shown is the one it was opened with. Bootstrap
  // cannot turn a half-finished opening or closing around, so settle() follows wanted only between them.
  let wanted = null;
  let shown = null;
  let phase = "closed"; // closed, opening, open, closing
  let returnTimer = null; // set while history.back() has not answered yet
  let clicked = null; // a click in that time, opened after it
  let kept = null; // what the user had in the details when a fresh read replaces them
  let lastTabWasBackwards = false;

  function sameId(a, b) {
    return String(a).toLowerCase() === String(b).toLowerCase();
  }

  function isShowing(orderId) {
    return !!wanted && !!shown && sameId(wanted.id, orderId) && sameId(shown.id, orderId);
  }

  function dialogIsOpen() {
    return doc.body.classList.contains("modal-open") || !!doc.querySelector(".modal.show");
  }

  // --- The address --------------------------------------------------------------------------------------------------

  function entryOf(state) {
    return state && state[STATE_KEY] ? state[STATE_KEY] : null;
  }

  // The list is read again with its own filters while the address is the order's.
  function openFromClick(order) {
    if (returnTimer !== null) {
      clicked = order;
      return;
    }
    const entry = { id: order.id, list: global.location.search };
    O.table.listSearch = entry.list;
    history.pushState({ [STATE_KEY]: entry }, "", order.href);
    wanted = order;
    settle();
  }

  function close() {
    if (!wanted) return;
    wanted = null;
    if (entryOf(history.state)) {
      returnTimer = global.setTimeout(onReturned, RETURN_TIMEOUT_MS);
      history.back();
    }
    settle();
  }

  function onReturned() {
    if (returnTimer !== null) global.clearTimeout(returnTimer);
    returnTimer = null;
    const next = clicked;
    clicked = null;
    if (next) openFromClick(next);
  }

  // Back closes what is on top: a dialog over the window first, and the window keeps its entry.
  function keepUnderDialog(entry) {
    if (returnTimer !== null || !wanted || !dialogIsOpen() || (entry && sameId(entry.id, wanted.id))) return false;
    history.pushState({ [STATE_KEY]: { id: wanted.id, list: O.table.listSearch } }, "", wanted.href);
    if (global.WaslaConfirm) global.WaslaConfirm.whenHidden(doc.querySelector(".modal.show"));
    return true;
  }

  function onPopState(ev) {
    const entry = entryOf(ev.state);
    if (keepUnderDialog(entry)) return;
    O.table.listSearch = entry ? entry.list : null;
    wanted = entry ? { id: entry.id, href: global.location.href } : null;
    settle();
    onReturned();
  }

  // --- Opening and closing -------------------------------------------------------------------------------------------

  function settle() {
    if (phase === "opening" || phase === "closing") return;
    if (wanted && phase === "closed") {
      phase = "opening";
      show(wanted);
      instance.show();
      if (O.printStatus && O.printStatus.start) O.printStatus.start();
    } else if (wanted && !sameId(wanted.id, shown.id)) {
      show(wanted);
    } else if (!wanted && phase === "open") {
      phase = "closing";
      instance.hide();
    }
  }

  // Every way out (the button, the backdrop) goes through close(), which also takes the address back.
  function onHide(ev) {
    if (phase === "closing") return;
    ev.preventDefault();
    close();
  }

  // The second press of a double click on a row lands on the backdrop, which is up at once: it is not a click outside.
  function onMouseDown(ev) {
    if (!ev.target.classList || !ev.target.classList.contains("offcanvas-backdrop")) return;
    if (phase !== "opening" && ev.detail < 2) return;
    ev.preventDefault();
    ev.stopPropagation();
  }

  function onShown() {
    phase = "open";
    focusInside();
    settle();
  }

  function onHidden() {
    phase = "closed";
    const last = shown;
    client.cancel("window");
    view.unfollow();
    if (O.printStatus && O.printStatus.stop) O.printStatus.stop();
    content.textContent = "";
    shown = null;
    markRow();
    if (!wanted) focusRow(last.id);
    settle();
  }

  // --- The list behind it --------------------------------------------------------------------------------------------

  function rowOf(orderId) {
    return doc.getElementById("order-" + String(orderId).toLowerCase());
  }

  function markRow() {
    const marked = doc.querySelectorAll(".wasla-orders-row.is-open");
    for (let i = 0; i < marked.length; i++) marked[i].classList.remove("is-open");
    const row = shown ? rowOf(shown.id) : null;
    if (row) row.classList.add("is-open");
  }

  // The row may have left the list (a status filter): then the list's own heading.
  function focusRow(orderId) {
    const row = rowOf(orderId);
    let target = row ? row.querySelector(ROW_LINK) : null;
    if (!target) {
      target = doc.querySelector("#ordersTableHost .wasla-orders-summary__count");
      if (target) target.setAttribute("tabindex", "-1");
    }
    if (target) target.focus({ preventScroll: true });
  }

  // --- Its contents --------------------------------------------------------------------------------------------------

  function showPart(name) {
    const parts = panel.querySelectorAll("[data-order-window-part]");
    for (let i = 0; i < parts.length; i++) parts[i].hidden = parts[i].getAttribute("data-order-window-part") !== name;
  }

  function show(order) {
    shown = order;
    content.textContent = "";
    showPart("loading");
    const links = panel.querySelectorAll("[data-order-window-page]");
    for (let i = 0; i < links.length; i++) links[i].setAttribute("href", order.href);
    markRow();
    read();
  }

  function read() {
    return client.load(content, shown.id, "window");
  }

  function createClient() {
    return O.createDetailClient({
      fetch: function (url, options) { return global.fetch(url, options); },
      urlFor: function (orderId, consumer) {
        return O.detailUrl(O.opts.orderDetailPanelUrl || "/orders/{id}/detail-panel", orderId, consumer);
      },
      getMessage: function (key) { return O.getMessage(key); },
      document: doc,
      onReplacing: keepPlace,
      onLoaded: onLoaded,
      failWindow: function (status) {
        const sessionEnded = status === 401;
        // An order that is on screen stays there; its buttons still ask the server.
        if (content.firstElementChild) {
          O.showOrdersWarning("order-details-refresh", O.getMessage(sessionEnded ? "ordersActionSessionExpired" : "orderDetailsRefreshFailed"));
          return;
        }
        // Without a session a retry cannot help: the order's page asks for the sign-in and then shows the order.
        showPart(sessionEnded ? "session" : "failed");
        focusInside();
      },
      onError: function (status) {
        if (O.isDebugEnabled()) O.debugWarn("order window failed", status);
      }
    });
  }

  function scroller() {
    return content.querySelector("[data-od-scroll]");
  }

  function keepPlace() {
    const scroll = scroller();
    kept = scroll
      ? {
        focus: dialogIsOpen() ? null : view.focusKey(doc.activeElement, content),
        scrollTop: scroll.scrollTop,
        contentScrollTop: content.parentElement.scrollTop,
        history: historyIsOpen() ? view.historyFilter(content) : null
      }
      : null;
  }

  function onLoaded() {
    showPart("content");
    // An open history follows its receipt; a closed one is read again when it opens.
    view.follow(content, function () { if (historyIsOpen()) read(); });
    // A notification that came while this read was under way was not for anything on screen.
    if (O.printStatus) O.printStatus.refresh(shown.id);
    if (!kept) {
      focusInside();
      return;
    }
    if (kept.history) {
      showHistory(true);
      view.setHistoryFilter(content, kept.history);
    }
    if (scroller()) scroller().scrollTop = kept.scrollTop;
    content.parentElement.scrollTop = kept.contentScrollTop;
    view.restoreFocus(content, kept.focus, kept.history ? "#orderSheetHistoryTitle" : null);
    kept = null;
  }

  // --- The history, in the window's own place --------------------------------------------------------------------------

  function historyIsOpen() {
    const section = content.querySelector("[data-od-history]");
    return !!section && !section.hidden;
  }

  let detailScrollTop = 0;

  function showHistory(open) {
    const section = content.querySelector("[data-od-history]");
    const detail = content.querySelector("[data-od-detail]");
    if (!section || !detail) return;
    if (open && !detail.hidden && scroller()) detailScrollTop = scroller().scrollTop;
    section.hidden = !open;
    detail.hidden = open;
    if (!open && scroller()) scroller().scrollTop = detailScrollTop;
  }

  function openHistory() {
    showHistory(true);
    focusOn("#orderSheetHistoryTitle");
    // The receipt moved on after the server rendered these entries.
    if (view.isReceiptStale()) read();
  }

  function closeHistory() {
    showHistory(false);
    focusOn("[data-od-history-open]");
  }

  // --- Focus and keys --------------------------------------------------------------------------------------------------

  function focusOn(selector) {
    const target = content.querySelector(selector);
    if (target) target.focus({ preventScroll: true });
  }

  /** The order's heading once it is there, before that the window itself; a control the user reached keeps the focus. */
  function focusInside() {
    const active = doc.activeElement;
    if (dialogIsOpen() || (active && active !== panel && panel.contains(active) && view.isUsable(active))) return;
    const headings = content.querySelectorAll("[data-od-heading]");
    const next = Array.prototype.find.call(panel.querySelectorAll("[data-order-window-retry], [data-order-window-page]"), view.isUsable);
    const target = view.isUsable(headings[0]) ? headings[0] : next || panel;
    target.focus({ preventScroll: true });
  }

  // Bootstrap keeps the focus inside its open panel, but a confirmation on top of it takes that over and does not give
  // it back.
  function onFocusIn(ev) {
    if (phase !== "open" || !wanted || dialogIsOpen() || ev.target === doc || panel.contains(ev.target)) return;
    const controls = Array.prototype.filter.call(panel.querySelectorAll("a[href], button"), view.isUsable);
    const target = lastTabWasBackwards ? controls[controls.length - 1] : controls[0];
    (target || panel).focus();
  }

  // On the way down, before a confirmation on top of the window handles its own Escape and is gone.
  function onKeyDown(ev) {
    if (ev.key === "Tab") lastTabWasBackwards = ev.shiftKey;
    if (ev.key !== "Escape" || !wanted || dialogIsOpen()) return;
    ev.preventDefault();
    if (historyIsOpen()) closeHistory();
    else close();
  }

  function onListClick(ev) {
    if (ev.defaultPrevented || ev.button !== 0 || ev.ctrlKey || ev.metaKey || ev.shiftKey || ev.altKey) return;
    const link = ev.target && ev.target.closest ? ev.target.closest("#ordersTableHost " + ROW_LINK) : null;
    const row = link ? link.closest("[data-order-id]") : null;
    if (!row) return;
    ev.preventDefault();
    openFromClick({ id: row.getAttribute("data-order-id"), href: link.href });
  }

  function onPanelClick(ev) {
    if (!ev.target.closest) return;
    if (ev.target.closest("[data-od-history-open]")) openHistory();
    else if (ev.target.closest("[data-od-history-close]")) closeHistory();
    else if (ev.target.closest("[data-order-window-retry]")) {
      showPart("loading");
      focusInside();
      read();
    }
  }

  function init() {
    panel = doc.querySelector("[data-order-window]");
    if (!panel || !global.bootstrap || !global.bootstrap.Offcanvas) return;
    content = panel.querySelector("[data-order-window-part=\"content\"]");
    instance = global.bootstrap.Offcanvas.getOrCreateInstance(panel);
    client = createClient();

    panel.addEventListener("hide.bs.offcanvas", onHide);
    panel.addEventListener("shown.bs.offcanvas", onShown);
    panel.addEventListener("hidden.bs.offcanvas", onHidden);
    panel.addEventListener("click", onPanelClick);
    doc.addEventListener("click", onListClick);
    doc.addEventListener("mousedown", onMouseDown, true);
    doc.addEventListener("focusin", onFocusIn);
    doc.addEventListener("keydown", onKeyDown, true);
    global.addEventListener("popstate", onPopState);

    O.orderWindow = {
      isOpen: isShowing,
      /** Reads the order again behind what is on screen; resolves to false when it is not open or could not be read. */
      refresh: function (orderId) { return isShowing(orderId) ? read() : Promise.resolve(false); },
      /** The status the window shows for the order, or null. */
      status: function (orderId) {
        const sheet = isShowing(orderId) ? content.querySelector("[data-od-sheet]") : null;
        return sheet ? sheet.getAttribute("data-order-status") : null;
      },
      /** Where the focus goes when an action's own button is gone; null while the window is not open. */
      focusTarget: function () {
        if (!wanted || phase === "closed") return null;
        const heading = content.querySelector("[data-od-heading]");
        return view.isUsable(heading) ? heading : panel;
      },
      /** The list was read again behind the window. */
      onListRefreshed: markRow
    };
  }

  doc.addEventListener("DOMContentLoaded", init);
})(window);
