// Orders table actions: approve/reject and post-approval lifecycle.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  // The Orders list and the Live Screen read orders again through O.table; an order's details page reads itself again
  // (WAS-348, orders-detail-page.js).
  const detailPage = O && O.opts && O.opts.pageMode === "orderDetails" && O.detailPage
    && typeof O.detailPage.refresh === "function" ? O.detailPage : null;
  if (!O || (!detailPage && (!O.table || typeof O.table.refreshOrdersTable !== "function"))) return;

  /**
   * @type {Record<string, { routine: boolean, confirmTitle?: string, confirmMessage?: string, confirmAction?: string,
   *   confirmClass?: string, pending: string, requiredStatus: string|string[], resultStatus: string, fallbackSuccess: string,
   *   toastKey: string, toastIcon: string, toastTone?: string }>}
   */
  // toastIcon and toastTone pick the success toast's icon and colour (WAS-351): a rejected order's confirmation is a
  // success in the danger tone.
  // Approve starts preparation (WAS-185), so Mark ready follows it. Approve and Mark ready (routine)
  // follow the employee's confirmation preference (WAS-119); every other step always asks (owner, 2026-12-27). "action:variant" is a step whose texts or starting status
  // depend on the order; the server puts the variant on the button (data-order-variant).
  const actionSpecs = {
    approve: {
      routine: true,
      confirmTitle: "ordersApproveConfirmTitle",
      confirmMessage: "ordersApproveConfirmMessage",
      confirmAction: "ordersApproveConfirmAction",
      confirmClass: "btn-success",
      pending: "ordersApproving",
      requiredStatus: "New",
      resultStatus: "Preparing",
      fallbackSuccess: "ordersApproveSuccess",
      toastKey: "order-approve-success",
      toastIcon: "approve"
    },
    reject: {
      routine: false,
      confirmTitle: "ordersRejectConfirmTitle",
      confirmMessage: "ordersRejectPlainConfirmMessage",
      confirmAction: "ordersRejectConfirmAction",
      confirmClass: "btn-danger",
      pending: "ordersRejecting",
      requiredStatus: "New",
      resultStatus: "Cancelled",
      fallbackSuccess: "ordersRejectSuccess",
      toastKey: "order-reject-success",
      toastIcon: "reject",
      toastTone: "danger"
    },
    // WAS-302: an order that was accepted already. Always asked in the reject dialog, which has its words: a reason is
    // needed, so without that dialog nothing is sent.
    cancel: {
      routine: false,
      pending: "ordersCancelling",
      requiredStatus: ["Preparing", "ReadyForPickup"],
      resultStatus: "Cancelled",
      fallbackSuccess: "ordersCancelSuccess",
      toastKey: "order-cancel-success",
      toastIcon: "reject",
      toastTone: "danger"
    },
    "mark-ready": {
      routine: true,
      confirmTitle: "ordersMarkReadyConfirmTitle",
      confirmMessage: "ordersMarkReadyConfirmMessage",
      confirmAction: "ordersMarkReadyConfirmAction",
      confirmClass: "btn-primary",
      pending: "ordersMarkingReady",
      requiredStatus: "Preparing",
      resultStatus: "ReadyForPickup",
      fallbackSuccess: "ordersMarkReadySuccess",
      toastKey: "order-mark-ready-success",
      toastIcon: "ready"
    },
    // WAS-320: the customer collected a pickup order. The server offers it only for a pickup whose completion Wasla
    // reports to the platform (OrderDeliveryPolicy).
    "mark-delivered": {
      routine: false,
      confirmTitle: "ordersMarkPickedUpConfirmTitle",
      confirmMessage: "ordersMarkPickedUpConfirmMessage",
      confirmAction: "ordersMarkPickedUpConfirmAction",
      confirmClass: "btn-primary",
      pending: "ordersMarkingPickedUp",
      requiredStatus: "ReadyForPickup",
      resultStatus: "Delivered",
      fallbackSuccess: "ordersMarkDeliveredSuccess",
      toastKey: "order-mark-delivered-success",
      toastIcon: "delivered"
    },
    // WAS-319: the restaurant's own courier left. The server offers it only for such an order.
    "hand-to-courier": {
      routine: false,
      confirmTitle: "ordersHandToCourierConfirmTitle",
      confirmMessage: "ordersHandToCourierConfirmMessage",
      confirmAction: "ordersHandToCourierConfirmAction",
      confirmClass: "btn-primary",
      pending: "ordersHandingToCourier",
      requiredStatus: "ReadyForPickup",
      resultStatus: "OnTheWay",
      fallbackSuccess: "ordersHandToCourierSuccess",
      toastKey: "order-hand-to-courier-success",
      toastIcon: "delivered"
    },
    // WAS-319: an order on the way was delivered. "delivery" tells the platform; "delivery-in-wasla" ends the order in
    // Wasla alone, because the platform (Yemeksepeti) takes no delivered report.
    "mark-delivered:delivery": {
      routine: false,
      confirmTitle: "ordersMarkDeliveredConfirmTitle",
      confirmMessage: "ordersMarkDeliveredConfirmMessage",
      confirmAction: "ordersMarkDeliveredConfirmAction",
      confirmClass: "btn-primary",
      pending: "ordersMarkingDelivered",
      requiredStatus: "OnTheWay",
      resultStatus: "Delivered",
      fallbackSuccess: "ordersMarkDeliveredSuccess",
      toastKey: "order-mark-delivered-success",
      toastIcon: "delivered"
    },
    "mark-delivered:delivery-in-wasla": {
      routine: false,
      confirmTitle: "ordersMarkDeliveredConfirmTitle",
      confirmMessage: "ordersMarkDeliveredInWaslaConfirmMessage",
      confirmAction: "ordersMarkDeliveredConfirmAction",
      confirmClass: "btn-primary",
      pending: "ordersMarkingDelivered",
      requiredStatus: "OnTheWay",
      resultStatus: "Delivered",
      fallbackSuccess: "ordersMarkDeliveredSuccess",
      toastKey: "order-mark-delivered-success",
      toastIcon: "delivered"
    }
  };

  // The restaurant's own channel has no platform behind it: the same steps, in words that tell and blame none.
  const OWN_CHANNEL = "OwnChannel";
  const ownChannelQuestions = {
    approve: "ordersOwnChannelApproveConfirmMessage",
    "mark-ready": "ordersOwnChannelMarkReadyConfirmMessage",
    "hand-to-courier": "ordersOwnChannelHandToCourierConfirmMessage",
    "mark-delivered": "ordersOwnChannelMarkDeliveredConfirmMessage"
  };

  function specFor(btn, action) {
    const variant = btn.getAttribute("data-order-variant");
    const spec = (variant ? actionSpecs[action + ":" + variant] : null) || actionSpecs[action];
    if (!spec || btn.getAttribute("data-order-platform") !== OWN_CHANNEL) return spec;
    return Object.assign({}, spec, {
      confirmMessage: ownChannelQuestions[action] || spec.confirmMessage,
      failed: "ordersActionFailed",
      stillWaiting: "ordersOwnChannelActionStillWaiting"
    });
  }

  /** The order can still take the action in this status. */
  function isWaiting(spec, status) {
    return [].concat(spec.requiredStatus).indexOf(status) >= 0;
  }

  function getCsrfToken() {
    const tokenInput =
      document.querySelector("#notificationSettingsForm input[name=\"__RequestVerificationToken\"]") ||
      document.querySelector("input[name=\"__RequestVerificationToken\"]");
    return tokenInput ? tokenInput.value : null;
  }

  function localize(key) {
    return (O && typeof O.getMessage === "function" ? O.getMessage(key) : null) || key;
  }

  async function postAction(url, reasonId) {
    const token = getCsrfToken();
    const headers = { "X-Requested-With": "XMLHttpRequest" };
    let body = undefined;
    if (token) headers["RequestVerificationToken"] = token;
    // The request carries its token in a header; a reject with a reason posts the operator's reason.
    const fields = [];
    if (reasonId) fields.push("reasonId=" + encodeURIComponent(reasonId));
    if (fields.length) {
      headers["Content-Type"] = "application/x-www-form-urlencoded";
      body = fields.join("&");
    }

    const resp = await fetch(url, { method: "POST", headers: headers, body: body });
    let payload = null;
    try {
      payload = await resp.json();
    } catch (_) { /* ignore */ }
    return { resp: resp, payload: payload };
  }

  function toastSuccess(key, spec) {
    const message = localize(key || spec.fallbackSuccess);
    if (global.WaslaToast && typeof global.WaslaToast.success === "function") {
      global.WaslaToast.success(message, { key: spec.toastKey, icon: spec.toastIcon, tone: spec.toastTone });
    }
  }

  function toastError(messageKey, toastKey, icon) {
    const message = localize(messageKey);
    if (global.WaslaToast && typeof global.WaslaToast.error === "function") {
      global.WaslaToast.error(message, { key: toastKey, icon: icon });
    }
  }

  function toastWarning(messageKey, toastKey) {
    const message = localize(messageKey);
    if (global.WaslaToast && typeof global.WaslaToast.warning === "function") {
      global.WaslaToast.warning(message, { key: toastKey });
    }
  }

  // Reject with a reason (Trendyol GO): the one dialog of the page shows the clicked order's platform group,
  // preselects nothing, and resolves with the chosen reason id, or null when the operator cancels. Platforms without a
  // group use the shared confirmation. The server checks the reason again against the stored order's platform.
  let rejectDialogOpen = false;

  // Orders with a dialog open or a request out. Every entry point for an order checks it (board, list, focus, detail),
  // so a card replaced by a refresh or a second entry point cannot start a second dialog or a second post.
  const busyOrders = new Set();

  function rejectReasonGroup(platform) {
    const dialog = document.querySelector("[data-order-reject-dialog]");
    if (!dialog || !platform || !global.WaslaConfirm || !global.bootstrap || !global.bootstrap.Modal) return null;
    const groups = dialog.querySelectorAll("[data-order-reject-reasons]");
    for (let i = 0; i < groups.length; i++) {
      if (groups[i].getAttribute("data-order-reject-reasons") === platform) return { dialog: dialog, group: groups[i] };
    }
    return null;
  }

  // Where focus goes when the action's own button is gone or inside a closed modal: the order's details button on the
  // Live Screen (the detail modal was closed for the dialog, or the card was re-rendered), otherwise the order host; on
  // the Orders list the side window when it is open.
  function focusFallback(orderId) {
    const inWindow = O.orderWindow ? O.orderWindow.focusTarget() : null;
    if (inWindow) return inWindow;
    const host = document.getElementById("ordersLiveScreenHost");
    const details = host ? host.querySelectorAll("[data-order-detail]") : [];
    for (let i = 0; i < details.length; i++) {
      if (details[i].getAttribute("data-order-detail") === String(orderId)) return details[i];
    }
    return host;
  }

  function focusAfterReject(btn, orderId) {
    const target = btn && btn.isConnected && !btn.closest(".modal") ? btn : focusFallback(orderId);
    if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
  }

  // The order the dialog is about: its code, total and a copy of the platform badge already on the page.
  function orderIdentity(btn) {
    const scope = btn.closest ? btn.closest("[data-order-id]:not([data-order-action])") : null;
    return {
      platform: scope ? scope.querySelector(".platform-badge") : null,
      primary: btn.getAttribute("data-order-code") || "",
      codes: btn.getAttribute("data-order-platform-codes") || "",
      detail: btn.getAttribute("data-order-total") || ""
    };
  }

  async function chooseRejectReason(found, btn, orderId, action, spec) {
    // Bootstrap does not stack modals: a Reject inside the order detail modal closes it first, after it has finished
    // opening when it is still opening.
    if (!await global.WaslaConfirm.whenHidden(btn.closest(".modal"))) return null;

    const dialog = found.dialog;
    const group = found.group;
    const form = dialog.querySelector("[data-order-reject-form]");
    const error = dialog.querySelector("[data-order-reject-error]");
    const groups = dialog.querySelectorAll("[data-order-reject-reasons]");
    for (let i = 0; i < groups.length; i++) {
      const active = groups[i] === group;
      groups[i].hidden = !active;
      groups[i].disabled = !active;
    }
    // Rejecting a new order and cancelling an accepted one ask the same in different words. The page is drawn with the
    // rejection's; only one of the two is ever in the dialog.
    // The own channel's words, where they differ, stand beside them (data-own-cancel-text, data-own-reject-text).
    const own = btn.getAttribute("data-order-platform") === OWN_CHANNEL;
    const words = action === "cancel" ? "cancel-text" : "reject-text";
    dialog.querySelectorAll("[data-cancel-text]").forEach(function (el) {
      if (!el.hasAttribute("data-reject-text")) el.setAttribute("data-reject-text", el.textContent);
      el.textContent = el.getAttribute((own && el.hasAttribute("data-own-" + words) ? "data-own-" : "data-") + words);
    });
    const inputs = group.querySelectorAll("input[name=\"reasonId\"]");
    for (let i = 0; i < inputs.length; i++) {
      inputs[i].checked = false;
      inputs[i].removeAttribute("aria-invalid");
    }
    if (error) error.hidden = true;
    global.WaslaConfirm.renderIdentity(dialog.querySelector("[data-order-reject-identity]"), orderIdentity(btn));

    const submitBtn = dialog.querySelector("[data-order-reject-confirm]");
    const unavailableNotice = dialog.querySelector("[data-order-reject-stale]");
    const context = dialog.querySelectorAll("[data-order-reject-context]");
    // Like the shared confirmation: when a refresh shows that the action is no longer possible, the dialog says so and
    // only Cancel remains.
    function setUnavailable(text) {
      unavailableNotice.textContent = text || "";
      unavailableNotice.hidden = !text;
      submitBtn.hidden = !!text;
      group.hidden = !!text;
      group.disabled = !!text;
      for (let i = 0; i < context.length; i++) context[i].hidden = !!text;
    }
    setUnavailable(null);

    return new Promise(function (resolve) {
      const modal = global.bootstrap.Modal.getOrCreateInstance(dialog);
      let chosen = null;
      // Set by the first of Reject, Cancel or Escape: later clicks while the dialog fades in or out change nothing.
      let closing = false;
      let unavailable = false;

      function close(reasonId) {
        if (closing) return;
        closing = true;
        chosen = reasonId;
        // While the dialog is still opening, it closes as soon as it has opened.
        global.WaslaConfirm.whenHidden(dialog);
      }
      function setInvalid(invalid) {
        if (error) error.hidden = !invalid;
        for (let i = 0; i < inputs.length; i++) {
          if (invalid) inputs[i].setAttribute("aria-invalid", "true");
          else inputs[i].removeAttribute("aria-invalid");
        }
      }
      function onSubmit(ev) {
        ev.preventDefault();
        if (closing || unavailable) return;
        const checked = group.querySelector("input[name=\"reasonId\"]:checked");
        if (!checked) {
          setInvalid(true);
          if (inputs.length) inputs[0].focus();
          return;
        }
        close(checked.value);
      }
      // Bootstrap's own Cancel handling ignores a click while the dialog is still opening.
      function onClick(ev) {
        if (ev.target.closest && ev.target.closest("[data-bs-dismiss=\"modal\"]")) close(null);
      }
      // Escape while the dialog is still opening never reaches Bootstrap (its focus trap and key handling start once
      // the dialog has opened), so it cancels here, like Cancel. Once open, Bootstrap's own Escape runs first.
      function onKeydown(ev) {
        if (ev.key !== "Escape" || closing) return;
        ev.preventDefault();
        close(null);
      }
      function onHide() { closing = true; }
      function onChange() { setInvalid(false); }
      function onShown() { if (!closing && !unavailable && inputs.length) inputs[0].focus(); }
      function onRendered(ev) {
        if (closing || unavailable) return;
        const text = staleOrderText(ev, orderId, spec);
        if (!text) return;
        unavailable = true;
        if (error) error.hidden = true;
        setUnavailable(text);
        const cancel = dialog.querySelector(".modal-footer [data-bs-dismiss=\"modal\"]");
        if (cancel) cancel.focus();
      }
      function onHidden() {
        form.removeEventListener("submit", onSubmit);
        dialog.removeEventListener("click", onClick);
        document.removeEventListener("keydown", onKeydown);
        dialog.removeEventListener("hide.bs.modal", onHide);
        group.removeEventListener("change", onChange);
        dialog.removeEventListener("shown.bs.modal", onShown);
        document.removeEventListener("wasla:live-rendered", onRendered);
        focusAfterReject(btn, orderId);
        resolve(chosen);
      }
      form.addEventListener("submit", onSubmit);
      dialog.addEventListener("click", onClick);
      document.addEventListener("keydown", onKeydown);
      dialog.addEventListener("hide.bs.modal", onHide);
      group.addEventListener("change", onChange);
      dialog.addEventListener("shown.bs.modal", onShown);
      dialog.addEventListener("hidden.bs.modal", onHidden, { once: true });
      if (O.opts.pageMode === "liveDisplay") document.addEventListener("wasla:live-rendered", onRendered);
      modal.show();
    });
  }

  // On the Live Screen a refresh can change the order behind an open dialog. It never retargets the dialog: when the
  // action stops being possible, the dialog says so and only Close remains.
  function watchOrder(orderId, spec) {
    if (O.opts.pageMode !== "liveDisplay") return null;
    return function (dialog) {
      function onRendered(ev) {
        const text = staleOrderText(ev, orderId, spec);
        if (text) dialog.invalidate(text);
      }
      document.addEventListener("wasla:live-rendered", onRendered);
      return function () { document.removeEventListener("wasla:live-rendered", onRendered); };
    };
  }

  /** Why this refresh ended the action for the order, or null while the action is still possible. */
  function staleOrderText(ev, orderId, spec) {
    const orders = ev.detail && ev.detail.orders;
    if (!Array.isArray(orders)) return null;
    const order = orders.filter(function (o) { return String(o.id) === String(orderId); })[0];
    if (!order) return localize("ordersConfirmGone");
    if (isWaiting(spec, order.status)) return null;
    return localize("ordersConfirmStale").replace("{0}", localize("status" + order.status));
  }

  /** Resolves with what to send (direct: nobody was asked), or null when nothing should be sent. */
  async function resolveConfirmation(btn, orderId, action, spec) {

    const reasons = action === "reject" || action === "cancel" ? rejectReasonGroup(btn.getAttribute("data-order-platform")) : null;
    if (reasons) {
      rejectDialogOpen = true;
      try {
        const reasonId = await chooseRejectReason(reasons, btn, orderId, action, spec);
        return reasonId ? { reasonId: reasonId } : null;
      } finally {
        rejectDialogOpen = false;
      }
    }

    if (spec.routine && O.actionPreference && !O.actionPreference.confirmsRoutineActions()) return { direct: true };
    if (!global.WaslaConfirm || !spec.confirmTitle) return null;

    const confirmed = await global.WaslaConfirm.ask({
      title: localize(spec.confirmTitle),
      body: localize(spec.confirmMessage),
      hint: spec.routine ? localize("ordersConfirmHint") : "",
      identity: orderIdentity(btn),
      confirmLabel: localize(spec.confirmAction),
      confirmClass: spec.confirmClass,
      initialFocus: action === "reject" ? "cancel" : "confirm",
      trigger: btn,
      focusFallback: function () { return focusFallback(orderId); },
      closeFirst: btn.closest(".modal"),
      watch: watchOrder(orderId, spec)
    });
    return confirmed ? {} : null;
  }

  function currentButtons(orderId, action) {
    return Array.prototype.slice.call(
      document.querySelectorAll("[data-order-action=\"" + action + "\"][data-order-id=\"" + orderId + "\"]"));
  }

  // Shows progress on every button for this action and order; a dialog may have outlived the button that opened it.
  function setPending(orderId, action, labelKey, code) {
    const label = localize(labelKey);
    if (global.WaslaConfirm) global.WaslaConfirm.announce(code ? code + ": " + label : label);
    const saved = currentButtons(orderId, action).map(function (el) {
      const previous = { el: el, html: el.innerHTML, disabled: el.disabled };
      const spinner = document.createElement("span");
      spinner.className = "spinner-border spinner-border-sm wasla-action-spinner me-1";
      spinner.setAttribute("aria-hidden", "true");
      el.textContent = "";
      el.appendChild(spinner);
      el.appendChild(document.createTextNode(label));
      el.disabled = true;
      el.setAttribute("aria-busy", "true");
      return previous;
    });
    return function clear() {
      saved.forEach(function (previous) {
        if (!previous.el.isConnected) return;
        previous.el.innerHTML = previous.html;
        previous.el.disabled = previous.disabled;
        previous.el.removeAttribute("aria-busy");
      });
    };
  }

  // No answer, a timeout or a server error is not proof of failure: the provider may have acted. Nothing is resent; the
  // current state is read and reported.
  // A redirect counts too: with an ended session the sign-in page answers 200 once fetch has followed it.
  function isUncertainResponse(resp) {
    return resp.redirected || resp.status >= 500 || resp.status === 408;
  }

  function nextSnapshot(startRead) {
    return new Promise(function (resolve) {
      let timer = null;
      function onRendered(ev) {
        clearTimeout(timer);
        document.removeEventListener("wasla:live-rendered", onRendered);
        resolve(ev.detail || null);
      }
      timer = setTimeout(function () {
        document.removeEventListener("wasla:live-rendered", onRendered);
        resolve(null);
      }, 6000);
      document.addEventListener("wasla:live-rendered", onRendered);
      startRead();
    });
  }

  // The order's status from a fresh read, or null when nothing could be read or the order is not in what was read: the
  // Live Screen leaves ended orders out, and the Orders list has filters and pages.
  async function readOrderStatus(orderId) {
    const liveStore = O.opts.pageMode === "liveDisplay" ? O.liveStore : null;
    if (liveStore && typeof liveStore.requestRefresh === "function") {
      const snapshot = await nextSnapshot(function () { liveStore.requestRefresh(); });
      const orders = snapshot && snapshot.orders;
      const order = Array.isArray(orders) ? orders.filter(function (o) { return String(o.id) === String(orderId); })[0] : null;
      return order ? order.status : null;
    }
    if (detailPage) {
      if (await detailPage.refresh() === false) return null;
      const page = document.querySelector("[data-order-details-root][data-order-id=\"" + orderId + "\"]");
      return page ? page.getAttribute("data-order-status") : null;
    }
    // The side window reads the order itself, so its answer also holds for an order the list's filters leave out.
    const reads = await Promise.all([O.table.refreshOrdersTable(), refreshWindow(orderId)]);
    if (reads[1]) return O.orderWindow.status(orderId);
    if (reads[0] === false) return null;
    const row = document.querySelector("[data-order-status][data-order-id=\"" + orderId + "\"]");
    return row ? row.getAttribute("data-order-status") : null;
  }

  /** The side window of the Orders list shows the order: it is read again. Resolves to false when it is not. */
  function refreshWindow(orderId) {
    return O.orderWindow ? O.orderWindow.refresh(orderId) : Promise.resolve(false);
  }

  function announceCompleted(orderId, action) {
    // Lets an open detail panel re-read the new server status without duplicating lifecycle rules.
    document.dispatchEvent(new CustomEvent("wasla:order-action-completed", {
      detail: { orderId: orderId, action: action }
    }));
  }

  async function reconcileUncertain(orderId, action, spec) {
    toastWarning("ordersActionChecking", "order-action-error");
    const status = await readOrderStatus(orderId);
    if (status === spec.resultStatus) {
      toastSuccess(null, spec);
      announceCompleted(orderId, action, false);
    } else if (isWaiting(spec, status)) {
      toastWarning(spec.stillWaiting || "ordersActionStillWaiting", "order-action-error");
    } else if (status) {
      if (global.WaslaToast && typeof global.WaslaToast.warning === "function") {
        global.WaslaToast.warning(localize("ordersConfirmStale").replace("{0}", localize("status" + status)), { key: "order-action-error" });
      }
    } else {
      toastWarning("ordersActionUnverified", "order-action-error");
    }
  }

  /** Resolves with true when the server accepted the action. */
  async function submitAction(btn, orderId, action, spec, reasonId) {
    const liveStore = O.opts.pageMode === "liveDisplay" ? O.liveStore : null;
    const endMutation = liveStore && typeof liveStore.beginMutation === "function"
      ? liveStore.beginMutation(btn)
      : null;
    // The restaurant's own number is never named without the platform's codes (WAS-358).
    const code = [btn.getAttribute("data-order-code"), btn.getAttribute("data-order-platform-codes")].filter(Boolean).join(" · ");
    const clearPending = setPending(orderId, action, spec.pending, code);
    btn.disabled = true;
    let uncertain = false;
    let accepted = false;
    try {
      const url = "/orders/"
        + encodeURIComponent(orderId) + "/" + encodeURIComponent(action);
      const result = await postAction(url, reasonId);

      if (!result.resp.ok || result.resp.redirected) {
        if (isUncertainResponse(result.resp)) {
          uncertain = true;
        } else {
          // 401 and 403: the order still waits, but this session may no longer act on it.
          const denied = result.resp.status === 401 ? "ordersActionSessionExpired"
            : result.resp.status === 403 ? "ordersActionNotAllowed" : null;
          const defaultErr = denied
            || spec.failed || (action === "approve" || action === "reject" ? "ordersActionFailed" : "ordersOrderActionFailed");
          const msgKey = (result.payload && result.payload.message) ? String(result.payload.message) : defaultErr;
          // Without the platform's answer nothing is known to have failed.
          if (msgKey === "ordersCancelUnconfirmed") toastWarning(msgKey, "order-action-error");
          else toastError(msgKey, "order-action-error");
          // A refusal usually means the order moved on: the Orders list with its side window, and the order page, read it
          // again. The Live Screen does by itself.
          if (!denied && detailPage) await detailPage.refresh();
          else if (!denied && !liveStore) await Promise.all([O.table.refreshOrdersTable(), refreshWindow(orderId)]);
        }
      } else {
        accepted = true;
        const msgKey = (result.payload && result.payload.message) ? String(result.payload.message) : null;
        toastSuccess(msgKey, spec);
        announceCompleted(orderId, action);

        if (detailPage) {
          // Reports its own failure.
          await detailPage.refresh();
        } else if (!liveStore) {
          try {
            await Promise.all([O.table.refreshOrdersTable(), refreshWindow(orderId)]);
          } catch (e2) {
            toastError("tableRefreshFailed", "orders-table-refresh-error", "refresh");
            if (O.isDebugEnabled()) O.debugWarn("orders table refresh failed after order action", e2);
          }
        }
      }
    } catch (e) {
      uncertain = true;
      if (O.isDebugEnabled()) O.debugWarn("order action failed", e);
    } finally {
      if (typeof endMutation === "function") endMutation();
      if (typeof clearPending === "function") clearPending();
      btn.disabled = false;
    }

    // After the Live Screen's mutation guard ends: the read below must be allowed to run.
    if (uncertain) await reconcileUncertain(orderId, action, spec);
    return accepted;
  }

  // Repeated presses. An action sent without a question changes what is under the pointer: the same order's next step, the
  // next order moving up, or another control of the row. For PAUSE_MS after the action (owner, 2026-12-27) that spot does
  // not start what appeared there. The pause counts from the moment the screen shows the change, which a slow connection
  // brings after the answer; until then the button of an accepted action sends nothing again. After a refusal it still
  // works. While somebody keeps pressing, the pause ends
  // only REPEAT_MS after the last press. The control there looks unavailable meanwhile (aria-disabled, so it keeps the
  // focus). Presses at other places work at once. For Enter and Space the spot is the focused control.
  // A question answered by key counts too: the focus moves on to the next step, and the same key would open and answer its
  // question again.
  const PAUSE_MS = 3000;
  const REPEAT_MS = 1200;
  const CHANGE_MS = 10000;
  // A press that came too late for an order that moved away: long enough to see that it did not count.
  const SHOWN_MS = 300;
  const orderHosts = "#ordersTableHost, #ordersCardsHost, #ordersLiveDisplayCardsHost, #ordersLiveScreenHost, #ordersLiveDetailModal, [data-order-details-actions], [data-order-items-actions]";
  /** @type {{ key: boolean, x: number, y: number, action: string|null, until: number, accepted?: boolean, waiting?: boolean, moved?: boolean }[]} */
  let spots = [];
  /** @type {{ held: boolean, used: boolean, click?: Event }|null} */
  let keyPress = null;
  let pauseTimer = null;

  function controlIdentity(control) {
    const order = control.getAttribute("data-order-id");
    const action = control.getAttribute("data-order-action");
    return order && action ? [order, action, control.getAttribute("data-order-variant") || ""].join("|") : "";
  }

  function hostedControl(el) {
    const control = el && el.closest ? el.closest("a, button") : null;
    return control && control.closest(orderHosts) ? control : null;
  }

  function currentSpots() {
    const now = performance.now();
    spots = spots.filter(function (spot) { return spot.until > now; });
    return spots;
  }

  function controlAt(spot) {
    return hostedControl(spot.key ? document.activeElement : document.elementFromPoint(spot.x, spot.y));
  }

  function isHeldBack(spot, control) {
    return spot.accepted === true || spot.action !== controlIdentity(control);
  }

  function isAt(spot, control) {
    const box = control.getBoundingClientRect();
    return spot.x >= box.left && spot.x <= box.right && spot.y >= box.top && spot.y <= box.bottom;
  }

  /** The pause that holds this control back, or null. */
  function pauseOver(control, key) {
    return currentSpots().filter(function (spot) {
      return spot.key === key && isHeldBack(spot, control) && controlAt(spot) === control;
    })[0] || null;
  }

  /** A free part of the Live Screen's List: a click there opens an order, so it counts as what appeared. */
  function isOnFreeList(spot) {
    const el = spot.key ? null : document.elementFromPoint(spot.x, spot.y);
    return !!el && !!el.closest(".wasla-live-screen-host--list");
  }

  function showPauses() {
    const held = [];
    currentSpots().forEach(function (spot) {
      const control = controlAt(spot);
      if (spot.waiting && (control ? spot.action !== controlIdentity(control) : isOnFreeList(spot))) {
        spot.waiting = false;
        spot.until = performance.now() + PAUSE_MS;
      }
      // An Orders row's link covers the whole row with its text elsewhere: it is held back but not dimmed.
      if (control && isHeldBack(spot, control) && (spot.key || isAt(spot, control))) held.push(control);
    });
    document.querySelectorAll("[data-order-press-pause]").forEach(function (control) {
      if (held.indexOf(control) >= 0) return;
      control.removeAttribute("data-order-press-pause");
      control.removeAttribute("aria-disabled");
    });
    held.forEach(function (control) {
      if (control.hasAttribute("data-order-press-pause") || control.hasAttribute("aria-disabled")) return;
      control.setAttribute("data-order-press-pause", "");
      control.setAttribute("aria-disabled", "true");
    });
    if (!spots.length) {
      clearInterval(pauseTimer);
      pauseTimer = null;
    } else if (!pauseTimer) {
      pauseTimer = setInterval(showPauses, 100);
    }
  }

  function endPauses(onlyKeys) {
    if (!spots.length) return;
    spots = onlyKeys ? spots.filter(function (spot) { return !spot.key; }) : [];
    showPauses();
  }

  // A press that lands within this many pixels of the last one repeats it.
  const SAME_SPOT_PX = 24;

  /** A List line opens its details from any free part: this click repeats an action's press and must not. */
  function holdsPress(ev) {
    const spot = currentSpots().filter(function (s) {
      return !s.key && !s.moved && Math.hypot(ev.clientX - s.x, ev.clientY - s.y) <= SAME_SPOT_PX;
    })[0];
    if (spot) spot.until = Math.max(spot.until, performance.now() + REPEAT_MS);
    return !!spot;
  }

  /** Where this click was pressed; null for a click without a press (a script, an assistive tool). */
  function spotOf(ev, control) {
    const identity = controlIdentity(control);
    if (ev.detail > 0) return { key: false, x: ev.clientX, y: ev.clientY, action: identity, until: 0 };
    return keyPress && (!keyPress.used || keyPress.click === ev) ? { key: true, x: 0, y: 0, action: identity, until: 0 } : null;
  }

  /**
   * The Live Screen's orders moved while this press was on its way (orders-live-press-guard.js): it was aimed at another
   * order and starts nothing. The control there looks unavailable until a press counts again.
   */
  function stopAimedElsewhere(ev, control) {
    const guard = O.liveStore ? O.liveStore.pressGuard : null;
    const until = guard ? guard.holds(ev) : 0;
    if (!until) return false;
    ev.preventDefault();
    ev.stopImmediatePropagation();
    if (control) {
      spots.push({ key: false, x: ev.clientX, y: ev.clientY, action: null, until: Math.max(until, performance.now() + SHOWN_MS), moved: true });
      showPauses();
    }
    return true;
  }

  function initRepeatedPressGuard() {
    document.addEventListener("keydown", function (ev) {
      if (ev.key === "Enter" || (ev.key === " " && !ev.repeat)) {
        keyPress = { held: ev.repeat, used: false };
      } else if (ev.key !== " ") {
        keyPress = null;
        endPauses(true);
      }
    }, true);
    // Scrolling moves other orders there on purpose.
    document.addEventListener("wheel", function () { endPauses(false); }, { capture: true, passive: true });
    // What is pressed next, a question's answer too, is not the keyboard's.
    document.addEventListener("pointerdown", function () { keyPress = null; }, true);
    document.addEventListener("pointercancel", function () { endPauses(false); }, true);
    document.addEventListener("click", function (ev) {
      const control = hostedControl(ev.target);
      if (stopAimedElsewhere(ev, control)) return;
      if (!control) return;
      const spot = spotOf(ev, control);
      if (!spot) return;
      const held = spot.key && keyPress.held && !!spot.action;
      if (spot.key) {
        keyPress.used = true;
        keyPress.click = ev;
      }
      const pause = pauseOver(control, spot.key);
      if (held || pause) {
        if (pause && !pause.moved) pause.until = Math.max(pause.until, performance.now() + REPEAT_MS);
        ev.preventDefault();
        ev.stopImmediatePropagation();
      } else if (!spot.action) {
        // Choosing an order or opening something else is a new start.
        endPauses(false);
      }
    }, true);
  }

  async function handleActionClick(btn, spot) {
    const orderId = btn.getAttribute("data-order-id");
    const action = btn.getAttribute("data-order-action");
    if (!orderId || !action) return;
    const spec = specFor(btn, action);
    if (!spec) return;

    if (busyOrders.has(orderId) || rejectDialogOpen || (global.WaslaConfirm && global.WaslaConfirm.isOpen())) return;

    busyOrders.add(orderId);
    try {
      const decision = await resolveConfirmation(btn, orderId, action, spec);
      if (!decision) return;
      // An answered question leaves the pointer elsewhere, but the keyboard on this order's next step.
      if (!decision.direct) spot = keyPress ? { key: true, x: 0, y: 0, action: controlIdentity(btn), until: 0 } : null;
      if (!spot) {
        await submitAction(btn, orderId, action, spec, decision.reasonId || null);
        return;
      }
      spot.until = Infinity;
      spots.push(spot);
      showPauses();
      try {
        spot.accepted = await submitAction(btn, orderId, action, spec, decision.reasonId || null);
      } finally {
        spot.waiting = spot.accepted === true;
        spot.until = performance.now() + (spot.waiting ? CHANGE_MS : PAUSE_MS);
        showPauses();
      }
    } finally {
      busyOrders.delete(orderId);
    }
  }

  function initActionDelegation() {
    document.addEventListener("click", function (ev) {
      const t = ev.target;
      const btn = t && t.closest ? t.closest("[data-order-action][data-order-id]") : null;
      if (!btn) return;
      if (!btn.closest(orderHosts)) return;
      ev.preventDefault();
      handleActionClick(btn, spotOf(ev, btn));
    });
  }

  O.orderPressPause = { holds: holdsPress };

  // What orders-item-removal.js shares with these actions: one dialog or request for an order at a time, the token, the
  // messages, and how each screen reads an order again.
  O.orderActions = {
    isBusy: function (orderId) { return busyOrders.has(orderId) || rejectDialogOpen; },
    setBusy: function (orderId, busy) { if (busy) busyOrders.add(orderId); else busyOrders.delete(orderId); },
    csrfToken: getCsrfToken,
    toast: function (type, key, options) {
      if (global.WaslaToast && typeof global.WaslaToast[type] === "function") global.WaslaToast[type](localize(key), options);
    },
    beginMutation: function (button) {
      const store = O.opts.pageMode === "liveDisplay" ? O.liveStore : null;
      return store && typeof store.beginMutation === "function" ? store.beginMutation(button) : null;
    },
    readAgain: function (orderId) {
      if (detailPage) return detailPage.refresh();
      if (O.opts.pageMode === "liveDisplay") return O.liveStore ? O.liveStore.requestRefresh() : null;
      return Promise.all([O.table.refreshOrdersTable(), refreshWindow(orderId)]);
    }
  };

  document.addEventListener("DOMContentLoaded", function () {
    initRepeatedPressGuard();
    initActionDelegation();
  });
})(window);
