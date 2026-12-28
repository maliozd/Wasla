// Live Screen order detail: one reusable dialog, markup fetched only when opened. It shows the same sheet as the side
// window of the Orders list (_OrderDetailSheet through orders-detail-sheet.js).
// Focus and the side window of the Orders list (orders-window.js) use the same request helper, each with its own
// container and cancellation slot.
// Lifecycle buttons inside the panel are server-rendered and posted through orders-actions.js,
// so transition rules and authorization stay on the server.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  }

  const O = root && root.WaslaOrders;
  if (!O) return;

  O.createDetailClient = api.createDetailClient;
  O.detailUrl = api.detailUrl;
  O.openOrderDetail = openDetail;

  let openOrderId = null;
  let returnFocus = null;
  let detailClient = null;
  let detailSheet = null;
  let pressedInside = false; // whether the running series of clicks began in the dialog

  function sheet() {
    if (!detailSheet && typeof O.createDetailSheet === "function" && modalBody()) {
      detailSheet = O.createDetailSheet({ content: modalBody(), read: refreshDetail, isCovered: function () { return !!anotherModalIsOpen(); } });
    }
    return detailSheet;
  }

  function client() {
    if (!detailClient) {
      detailClient = api.createDetailClient({
        fetch: function (url, options) { return fetch(url, options); },
        getMessage: function (key) { return O.getMessage(key); },
        urlFor: buildDetailUrl,
        document: document,
        onReplacing: function (container, consumer) {
          if (consumer === "modal") sheet().keepPlace();
        },
        onLoaded: function (container, consumer) {
          if (consumer === "modal") {
            if (!sheet().restorePlace(openOrderId)) focusHeading();
            return;
          }
          if (consumer !== "focus" || typeof O.applyDetailCurrency !== "function") return;
          const culture = (O.opts && O.opts.displayCulture)
            || (document.documentElement && document.documentElement.lang)
            || "tr-TR";
          O.applyDetailCurrency(container, culture);
        },
        failModal: function (status) {
          const text = O.getMessage(status === 401 ? "ordersActionSessionExpired" : "liveScreenDetailLoadFailed");
          // An order that is on screen stays there; its buttons still ask the server.
          if (modalBody().querySelector("[data-od-sheet]")) O.showOrdersWarning("order-details-refresh", text);
          else renderMessage(text);
        },
        onError: function (status) {
          if (O.isDebugEnabled()) O.debugWarn("order detail panel failed", status);
        }
      });
    }
    return detailClient;
  }

  function isLiveDisplayPage() {
    return O.opts.pageMode === "liveDisplay";
  }

  function modalElement() {
    return document.getElementById("ordersLiveDetailModal");
  }

  function modalBody() {
    return document.getElementById("ordersLiveDetailModalBody");
  }

  /** Reuses the single Bootstrap instance bound to the one modal element. */
  function modalInstance() {
    const el = modalElement();
    if (!el || !root.bootstrap || !root.bootstrap.Modal) return null;
    return root.bootstrap.Modal.getOrCreateInstance(el);
  }

  function buildDetailUrl(orderId, consumer) {
    return api.detailUrl(O.opts.orderDetailPanelUrl || "/orders/{id}/detail-panel", orderId, consumer);
  }

  function renderMessage(message) {
    const body = modalBody();
    if (!body) return;
    body.innerHTML = "<p class=\"wasla-od-window__state\" role=\"status\">" + O.escapeHtml(message) + "</p>";
  }

  async function loadDetail(orderId) {
    const body = modalBody();
    if (!body) return;
    if (sheet()) sheet().clear();
    renderMessage(O.getMessage("commonLoading"));
    await client().load(body, orderId, "modal");
  }

  /** Reads the open order again behind what is on screen. */
  function refreshDetail() {
    return openOrderId ? client().load(modalBody(), openOrderId, "modal") : Promise.resolve(false);
  }

  /** The order's number, once the dialog has opened and unless the user is already somewhere in it. */
  function focusHeading() {
    const el = modalElement();
    const heading = modalBody().querySelector("[data-od-heading]");
    if (!heading || anotherModalIsOpen() || (document.activeElement !== el && document.activeElement !== document.body)) return;
    heading.focus({ preventScroll: true });
  }

  function detailButton(orderId) {
    const host = document.getElementById("ordersLiveScreenHost");
    if (!host || !orderId) return null;
    const buttons = host.querySelectorAll("[data-order-detail]");
    for (let i = 0; i < buttons.length; i++) {
      if (buttons[i].getAttribute("data-order-detail") === String(orderId)) return buttons[i];
    }
    return null;
  }

  function anotherModalIsOpen() {
    return document.querySelector(".modal.show:not(#ordersLiveDetailModal)");
  }

  /** Laid out on the page: an element in a closed summary or a hidden list has no boxes and cannot take focus. */
  function isShown(el) {
    return !!el && el.isConnected && typeof el.getClientRects === "function" && el.getClientRects().length > 0;
  }

  /** The heading button of the closed Board summary that holds the element, when that button is on the page. */
  function closedSummaryToggle(el) {
    const column = el && el.closest ? el.closest("[data-board-column]") : null;
    const toggle = column ? column.querySelector("[data-board-summary-toggle]") : null;
    return toggle && toggle.getAttribute("aria-expanded") === "false" && isShown(toggle) ? toggle : null;
  }

  function restoreDetailFocus() {
    const opener = returnFocus;
    returnFocus = null;
    const other = anotherModalIsOpen();
    if (other) {
      if (!other.contains(document.activeElement) && typeof other.focus === "function") {
        other.focus({ preventScroll: true });
      }
      return;
    }
    const host = document.getElementById("ordersLiveScreenHost");
    // A live update may have replaced the opener (a changed order gets a new line or card): its button is found again.
    let target = opener && opener.isConnected ? opener : null;
    if (!target && opener && opener.getAttribute) target = detailButton(opener.getAttribute("data-order-detail"));
    // The order may have moved into a closed summary (On the way to Completed): its line is not on the page, so focus
    // goes to that summary's heading button.
    if (target && !isShown(target)) target = closedSummaryToggle(target);
    if (!target) target = host;
    if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
  }

  function openDetail(orderId, trigger) {
    const instance = modalInstance();
    if (!instance) return;
    openOrderId = orderId;
    pressedInside = false;
    returnFocus = trigger || detailButton(orderId);
    instance.show();
    loadDetail(orderId);
  }

  /**
   * The List row a click on its free part belongs to (owner, 2026-12-27): its buttons and links keep their own action,
   * selecting text opens nothing, and neither does a repeated press on the spot of an action just sent
   * (orders-actions.js). The keyboard uses the details button.
   */
  function freeRow(ev) {
    const target = ev.target;
    const row = target && target.closest ? target.closest("#ordersLiveScreenHost .wasla-live-list-row") : null;
    if (!row || row.hasAttribute("data-wasla-demo") || ev.defaultPrevented || ev.button !== 0) return null;
    if (target.closest("a, button, [data-order-actions]")) return null;
    const selection = typeof root.getSelection === "function" ? root.getSelection() : null;
    if (selection && String(selection)) return null;
    if (O.orderPressPause && O.orderPressPause.holds(ev)) return null;
    return row;
  }

  function init() {
    if (!isLiveDisplayPage()) return;
    const el = modalElement();
    if (!el) return;

    // Delegated once on document: live cards are replaced on every poll, so per-card
    // listeners would accumulate. This single listener survives re-renders.
    document.addEventListener("click", function (ev) {
      const target = ev.target;
      const row = freeRow(ev);
      const trigger = row ? row.querySelector("[data-order-detail]")
        : target && target.closest ? target.closest("[data-order-detail]") : null;
      if (!trigger) return;
      if (!trigger.closest("#ordersLiveScreenHost")) return;
      const orderId = trigger.getAttribute("data-order-detail");
      if (!orderId) return;
      ev.preventDefault();
      openDetail(orderId, trigger);
    });

    // The second press of the double click that opened the dialog lands on whatever stands there now: a button, a link or
    // the ground outside. It is not meant for it. A click from the keyboard has no count.
    el.addEventListener("click", function (ev) {
      if (ev.detail === 1) pressedInside = true;
      if (ev.detail < 2 || pressedInside) return;
      ev.preventDefault();
      ev.stopImmediatePropagation();
    }, true);
    el.addEventListener("shown.bs.modal", focusHeading);
    el.addEventListener("click", function (ev) { if (sheet()) sheet().handleClick(ev); });
    // On the way down, before Bootstrap closes the dialog: Escape steps back from the history to the order first.
    document.addEventListener("keydown", function (ev) {
      if (ev.key !== "Escape" || !openOrderId || anotherModalIsOpen() || !sheet() || !sheet().historyIsOpen()) return;
      ev.preventDefault();
      ev.stopPropagation();
      sheet().closeHistory();
    }, true);

    el.addEventListener("hidden.bs.modal", function () {
      openOrderId = null;
      client().cancel("modal");
      if (sheet()) sheet().clear();
      renderMessage(O.getMessage("commonLoading"));
      restoreDetailFocus();
    });

    // A lifecycle action completed elsewhere: refresh only the open panel so its
    // buttons match the new server status.
    document.addEventListener("wasla:order-action-completed", function (ev) {
      if (!openOrderId) return;
      const changedId = ev && ev.detail ? ev.detail.orderId : null;
      if (changedId && String(changedId) !== String(openOrderId)) return;
      refreshDetail();
    });
  }

  O.liveDetailModal = {
    open: openDetail,
    getOpenOrderId: function () { return openOrderId; },
    /** Reads the open order again behind what is on screen. */
    refresh: refreshDetail,
    loadPanel: function (container, orderId, consumer) { return client().load(container, orderId, consumer); },
    cancelPanel: function (consumer) { client().cancel(consumer); }
  };

  document.addEventListener("DOMContentLoaded", init);
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /** Focus has its own panel (_OrderFocusPanel); the dialog and the side window have the sheet (_OrderDetailSheet). */
  const VIEWS = { modal: "", focus: "?view=focus", window: "?view=window" };

  function detailUrl(template, orderId, consumer) {
    return template.replace("{id}", encodeURIComponent(orderId)) + (VIEWS[consumer] || "");
  }

  function createDetailClient(deps) {
    const requests = { modal: null, focus: null, window: null };
    let nextId = 0;
    const doc = deps.document;
    const Abort = deps.AbortController || AbortController;

    function begin(container, orderId, consumer) {
      const previous = requests[consumer];
      if (previous) previous.controller.abort();
      const request = {
        id: ++nextId,
        orderId: String(orderId),
        consumer: consumer,
        controller: new Abort(),
        container: container
      };
      requests[consumer] = request;
      return request;
    }

    function isCurrent(request) {
      return requests[request.consumer] === request
        && !!request.container
        && request.container.isConnected !== false;
    }

    function writeFocusFailure(container) {
      while (container.firstChild) container.removeChild(container.firstChild);
      const message = doc.createElement("p");
      message.className = "text-muted small mb-2";
      message.textContent = deps.getMessage("liveScreenDetailLoadFailed");
      const retry = doc.createElement("button");
      retry.type = "button";
      retry.className = "btn btn-sm btn-outline-secondary";
      retry.setAttribute("type", "button");
      retry.setAttribute("data-focus-detail-retry", "");
      retry.textContent = deps.getMessage("detailRetry");
      container.appendChild(message);
      container.appendChild(retry);
    }

    function fail(container, consumer, status) {
      if (!container) return;
      if (consumer === "focus") writeFocusFailure(container);
      else if (consumer === "window") deps.failWindow(status);
      else if (deps.failModal) deps.failModal(status);
      if (deps.onError) deps.onError(status);
    }

    async function load(container, orderId, consumer) {
      if (!container || !orderId || !Object.prototype.hasOwnProperty.call(VIEWS, consumer)) return false;
      const request = begin(container, orderId, consumer);
      try {
        const resp = await deps.fetch(deps.urlFor(orderId, consumer), {
          headers: { "X-Requested-With": "XMLHttpRequest" },
          signal: request.controller.signal
        });
        if (!isCurrent(request)) return false;
        // A redirect was followed to another page, which is not this order's details.
        if (!resp.ok || resp.redirected) {
          fail(container, consumer, resp.status);
          return false;
        }
        const html = await resp.text();
        if (!isCurrent(request)) return false;
        if (typeof deps.onReplacing === "function") deps.onReplacing(container, consumer);
        container.innerHTML = html;
        if (typeof deps.onLoaded === "function") deps.onLoaded(container, consumer);
        return true;
      } catch (error) {
        if (!isCurrent(request) || (error && error.name === "AbortError")) return false;
        fail(container, consumer, error);
        return false;
      } finally {
        if (requests[request.consumer] === request) requests[request.consumer] = null;
      }
    }

    function cancel(consumer) {
      const request = requests[consumer];
      if (!request) return;
      request.controller.abort();
      requests[consumer] = null;
    }

    return {
      load: load,
      cancel: cancel
    };
  }

  return { createDetailClient: createDetailClient, detailUrl: detailUrl };
});
