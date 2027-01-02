// Takes a sold-out product out of an order (WAS-375): one dialog for the Live Screen's dialog and Focus view, the side window
// of the Orders list and the order page. Its content (_OrderItemRemovalDialog.cshtml) is read from the server each time, with
// the order's lines as they are and every sentence it shows. This script moves between its two steps and sends the choice.
// It also sends the one step that the notice above the products offers (_OrderItemChange.cshtml): the last request again, or
// telling the platform about the order. It changes nothing on the screen itself: the platform decides, and the order is read again. Load after orders-actions.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  const O = root && root.WaslaOrders;
  if (O && O.orderActions && typeof root.document !== "undefined") {
    root.document.addEventListener("DOMContentLoaded", function () { api.attach(root, O); });
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /**
   * Without an answer from the platform the server looks at the order for a while (OrderItemRemovals). The dialog does not
   * keep the kitchen that long: it closes, the order shows that it is being checked, and the result follows as a message.
   */
  const DIALOG_WAITS_MS = 8000;

  /**
   * What the chosen units of a line cost: the whole line as it stands in the order, or so many times one of its units. In
   * hundredths, so the sum of amounts such as 0,1 and 0,2 stays exact.
   */
  function centsOf(line) {
    return line.units >= line.quantity ? Math.round(line.linePrice * 100) : Math.round(line.unitPrice * 100) * line.units;
  }

  /**
   * What the choice means. lines: { quantity, linePrice, unitPrice, picked, units } in the order of the dialog, units 0 while
   * no number is chosen for a picked line of several. problem: "nothing", "count", "last" (nothing would be left) or null.
   */
  function evaluate(lines) {
    const picked = lines.filter(function (l) { return l.picked; });
    const units = picked.reduce(function (sum, l) { return sum + l.units; }, 0);
    const all = lines.reduce(function (sum, l) { return sum + l.quantity; }, 0);
    let problem = null;
    if (!picked.length) problem = "nothing";
    else if (picked.some(function (l) { return !l.units; })) problem = "count";
    else if (units >= all) problem = "last";
    const amount = picked.reduce(function (sum, l) { return sum + centsOf(l); }, 0) / 100;
    return { problem: problem, units: units, amount: amount };
  }

  function attach(global, O) {
    const document = global.document;
    const actions = O.orderActions;
    const dialog = document.querySelector("[data-order-removal-dialog]");
    const host = dialog ? dialog.querySelector("[data-removal-host]") : null;
    if (!host || !global.bootstrap || !global.WaslaConfirm) return;

    const money = new Intl.NumberFormat(global.WaslaLocale.withLatinDigits((O.opts && O.opts.displayCulture) || document.documentElement.lang), {
      style: "currency", currency: "TRY", currencyDisplay: "narrowSymbol", minimumFractionDigits: 2, maximumFractionDigits: 2
    });
    /** The order whose dialog is being opened, open or being sent; null otherwise. */
    let current = null;

    function form() { return host.querySelector("[data-removal-form]"); }

    function readLines() {
      return Array.prototype.map.call(form().querySelectorAll("[data-removal-line]"), function (el) {
        const quantity = Number(el.getAttribute("data-quantity"));
        // Without a number to choose the line goes as a whole.
        const counted = el.querySelector("[data-removal-count]");
        // A product that cannot be taken out has no box.
        const pick = el.querySelector("[data-removal-pick]");
        const chosen = counted ? counted.querySelector("input:checked") : null;
        return {
          el: el,
          line: Number(el.getAttribute("data-removal-line")),
          name: el.getAttribute("data-name") || "",
          quantity: quantity,
          linePrice: Number(el.getAttribute("data-line-price")),
          unitPrice: Number(el.getAttribute("data-unit-price")),
          picked: !!pick && pick.checked,
          units: counted ? (chosen ? Number(chosen.value) : 0) : quantity,
          needsCall: el.getAttribute("data-needs-call") === "true",
          wantsCancel: el.getAttribute("data-wants-cancel") === "true"
        };
      });
    }

    /** A chosen product goes only after somebody has said that they spoke to the customer. The server asks for it too. */
    function awaitsCall(lines) {
      const called = form().querySelector("[data-removal-called]");
      return lines.some(function (l) { return l.picked && l.needsCall; }) && !(called && called.checked);
    }

    function showError(name) {
      form().querySelectorAll("[data-removal-error]").forEach(function (el) { el.hidden = el.getAttribute("data-removal-error") !== name; });
    }

    function syncChoice() {
      const lines = readLines();
      lines.forEach(function (l) {
        l.el.classList.toggle("is-picked", l.picked);
        const count = l.el.querySelector("[data-removal-count]");
        if (count) count.hidden = !l.picked;
      });
      // Choosing every product is a rejection of the order, which has a dialog of its own.
      const last = evaluate(lines).problem === "last";
      showError(last ? "last" : null);
      syncCall(lines, last);
      const next = form().querySelector("[data-removal-continue]");
      next.hidden = last;
      next.disabled = awaitsCall(lines);
      const reject = form().querySelector("[data-removal-reject]");
      if (reject) reject.hidden = !last;
    }

    /**
     * The box with the customer's phone and the tick. The tick is about the products that were chosen when it was set, so
     * another choice clears it. The box stands below the products: when it opens it is brought into view.
     */
    function syncCall(lines, last) {
      const call = form().querySelector("[data-removal-call]");
      if (!call) return;
      const about = lines.filter(function (l) { return l.picked && l.needsCall; }).map(function (l) { return l.line; }).join();
      if (call.getAttribute("data-about") !== about) {
        call.setAttribute("data-about", about);
        call.querySelector("[data-removal-called]").checked = false;
      }
      call.querySelector("[data-removal-whole-order]").hidden = !lines.some(function (l) { return l.picked && l.wantsCancel; });
      const wasHidden = call.hidden;
      call.hidden = last || !about;
      if (wasHidden && !call.hidden) call.scrollIntoView({ block: "nearest" });
    }

    function showStep(name) {
      form().querySelectorAll("[data-removal-step]").forEach(function (el) { el.hidden = el.getAttribute("data-removal-step") !== name; });
      form().setAttribute("data-step", name);
      host.querySelector("#orderItemRemovalTitle").focus();
    }

    function showConfirm(lines) {
      const out = form().querySelector("[data-removal-out]");
      const part = out.getAttribute("data-part");
      out.textContent = "";
      lines.filter(function (l) { return l.picked; }).forEach(function (l) {
        const li = document.createElement("li");
        const qty = document.createElement("bdi");
        qty.className = "wasla-removal__qty";
        qty.dir = "ltr";
        qty.textContent = l.units + "×";
        const text = document.createElement("span");
        text.className = "wasla-removal__text wasla-od";
        const name = document.createElement("span");
        name.className = "wasla-removal__name";
        name.dir = "auto";
        name.textContent = l.name;
        text.appendChild(name);
        // The same product can be in the order twice: its note says which one goes.
        const note = l.el.querySelector("[data-removal-item-note]");
        if (note) text.appendChild(note.cloneNode(true));
        if (l.units < l.quantity) {
          const small = document.createElement("small");
          small.textContent = part.replace("{0}", l.quantity).replace("{1}", l.units).replace("{2}", l.quantity - l.units);
          text.appendChild(small);
        }
        li.appendChild(qty);
        li.appendChild(text);
        // Left out where a line alone does not say what goes with it.
        if (l.el.getAttribute("data-line-price")) {
          const price = document.createElement("span");
          price.className = "wasla-removal__price";
          price.textContent = "\u2212" + money.format(centsOf(l) / 100);
          li.appendChild(price);
        }
        out.appendChild(li);
      });
      const total = form().querySelector("[data-removal-new-total]");
      if (total) total.textContent = money.format(Number(form().getAttribute("data-total")) - evaluate(lines).amount);
      showStep("confirm");
    }

    function submit() {
      if (form().getAttribute("data-choice") === "none") return;
      const lines = readLines();
      const problem = evaluate(lines).problem;
      if (!problem && awaitsCall(lines)) return;
      if (form().getAttribute("data-step") === "confirm") {
        if (!problem) send(lines);
        return;
      }
      if (!problem) {
        showConfirm(lines);
        return;
      }
      showError(problem);
      const field = problem === "count"
        ? lines.filter(function (l) { return l.picked && !l.units; })[0].el.querySelector("[data-removal-count] input")
        : form().querySelector("[data-removal-pick]");
      if (field) field.focus();
    }

    async function send(lines) {
      const request = current;
      const button = form().querySelector("[data-removal-confirm]");
      const body = new URLSearchParams();
      body.set("itemsToken", form().querySelector("[name=\"itemsToken\"]").value);
      lines.filter(function (l) { return l.picked; }).forEach(function (l) {
        body.append("lines", String(l.line));
        body.append("quantities", String(l.units));
      });
      const called = form().querySelector("[data-removal-called]");
      if (called && called.checked) body.set("customerAgreed", "true");
      // Until the answer the dialog stays: closing it could not take the request back.
      request.sending = true;
      form().querySelectorAll("button").forEach(function (el) { el.disabled = true; });
      const spinner = document.createElement("span");
      spinner.className = "spinner-border spinner-border-sm me-1";
      spinner.setAttribute("aria-hidden", "true");
      button.replaceChildren(spinner, button.getAttribute("data-pending"));
      global.WaslaConfirm.announce(button.getAttribute("data-pending"));
      const endMutation = actions.beginMutation(button);
      let left = false;
      function release() {
        if (typeof endMutation === "function") endMutation();
        request.sending = false;
      }
      const timer = global.setTimeout(function () {
        left = true;
        release();
        close();
        actions.readAgain(request.orderId);
      }, DIALOG_WAITS_MS);
      const shown = await post(url(request.orderId), body);
      global.clearTimeout(timer);
      if (!left) release();
      actions.toast(shown.type, shown.key, { key: "order-item-removal" });
      if (!left) await close();
      await actions.readAgain(request.orderId);
    }

    /** What to say when this session may not do it (any more); null for every other answer. */
    function deniedKey(response) {
      return response.status === 401 ? "ordersActionSessionExpired" : response.status === 403 ? "ordersActionNotAllowed" : null;
    }

    /** Sends one request and resolves with the message to show; it never fails. */
    async function post(address, body) {
      try {
        const headers = { "X-Requested-With": "XMLHttpRequest" };
        const token = actions.csrfToken();
        if (token) headers["RequestVerificationToken"] = token;
        const response = await global.fetch(address, { method: "POST", headers: headers, body: body });
        const payload = await response.json().catch(function () { return null; });
        const key = payload && payload.message ? String(payload.message) : null;
        // A redirect is the sign-in page answering for an ended session.
        if (response.redirected || response.status >= 500 || response.status === 408) return { type: "warning", key: "ordersActionUnverified" };
        if (response.ok) return { type: key === "ordersItemsWaiting" ? "warning" : "success", key: key || "ordersItemsRemoved" };
        if (deniedKey(response)) return { type: "error", key: deniedKey(response) };
        return { type: key === "ordersItemsUnconfirmed" || key === "ordersItemsWaiting" ? "warning" : "error", key: key || "ordersOrderActionFailed" };
      } catch (_) {
        // No answer from Wasla: whether the platform was asked shows on the order itself.
        return { type: "warning", key: "ordersActionUnverified" };
      }
    }

    /**
     * The step of the notice. The screen goes on reading meanwhile, because the answer can take long, so the notice may be
     * drawn again before it.
     */
    async function sendStep(button) {
      const orderId = button.getAttribute("data-order-id");
      if (actions.isBusy(orderId)) return;
      actions.setBusy(orderId, true);
      button.disabled = true;
      const icon = button.querySelector(".bi");
      if (icon) icon.className = "spinner-border spinner-border-sm";
      const shown = await post("/orders/" + encodeURIComponent(orderId) + (button.getAttribute("data-order-item-step") === "tell" ? "/tell-platform" : "/remove-items/retry"));
      actions.setBusy(orderId, false);
      actions.toast(shown.type, shown.key, { key: "order-item-removal" });
      await actions.readAgain(orderId);
      if (button.isConnected) {
        button.disabled = false;
        if (icon) icon.className = "bi " + (button.getAttribute("data-order-item-step") === "tell" ? "bi-send" : "bi-arrow-clockwise");
      }
    }

    function url(orderId) { return "/orders/" + encodeURIComponent(orderId) + "/remove-items"; }

    function close() { return global.WaslaConfirm.whenHidden(dialog); }

    async function open(button) {
      const orderId = button.getAttribute("data-order-remove-items");
      if (current || actions.isBusy(orderId) || global.WaslaConfirm.isOpen()) return;
      // Bootstrap does not stack modals: the Live Screen's order dialog closes first and opens again afterwards.
      const inDialog = button.closest(".modal");
      current = { orderId: orderId, button: button, reopen: !!inDialog && !!O.liveDetailModal, sending: false, rejecting: false };
      actions.setBusy(orderId, true);
      button.disabled = true;
      try {
        const response = await global.fetch(url(orderId), { headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store" });
        const isPage = response.ok && !response.redirected;
        if (!isPage) {
          // A redirect is the sign-in page answering for an ended session, and nothing was sent that could have an effect.
          const denied = response.redirected ? "ordersActionSessionExpired" : deniedKey(response);
          const payload = await response.json().catch(function () { return null; });
          actions.toast("error", denied || (payload && payload.message ? String(payload.message) : "ordersItemsDialogFailed"), { key: "order-item-removal" });
          finish(false);
          if (!denied) await actions.readAgain(orderId);
          return;
        }
        const html = await response.text();
        if (!await global.WaslaConfirm.whenHidden(inDialog)) return finish(false);
        host.innerHTML = html;
        form().setAttribute("data-step", "choose");
        global.bootstrap.Modal.getOrCreateInstance(dialog).show();
      } catch (_) {
        actions.toast("error", "ordersItemsDialogFailed", { key: "order-item-removal" });
        finish(false);
      } finally {
        button.disabled = false;
      }
    }

    /** Ends the dialog's hold on the order and gives the place it was opened from back. */
    function finish(wasShown) {
      const ended = current;
      current = null;
      if (!ended) return;
      actions.setBusy(ended.orderId, false);
      if (!wasShown) return;
      host.innerHTML = "";
      if (ended.rejecting) {
        const reject = document.querySelector("[data-order-action=\"reject\"][data-order-id=\"" + ended.orderId + "\"]");
        if (reject) reject.click();
        return;
      }
      if (ended.reopen) O.liveDetailModal.open(ended.orderId);
      else {
        // The screen behind may have been drawn again since.
        const button = ended.button.isConnected ? ended.button : document.querySelector("[data-order-remove-items=\"" + ended.orderId + "\"]");
        if (button) button.focus({ preventScroll: true });
      }
    }

    document.addEventListener("click", function (ev) {
      const button = ev.target.closest ? ev.target.closest("[data-order-remove-items]") : null;
      if (button) open(button);
      const step = ev.target.closest ? ev.target.closest("[data-order-item-step]") : null;
      if (step) sendStep(step);
    });
    host.addEventListener("change", syncChoice);
    host.addEventListener("submit", function (ev) {
      ev.preventDefault();
      if (current && !current.sending) submit();
    });
    host.addEventListener("click", function (ev) {
      if (!current || current.sending) return;
      if (ev.target.closest("[data-removal-back]")) showStep("choose");
      if (ev.target.closest("[data-removal-reject]")) {
        current.rejecting = true;
        close();
      }
    });
    dialog.addEventListener("hide.bs.modal", function (ev) { if (current && current.sending) ev.preventDefault(); });
    dialog.addEventListener("shown.bs.modal", function () {
      const first = host.querySelector("[data-removal-pick]") || host.querySelector("#orderItemRemovalTitle");
      if (first) first.focus();
    });
    dialog.addEventListener("hidden.bs.modal", function () { finish(true); });
  }

  return { evaluate: evaluate, attach: attach };
});
