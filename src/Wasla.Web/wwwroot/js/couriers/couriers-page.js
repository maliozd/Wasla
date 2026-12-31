// Deliveries → Couriers (WAS-381): adding a courier, showing their connection code until a phone uses it, a new code,
// cutting a phone's access and removing a courier. The server decides everything; the list is read again after a change.
(function () {
  "use strict";

  const root = document.querySelector("[data-couriers]");
  const options = window.waslaCouriersOptions;
  if (!root || !options) return;

  const POLL_MS = 3000;
  const messages = options.messages;
  const list = root.querySelector("[data-couriers-list]");
  const addButton = root.querySelector("[data-courier-add]");
  const dialog = root.querySelector("[data-courier-dialog]");
  const title = dialog.querySelector("[data-courier-title]");
  const form = dialog.querySelector("form[data-courier-step='add']");
  const codeStep = dialog.querySelector("[data-courier-step='code']");
  const newCodeButton = dialog.querySelector("[data-courier-new-code]");
  const qrImage = dialog.querySelector("[data-courier-qr-image]");
  const digits = dialog.querySelector("[data-courier-digits]");
  const modal = window.bootstrap.Modal.getOrCreateInstance(dialog);

  // The code on the screen, or null. A timer or an answer that belongs to an earlier one changes nothing.
  let shown = null;
  let changed = false;
  let returnTo = null;

  function post(url, body) {
    const data = body || new FormData();
    data.set("__RequestVerificationToken", root.querySelector("[name='__RequestVerificationToken']").value);
    return window.WaslaRequests.send(url, { method: "POST", body: data, headers: { "X-Requested-With": "XMLHttpRequest" } })
      .then(async function (result) {
        if (result.problem) return result;
        // Every courier address answers 404 once the package is closed; the page is then no longer there either.
        if (result.response.status === 404) { window.location.reload(); return new Promise(function () { }); }
        const answer = await result.response.json().catch(function () { return null; });
        return { ok: result.response.ok && !!answer, refused: window.WaslaRequests.isRefusal(result.response), answer: answer };
      });
  }

  // What to say about a request that did not do its work. Without an answer it may still have been carried out.
  function failureText(result) {
    if (result.answer && result.answer.message) return result.answer.message;
    return result.refused ? messages.failed : messages.unknown;
  }

  async function refreshList() {
    const result = await window.WaslaRequests.send(options.listUrl, { headers: { "X-Requested-With": "XMLHttpRequest" } });
    if (result.problem) { window.WaslaRequests.showProblem(result.problem); return; }
    if (result.response.status === 404) { window.location.reload(); return; }
    if (result.response.ok) list.innerHTML = await result.response.text();
  }

  function show(step, heading, focus) {
    dialog.querySelectorAll("[data-courier-step]").forEach(function (el) { el.hidden = el.getAttribute("data-courier-step") !== step; });
    dialog.querySelector("[data-courier-dialog-size]").classList.toggle("is-wide", step === "code");
    title.textContent = heading;
    alertIn(null);
    if (dialog.classList.contains("show")) (focus || title).focus({ preventScroll: true });
  }

  function alertIn(text) {
    dialog.querySelectorAll("[data-courier-alert]").forEach(function (el) {
      el.hidden = !text || el.closest("[data-courier-step]").hidden;
      el.textContent = el.hidden ? "" : text;
    });
  }

  function fieldError(name, text) {
    const input = dialog.querySelector("[data-courier-field='" + name + "']");
    input.classList.toggle("is-invalid", !!text);
    if (text) input.setAttribute("aria-invalid", "true"); else input.removeAttribute("aria-invalid");
    dialog.querySelector("[data-courier-error='" + name + "']").textContent = text || "";
    return input;
  }

  function busy(button, value) {
    if (value) button.setAttribute("aria-disabled", "true"); else button.removeAttribute("aria-disabled");
  }

  function isBusy(button) { return button.getAttribute("aria-disabled") === "true"; }

  function openAdd() {
    form.reset();
    fieldError("name");
    fieldError("phoneNumber");
    forgetCode();
    const name = dialog.querySelector("[data-courier-field='name']");
    show("add", title.getAttribute("data-title-add"), name);
    modal.show();
  }

  function openCode(code, keepsOldPhone) {
    forgetCode();
    shown = code;
    changed = true;
    qrImage.src = code.qrImage;
    digits.textContent = code.digits.slice(0, 3) + " " + code.digits.slice(3);
    dialog.querySelector("[data-courier-keeps]").hidden = !keepsOldPhone;
    shown.keepsOldPhone = keepsOldPhone;
    show("code", code.title);
    modal.show();
    watch(code);
  }

  function forgetCode() {
    shown = null;
    qrImage.removeAttribute("src");
    digits.textContent = "";
    setEnded(false);
  }

  function setEnded(value) {
    codeStep.querySelector(".wasla-couriers-code").classList.toggle("is-ended", value);
    dialog.querySelector("[data-courier-ended]").hidden = !value;
  }

  // Asks until this code was used or ended. A failed question is asked again; it says nothing about the code.
  function watch(code) {
    window.setTimeout(async function () {
      if (shown !== code) return;
      if (!document.hidden) {
        const url = options.url + "/" + code.courierId + "/code/" + code.codeId;
        const result = await window.WaslaRequests.send(url, { headers: { "X-Requested-With": "XMLHttpRequest" } });
        if (shown !== code) return;
        if (result.problem === "signedOut") { window.WaslaRequests.showProblem("signedOut", { container: codeStep.querySelector(".modal-body") }); return; }
        const answer = result.response && result.response.ok ? await result.response.json().catch(function () { return null; }) : null;
        if (shown !== code) return;
        if (answer && answer.state === "Used") {
          forgetCode();
          show("connected", code.connectedTitle);
          return;
        }
        if (answer && answer.state === "Ended") { setEnded(true); return; }
      }
      watch(code);
    }, POLL_MS);
  }

  async function requestCode(courierId, keepsOldPhone, button) {
    if (isBusy(button)) return;
    busy(button, true);
    const result = await post(options.url + "/" + courierId + "/code");
    busy(button, false);
    if (result.ok) { openCode(result.answer, keepsOldPhone); return; }
    const inDialog = dialog.classList.contains("show");
    if (window.WaslaRequests.showProblem(result.problem, { change: true, container: inDialog ? codeStep.querySelector(".modal-body") : null })) return;
    if (inDialog) alertIn(failureText(result)); else window.WaslaToast.error(failureText(result));
    refreshList();
  }

  function confirmChange(row, trigger, path, texts) {
    window.WaslaConfirm.run({
      title: texts.title,
      body: texts.body,
      hint: texts.hint,
      identity: { primary: row.getAttribute("data-courier-name") },
      confirmLabel: texts.action,
      pendingLabel: messages.working,
      confirmClass: "btn-danger",
      initialFocus: "cancel",
      trigger: trigger,
      focusFallback: function () { return addButton; },
      action: async function () {
        const result = await post(options.url + "/" + row.getAttribute("data-courier") + path);
        if (window.WaslaRequests.showProblem(result.problem, { change: true })) return { close: true };
        await refreshList();
        if (!result.ok) return { notice: failureText(result), tone: result.refused ? "danger" : "warning", hideBody: true };
        window.WaslaToast.success(result.answer.message);
        return { close: true };
      }
    });
  }

  function removalHint(row) {
    const waiting = Number(row.getAttribute("data-packages-waiting"));
    const onTheWay = Number(row.getAttribute("data-packages-on-the-way"));
    return [waiting && messages.removeWaiting.replace("{0}", waiting), onTheWay && messages.removeOnTheWay.replace("{0}", onTheWay)]
      .filter(Boolean).join(" ");
  }

  list.addEventListener("click", function (event) {
    const item = event.target.closest("[data-courier-action]");
    if (!item) return;
    const row = item.closest("[data-courier]");
    const trigger = row.querySelector("[data-courier-menu]");
    const action = item.getAttribute("data-courier-action");
    if (action === "code") {
      returnTo = trigger;
      requestCode(row.getAttribute("data-courier"), row.getAttribute("data-courier-connected") === "true", trigger);
    } else if (action === "disconnect") {
      confirmChange(row, trigger, "/disconnect", { title: messages.disconnectTitle, body: messages.disconnectBody, action: messages.disconnectAction });
    } else {
      confirmChange(row, trigger, "/remove", { title: messages.removeTitle, body: messages.removeBody, hint: removalHint(row), action: messages.removeAction });
    }
  });

  addButton.addEventListener("click", function () { returnTo = addButton; openAdd(); });
  dialog.querySelector("[data-courier-add-another]").addEventListener("click", openAdd);

  newCodeButton.addEventListener("click", function () {
    if (shown) requestCode(shown.courierId, shown.keepsOldPhone, newCodeButton);
  });

  // What was said about a field is about the value that was sent, not the one being typed.
  form.addEventListener("input", function (event) {
    const field = event.target.getAttribute("data-courier-field");
    if (field) fieldError(field);
  });

  form.addEventListener("submit", async function (event) {
    event.preventDefault();
    const submit = form.querySelector("[type='submit']");
    if (isBusy(submit)) return;
    fieldError("name");
    fieldError("phoneNumber");
    alertIn(null);
    busy(submit, true);
    const result = await post(form.action, new FormData(form));
    busy(submit, false);
    if (result.ok) {
      if (dialog.classList.contains("show")) openCode(result.answer, false); else refreshList();
      return;
    }
    if (window.WaslaRequests.showProblem(result.problem, { change: true, container: form.querySelector(".modal-body") })) return;
    if (result.answer && result.answer.field) { fieldError(result.answer.field, result.answer.message).focus(); return; }
    // The courier may have been added although no answer came: the list says it.
    alertIn(failureText(result));
    refreshList();
  });

  dialog.addEventListener("shown.bs.modal", function () {
    const step = dialog.querySelector("[data-courier-step]:not([hidden])");
    if (step === form) dialog.querySelector("[data-courier-field='name']").focus();
  });

  dialog.addEventListener("hidden.bs.modal", async function () {
    forgetCode();
    window.WaslaRequests.clearProblem();
    const courierRow = returnTo && returnTo.closest("[data-courier]");
    const courierId = courierRow && courierRow.getAttribute("data-courier");
    if (changed) { changed = false; await refreshList(); }
    // The list may have been drawn again: the same courier's menu, or the add button.
    const target = courierId ? list.querySelector("[data-courier='" + courierId + "'] [data-courier-menu]") : null;
    (target || addButton).focus({ preventScroll: true });
  });
})();
