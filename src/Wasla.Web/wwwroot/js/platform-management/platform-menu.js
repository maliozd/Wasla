// The menu screen of a platform connection (WAS-274). Search, the "Show" choice and section grouping run here over the
// rows the server rendered from one menu read: nothing is fetched per row. The choice's counts follow every row change;
// the rows shown change only when the user changes the search or the choice, so a row never disappears while its result
// is being read. A product's sale status change is one POST; the server sends
// it to the platform through the command service and answers with the command's result.
// Every sale status shown comes from a provider read: the page's menu read, or the read a command's answer carries, and
// only when that read is newer than the one the row shows. A badge says what became of a request, never the status.
// While a product's command is under way (WAS-280: the answer's inProgress, or data-in-progress on a row the server
// rendered) the product's actions stay disabled and the screen asks statusUrl again every followIntervalMs. That check
// reads Wasla's database only, never the platform, and its answer says whether to keep asking. When the tab becomes
// visible again, or the browser is back online, every product still shown under way is checked at once, also after its
// following stopped at followMaxMs while the tab was hidden or the network was down.
// The requests being followed (Figma Ö1) are listed above the menu, closed at first: a product whose request is being
// sent, awaits verification or ended uncertain. Its count follows the rows; an item stays listed with its result once its
// request ends, and a request started on the page joins the list. Read again, offered after an uncertain result, is a
// link to the page's fresh read: it sends nothing.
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
  const table = root.querySelector("[data-menu-table]");
  const filters = Array.prototype.slice.call(root.querySelectorAll("[data-menu-filter]"));
  const sections = Array.prototype.slice.call(root.querySelectorAll("[data-menu-section]"));
  const rows = Array.prototype.slice.call(root.querySelectorAll("[data-menu-product]"));
  const total = count ? Number(count.getAttribute("data-total")) || 0 : 0;
  const locale = document.documentElement.lang || undefined;
  const followIntervalMs = Number(options.followIntervalMs) > 0 ? Number(options.followIntervalMs) : 5000;
  const followMaxMs = Number(options.followMaxMs) > 0 ? Number(options.followMaxMs) : 600000;

  // Per product id: the timer of its next check, when following started and the number of its newest request (WAS-280).
  const follows = new Map();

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

  // --- The "Show" choice: every product, those the platform shows off sale, those with a command under way ---

  const choices = {
    all: function () { return true; },
    passive: function (row) { return row.getAttribute("data-status") === "passive"; },
    "in-progress": function (row) { return inProgress(row); },
    uncertain: function (row) { return hasBadge(row, "ResultUncertain"); },
    drifted: function (row) { return hasBadge(row, "Drifted"); }
  };
  const choiceLabels = {
    all: messages.filterAll,
    passive: messages.filterPassive,
    "in-progress": messages.filterInProgress,
    uncertain: messages.filterUncertain,
    drifted: messages.filterDrifted
  };

  // The kinds of the row's command badges (data-badges), as the server rendered them or the last answer gave them.
  function badgesOf(row) {
    return String(row.getAttribute("data-badges") || "").split(" ").filter(Boolean);
  }

  function hasBadge(row, kind) {
    return badgesOf(row).indexOf(kind) !== -1;
  }

  // A request is followed while its command is being sent, awaits verification or ended uncertain
  // (PlatformCommandBadges.IsFollowed on the server).
  const followedKinds = ["Verifying", "AwaitingVerification", "ResultUncertain"];

  function isFollowed(row) {
    return badgesOf(row).some(function (kind) { return followedKinds.indexOf(kind) !== -1; });
  }

  function chosen() {
    const checked = filters.filter(function (input) { return input.checked; })[0];
    return checked && choices[checked.value] ? checked.value : "all";
  }

  // A product listed in two sections counts once.
  function productsWhere(match) {
    const ids = new Set();
    rows.forEach(function (row) {
      if (match(row)) ids.add(row.getAttribute("data-product-id"));
    });
    return ids.size;
  }

  function updateChoiceCounts() {
    filters.forEach(function (input) {
      const label = root.querySelector("[data-menu-filter-label='" + input.value + "']");
      if (label && choices[input.value]) label.textContent = format(choiceLabels[input.value], [productsWhere(choices[input.value])]);
    });
    updateRequestCount();
  }

  function applyFilters() {
    const query = normalize(search ? search.value : "");
    const choice = chosen();
    const shown = new Set();
    rows.forEach(function (row, index) {
      const match = (!query || names[index].indexOf(query) !== -1) && choices[choice](row);
      row.hidden = !match;
      if (match) shown.add(row.getAttribute("data-product-id"));
    });
    sections.forEach(function (section) {
      section.hidden = !section.querySelector("[data-menu-product]:not([hidden])");
    });
    if (table) table.hidden = shown.size === 0;

    const text = format(messages.searchCount, [shown.size, total]);
    if (count) count.textContent = text;
    if (noMatches) {
      noMatches.hidden = shown.size > 0 || total === 0;
      const reason = !query && choice !== "all" ? messages.noFilterMatches : messages.noMatches;
      if (reason) noMatches.textContent = reason;
    }
    return text;
  }

  // Announced once typing pauses, not on every key.
  if (search) {
    search.addEventListener("input", function () {
      const text = applyFilters();
      clearTimeout(searchAnnounceTimer);
      searchAnnounceTimer = setTimeout(function () { announce(text); }, 500);
    });
  }

  filters.forEach(function (input) {
    input.addEventListener("change", function () {
      if (!input.checked) return;
      clearTimeout(searchAnnounceTimer);
      announce(applyFilters());
    });
  });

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

  function inProgress(row) {
    return row.getAttribute("data-in-progress") === "true";
  }

  // While a press is out every action waits; afterwards only the products whose command is under way stay disabled.
  function setBusy(busy) {
    root.querySelectorAll("[data-product-action]").forEach(function (button) {
      const row = button.closest("[data-menu-product]");
      if (busy || (row && inProgress(row))) button.setAttribute("aria-disabled", "true");
      else button.removeAttribute("aria-disabled");
    });
    root.setAttribute("aria-busy", busy ? "true" : "false");
  }

  // A command under way keeps both of the product's actions disabled, described by the row's message (WAS-280).
  function setProgress(row, under) {
    const message = row.querySelector("[data-product-message]");
    if (under) row.setAttribute("data-in-progress", "true");
    else row.removeAttribute("data-in-progress");
    actions(row).forEach(function (button) {
      if (under || inFlight) button.setAttribute("aria-disabled", "true");
      else button.removeAttribute("aria-disabled");
      if (under && message && message.id) button.setAttribute("aria-describedby", message.id);
      else button.removeAttribute("aria-describedby");
    });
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

  // --- The requests being followed (Figma Ö1): the count is the products whose request is still followed; a request that
  // ends stays listed with its result, so what the operator followed never vanishes by itself ---

  const requests = root.querySelector("[data-menu-requests]");
  const requestList = root.querySelector("[data-menu-requests-list]");
  const requestCount = root.querySelector("[data-menu-requests-count]");
  const requestTemplate = root.querySelector("[data-menu-request-template]");

  function requestItem(productId) {
    if (!requestList) return null;
    return Array.prototype.slice.call(requestList.querySelectorAll("[data-request-product]")).filter(function (item) {
      return item.getAttribute("data-request-product") === productId;
    })[0] || null;
  }

  function updateRequest(row, answer) {
    if (!requestList) return;
    const productId = row.getAttribute("data-product-id");
    let item = requestItem(productId);
    if (!item) {
      if (!isFollowed(row) || !requestTemplate) return;
      item = requestTemplate.content.firstElementChild.cloneNode(true);
      item.setAttribute("data-request-product", productId);
      const link = item.querySelector("[data-request-link]");
      if (link) link.setAttribute("href", "#" + row.id);
      const name = item.querySelector("[data-request-name]");
      if (name) name.textContent = row.getAttribute("data-product-name") || "";
      requestList.appendChild(item);
    }
    const state = item.querySelector("[data-request-state]");
    if (state) {
      const parts = (Array.isArray(answer.badges) ? answer.badges : []).map(function (badge) { return badge.label || ""; });
      if (answer.request) parts.push(answer.request);
      // Once nothing is followed any more, the line says the result instead.
      state.textContent = parts.filter(Boolean).join(" · ") || answer.message || "";
    }
  }

  function updateRequestCount() {
    if (!requests) return;
    if (requestCount) requestCount.textContent = format(messages.requestsCount, [productsWhere(isFollowed)]);
    requests.hidden = !requestList || requestList.children.length === 0;
  }

  // A request's product link: the row is shown again if the search or the choice hides it, then focused.
  if (requestList) {
    requestList.addEventListener("click", function (ev) {
      const link = ev.target.closest ? ev.target.closest("[data-request-link]") : null;
      if (!link) return;
      const item = link.closest("[data-request-product]");
      const target = item ? rowsOf(item.getAttribute("data-request-product"))[0] : null;
      if (!target) return;
      ev.preventDefault();
      if (target.hidden) {
        if (search) search.value = "";
        const all = filters.filter(function (input) { return input.value === "all"; })[0];
        if (all) all.checked = true;
        applyFilters();
      }
      if (!target.hasAttribute("tabindex")) target.setAttribute("tabindex", "-1");
      // A jump, as a page anchor does: the page's smooth scrolling can stop short or not run at all (a headless or
      // throttled tab), and the focused row must be in view.
      target.focus({ preventScroll: true });
      target.scrollIntoView({ block: "center", behavior: "instant" });
    });
  }

  // Rebuilds the row's badges as the shared _PlatformCommandBadges partial renders them. Text only, never HTML.
  function applyBadges(row, answer) {
    if (!Array.isArray(answer.badges)) return;
    row.setAttribute("data-badges", answer.badges.map(function (badge) { return badge.kind || ""; }).join(" "));
    // Read again is offered after an uncertain result only; it is a link to the page's fresh read.
    const reread = row.querySelector("[data-product-reread]");
    if (reread) reread.hidden = !hasBadge(row, "ResultUncertain");
    updateRequest(row, answer);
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

  // --- Following a command under way (WAS-280) ---

  function followOf(productId) {
    let follow = follows.get(productId);
    if (!follow) {
      follow = { timer: null, since: 0, seq: 0 };
      follows.set(productId, follow);
    }
    return follow;
  }

  function stopFollowing(productId) {
    const follow = followOf(productId);
    if (follow.timer) clearTimeout(follow.timer);
    follow.timer = null;
    follow.since = 0;
  }

  function startFollowing(productId) {
    const follow = followOf(productId);
    if (!follow.since) follow.since = Date.now();
    if (Date.now() - follow.since > followMaxMs) {
      stopFollowing(productId);
      return;
    }
    if (follow.timer) clearTimeout(follow.timer);
    follow.timer = setTimeout(function () { check(productId); }, followIntervalMs);
  }

  // One check: the product's stored state, from Wasla's database only. It waits while the page is hidden or a press is
  // out; a press of the same product started meanwhile wins over its answer.
  async function check(productId) {
    const follow = followOf(productId);
    follow.timer = null;
    const targets = rowsOf(productId);
    if (targets.length === 0 || !targets.some(inProgress)) {
      stopFollowing(productId);
      return;
    }
    if (document.hidden || inFlight) {
      startFollowing(productId);
      return;
    }

    const seq = ++follow.seq;
    let response;
    let data = null;
    try {
      response = await fetch(options.statusUrl + "?productId=" + encodeURIComponent(productId), {
        credentials: "same-origin",
        cache: "no-store",
        headers: { "X-Requested-With": "fetch", "Accept": "application/json" }
      });
      if (response.ok) data = await response.json();
    } catch (_) {
      data = null;
    }
    if (seq !== follow.seq) return;

    if (response && (response.status === 404 || response.status === 400)) {
      // The product or the connection can no longer be checked: stop, and say so.
      stopFollowing(productId);
      targets.forEach(function (r) {
        setProgress(r, false);
        showMessage(r, messages.notFound, "danger");
      });
      updateChoiceCounts();
      return;
    }
    if (!data || typeof data.message !== "string") {
      // No usable answer: the rows keep what they show and the product is checked again later.
      startFollowing(productId);
      return;
    }

    const under = data.inProgress === true;
    targets.forEach(function (r) {
      applyStatus(r, data);
      applyBadges(r, data);
      showMessage(r, data.message, data.tone);
      setProgress(r, under);
    });
    updateChoiceCounts();

    if (under) {
      startFollowing(productId);
    } else {
      stopFollowing(productId);
      if (data.message) announce(format(messages.productAnnouncement, [targets[0].getAttribute("data-product-name") || "", data.message]));
    }
  }

  async function send(row, button, status) {
    const productId = row.getAttribute("data-product-id");
    const name = row.getAttribute("data-product-name") || "";
    const targets = rowsOf(productId);
    // A check of this product still out was asked before this press: its answer is dropped.
    followOf(productId).seq++;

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
        setProgress(r, answer.inProgress === true);
      });
      updateChoiceCounts();
      if (answer.inProgress === true) {
        // A new command: its own time limit starts now.
        stopFollowing(productId);
        startFollowing(productId);
      } else {
        stopFollowing(productId);
      }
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
    const price = row.querySelector("[data-product-price]");
    global.WaslaConfirm.ask({
      title: messages.confirmTitle,
      body: messages.confirmBody,
      hint: warning,
      identity: { primary: row.getAttribute("data-product-name") || "", detail: price ? price.textContent.trim() : "" },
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

  // A command still under way when the page opened (or was reloaded) is followed again.
  const followed = new Set();
  rows.forEach(function (row) {
    const productId = row.getAttribute("data-product-id");
    if (inProgress(row) && !followed.has(productId)) {
      followed.add(productId);
      startFollowing(productId);
    }
  });

  // Back in the tab, or back online: every product still shown under way is checked at once, and its time limit starts
  // again. A hidden tab checks nothing and an offline one fails, so its following may have stopped meanwhile (WAS-280).
  function recheckUnderWay() {
    if (document.hidden) return;
    const due = new Set();
    rows.forEach(function (row) {
      if (inProgress(row)) due.add(row.getAttribute("data-product-id"));
    });
    due.forEach(function (productId) {
      stopFollowing(productId);
      followOf(productId).since = Date.now();
      check(productId);
    });
  }

  document.addEventListener("visibilitychange", recheckUnderWay);
  global.addEventListener("online", recheckUnderWay);
})(window);
