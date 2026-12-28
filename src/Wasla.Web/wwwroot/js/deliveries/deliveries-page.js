// Deliveries → Assignment (WAS-384): choosing ready orders, giving them to a courier and taking them back. The server renders the
// board and decides every step; this script keeps what the user chose, the focus and an open courier list while the board
// is read again, every few seconds and after each step. Giving is not leaving: nothing here tells a platform.
// Load after orders-core.js and wasla-press-hold.js, and before the scripts of the order's side window, which read the page again through
// O.table.refreshOrdersTable.
(function (global) {
  "use strict";

  const doc = global.document;
  const O = global.WaslaOrders;
  const root = doc.querySelector("[data-deliveries]");
  const options = global.waslaDeliveriesOptions;
  if (!root || !options || !O) return;

  const POLL_MS = 10000;
  const messages = options.messages;
  const host = root.querySelector("[data-delivery-board-host]");
  const status = root.querySelector("[data-delivery-status]");
  const bar = root.querySelector("[data-delivery-bar]");
  const chooseButton = root.querySelector("[data-delivery-choose]");
  const sheet = root.querySelector("[data-delivery-sheet]");
  const sheetTitle = root.querySelector("[data-delivery-sheet-title]");
  const sheetList = root.querySelector("[data-delivery-sheet-list]");
  const phone = global.matchMedia("(max-width: 767.98px)");

  // A new board or courier list waits for the end of a press on this page: a control replaced under it gets no click.
  const press = global.WaslaPressHold.on(function () { return root; });

  // The chosen orders in the order they were chosen: id → the code people read.
  const chosen = new Map();
  let sending = false;
  let reads = 0;
  let timer = null;
  let openedFrom = null; // the focus key of the link that opened the order's window

  function fill(text) {
    const values = Array.prototype.slice.call(arguments, 1);
    return text.replace(/\{(\d)\}/g, function (_, i) { return values[Number(i)]; });
  }

  // A code inside a sentence keeps its own direction in Arabic.
  function isolated(code) { return "\u2068" + code + "\u2069"; }

  function question() {
    const codes = Array.from(chosen.values());
    if (codes.length === 0) return messages.couriers;
    if (codes.length === 1) return fill(messages.questionOne, isolated(codes[0]));
    if (codes.length === 2) return fill(messages.questionTwo, isolated(codes[0]), isolated(codes[1]));
    return fill(messages.questionMany, codes.length);
  }

  // --- The choice ------------------------------------------------------------------------------------------------------

  function show() {
    const count = chosen.size;
    host.querySelectorAll("[data-pick]").forEach(function (control) {
      const isChosen = chosen.has(control.getAttribute("data-pick"));
      if (control.type === "checkbox") control.checked = isChosen;
      else control.setAttribute("aria-pressed", String(isChosen));
    });
    root.classList.toggle("is-choosing", count > 0);
    const heading = host.querySelector("[data-delivery-question]");
    if (heading) heading.textContent = phone.matches ? messages.couriers : question();
    const hint = host.querySelector("[data-delivery-selected]");
    if (hint) hint.textContent = count > 0 ? fill(messages.selected, count) : messages.oldestFirst;
    bar.hidden = count === 0 || !host.querySelector("[data-courier]");
    chooseButton.textContent = fill(messages.giveSelected, count);
    if (count === 0) closeSheet();
    else drawSheet();
  }

  function say(text) { if (status.textContent !== text) status.textContent = text; }

  function choose(control, isChosen) {
    const id = control.getAttribute("data-pick");
    if (isChosen) chosen.set(id, control.getAttribute("data-code"));
    else chosen.delete(id);
    show();
    say(chosen.size > 0 ? fill(messages.selected, chosen.size) : "");
  }

  // An order that somebody else gave, or that is no longer ready, leaves the choice.
  function dropGone() {
    let gone = false;
    Array.from(chosen.keys()).forEach(function (id) {
      if (!host.querySelector("[data-pick=\"" + id + "\"]")) { chosen.delete(id); gone = true; }
    });
    if (gone) say(fill(messages.selected, chosen.size));
  }

  // --- The board ---------------------------------------------------------------------------------------------------------

  // "Package closed" and "signed out" both mean that this page is no longer the user's.
  function left(response) {
    if (response.status !== 404) return false;
    global.location.reload();
    return true;
  }

  function focusKey() {
    const active = doc.activeElement;
    return active && host.contains(active) ? active.getAttribute("data-focus-key") : null;
  }

  function focusOn(key) {
    const target = key ? host.querySelector("[data-focus-key=\"" + key + "\"]") : null;
    if (!target || target.offsetParent === null) return false;
    target.focus({ preventScroll: true });
    return true;
  }

  /** Reads the board again. Resolves to false when it could not be read; an answer older than a newer read is left out. */
  async function refresh() {
    reads += 1;
    const read = reads;
    const result = await global.WaslaRequests.send(options.boardUrl, { headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store" });
    if (read !== reads) return true;
    if (result.problem === "signedOut") { global.clearTimeout(timer); timer = null; global.WaslaRequests.showProblem("signedOut"); return false; }
    if (result.problem || left(result.response) || !result.response.ok) return false;
    const html = await result.response.text();
    await press.ended();
    if (read !== reads) return true;
    const hadFocus = host.contains(doc.activeElement) && doc.activeElement !== doc.body;
    const key = focusKey();
    host.innerHTML = html;
    dropGone();
    show();
    if (hadFocus && !focusOn(key)) focusHeading();
    return true;
  }

  function focusHeading() {
    const heading = host.querySelector(chosen.size > 0 ? "[data-delivery-question]" : "[data-delivery-ready]");
    if (heading) heading.focus({ preventScroll: true });
  }

  function schedule() {
    global.clearTimeout(timer);
    timer = global.setTimeout(async function () {
      timer = null;
      let mayGoOn = true;
      if (!doc.hidden && !sending) {
        await refresh();
        mayGoOn = !doc.querySelector("[data-request-notice=\"signedOut\"]");
      }
      if (mayGoOn) schedule();
    }, POLL_MS);
  }

  // --- Giving and taking back ----------------------------------------------------------------------------------------------

  async function send(url, fields, button) {
    if (sending) return false;
    sending = true;
    button.setAttribute("aria-disabled", "true");
    const data = new FormData();
    data.set("__RequestVerificationToken", doc.querySelector("[name='__RequestVerificationToken']").value);
    fields.forEach(function (field) { data.append(field[0], field[1]); });
    try {
      const result = await global.WaslaRequests.send(url, { method: "POST", body: data, headers: { "X-Requested-With": "XMLHttpRequest" } });
      if (global.WaslaRequests.showProblem(result.problem, { change: true })) return false;
      if (result.response && left(result.response)) return false;
      const answer = result.response ? await result.response.json().catch(function () { return null; }) : null;
      if (answer && answer.message) global.WaslaToast[answer.tone](answer.message);
      else if (result.response && global.WaslaRequests.isRefusal(result.response)) global.WaslaToast.error(messages.failed);
      else global.WaslaToast.warning(messages.unknown);
      return !!(result.response && result.response.ok && answer);
    } finally {
      sending = false;
      button.removeAttribute("aria-disabled");
    }
  }

  async function give(courierId, button) {
    if (chosen.size === 0) return;
    const fields = [["courierId", courierId]];
    chosen.forEach(function (_, id) { fields.push(["orderIds", id]); });
    // The board says what was given: an order that stays on it stays chosen only while it can still be given.
    if (await send(options.assignUrl, fields, button)) chosen.clear();
    closeSheet();
    await refresh();
    if (!host.contains(doc.activeElement) && !focusOn("back-" + courierId)) focusHeading();
  }

  async function takeBack(button) {
    const fields = [];
    button.getAttribute("data-take-back").split(",").forEach(function (id) { fields.push(["deliveryIds", id]); });
    button.getAttribute("data-orders").split(",").forEach(function (id) { fields.push(["orderIds", id]); });
    await send(options.withdrawUrl, fields, button);
    await refresh();
  }

  // --- The couriers on a phone -----------------------------------------------------------------------------------------------

  function sheetInstance() { return global.bootstrap.Offcanvas.getOrCreateInstance(sheet); }

  function closeSheet() {
    if (sheet.classList.contains("show") || sheet.classList.contains("showing")) sheetInstance().hide();
  }

  function drawSheet() {
    if (!sheet.classList.contains("show") && !sheet.classList.contains("showing") && !drawSheet.opening) return;
    const active = sheetList.contains(doc.activeElement) ? doc.activeElement.getAttribute("data-give-to") : null;
    sheetTitle.textContent = question();
    sheetList.textContent = "";
    host.querySelectorAll("[data-courier]").forEach(function (courier) {
      const button = doc.createElement("button");
      button.type = "button";
      button.setAttribute("data-give-to", courier.getAttribute("data-courier"));
      const name = doc.createElement("bdi");
      name.textContent = courier.getAttribute("data-courier-name");
      const says = doc.createElement("span");
      says.textContent = courier.getAttribute("data-courier-says");
      const arrow = doc.createElement("i");
      arrow.className = "bi bi-chevron-right";
      arrow.setAttribute("aria-hidden", "true");
      button.append(name, says, arrow);
      const item = doc.createElement("li");
      item.appendChild(button);
      sheetList.appendChild(item);
      if (active === courier.getAttribute("data-courier")) button.focus({ preventScroll: true });
    });
  }

  chooseButton.addEventListener("click", function () {
    drawSheet.opening = true;
    drawSheet();
    drawSheet.opening = false;
    sheetInstance().show(chooseButton);
  });

  sheetList.addEventListener("click", function (event) {
    const button = event.target.closest("[data-give-to]");
    if (button) give(button.getAttribute("data-give-to"), button);
  });

  sheet.addEventListener("hidden.bs.offcanvas", function () {
    if (!bar.hidden && doc.activeElement === doc.body) chooseButton.focus({ preventScroll: true });
  });

  // The page grew to two columns: the couriers' own buttons are there.
  phone.addEventListener("change", function () { if (!phone.matches) closeSheet(); show(); });

  // --- Events ----------------------------------------------------------------------------------------------------------------

  host.addEventListener("change", function (event) {
    if (event.target.matches("input[data-pick]")) choose(event.target, event.target.checked);
  });

  host.addEventListener("click", function (event) {
    const opener = event.target.closest("[data-order-open]");
    if (opener) { openedFrom = opener.getAttribute("data-focus-key"); return; }
    const button = event.target.closest("button");
    if (!button || button.getAttribute("aria-disabled") === "true") return;
    if (button.hasAttribute("data-pick")) {
      const isChosen = button.getAttribute("aria-pressed") !== "true";
      choose(button, isChosen);
      if (isChosen && !phone.matches) focusHeading();
    } else if (button.hasAttribute("data-give")) {
      give(button.closest("[data-courier]").getAttribute("data-courier"), button);
    } else if (button.hasAttribute("data-take-back")) {
      takeBack(button);
    }
  });

  // The window closed: back to the link that opened it, or to the list when the order has left it.
  doc.addEventListener("hidden.bs.offcanvas", function (event) {
    if (!event.target.matches("[data-order-window]")) return;
    refresh().then(function () {
      if (doc.activeElement === doc.body && !focusOn(openedFrom)) focusHeading();
      openedFrom = null;
    });
  });

  doc.addEventListener("visibilitychange", function () { if (!doc.hidden && timer !== null && !sending) refresh(); });

  O.table.refreshOrdersTable = refresh;

  if (options.chosenOrder) {
    const control = host.querySelector("[data-pick=\"" + options.chosenOrder + "\"]");
    if (control) choose(control, true);
    // The choice was for this visit; a reload must not make it again.
    global.history.replaceState(global.history.state, "", global.location.pathname);
  } else {
    show();
  }
  schedule();
})(window);
