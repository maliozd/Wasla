// Answers a refund request (WAS-379): the choice for each product in the order's details (_OrderRefundAnswer.cshtml), one
// question with what goes back to the customer, and one request to the server. The server reads the request from the platform
// first and decides; whatever it answers, the order is read again and shows what is true. A choice stays when the details are
// read again meanwhile. Load after orders-actions.js; every sentence comes with the markup.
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

  // The press that opened the question must not also answer it (as in wasla-confirm.js).
  const ARM_MS = 400;
  // The Worker reads every request again within a few minutes; a screen that waits for it looks once a minute.
  const LOOK_AGAIN_MS = 60000;

  /**
   * What the choices mean. items: { name, amount (number or null), answer ("accept", "reject" or null), reason }.
   * missing: null, { what: "choice" } or { what: "reason", name }. kind: "accept", "reject" or "both". amount: what goes
   * back to the customer, null when nothing does or a price is unknown.
   */
  function evaluate(items, sentAgain) {
    const accepted = items.filter(function (i) { return i.answer === "accept"; });
    const rejected = items.filter(function (i) { return i.answer === "reject"; });
    const withoutReason = rejected.filter(function (i) { return !i.reason; })[0];
    let missing = null;
    if (!items.length || accepted.length + rejected.length < items.length) missing = { what: "choice" };
    else if (withoutReason) missing = { what: "reason", name: withoutReason.name };
    const known = !sentAgain && accepted.length > 0 && accepted.every(function (i) { return i.amount !== null; });
    // In hundredths, so the sum of amounts such as 0,1 and 0,2 stays exact.
    const amount = known ? accepted.reduce(function (sum, i) { return sum + Math.round(i.amount * 100); }, 0) / 100 : null;
    return { missing: missing, kind: accepted.length && rejected.length ? "both" : rejected.length ? "reject" : "accept", amount: amount };
  }

  /** The request's body. The amount is the one that was shown, with a point whatever the page's language. */
  function bodyOf(items, note, amount) {
    const body = new URLSearchParams();
    items.forEach(function (i) {
      body.append(i.answer, i.id);
      if (i.answer === "reject") body.append("reasons", i.reason);
    });
    if (note) body.set("note", note);
    if (amount !== null) body.set("amount", amount.toFixed(2));
    return body;
  }

  function attach(global, O) {
    const document = global.document;
    const actions = O.orderActions;
    const dialog = document.querySelector("[data-refund-dialog]");
    const host = dialog ? dialog.querySelector("[data-refund-question-host]") : null;
    if (!host || !global.bootstrap || !global.WaslaConfirm || !global.WaslaRequests) return;

    const money = new Intl.NumberFormat(global.WaslaLocale.withLatinDigits((O.opts && O.opts.displayCulture) || document.documentElement.lang), {
      style: "currency", currency: "TRY", currencyDisplay: "narrowSymbol", minimumFractionDigits: 2, maximumFractionDigits: 2
    });
    /** The choices by request and product, kept while the page is open: { answer, reason }. */
    const choices = new Map();
    const notes = new Map();
    /** The question that is being asked: { form, items, result, reopen, armedAt, sending }; null otherwise. */
    let asked = null;
    let lookAgain = null;
    let stripReads = 0;

    // ---- The choices ------------------------------------------------------------------------------------------------

    function idOf(form) { return form.getAttribute("data-refund-answer"); }

    function formsOf(id) { return document.querySelectorAll("[data-refund-answer=\"" + id + "\"]"); }

    function choiceOf(id, item) {
      const known = choices.get(id) || choices.set(id, new Map()).get(id);
      return known.get(item) || known.set(item, { answer: null, reason: "" }).get(item);
    }

    function readItems(form) {
      return Array.prototype.map.call(form.querySelectorAll("[data-refund-item]"), function (el) {
        const id = el.getAttribute("data-refund-item");
        const choice = choiceOf(idOf(form), id);
        const amount = el.getAttribute("data-amount");
        return { el: el, id: id, name: el.getAttribute("data-name") || "", amount: amount ? Number(amount) : null, answer: choice.answer, reason: choice.reason };
      });
    }

    function evaluateForm(form) {
      return evaluate(readItems(form), form.getAttribute("data-sent-again") === "true");
    }

    /** Writes the kept choices into one copy of the box and into the button that belongs to it. */
    function show(form) {
      readItems(form).forEach(function (item) {
        item.el.querySelectorAll("input[type=\"radio\"]").forEach(function (radio) { radio.checked = radio.value === item.answer; });
        const reason = item.el.querySelector("[data-refund-reason]");
        const select = reason.querySelector("select");
        reason.hidden = item.answer !== "reject";
        select.value = item.reason;
        select.classList.toggle("is-missing", item.answer === "reject" && !item.reason);
      });
      const result = evaluateForm(form);
      const sum = form.querySelector("[data-refund-sum]");
      if (sum) {
        sum.hidden = result.amount === null;
        sum.querySelector("[data-refund-amount]").textContent = result.amount === null ? "" : money.format(result.amount);
      }
      const text = !result.missing ? ""
        : result.missing.what === "choice" ? form.getAttribute("data-text-choice")
        : form.getAttribute("data-text-reason").replace("{0}", result.missing.name);
      document.querySelectorAll("[data-refund-missing=\"" + idOf(form) + "\"]").forEach(function (line) {
        line.textContent = text;
        line.hidden = !text;
      });
      document.querySelectorAll("[data-refund-send=\"" + idOf(form) + "\"]").forEach(function (button) { button.disabled = !!result.missing; });
    }

    function showAll(id) { formsOf(id).forEach(show); }

    /** Details that were read again get the choices back; an answer without a known result is looked at again. */
    function adopt() {
      document.querySelectorAll("[data-refund-answer]:not([data-refund-ready])").forEach(function (form) {
        form.setAttribute("data-refund-ready", "");
        show(form);
      });
      const unclear = document.querySelector(".wasla-refund[data-refund-state=\"AnswerUnclear\"]");
      if (unclear && !lookAgain) {
        lookAgain = global.setTimeout(function () {
          lookAgain = null;
          const still = document.querySelector(".wasla-refund[data-refund-state=\"AnswerUnclear\"]");
          const order = still ? still.closest("[data-order-id]") : null;
          if (order) readAgain(order.getAttribute("data-order-id"));
        }, LOOK_AGAIN_MS);
      }
    }

    document.addEventListener("change", function (ev) {
      const item = ev.target.closest ? ev.target.closest("[data-refund-item]") : null;
      if (!item) return;
      const id = idOf(item.closest("[data-refund-answer]"));
      const choice = choiceOf(id, item.getAttribute("data-refund-item"));
      if (ev.target.matches("input[type=\"radio\"]")) choice.answer = ev.target.value;
      else if (ev.target.matches("select")) choice.reason = ev.target.value;
      showAll(id);
    });

    document.addEventListener("click", function (ev) {
      const target = ev.target.closest ? ev.target : null;
      const all = target && target.closest("[data-refund-all]");
      if (all) {
        const form = all.closest("[data-refund-answer]");
        readItems(form).forEach(function (item) { choiceOf(idOf(form), item.id).answer = all.getAttribute("data-refund-all"); });
        showAll(idOf(form));
      }
      const send = target && target.closest("[data-refund-send]");
      if (send) ask(send);
    });

    // The time ended while the choices were on the screen: the order says so itself.
    document.addEventListener("wasla:refund-over", function (ev) {
      const box = ev.target.closest(".wasla-refund");
      const form = box ? box.querySelector("[data-refund-answer]") : null;
      if (form && !asked) readAgain(form.getAttribute("data-refund-order"));
    });

    // ---- The question -----------------------------------------------------------------------------------------------

    function fill(question, items, result) {
      question.querySelectorAll("[data-refund-when]").forEach(function (el) { if (el.getAttribute("data-refund-when") !== result.kind) el.remove(); });
      question.querySelectorAll("[data-refund-has]").forEach(function (el) {
        if (result.kind !== "both" && el.getAttribute("data-refund-has") !== result.kind) el.remove();
      });
      question.querySelectorAll("[data-refund-list]").forEach(function (list) {
        items.filter(function (i) { return i.answer === list.getAttribute("data-refund-list"); }).forEach(function (item) {
          const line = document.createElement("li");
          const what = document.createElement("span");
          const name = document.createElement("bdi");
          name.textContent = item.name;
          what.appendChild(name);
          if (item.answer === "reject") {
            const reason = document.createElement("small");
            reason.textContent = item.el.querySelector("option[value=\"" + item.reason + "\"]").textContent;
            what.appendChild(reason);
          }
          line.appendChild(what);
          if (item.amount !== null && item.answer === "accept" && result.amount !== null) {
            const price = document.createElement("bdi");
            price.textContent = money.format(item.amount);
            line.appendChild(price);
          }
          list.appendChild(line);
        });
      });
      const known = question.querySelector("[data-refund-known]");
      if (known) {
        (result.amount === null ? known : question.querySelector("[data-refund-not-known]")).remove();
        const total = question.querySelector("[data-refund-total]");
        if (total) total.textContent = money.format(result.amount);
      }
      question.querySelector("[data-refund-confirm]").classList.toggle("is-reject", result.kind === "reject");
    }

    async function ask(button) {
      const id = button.getAttribute("data-refund-send");
      const form = formsOf(id)[0];
      if (!form || asked || global.WaslaConfirm.isOpen()) return;
      const orderId = form.getAttribute("data-refund-order");
      const result = evaluateForm(form);
      if (result.missing || actions.isBusy(orderId)) return;

      // Bootstrap does not stack modals: the Live Screen's order dialog closes first and opens again afterwards.
      const inDialog = button.closest(".modal");
      asked = { id: id, form: form, orderId: orderId, items: readItems(form), result: result, reopen: !!inDialog && !!O.liveDetailModal, armedAt: Infinity, sending: false };
      actions.setBusy(orderId, true);
      const question = form.querySelector("[data-refund-question]").content.cloneNode(true);
      fill(question, asked.items, result);
      if (!await global.WaslaConfirm.whenHidden(inDialog)) return finish(false);
      host.replaceChildren(question);
      const note = host.querySelector("textarea");
      if (note) note.value = notes.get(id) || "";
      asked.armedAt = Date.now() + ARM_MS;
      global.bootstrap.Modal.getOrCreateInstance(dialog).show();
    }

    async function send() {
      const request = asked;
      const button = host.querySelector("[data-refund-confirm]");
      const note = host.querySelector("textarea");
      const token = actions.csrfToken();
      // Until the answer the question stays: closing it could not take the request back.
      request.sending = true;
      host.querySelectorAll("button, textarea").forEach(function (el) { el.disabled = true; });
      const spinner = document.createElement("span");
      spinner.className = "spinner-border spinner-border-sm wasla-action-spinner me-2";
      spinner.setAttribute("aria-hidden", "true");
      const label = Array.prototype.slice.call(button.childNodes);
      button.replaceChildren(spinner, button.getAttribute("data-pending"));
      dialog.focus({ preventScroll: true });
      global.WaslaConfirm.announce(button.getAttribute("data-pending"));

      const headers = { "X-Requested-With": "XMLHttpRequest" };
      if (token) headers.RequestVerificationToken = token;
      const answer = await global.WaslaRequests.send(request.form.getAttribute("data-refund-url"), {
        method: "POST", headers: headers, body: bodyOf(request.items, note ? note.value.trim() : "", request.result.amount)
      });
      request.sending = false;

      if (answer.problem === "offline") {
        // Nothing left: the question stays as it was.
        global.WaslaRequests.showProblem(answer.problem, { change: true, container: host.querySelector(".modal-body") });
        host.querySelectorAll("button, textarea").forEach(function (el) { el.disabled = false; });
        button.replaceChildren.apply(button, label);
        button.focus({ preventScroll: true });
        return;
      }

      const said = answer.response && !answer.problem ? await answer.response.json().catch(function () { return null; }) : null;
      if (!global.WaslaRequests.showProblem(answer.problem, { change: true })) {
        if (said && said.message && said.tone) global.WaslaToast[said.tone](said.message, { key: "refund-answer" });
        else if (answer.response && answer.response.status === 403) global.WaslaToast.error(request.form.getAttribute("data-text-not-allowed"), { key: "refund-answer" });
        else global.WaslaToast.warning(request.form.getAttribute("data-text-unknown"), { key: "refund-answer" });
        // The answer is given or the request is another one: old choices must not wait in a new box. They stay only when the
        // server says that nothing was sent and the request is still the same.
        if (!said || !said.keepsChoices) {
          choices.delete(request.id);
          notes.delete(request.id);
        }
      }
      request.answered = true;
      await global.WaslaConfirm.whenHidden(dialog);
    }

    /** Ends the question and gives the place it was asked from back. */
    async function finish(wasShown) {
      const ended = asked;
      asked = null;
      if (!ended) return;
      actions.setBusy(ended.orderId, false);
      if (!wasShown) return;
      host.replaceChildren();
      if (ended.reopen) O.liveDetailModal.open(ended.orderId);
      if (ended.answered) await readAgain(ended.orderId);
      if (ended.reopen) return;
      const shown = function (el) { return !el.disabled && el.getClientRects().length > 0; };
      const target = Array.prototype.find.call(document.querySelectorAll("[data-refund-send=\"" + ended.id + "\"]"), shown)
        || (O.orderWindow && O.orderWindow.focusTarget())
        || Array.prototype.find.call(document.querySelectorAll("[data-od-heading]"), shown);
      if (target) target.focus({ preventScroll: true });
    }

    dialog.addEventListener("shown.bs.modal", function () {
      if (!asked) return;
      host.querySelector(".modal-footer [data-bs-dismiss=\"modal\"]").focus({ preventScroll: true });
    });
    dialog.addEventListener("hide.bs.modal", function (ev) { if (asked && asked.sending) ev.preventDefault(); });
    dialog.addEventListener("hidden.bs.modal", function () { finish(true); });
    // A held key presses the button again and again.
    dialog.addEventListener("keydown", function (ev) { if (ev.repeat && ev.key === "Enter") ev.preventDefault(); });
    host.addEventListener("input", function (ev) { if (asked && ev.target.matches("textarea")) notes.set(asked.id, ev.target.value); });
    host.addEventListener("submit", function (ev) {
      ev.preventDefault();
      if (asked && !asked.sending && !asked.answered && Date.now() >= asked.armedAt) send();
    });

    // ---- Reading again ---------------------------------------------------------------------------------------------

    function readAgain(orderId) {
      // The Live Screen's dialog and Focus panel read the order again; its snapshot has the notices.
      document.dispatchEvent(new CustomEvent("wasla:order-action-completed", { detail: { orderId: orderId, action: "refund-answer" } }));
      return Promise.all([actions.readAgain(orderId), readStrip()]);
    }

    // The waiting requests above the Orders list.
    async function readStrip() {
      const strip = document.querySelector("[data-refund-host]");
      if (!strip) return;
      stripReads += 1;
      const read = stripReads;
      const answer = await global.WaslaRequests.send("/orders/refunds", { headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store" });
      if (answer.problem || !answer.response.ok) return;
      const html = await answer.response.text();
      if (read === stripReads) strip.innerHTML = html;
    }

    new global.MutationObserver(adopt).observe(document.body, { childList: true, subtree: true });
    adopt();
  }

  return { evaluate: evaluate, bodyOf: bodyOf, attach: attach };
});
