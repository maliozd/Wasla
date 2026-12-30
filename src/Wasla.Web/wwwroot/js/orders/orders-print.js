// Manual receipt printing. Posts to the existing Orders print endpoint, which queues a job on the
// Print Bridge pipeline. Success means "queued", never "printed on paper".
// The clicked button goes to queued at once. Later PrintJob transitions (Printing, Printed, Failed) reach the open
// panel through orders-print-status.js, which reads the server state again (docs/architecture/realtime.md).
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O) return;

  const inFlight = {};
  const settled = {};
  // Orders whose reprint confirmation is open: a second activation does not ask twice.
  const confirming = {};

  function localize(key) {
    return (typeof O.getMessage === "function" ? O.getMessage(key) : null) || key;
  }

  function getCsrfToken() {
    const input = document.querySelector("input[name=\"__RequestVerificationToken\"]");
    return input ? input.value : null;
  }

  function buildUrl(orderId) {
    const template = O.opts.orderPrintUrl || "/orders/{id}/print";
    return template.replace("{id}", encodeURIComponent(orderId));
  }

  // Every print toast shows a receipt (WAS-351): "receiptx" when nothing was queued, the info tone when a receipt waits
  // in the queue (queued is never "printed").
  function toast(message, type, icon, tone) {
    if (global.WaslaToast) {
      const fn = global.WaslaToast[type];
      if (typeof fn === "function") {
        fn(message, { key: "order-print", icon: icon || "receipt", tone: tone });
        return;
      }
    }
    if (typeof O.showMessage === "function") O.showMessage(message, type);
  }

  function setLabel(btn, text) {
    const span = btn.querySelector("[data-print-label]");
    if (span) span.textContent = text;
    else btn.textContent = text;
  }

  /** Server state decides the button; the client never guesses that a receipt was physically printed. */
  function applyQueuedState(btn) {
    btn.setAttribute("data-print-mode", "queued");
    btn.disabled = true;
    setLabel(btn, btn.getAttribute("data-label-queued") || localize("orderPrintInQueue"));
    // The previous receipt's outcome no longer describes what is shown.
    const root = btn.closest ? btn.closest("[data-print-action-for]") : null;
    const outcome = root ? root.querySelector("[data-print-outcome]") : null;
    if (outcome) {
      outcome.setAttribute("data-print-outcome", "none");
      if (outcome.textContent !== "") outcome.textContent = "";
    }
  }

  function restore(btn, mode) {
    btn.setAttribute("data-print-mode", mode);
    btn.disabled = false;
    setLabel(
      btn,
      mode === "reprint"
        ? (btn.getAttribute("data-label-reprint") || localize("orderPrintReprint"))
        : (btn.getAttribute("data-label-print") || localize("orderPrintAction")));
  }

  /** A reprint requests another physical copy, so it always asks. A first print does not. */
  async function confirmReprint(btn, orderId) {
    if (!global.WaslaConfirm || confirming[orderId]) return false;
    confirming[orderId] = true;
    try {
      const scope = btn.closest("[data-order-id]");
      return await global.WaslaConfirm.ask({
        title: btn.getAttribute("data-confirm-reprint") || localize("orderPrintConfirmReprint"),
        body: btn.getAttribute("data-confirm-reprint-message") || "",
        identity: {
          platform: scope ? scope.querySelector(".platform-badge") : null,
          primary: btn.getAttribute("data-order-code") || "",
          codes: btn.getAttribute("data-order-platform-codes") || "",
          detail: btn.getAttribute("data-order-total") || ""
        },
        confirmLabel: btn.getAttribute("data-label-reprint") || localize("orderPrintReprint"),
        confirmClass: "btn-primary",
        initialFocus: "cancel",
        trigger: btn,
        focusFallback: function () {
          return document.querySelector("[data-order-detail=\"" + orderId + "\"]")
            || document.getElementById("ordersLiveScreenHost")
            || (O.orderWindow ? O.orderWindow.focusTarget() : null);
        },
        closeFirst: btn.closest(".modal")
      });
    } finally {
      delete confirming[orderId];
    }
  }

  async function submit(btn, orderId) {
    const previousMode = btn.getAttribute("data-print-mode") || "print";

    const reprint = previousMode === "reprint";

    if (reprint && !await confirmReprint(btn, orderId)) return;

    inFlight[orderId] = true;
    btn.disabled = true;

    try {
      const token = getCsrfToken();
      const headers = { "X-Requested-With": "XMLHttpRequest" };
      if (token) headers["RequestVerificationToken"] = token;
      // Says the operator confirmed another copy. Without it the server never creates one.
      if (reprint) headers["Content-Type"] = "application/x-www-form-urlencoded";

      const resp = await fetch(buildUrl(orderId), {
        method: "POST",
        headers: headers,
        body: reprint ? "reprintConfirmed=true" : undefined
      });

      let payload = null;
      try {
        payload = await resp.json();
      } catch (_) { /* non-JSON error page */ }

      const message = (payload && payload.message) ? String(payload.message) : null;

      // A redirect is the sign-in page answering for an ended session, not this endpoint.
      if (resp.ok && !resp.redirected) {
        toast(message || localize("orderPrintQueued"), "success", "receipt", "info");
        applyQueuedState(btn);
        return;
      }

      // 409: a receipt is already Pending/Printing for this order; no second job was created.
      if (resp.status === 409) {
        toast(message || localize("orderPrintAlreadyQueued"), "warning", "receipt", "info");
        applyQueuedState(btn);
        return;
      }

      // 412: this button still offered a first print, but a receipt has finished since. Nothing was created; the read
      // below shows Reprint, which asks.
      if (resp.status === 412) {
        toast(message || localize("orderPrintFailed"), "warning", "receiptx");
        restore(btn, "reprint");
        return;
      }

      // A timeout or server error is not proof of failure: the job may be queued. The read below shows what the server has.
      if (resp.redirected || resp.status >= 500 || resp.status === 408) toast(localize("orderPrintUnverified"), "warning");
      else toast(message || localize("orderPrintFailed"), "error", "receiptx");
      restore(btn, previousMode);
    } catch (error) {
      toast(localize("orderPrintUnverified"), "warning");
      restore(btn, previousMode);
      if (O.isDebugEnabled()) O.debugWarn("manual order print failed", error);
    } finally {
      delete inFlight[orderId];
      settled[orderId] = (settled[orderId] || 0) + 1;
      // Read the server's state now that this submit is settled (a live notification may have been held back).
      if (O.printStatus && typeof O.printStatus.refresh === "function") O.printStatus.refresh(orderId);
    }
  }

  function init() {
    // Registered once on document: detail markup is re-fetched on every modal open and the Live
    // Screen host re-renders on every poll, so per-button listeners would accumulate.
    document.addEventListener("click", function (ev) {
      const target = ev.target;
      const btn = target && target.closest ? target.closest("[data-order-print]") : null;
      if (!btn) return;

      const orderId = btn.getAttribute("data-order-print");
      if (!orderId) return;

      ev.preventDefault();

      if (btn.disabled || inFlight[orderId] || confirming[orderId]) return;
      submit(btn, orderId);
    });
  }

  O.print = {
    submit: submit,
    /** A manual print of this order is being submitted; status refreshes wait for it. */
    isBusy: function (orderId) { return !!inFlight[orderId]; },
    /** How many manual print submits of this order have finished; a status read started before one is not shown. */
    submitGeneration: function (orderId) { return settled[orderId] || 0; }
  };

  document.addEventListener("DOMContentLoaded", init);
})(window);
