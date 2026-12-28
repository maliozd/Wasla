// The courier steps in an order's details (WAS-384, _OrderDelivery.cshtml), on the order page and in the side window: taking the
// package back, leaving again, not delivered with a reason, and closing the order. Each button carries its address and
// its texts. A step with a question asks it first; the server decides, and the details are read again after every answer.
// Load after orders-detail-page.js or orders-window.js.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O) return;

  const doc = global.document;
  let running = false;
  let noticeReads = 0;

  function send(button) {
    const data = new FormData();
    const token = doc.querySelector("[name='__RequestVerificationToken']");
    data.set("__RequestVerificationToken", token ? token.value : "");
    if (button.hasAttribute("data-courier-id")) data.set("courierId", button.getAttribute("data-courier-id"));
    if (button.hasAttribute("data-reason")) data.set("reason", button.getAttribute("data-reason"));
    return global.WaslaRequests.send(button.getAttribute("data-delivery-step"), {
      method: "POST", body: data, headers: { "X-Requested-With": "XMLHttpRequest" }
    });
  }

  function readAgain(orderId) {
    if (O.detailPage) return O.detailPage.refresh();
    const reads = [];
    if (O.table && typeof O.table.refreshOrdersTable === "function") reads.push(O.table.refreshOrdersTable());
    if (O.orderWindow) reads.push(O.orderWindow.refresh(orderId));
    reads.push(readNotice());
    return Promise.all(reads);
  }

  // The undelivered orders above the Orders list: a step here, or the order's own, may have ended one.
  async function readNotice() {
    const host = doc.querySelector("[data-undelivered-host]");
    if (!host) return;
    noticeReads += 1;
    const read = noticeReads;
    const result = await global.WaslaRequests.send("/orders/undelivered", { headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store" });
    if (result.problem || !result.response.ok) return;
    const html = await result.response.text();
    if (read === noticeReads) host.innerHTML = html;
  }

  doc.addEventListener("wasla:order-action-completed", readNotice);

  function focusHeading() {
    const inWindow = O.orderWindow ? O.orderWindow.focusTarget() : null;
    if (inWindow) return inWindow;
    return Array.prototype.find.call(doc.querySelectorAll("[data-od-heading]"), function (el) { return el.offsetParent !== null; }) || null;
  }

  // Resolves once the details show what is now true. Without an answer the step may still have been taken.
  async function take(button) {
    const section = button.closest("[data-order-delivery]");
    const texts = section.querySelector("[data-delivery-texts]");
    const orderId = section.getAttribute("data-delivery-order");
    const result = await send(button);
    if (global.WaslaRequests.showProblem(result.problem, { change: true })) return;
    const answer = result.response ? await result.response.json().catch(function () { return null; }) : null;
    if (answer && answer.message) global.WaslaToast[answer.tone === "success" ? "success" : "error"](answer.message);
    else if (result.response && global.WaslaRequests.isRefusal(result.response)) global.WaslaToast.error(texts.getAttribute("data-failed"));
    else global.WaslaToast.warning(texts.getAttribute("data-unknown"));
    await readAgain(orderId);
  }

  doc.addEventListener("click", async function (event) {
    const button = event.target && event.target.closest ? event.target.closest("[data-delivery-step]") : null;
    if (!button || running) return;
    const texts = button.closest("[data-order-delivery]").querySelector("[data-delivery-texts]");
    running = true;
    try {
      if (!button.hasAttribute("data-title")) {
        button.setAttribute("aria-disabled", "true");
        await take(button);
        // The button is gone with the package, and the focus with it.
        if (doc.activeElement === doc.body) { const heading = focusHeading(); if (heading) heading.focus({ preventScroll: true }); }
        return;
      }
      await global.WaslaConfirm.run({
        title: button.getAttribute("data-title"),
        body: button.getAttribute("data-body"),
        identity: { primary: texts.getAttribute("data-order-code") },
        confirmLabel: button.getAttribute("data-accept") || button.textContent.trim(),
        pendingLabel: texts.getAttribute("data-working"),
        confirmClass: button.hasAttribute("data-danger") ? "btn-danger" : "btn-primary",
        initialFocus: button.hasAttribute("data-danger") ? "cancel" : "confirm",
        trigger: button.closest(".dropdown") ? button.closest(".dropdown").querySelector("[data-delivery-undelivered]") : button,
        focusFallback: focusHeading,
        action: async function () { await take(button); return { close: true }; }
      });
    } finally {
      button.removeAttribute("aria-disabled");
      running = false;
    }
  });
})(window);
