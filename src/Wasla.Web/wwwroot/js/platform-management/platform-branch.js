// The branch card of platform management (WAS-273).
//   Each card reads its branch over HTTP when the page opens, when the page comes back from the back/forward cache and
//   when the operator presses Refresh. No SignalR.
//   While the branch's latest command is under way (WAS-280) the status region carries data-branch-follow-url: the card
//   asks that address again every followIntervalMs, and it answers the region from Wasla's database only, never from the
//   platform. The region the server answers says whether to keep asking; a page opened or reloaded meanwhile follows the
//   command again the same way. The branch's actions stay disabled (aria-disabled) while it is under way. When the tab
//   becomes visible again, or the browser is back online, a card still showing a command under way asks at once, also
//   after its following stopped at followMaxMs while the tab was hidden or the network was down.
//   Open posts the card's form at once; Close asks first in the shared confirmation dialog (wasla-confirm.js). The form
//   carries the idempotency key the server rendered, so a repeated post of the same form is one command. A close sends
//   the reason and duration its confirmation named, with the key of the form the card shows by then. The ones chosen on
//   the card stay chosen when a read replaces it.
//   The server answers HTML: a read replaces the card's body, a command its status region. The working hours that come
//   with a body move into their own card below the platforms list, and the list's row is copied from the card, as text,
//   after every change (Figma Ö1-D1). The listeners live on the page root and are added once, so replacing a card's
//   content never adds another.
//   Every sentence comes from window.waslaPlatformBranchOptions.messages (SharedResource); none is written here.
(function (global) {
  "use strict";

  const root = document.querySelector("[data-platform-branches]");
  if (!root || root.hasAttribute("data-branch-bound")) return;
  root.setAttribute("data-branch-bound", "");

  const options = global.waslaPlatformBranchOptions || {};
  const messages = options.messages || {};
  const followIntervalMs = Number(options.followIntervalMs) > 0 ? Number(options.followIntervalMs) : 5000;
  const followMaxMs = Number(options.followMaxMs) > 0 ? Number(options.followMaxMs) : 600000;

  // Per card: the number of the newest request (an older answer is dropped), whether a command is out, whether the
  // Close confirmation is open, who wants to hear that the card's content changed, the close's reason and duration the
  // operator picked, and the command it follows (WAS-280).
  const states = new Map();

  function stateOf(card) {
    const id = card.getAttribute("data-connection-id") || "";
    let state = states.get(id);
    if (!state) {
      state = { seq: 0, writing: false, confirming: false, watchers: new Set(), picked: {}, followUrl: null, followSince: 0, followTimer: null };
      states.set(id, state);
    }
    return state;
  }

  // A polite announcement that never moves focus. Cleared first, so the same sentence twice is announced twice.
  function announce(text) {
    const region = document.querySelector("[data-wasla-confirm-announcer]");
    if (!region || !text) return;
    region.textContent = "";
    global.requestAnimationFrame(function () { region.textContent = text; });
  }

  function parse(html) {
    const template = document.createElement("template");
    template.innerHTML = (html || "").trim();
    const part = template.content.firstElementChild;
    return part && part.hasAttribute("data-branch-part") ? part : null;
  }

  function announcementOf(part) {
    const source = part.hasAttribute("data-branch-announce") ? part : part.querySelector("[data-branch-announce]");
    return source ? source.getAttribute("data-branch-announce") : "";
  }

  function focusedAction(card) {
    const active = document.activeElement;
    if (!active || !card.contains(active)) return null;
    const action = active.closest("[data-branch-action]");
    if (action) return action.getAttribute("data-branch-action");
    // Only the body is replaced: focus elsewhere in the card, such as on the menu link, stays where it is.
    const body = card.querySelector("[data-branch-body]");
    return body && body.contains(active) ? "title" : null;
  }

  // Focus goes back to the same control in the new content, or to the card's heading when that control is gone.
  function restoreFocus(card, action) {
    if (!action) return;
    const target = (action !== "title" && card.querySelector("[data-branch-action=\"" + action + "\"]"))
      || card.querySelector("[data-branch-title]");
    if (target && document.activeElement !== target) target.focus({ preventScroll: true });
  }

  function closeSelects(card) {
    return {
      reason: card.querySelector("[data-branch-close-reason]"),
      duration: card.querySelector("[data-branch-close-duration]")
    };
  }

  function offers(select, value) {
    return Array.from(select.options).some(function (option) { return option.value === value; });
  }

  // The new content starts at its first reason and duration: what the operator picked before is chosen again, when it is
  // still offered.
  function restorePicked(card) {
    const picked = stateOf(card).picked;
    const selects = closeSelects(card);
    Object.keys(picked).forEach(function (name) {
      const select = selects[name];
      if (select && offers(select, picked[name])) select.value = picked[name];
    });
  }

  function contentChanged(card) {
    restorePicked(card);
    syncRow(card);
    stateOf(card).watchers.forEach(function (watcher) { watcher(); });
  }

  function text(el) {
    return el ? el.textContent.replace(/\s+/g, " ").trim() : "";
  }

  // The platforms list beside the card (Figma Ö1-D1) repeats what the card shows: the branch's name, the status the
  // platform showed with its read time, the request's badges and today's working hours. It is copied from the card after
  // every change, as text, so the list never says more than the card; the branch's action stays in the card alone.
  function syncRow(card) {
    const row = card.querySelector("[data-branch-row-state]");
    if (!row) return;
    const name = card.querySelector("[data-branch-row-name]");
    const badges = card.querySelector("[data-branch-row-badges]");
    const time = card.querySelector("[data-branch-row-time]");
    const today = card.querySelector("[data-branch-row-today]");
    const status = card.querySelector("[data-branch-status]");

    if (name) name.textContent = text(card.querySelector("[data-branch-name]"));

    const observed = status ? status.querySelector("[data-branch-observed]") : null;
    if (observed) {
      row.className = "wasla-branch-list__status " + observed.className;
      row.textContent = text(observed);
    } else {
      // No status region: the first read failed. The list says nothing the card does not.
      row.className = "wasla-branch-list__status";
      row.textContent = "";
    }

    if (time) {
      const at = status ? status.querySelector("[data-branch-observed-at], [data-branch-never-read]") : null;
      time.textContent = text(at);
    }

    if (badges) {
      badges.replaceChildren();
      if (status) {
        status.querySelectorAll("[data-command-badge]").forEach(function (badge) {
          const copy = document.createElement("span");
          copy.className = badge.className;
          copy.textContent = text(badge);
          badges.appendChild(copy);
        });
      }
    }

    if (today) {
      const day = card.querySelector("[data-branch-hours-slot] [aria-current=\"date\"]");
      const cell = day ? day.closest("tr") && day.closest("tr").querySelector("td") : null;
      today.textContent = cell ? text(cell) : (today.getAttribute("data-empty") || "");
    }
  }

  function format(template, values) {
    return String(template || "").replace(/\{(\d+)\}/g, function (_, index) {
      const value = values[Number(index)];
      return value === undefined || value === null ? "" : String(value);
    });
  }

  // The working hours arrive with the branch's body but are shown in their own card beside the menu entry: whenever the
  // body is replaced, its hours part moves there. A body without one (a notice: the connection can no longer be
  // managed) empties and hides that card.
  function replaceBody(card, body, part) {
    body.replaceChildren(part);
    const slot = card.querySelector("[data-branch-hours-slot]");
    if (!slot) return;
    const hours = part.querySelector("[data-branch-hours-part]");
    if (hours) slot.replaceChildren(hours);
    else slot.replaceChildren();
    const holder = slot.closest("[data-branch-hours-card]");
    if (holder) holder.hidden = !hours;
  }

  function showProblem(container, text) {
    if (!container) return;
    const loading = container.querySelector("[data-branch-loading]");
    if (loading) loading.remove();
    let alert = container.querySelector(":scope > [data-branch-problem]");
    if (!alert) {
      alert = document.createElement("div");
      alert.className = "alert alert-warning wasla-branch-status__alert";
      alert.setAttribute("data-branch-problem", "");
      container.prepend(alert);
    }
    alert.textContent = text || "";
  }

  function setRefreshing(card, busy) {
    const refresh = card.querySelector("[data-branch-action=\"refresh\"]");
    if (busy) card.setAttribute("aria-busy", "true");
    else card.removeAttribute("aria-busy");
    if (refresh) refresh.classList.toggle("is-busy", busy);
  }

  async function read(card, announceResult) {
    const url = card.getAttribute("data-read-url");
    const state = stateOf(card);
    // A command's answer will show the recorded result; a read meanwhile would only race it.
    if (!url || state.writing) return;
    const seq = ++state.seq;
    setRefreshing(card, true);

    let html = null;
    let failure = messages.refreshFailed;
    try {
      const response = await global.fetch(url, {
        credentials: "same-origin",
        cache: "no-store",
        headers: { "Accept": "text/html", "X-Requested-With": "XMLHttpRequest" }
      });
      if (response.redirected || response.status === 404) failure = messages.unavailable;
      else if (response.ok) html = await response.text();
    } catch (_) {
      // The network failed; the card keeps what it showed and says so.
    }

    if (seq !== state.seq) return;
    setRefreshing(card, false);
    const body = card.querySelector("[data-branch-body]");
    const part = parse(html);
    if (!part || !body) {
      showProblem(body, failure);
      syncRow(card);
      announce(failure);
      // The card still shows its last region: a command it was following is followed on.
      follow(card);
      return;
    }

    const focused = focusedAction(card);
    replaceBody(card, body, part);
    restoreFocus(card, focused);
    contentChanged(card);
    if (announceResult) announce(announcementOf(part));
    follow(card);
  }

  // --- Following a command under way (WAS-280) ---

  function followUrlOf(card) {
    const region = card.querySelector("[data-branch-status]");
    return (region && region.getAttribute("data-branch-follow-url")) || null;
  }

  function stopFollowing(state) {
    if (state.followTimer) global.clearTimeout(state.followTimer);
    state.followTimer = null;
    state.followUrl = null;
    state.followSince = 0;
  }

  // Called whenever the card's content changed: asks again later while the region says a command is under way.
  function follow(card) {
    const state = stateOf(card);
    const url = followUrlOf(card);
    if (!url) {
      stopFollowing(state);
      return;
    }
    if (url !== state.followUrl) {
      // Another command: its own time limit starts now.
      state.followUrl = url;
      state.followSince = Date.now();
    }
    if (Date.now() - state.followSince > followMaxMs) {
      stopFollowing(state);
      return;
    }
    if (state.followTimer) global.clearTimeout(state.followTimer);
    state.followTimer = global.setTimeout(function () { check(card); }, followIntervalMs);
  }

  // One check: the status region again, from Wasla's database only. Waits while the page is hidden, a command is being
  // sent or the Close confirmation is open; a read or a command started meanwhile wins over its answer.
  async function check(card) {
    const state = stateOf(card);
    state.followTimer = null;
    const url = state.followUrl;
    if (!url || url !== followUrlOf(card)) {
      follow(card);
      return;
    }
    if (document.hidden || state.writing || state.confirming) {
      follow(card);
      return;
    }

    const seq = ++state.seq;
    let html = null;
    let gone = false;
    try {
      const response = await global.fetch(url, {
        credentials: "same-origin",
        cache: "no-store",
        headers: { "Accept": "text/html", "X-Requested-With": "XMLHttpRequest" }
      });
      if (response.redirected || response.status === 404) gone = true;
      else if (response.ok) html = await response.text();
    } catch (_) {
      // The network failed: the card keeps what it shows and asks again later.
    }

    if (seq !== state.seq) return;
    const region = card.querySelector("[data-branch-status]");
    if (gone) {
      stopFollowing(state);
      showProblem(region, messages.unavailable);
      announce(messages.unavailable);
      return;
    }

    const part = parse(html);
    if (!part || !region) {
      follow(card);
      return;
    }

    const focused = focusedAction(card);
    if (part.hasAttribute("data-branch-status")) {
      region.replaceWith(part);
    } else {
      const body = card.querySelector("[data-branch-body]");
      if (body) replaceBody(card, body, part);
    }
    restoreFocus(card, focused);
    contentChanged(card);
    // Only the end is announced: the result, or that the connection can no longer be managed.
    if (!followUrlOf(card)) announce(announcementOf(part));
    follow(card);
  }

  function setSending(region, button, sending) {
    if (sending) region.setAttribute("aria-busy", "true");
    else region.removeAttribute("aria-busy");
    region.querySelectorAll("[data-branch-action]").forEach(function (control) {
      if (sending) control.setAttribute("aria-disabled", "true");
      else control.removeAttribute("aria-disabled");
    });
    if (sending) {
      // The pressed button keeps focus (it is not disabled) and says what is happening.
      button.setAttribute("data-label-html", button.innerHTML);
      button.textContent = "";
      const spinner = document.createElement("span");
      spinner.className = "spinner-border spinner-border-sm wasla-action-spinner";
      spinner.setAttribute("aria-hidden", "true");
      const label = document.createElement("span");
      label.textContent = messages.sending || "";
      button.append(spinner, label);
    } else if (button.hasAttribute("data-label-html")) {
      button.innerHTML = button.getAttribute("data-label-html");
      button.removeAttribute("data-label-html");
    }
  }

  // closing: the reason and duration a confirmed close named, for a platform whose close takes them (WAS-334).
  async function send(card, button, closing) {
    const state = stateOf(card);
    const region = card.querySelector("[data-branch-status]");
    const form = region && region.querySelector("[data-branch-command-form]");
    if (state.writing || !form || !region.contains(button)) return;

    const fields = new URLSearchParams(new FormData(form));
    const targetStatus = button.getAttribute("data-target-status") || "";
    fields.set("targetStatus", targetStatus);
    // The close's reason and duration (WAS-334) go with a close only.
    if (targetStatus !== "Closed") {
      fields.delete("closeReason");
      fields.delete("closeDuration");
    } else if (closing && closing.reason !== null) {
      fields.set("closeReason", closing.reason);
      fields.set("closeDuration", closing.duration);
    }
    state.writing = true;
    // A read that is still out was started before this command; its answer is no longer shown, so it ends here.
    state.seq++;
    setRefreshing(card, false);
    setSending(region, button, true);
    announce(messages.sending);

    let html = null;
    let failure = messages.noAnswer;
    try {
      const response = await global.fetch(form.getAttribute("action"), {
        method: "POST",
        credentials: "same-origin",
        cache: "no-store",
        headers: {
          "Content-Type": "application/x-www-form-urlencoded;charset=UTF-8",
          "Accept": "text/html",
          "X-Requested-With": "XMLHttpRequest"
        },
        body: fields.toString()
      });
      if (response.redirected || response.status === 404) failure = messages.unavailable;
      else if (response.status === 400) failure = messages.invalid;
      else if (response.ok) html = await response.text();
    } catch (_) {
      // No answer: the command may have been recorded. The form keeps its key, so pressing again repeats this same
      // press and returns its command instead of sending a second write.
    }

    state.writing = false;
    const part = parse(html);
    if (!part) {
      setSending(region, button, false);
      showProblem(region, failure);
      announce(failure);
      return;
    }

    // The command was answered: the next close starts from its own choice.
    state.picked = {};
    const focused = focusedAction(card) || (document.activeElement === document.body ? button.getAttribute("data-branch-action") : null);
    if (part.hasAttribute("data-branch-status")) {
      region.replaceWith(part);
    } else {
      const body = card.querySelector("[data-branch-body]");
      if (body) replaceBody(card, body, part);
    }
    restoreFocus(card, focused);
    contentChanged(card);
    announce(announcementOf(part));
    follow(card);
  }

  function branchName(card) {
    const name = card.querySelector("[data-branch-name]");
    return (name && name.textContent.trim()) || card.getAttribute("data-platform-name") || "";
  }

  // The confirmation's title names the platform and, when the platform reported it, the branch's real name.
  function closeTitle(card) {
    const platform = card.getAttribute("data-platform-name") || "";
    const name = card.querySelector("[data-branch-name]");
    const branch = name ? name.textContent.trim() : "";
    return branch ? format(messages.closeTitle, [platform, branch]) : format(messages.closeTitlePlatform, [platform]);
  }

  function selectedText(card, selector) {
    const select = card.querySelector(selector);
    const option = select && select.selectedOptions && select.selectedOptions[0];
    return option ? option.textContent.trim() : "";
  }

  // A platform whose close takes a reason and a duration (WAS-334): the confirmation names the ones chosen on the card.
  function closeBody(card) {
    const reason = selectedText(card, "[data-branch-close-reason]");
    const duration = selectedText(card, "[data-branch-close-duration]");
    if (!reason || !duration || !messages.closeDetails) return messages.closeBody;
    return messages.closeBody + " " + format(messages.closeDetails, [reason, duration]);
  }

  // The reason and duration chosen on the card now; both null on a platform whose close takes none.
  function chosenClosing(card) {
    const selects = closeSelects(card);
    return {
      reason: selects.reason ? selects.reason.value : null,
      duration: selects.duration ? selects.duration.value : null
    };
  }

  // Whether the card, as it is now, still takes a close with this reason and duration.
  function takesClosing(card, closing) {
    const selects = closeSelects(card);
    return ["reason", "duration"].every(function (name) {
      return closing[name] === null ? !selects[name] : !!selects[name] && offers(selects[name], closing[name]);
    });
  }

  async function confirmClose(card) {
    const state = stateOf(card);
    const confirm = global.WaslaConfirm;
    if (state.writing || state.confirming || !confirm || typeof confirm.ask !== "function") return;

    // What the dialog names is what is sent, whatever the card behind it is replaced with.
    const closing = chosenClosing(card);
    state.confirming = true;
    let confirmed = false;
    try {
      confirmed = await confirm.ask({
        title: closeTitle(card),
        body: closeBody(card),
        confirmLabel: messages.closeConfirm,
        confirmClass: "btn-danger",
        identity: { platform: card.querySelector(".platform-badge"), primary: branchName(card) },
        trigger: card.querySelector("[data-branch-action=\"close\"]"),
        focusFallback: function () {
          return card.querySelector("[data-branch-action=\"close\"]") || card.querySelector("[data-branch-title]");
        },
        // A read that lands while the dialog is open replaces the card behind it. If Close, or the reason or duration
        // the dialog names, is no longer offered, the dialog says so instead of sending.
        watch: function (handle) {
          const watcher = function () {
            if (!card.querySelector("[data-branch-action=\"close\"]")) handle.invalidate(messages.confirmStale);
            else if (!takesClosing(card, closing)) handle.invalidate(messages.confirmChoiceGone);
          };
          state.watchers.add(watcher);
          return function () { state.watchers.delete(watcher); };
        }
      });
    } finally {
      state.confirming = false;
    }

    // The card may have been read again meanwhile: send with its current form (and key), never an old one, and with the
    // reason and duration that were confirmed.
    const current = card.querySelector("[data-branch-action=\"close\"]");
    if (!confirmed || !current) return;
    if (!takesClosing(card, closing)) {
      // Replaced after the press, while the dialog was closing.
      showProblem(card.querySelector("[data-branch-status]"), messages.confirmChoiceGone);
      announce(messages.confirmChoiceGone);
      return;
    }
    send(card, current, closing);
  }

  root.addEventListener("click", function (event) {
    const button = event.target && event.target.closest ? event.target.closest("[data-branch-action]") : null;
    if (!button || !root.contains(button)) return;
    const card = button.closest("[data-branch-card]");
    if (!card) return;
    event.preventDefault();
    if (button.getAttribute("aria-disabled") === "true") return;

    switch (button.getAttribute("data-branch-action")) {
      case "refresh":
        read(card, true);
        break;
      case "open":
        send(card, button);
        break;
      case "close":
        confirmClose(card);
        break;
    }
  });

  root.addEventListener("change", function (event) {
    const select = event.target;
    const card = select && select.closest ? select.closest("[data-branch-card]") : null;
    if (!card) return;
    const picked = stateOf(card).picked;
    if (select.hasAttribute("data-branch-close-reason")) picked.reason = select.value;
    else if (select.hasAttribute("data-branch-close-duration")) picked.duration = select.value;
  });

  function readAll() {
    root.querySelectorAll("[data-branch-card][data-read-url]").forEach(function (card) { read(card, false); });
  }

  // Back in the tab, or back online: every card that still shows a command under way asks Wasla at once, and its time
  // limit starts again. A hidden tab checks nothing and an offline one fails, so its following may have stopped
  // meanwhile (WAS-280).
  function recheckUnderWay() {
    if (document.hidden) return;
    root.querySelectorAll("[data-branch-card]").forEach(function (card) {
      const url = followUrlOf(card);
      if (!url) return;
      const state = stateOf(card);
      if (state.followTimer) global.clearTimeout(state.followTimer);
      state.followTimer = null;
      state.followUrl = url;
      state.followSince = Date.now();
      check(card);
    });
  }

  readAll();
  // A page restored from the back/forward cache shows an old state: read it again, once.
  global.addEventListener("pageshow", function (event) {
    if (event.persisted) readAll();
  });
  document.addEventListener("visibilitychange", recheckUnderWay);
  global.addEventListener("online", recheckUnderWay);
})(window);
