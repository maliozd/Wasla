// The menu screen of a platform connection (WAS-274). Search and section grouping run here over the rows the server
// rendered from one menu read: nothing is fetched per row. A product's sale status change is one POST; the server sends
// it to the platform through the command service and answers with the command's result.
// Every sale status shown comes from a provider read: the page's menu read, or the read a command's answer carries, and
// only when that read is newer than the one the row shows. A badge says what became of a request, never the status.
// All text comes from window.waslaPlatformMenuOptions.messages or the answer; nothing here is a UI sentence.
(function (global) {
  "use strict";

  const root = document.querySelector("[data-platform-menu]");
  if (!root) return;

  const options = global.waslaPlatformMenuOptions || {};
  const messages = options.messages || {};
  const announcer = root.querySelector("[data-menu-announcer]");
  const search = root.querySelector("[data-menu-search]");
  const count = root.querySelector("[data-menu-count]");
  const noMatches = root.querySelector("[data-menu-no-matches]");
  const sections = Array.prototype.slice.call(root.querySelectorAll("[data-menu-section]"));
  const rows = Array.prototype.slice.call(root.querySelectorAll("[data-menu-product]"));
  const total = count ? Number(count.getAttribute("data-total")) || 0 : 0;
  const locale = document.documentElement.lang || undefined;

  let inFlight = false;
  let announceTimer = null;
  let searchAnnounceTimer = null;

  function format(template, values) {
    return String(template || "").replace(/\{(\d+)\}/g, function (_, index) {
      const value = values[Number(index)];
      return value === undefined || value === null ? "" : String(value);
    });
  }

  // Polite and never focused. The region is emptied first so the same text is announced again.
  function announce(text) {
    if (!announcer) return;
    clearTimeout(announceTimer);
    announcer.textContent = "";
    announceTimer = setTimeout(function () { announcer.textContent = text || ""; }, 60);
  }

  // --- Search: name only, in the page's language (Turkish İ/ı, Arabic and Cyrillic included) ---

  function normalize(value) {
    let text = String(value || "").normalize("NFC");
    try {
      text = text.toLocaleLowerCase(locale);
    } catch (_) {
      text = text.toLowerCase();
    }
    return text.trim();
  }

  const names = rows.map(function (row) { return normalize(row.getAttribute("data-product-name")); });

  function applySearch() {
    const query = normalize(search ? search.value : "");
    const shown = new Set();
    rows.forEach(function (row, index) {
      const match = !query || names[index].indexOf(query) !== -1;
      row.hidden = !match;
      if (match) shown.add(row.getAttribute("data-product-id"));
    });
    sections.forEach(function (section) {
      section.hidden = !section.querySelector("[data-menu-product]:not([hidden])");
    });

    const text = format(messages.searchCount, [shown.size, total]);
    if (count) count.textContent = text;
    if (noMatches) noMatches.hidden = shown.size > 0 || total === 0;

    // Announced once typing pauses, not on every key.
    clearTimeout(searchAnnounceTimer);
    searchAnnounceTimer = setTimeout(function () { announce(text); }, 500);
  }

  if (search) search.addEventListener("input", applySearch);

  // --- Rows ---

  function rowsOf(productId) {
    return rows.filter(function (row) { return row.getAttribute("data-product-id") === productId; });
  }

  function actions(row) {
    return Array.prototype.slice.call(row.querySelectorAll("[data-product-action]"));
  }

  function firstVisibleAction(row) {
    return actions(row).filter(function (button) { return !button.hidden; })[0] || null;
  }

  function setBusy(busy) {
    root.querySelectorAll("[data-product-action]").forEach(function (button) {
      if (busy) button.setAttribute("aria-disabled", "true");
      else button.removeAttribute("aria-disabled");
    });
    root.setAttribute("aria-busy", busy ? "true" : "false");
  }

  function showMessage(row, text, tone) {
    const el = row.querySelector("[data-product-message]");
    if (!el) return;
    el.textContent = text || "";
    el.hidden = !text;
    el.className = "wasla-menu__message wasla-menu__message--" + (tone || "info");
  }

  function readTime(value) {
    if (typeof value !== "string" || !/(?:Z|[+-]\d{2}:\d{2})$/.test(value)) return null;
    const ms = Date.parse(value);
    return isNaN(ms) ? null : ms;
  }

  // A provider read applies only when it is at least as new as the read the row shows.
  function applyStatus(row, answer) {
    if (!answer.status) return;
    const incoming = readTime(answer.statusReadAt);
    const shown = readTime(row.getAttribute("data-read-at"));
    if (incoming === null || (shown !== null && incoming < shown)) return;

    row.setAttribute("data-status", answer.status);
    row.setAttribute("data-read-at", answer.statusReadAt);
    const status = row.querySelector("[data-product-status]");
    if (status) {
      status.className = "wasla-status wasla-menu__status wasla-menu__status--" + answer.status;
      const label = status.querySelector("[data-product-status-label]");
      if (label) label.textContent = answer.statusLabel || "";
    }
    const read = row.querySelector("[data-product-read]");
    if (read) {
      read.textContent = answer.statusReadAtText || "";
      read.hidden = !answer.statusReadAtText;
    }
    actions(row).forEach(function (button) {
      const target = button.getAttribute("data-product-action");
      button.hidden = answer.status === target;
    });
  }

  // Rebuilds the row's badges as the shared _PlatformCommandBadges partial renders them. Text only, never HTML.
  function applyBadges(row, answer) {
    if (!Array.isArray(answer.badges)) return;
    const slot = row.querySelector("[data-command-badges-slot]");
    if (slot) {
      while (slot.firstChild) slot.removeChild(slot.firstChild);
      if (answer.badges.length > 0) {
        const list = document.createElement("ul");
        list.className = "wasla-command-badges";
        list.setAttribute("aria-label", messages.badgesLabel || "");
        list.setAttribute("data-command-badges", "");
        answer.badges.forEach(function (badge) {
          const item = document.createElement("li");
          const span = document.createElement("span");
          span.className = "badge " + (badge.cssClass || "");
          span.setAttribute("data-command-badge", badge.kind || "");
          span.textContent = badge.label || "";
          item.appendChild(span);
          list.appendChild(item);
        });
        slot.appendChild(list);
      }
    }
    const request = row.querySelector("[data-command-request]");
    if (request) {
      request.textContent = answer.request || "";
      request.hidden = !answer.request;
    }
  }

  function antiforgeryToken() {
    const input = document.querySelector("#platformMenuAntiForgery input[name='__RequestVerificationToken']");
    return input ? input.value : "";
  }

  async function post(fields) {
    const token = antiforgeryToken();
    const body = new URLSearchParams();
    body.set("__RequestVerificationToken", token);
    Object.keys(fields).forEach(function (key) { body.set(key, fields[key]); });

    let response;
    try {
      response = await fetch(options.statusUrl, {
        method: "POST",
        credentials: "same-origin",
        headers: { "RequestVerificationToken": token, "X-Requested-With": "fetch", "Accept": "application/json" },
        body: body
      });
    } catch (_) {
      return { kind: "noAnswer" };
    }

    if (response.status === 404) return { kind: "notFound" };
    let data = null;
    try {
      data = await response.json();
    } catch (_) {
      data = null;
    }
    // A server error or an answer that is not the expected one is not proof of anything: the change may have been sent.
    if (!data || response.status >= 500 || typeof data.message !== "string") return { kind: "noAnswer" };
    return { kind: "answer", data: data };
  }

  async function send(row, button, status) {
    const productId = row.getAttribute("data-product-id");
    const name = row.getAttribute("data-product-name") || "";
    const targets = rowsOf(productId);

    inFlight = true;
    setBusy(true);
    targets.forEach(function (r) { showMessage(r, messages.sending, "info"); });
    announce(format(messages.productAnnouncement, [name, messages.sending]));

    let result;
    try {
      const fields = { productId: productId, status: status };
      fields[options.keyField || "idempotencyKey"] = row.getAttribute("data-key") || "";
      result = await post(fields);
    } finally {
      inFlight = false;
      setBusy(false);
    }

    let text;
    let tone;
    if (result.kind === "answer") {
      const answer = result.data;
      text = answer.message;
      tone = answer.tone;
      targets.forEach(function (r) {
        applyStatus(r, answer);
        applyBadges(r, answer);
        // The press is finished; the next one is a new request. Without an answer the key stays, so pressing again
        // returns this press's command instead of sending a second change.
        if (answer.nextKey) r.setAttribute("data-key", answer.nextKey);
      });
    } else if (result.kind === "notFound") {
      text = messages.notFound;
      tone = "danger";
    } else {
      text = messages.noAnswer;
      tone = "warning";
    }

    targets.forEach(function (r) { showMessage(r, text, tone); });
    announce(format(messages.productAnnouncement, [name, text]));

    // The pressed button may now be hidden (the status changed): keep focus in the row.
    if (button.hidden || !button.isConnected) {
      const next = firstVisibleAction(row);
      if (next) next.focus({ preventScroll: true });
    }
  }

  function confirmThenSend(row, button) {
    // Fail closed: nothing is taken off sale without a confirmation the user could see.
    if (!global.WaslaConfirm) return;
    inFlight = true;
    const warning = row.getAttribute("data-free-option-warning") || "";
    global.WaslaConfirm.ask({
      title: messages.confirmTitle,
      body: messages.confirmBody,
      hint: warning,
      identity: { primary: row.getAttribute("data-product-name") || "" },
      confirmLabel: messages.takeOffSale,
      confirmClass: "btn-danger",
      initialFocus: "cancel",
      trigger: button,
      focusFallback: function () { return firstVisibleAction(row); }
    }).then(function (confirmed) {
      inFlight = false;
      if (confirmed) send(row, button, "passive");
    }, function () {
      inFlight = false;
    });
  }

  root.addEventListener("click", function (ev) {
    const button = ev.target.closest ? ev.target.closest("[data-product-action]") : null;
    if (!button || !root.contains(button)) return;
    const row = button.closest("[data-menu-product]");
    if (!row || inFlight || button.getAttribute("aria-disabled") === "true") return;

    const status = button.getAttribute("data-product-action");
    if (status === "passive") confirmThenSend(row, button);
    else if (status === "active") send(row, button, "active");
  });
})(window);
