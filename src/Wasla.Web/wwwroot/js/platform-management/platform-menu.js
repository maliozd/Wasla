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
// link to the page's fresh read: it sends nothing. It and Refresh carry the page's context (search, choice, product
// looked at) in the read's address, and the page puts it back once read, then cleans the address.
// A product's name opens its details (Figma Ö1-D1): beside the list from xl up, a sheet from the bottom below it. They are
// copied from the row whenever it changes and offer the row's actions with the same rules.
// "Edit price" in the details (WAS-295) opens the price dialog for the chosen product on the connection's own branch. The
// price is typed in the page's language and read on the server. An accepted request shows "Awaiting verification" beside
// the price, which stays the platform's last read until the platform verifies the new one; the screen then follows the
// request from Wasla's database (priceUrl), as it follows a sale status command. A refusal keeps the dialog open and says
// why no price was sent. Nothing is ever resent by itself.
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
  const categorySelect = root.querySelector("[data-menu-category]");
  const sections = Array.prototype.slice.call(root.querySelectorAll("[data-menu-section]"));
  const rows = Array.prototype.slice.call(root.querySelectorAll("[data-menu-product]"));
  const total = count ? Number(count.getAttribute("data-total")) || 0 : 0;
  const locale = document.documentElement.lang || undefined;
  const followIntervalMs = Number(options.followIntervalMs) > 0 ? Number(options.followIntervalMs) : 5000;
  const followMaxMs = Number(options.followMaxMs) > 0 ? Number(options.followMaxMs) : 600000;

  // Per product id: the timer of its next check, when following started and the number of its newest request (WAS-280).
  const follows = new Map();

  let inFlight = false;
  let priceInFlight = false;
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
    // A price request (WAS-295) counts with the sale status requests: under way, or uncertain.
    "in-progress": function (row) { return inProgress(row) || row.getAttribute("data-price-in-progress") === "true"; },
    uncertain: function (row) {
      return hasBadge(row, "ResultUncertain")
        || String(row.getAttribute("data-price-badges") || "").split(" ").indexOf("ResultUncertain") !== -1;
    },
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

  // keepId: a product shown whatever the search and the choice say, once: the one the operator was looking at when the page
  // was read again (Read again keeps the page's context).
  function applyFilters(keepId) {
    const query = normalize(search ? search.value : "");
    const choice = chosen();
    const category = categorySelect ? categorySelect.value : "";
    const shown = new Set();
    rows.forEach(function (row, index) {
      const match = (keepId && row.getAttribute("data-product-id") === keepId)
        || ((!query || names[index].indexOf(query) !== -1) && choices[choice](row) && (!category || categoryOf(row) === category));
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
      const reason = !query && (choice !== "all" || category) ? messages.noFilterMatches : messages.noMatches;
      if (reason) noMatches.textContent = reason;
    }
    return text;
  }

  // --- Categories (Figma Ö1-D1): one category or all, with the search and the "Show" choice; and each category's heading
  // opens and closes its products, on its own, open at first. ---

  function categoryOf(row) {
    const section = row.closest("[data-menu-section]");
    return section ? section.getAttribute("data-section-title") || "" : "";
  }

  function sectionOpen(section) {
    const toggle = section.querySelector("[data-section-toggle]");
    return !toggle || toggle.getAttribute("aria-expanded") !== "false";
  }

  function setSectionOpen(section, open) {
    const toggle = section.querySelector("[data-section-toggle]");
    const products = section.querySelector("[data-section-products]");
    if (toggle) toggle.setAttribute("aria-expanded", open ? "true" : "false");
    if (products) products.hidden = !open;
    section.classList.toggle("is-collapsed", !open);
  }

  function closedCategories() {
    return sections.filter(function (section) { return !sectionOpen(section); })
      .map(function (section) { return section.getAttribute("data-section-title") || ""; });
  }

  root.addEventListener("click", function (ev) {
    const toggle = ev.target.closest ? ev.target.closest("[data-section-toggle]") : null;
    if (!toggle || !root.contains(toggle)) return;
    const section = toggle.closest("[data-menu-section]");
    if (section) setSectionOpen(section, !sectionOpen(section));
  });

  if (categorySelect) {
    categorySelect.addEventListener("change", function () {
      clearTimeout(searchAnnounceTimer);
      announce(applyFilters());
    });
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
    detailChanged(null);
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
    detailChanged(row);
  }

  // An uncertain result reads short in the row (its badge says the rest); the full message stays with the row for its
  // details, and is what is announced.
  function showMessage(row, text, tone) {
    const el = row.querySelector("[data-product-message]");
    if (!el) return;
    el.setAttribute("data-full-message", text || "");
    const short = text && tone === "warning" && hasBadge(row, "ResultUncertain") && messages.uncertainShort;
    el.textContent = short ? messages.uncertainShort : text || "";
    el.hidden = !text;
    el.className = "wasla-menu__message wasla-menu__message--" + (tone || "info");
    detailChanged(row);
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
    detailChanged(row);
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
      const targetSection = target.closest("[data-menu-section]");
      if (targetSection && !sectionOpen(targetSection)) setSectionOpen(targetSection, true);
      if (target.hidden) {
        if (search) search.value = "";
        if (categorySelect) categorySelect.value = "";
        const all = filters.filter(function (input) { return input.value === "all"; })[0];
        if (all) all.checked = true;
        applyFilters();
      }
      select(target);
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
    detailChanged(row);
  }

  // --- The chosen product's details (Figma Ö1-D1): beside the list from xl up, a sheet from the bottom below it (one
  // element, Bootstrap's offcanvas-xl). It is filled from the chosen row, as text and copies, whenever that row changes,
  // so it never says more than the row; its actions are the row's, with the same rules. ---

  const detail = root.querySelector("[data-menu-detail]");
  const wide = global.matchMedia ? global.matchMedia("(min-width: 1200px)") : null;
  const headRead = root.querySelector(".wasla-menu__read-at");
  let selected = null;
  let sheetTrigger = null;

  function isWide() {
    return !wide || wide.matches;
  }

  function sheet() {
    if (!detail || !global.bootstrap || !global.bootstrap.Offcanvas) return null;
    return global.bootstrap.Offcanvas.getOrCreateInstance(detail);
  }

  function part(selector) {
    return detail ? detail.querySelector(selector) : null;
  }

  function textOf(el) {
    return el ? el.textContent.replace(/\s+/g, " ").trim() : "";
  }

  function setText(selector, value, hideWhenEmpty) {
    const el = part(selector);
    if (!el) return;
    el.textContent = value || "";
    if (hideWhenEmpty) {
      const holder = el.closest("p") || el;
      holder.hidden = !value;
    }
  }

  function detailActions() {
    return detail ? Array.prototype.slice.call(detail.querySelectorAll("[data-detail-action]")) : [];
  }

  function firstVisibleDetailAction() {
    return detailActions().filter(function (button) { return !button.hidden; })[0] || null;
  }

  function detailChanged(row) {
    if (!selected) return;
    if (row && row.getAttribute("data-product-id") !== selected.getAttribute("data-product-id")) return;
    renderDetail();
  }

  function renderDetail() {
    if (!detail) return;
    const content = part("[data-detail-content]");
    const empty = part("[data-detail-empty]");
    rows.forEach(function (r) {
      const chosenRow = !!selected && r === selected;
      r.classList.toggle("is-selected", chosenRow);
      if (chosenRow) r.setAttribute("aria-current", "true");
      else r.removeAttribute("aria-current");
    });
    if (!selected) {
      if (content) content.hidden = true;
      if (empty) empty.hidden = false;
      return;
    }
    if (content) content.hidden = false;
    if (empty) empty.hidden = true;

    const row = selected;
    const section = row.closest("[data-menu-section]");
    setText("[data-detail-section]", section ? section.getAttribute("data-section-title") || "" : "", true);
    setText("[data-detail-name]", row.getAttribute("data-product-name") || "");
    setText("[data-detail-description]", textOf(row.querySelector(".wasla-menu__product-description")), true);
    // The price as the row shows it: the platform's price, ₺0,00 included, or the dash read as "no price".
    const price = row.querySelector("[data-product-price]");
    const shownPrice = part("[data-detail-price]");
    if (shownPrice) {
      shownPrice.replaceChildren();
      if (price) price.childNodes.forEach(function (node) { shownPrice.appendChild(node.cloneNode(true)); });
      shownPrice.setAttribute("data-price", price ? price.getAttribute("data-price") || "" : "");
      shownPrice.hidden = !price;
    }

    const status = row.querySelector("[data-product-status]");
    const shownStatus = part("[data-detail-status]");
    if (status && shownStatus) {
      shownStatus.className = status.className;
      setText("[data-detail-status-label]", textOf(status.querySelector("[data-product-status-label]")));
    }
    // The time of the read the status comes from: the row's own when a later read gave it, else the menu's.
    const read = row.querySelector("[data-product-read]");
    setText("[data-detail-read]", read && !read.hidden ? textOf(read) : textOf(headRead));

    const badges = part("[data-detail-badges]");
    if (badges) {
      badges.replaceChildren();
      const list = row.querySelector("[data-command-badges-slot] .wasla-command-badges");
      if (list) {
        const copy = document.createElement("ul");
        copy.className = "wasla-command-badges";
        copy.setAttribute("aria-label", list.getAttribute("aria-label") || "");
        list.querySelectorAll("[data-command-badge]").forEach(function (badge) {
          const item = document.createElement("li");
          const span = document.createElement("span");
          span.className = badge.className;
          // The kind sets the mark and the colour; the row keeps data-command-badge for itself.
          span.setAttribute("data-detail-badge", badge.getAttribute("data-command-badge") || "");
          span.textContent = textOf(badge);
          item.appendChild(span);
          copy.appendChild(item);
        });
        badges.appendChild(copy);
      }
    }
    const request = row.querySelector("[data-command-request]");
    setText("[data-detail-request]", request && !request.hidden ? textOf(request) : "", true);

    const warning = row.getAttribute("data-free-option-warning") || "";
    const warningHolder = part("[data-detail-warning]");
    setText("[data-detail-warning-text]", warning);
    if (warningHolder) warningHolder.hidden = !warning;

    const message = row.querySelector("[data-product-message]");
    const shownMessage = part("[data-detail-message]");
    if (shownMessage) {
      shownMessage.textContent = message && !message.hidden ? message.getAttribute("data-full-message") || message.textContent : "";
      shownMessage.hidden = !message || message.hidden;
      shownMessage.className = message ? message.className : "wasla-menu__message";
    }

    const under = inProgress(row);
    detailActions().forEach(function (button) {
      const own = row.querySelector("[data-product-action=\"" + button.getAttribute("data-detail-action") + "\"]");
      button.hidden = !own || own.hidden;
      if (under || inFlight) button.setAttribute("aria-disabled", "true");
      else button.removeAttribute("aria-disabled");
      if (under && shownMessage && !shownMessage.hidden) button.setAttribute("aria-describedby", shownMessage.id);
      else button.removeAttribute("aria-describedby");
    });
    const reread = part("[data-detail-reread]");
    if (reread) reread.hidden = !hasBadge(row, "ResultUncertain");

    // The price request (WAS-295): its badges and what was asked, and its full message, copied from the row.
    const priceRequest = row.querySelector("[data-price-request]");
    const shownRequest = part("[data-detail-price-request]");
    if (shownRequest) {
      shownRequest.replaceChildren();
      if (priceRequest) priceRequest.childNodes.forEach(function (node) { shownRequest.appendChild(node.cloneNode(true)); });
      shownRequest.querySelectorAll("[data-command-badge]").forEach(function (badge) {
        badge.setAttribute("data-detail-badge", badge.getAttribute("data-command-badge") || "");
        badge.removeAttribute("data-command-badge");
      });
      shownRequest.hidden = !priceRequest || priceRequest.hidden;
    }
    const priceMessage = row.querySelector("[data-price-message]");
    const shownPriceMessage = part("[data-detail-price-message]");
    if (shownPriceMessage) {
      const text = priceMessage ? priceMessage.textContent.trim() : "";
      shownPriceMessage.textContent = text;
      shownPriceMessage.hidden = !text;
      shownPriceMessage.className = "wasla-menu__message wasla-menu__message--" + ((priceMessage && priceMessage.getAttribute("data-tone")) || "info");
    }
    const priceEdit = part("[data-detail-price-edit]");
    if (priceEdit) {
      priceEdit.setAttribute("aria-label", format(messages.priceEditLabel, [row.getAttribute("data-product-name") || ""]));
      if (priceInFlight) priceEdit.setAttribute("aria-disabled", "true");
      else priceEdit.removeAttribute("aria-disabled");
    }
    detail.querySelectorAll("[data-detail-hint]").forEach(function (hint) {
      const kind = hint.getAttribute("data-detail-hint");
      const offered = detailActions().some(function (b) { return !b.hidden && b.getAttribute("data-detail-action") === kind; });
      hint.hidden = kind === "progress" ? !under : under || !offered;
    });
  }

  // Choose a product. From xl up the panel beside the list shows it and, when asked, takes the focus; below xl the sheet
  // opens, and gives the focus back to the name that opened it when it closes.
  function select(row, how) {
    selected = row;
    renderDetail();
    if (!how) return;
    if (isWide()) {
      if (how.focus) {
        const heading = part("[data-detail-name-heading]");
        if (heading) heading.focus({ preventScroll: true });
      }
    } else if (how.open) {
      const offcanvas = sheet();
      if (offcanvas) {
        sheetTrigger = how.trigger || null;
        offcanvas.show();
      }
    }
  }

  if (detail) {
    detail.addEventListener("shown.bs.offcanvas", function () {
      const heading = part("[data-detail-name-heading]");
      if (heading) heading.focus({ preventScroll: true });
    });
    detail.addEventListener("hidden.bs.offcanvas", function () {
      if (sheetTrigger && sheetTrigger.isConnected) sheetTrigger.focus({ preventScroll: true });
      sheetTrigger = null;
    });

    // The details' actions are the chosen row's. From the sheet, Take off sale first closes the sheet and asks from the
    // row: the confirmation is a dialog of its own and cannot open inside another.
    detail.addEventListener("click", function (ev) {
      const button = ev.target.closest ? ev.target.closest("[data-detail-action]") : null;
      if (!button || !selected || inFlight || button.getAttribute("aria-disabled") === "true") return;
      const row = selected;
      const status = button.getAttribute("data-detail-action");
      if (status === "active") {
        send(row, button, "active");
        return;
      }
      if (isWide()) {
        confirmThenSend(row, button);
        return;
      }
      const offcanvas = sheet();
      const own = row.querySelector("[data-product-action=\"passive\"]");
      if (!offcanvas || !own) return;
      sheetTrigger = null;
      detail.addEventListener("hidden.bs.offcanvas", function () { confirmThenSend(row, own); }, { once: true });
      offcanvas.hide();
    });
  }

  // A product is chosen from anywhere on its row or card: its name, price, status or the space between them. The row's
  // own controls (Put on sale, Take off sale, Read again) only do their own work, and selecting the row's text to copy it
  // chooses nothing. By keyboard the name is the one way in: it takes the focus to the details beside the list, and back to
  // the name when the sheet closes. A mouse or a finger leaves the focus where it was beside the list.
  const rowControls = "a, button, input, select, textarea, label, summary, [role='button']";

  root.addEventListener("click", function (ev) {
    const target = ev.target;
    if (!target || !target.closest) return;
    const row = target.closest("[data-menu-product]");
    if (!row || !root.contains(row)) return;
    const open = target.closest("[data-product-open]");
    if (!open) {
      const control = target.closest(rowControls);
      if (control && row.contains(control)) return;
      const selection = global.getSelection ? global.getSelection() : null;
      if (selection && !selection.isCollapsed && row.contains(selection.anchorNode)) return;
    }
    select(row, { focus: ev.detail === 0, open: true, trigger: open || row.querySelector("[data-product-open]") });
  });

  // --- Read again and Refresh keep the page's context: the search, the choice and the product being looked at go with
  // the read's address, and the page puts them back once the menu has been read. They are page state, not data. ---

  root.addEventListener("click", function (ev) {
    const link = ev.target.closest ? ev.target.closest("[data-menu-reread]") : null;
    if (!link || !root.contains(link)) return;
    const row = link.closest("[data-menu-product]");
    const product = row ? row.getAttribute("data-product-id") : selected ? selected.getAttribute("data-product-id") : null;
    const url = new URL(link.getAttribute("href"), global.location.href);
    const query = search ? search.value.trim() : "";
    ["q", "show", "category", "closed", "product", "at"].forEach(function (key) { url.searchParams.delete(key); });
    if (query) url.searchParams.set("q", query);
    if (categorySelect && categorySelect.value) url.searchParams.set("category", categorySelect.value);
    closedCategories().forEach(function (title) { url.searchParams.append("closed", title); });
    if (chosen() !== "all") url.searchParams.set("show", chosen());
    if (product) url.searchParams.set("product", product);
    url.searchParams.set("at", row || (detail && detail.contains(link)) ? "product" : "page");
    link.setAttribute("href", url.pathname + url.search);
  });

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

    // The pressed button may now be hidden (the status changed): keep focus where it was, in the row or in the details.
    if (button.hidden || !button.isConnected) {
      const next = detail && detail.contains(button) ? firstVisibleDetailAction() : firstVisibleAction(row);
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
      identity: { primary: row.getAttribute("data-product-name") || "", detail: price ? price.getAttribute("data-price-text") || "" : "" },
      confirmLabel: messages.takeOffSale,
      confirmClass: "btn-danger",
      initialFocus: "cancel",
      trigger: button,
      focusFallback: function () { return detail && detail.contains(button) ? firstVisibleDetailAction() : firstVisibleAction(row); }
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

  // --- One product's price (WAS-295) ---

  const priceDialog = root.querySelector("[data-price-dialog]");
  const priceForm = priceDialog ? priceDialog.querySelector("[data-price-form]") : null;
  const priceInput = priceDialog ? priceDialog.querySelector("[data-price-dialog-input]") : null;
  const priceError = priceDialog ? priceDialog.querySelector("[data-price-dialog-error]") : null;
  const priceAlert = priceDialog ? priceDialog.querySelector("[data-price-dialog-alert]") : null;
  const priceSave = priceDialog ? priceDialog.querySelector("[data-price-dialog-save]") : null;
  // Per product id: the timer of its next price check, when following started and the number of its newest request.
  const priceFollows = new Map();
  let priceRow = null;
  let priceReturnFocus = null;

  function priceModal() {
    if (!priceDialog || !global.bootstrap || !global.bootstrap.Modal) return null;
    return global.bootstrap.Modal.getOrCreateInstance(priceDialog);
  }

  function setPriceFieldError(text) {
    if (!priceInput || !priceError) return;
    priceError.textContent = text || "";
    priceInput.classList.toggle("is-invalid", !!text);
    if (text) priceInput.setAttribute("aria-invalid", "true");
    else priceInput.removeAttribute("aria-invalid");
  }

  function setPriceAlert(text, tone) {
    if (!priceAlert) return;
    priceAlert.textContent = text || "";
    priceAlert.className = "alert wasla-menu__price-alert alert-" + ({ success: "success", warning: "warning", danger: "danger" }[tone] || "info");
    priceAlert.hidden = !text;
  }

  function setPriceBusy(busy) {
    priceInFlight = busy;
    if (priceSave) {
      if (busy) priceSave.setAttribute("aria-disabled", "true");
      else priceSave.removeAttribute("aria-disabled");
    }
    if (priceForm) priceForm.setAttribute("aria-busy", busy ? "true" : "false");
    detailChanged(null);
  }

  // The dialog says what the row says: the product, the branch and the price last read from the platform, with its time.
  function openPriceDialog(row, returnFocus) {
    const modal = priceModal();
    if (!modal || !priceInput) return;
    priceRow = row;
    priceReturnFocus = returnFocus || null;
    const price = row.querySelector("[data-product-price]");
    const kind = price ? price.getAttribute("data-price") : "none";
    const product = priceDialog.querySelector("[data-price-dialog-product]");
    const current = priceDialog.querySelector("[data-price-dialog-current]");
    const read = priceDialog.querySelector("[data-price-dialog-read]");
    if (product) product.textContent = row.getAttribute("data-product-name") || "";
    if (current) current.textContent = kind === "none" || !price ? messages.priceCurrentNone || "" : price.getAttribute("data-price-text") || textOf(price);
    if (read) read.textContent = textOf(headRead);
    priceInput.value = row.getAttribute("data-price-input") || "";
    setPriceFieldError("");
    setPriceAlert("", "info");
    modal.show();
  }

  if (priceDialog) {
    priceDialog.addEventListener("shown.bs.modal", function () {
      if (!priceInput) return;
      priceInput.focus({ preventScroll: true });
      priceInput.select();
    });
    priceDialog.addEventListener("hidden.bs.modal", function () {
      const target = priceReturnFocus && priceReturnFocus.isConnected ? priceReturnFocus : null;
      priceReturnFocus = null;
      priceRow = null;
      if (target) target.focus({ preventScroll: true });
    });
    if (priceInput) priceInput.addEventListener("input", function () { setPriceFieldError(""); });
  }

  if (detail) {
    detail.addEventListener("click", function (ev) {
      const button = ev.target.closest ? ev.target.closest("[data-detail-price-edit]") : null;
      if (!button || !selected || button.getAttribute("aria-disabled") === "true") return;
      const row = selected;
      if (isWide()) {
        openPriceDialog(row, button);
        return;
      }
      // From the sheet: the sheet closes first (a dialog cannot open inside another), and the focus goes back to the
      // product's name when the price dialog closes.
      const offcanvas = sheet();
      const name = row.querySelector("[data-product-open]");
      if (!offcanvas) return;
      sheetTrigger = null;
      detail.addEventListener("hidden.bs.offcanvas", function () { openPriceDialog(row, name); }, { once: true });
      offcanvas.hide();
    });
  }

  async function postPrice(fields) {
    const token = antiforgeryToken();
    const body = new URLSearchParams();
    body.set("__RequestVerificationToken", token);
    Object.keys(fields).forEach(function (key) { body.set(key, fields[key]); });
    let response;
    try {
      response = await fetch(options.priceUrl, {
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
    // Without an answer the price may have been sent: the press keeps its key, so pressing again gets the same request.
    if (!data || response.status >= 500 || typeof data.message !== "string") return { kind: "noAnswer" };
    return { kind: "answer", data: data };
  }

  // The row's price, from a provider read only: the read that verified a request, or a fresh read that showed it.
  function applyPrice(row, answer) {
    if (!answer.price) return;
    const price = row.querySelector("[data-product-price]");
    if (!price) return;
    price.textContent = answer.price;
    price.setAttribute("data-price-text", answer.price);
    price.setAttribute("data-price", answer.priceInput && /^0+([.,\u066B]0+)?$/.test(answer.priceInput) ? "zero" : "set");
    if (answer.priceInput) row.setAttribute("data-price-input", answer.priceInput);
  }

  // The price request's badges, what was asked and its message, as the server renders them.
  function applyPriceRequest(row, answer) {
    if (!Array.isArray(answer.badges)) return;
    row.setAttribute("data-price-badges", answer.badges.map(function (badge) { return badge.kind || ""; }).join(" "));
    const line = row.querySelector("[data-price-request]");
    if (line) {
      const slot = line.querySelector("[data-price-badges-slot]");
      if (slot) {
        slot.replaceChildren();
        if (answer.badges.length > 0) {
          const list = document.createElement("ul");
          list.className = "wasla-command-badges";
          list.setAttribute("aria-label", messages.badgesLabel || "");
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
      const text = line.querySelector("[data-price-request-text]");
      if (text) text.textContent = answer.request || "";
      line.hidden = answer.badges.length === 0;
    }
    const message = row.querySelector("[data-price-message]");
    if (message) {
      message.textContent = answer.message || "";
      message.setAttribute("data-tone", answer.tone || "info");
    }
  }

  function setPriceProgress(row, under) {
    if (under) row.setAttribute("data-price-in-progress", "true");
    else row.removeAttribute("data-price-in-progress");
  }

  function priceFollowOf(productId) {
    let follow = priceFollows.get(productId);
    if (!follow) {
      follow = { timer: null, since: 0, seq: 0 };
      priceFollows.set(productId, follow);
    }
    return follow;
  }

  function stopFollowingPrice(productId) {
    const follow = priceFollowOf(productId);
    if (follow.timer) clearTimeout(follow.timer);
    follow.timer = null;
    follow.since = 0;
  }

  function startFollowingPrice(productId) {
    const follow = priceFollowOf(productId);
    if (!follow.since) follow.since = Date.now();
    if (Date.now() - follow.since > followMaxMs) {
      stopFollowingPrice(productId);
      return;
    }
    if (follow.timer) clearTimeout(follow.timer);
    follow.timer = setTimeout(function () { checkPrice(productId); }, followIntervalMs);
  }

  // One check of a price request under way: Wasla's database only, never the platform.
  async function checkPrice(productId) {
    const follow = priceFollowOf(productId);
    follow.timer = null;
    const targets = rowsOf(productId);
    if (targets.length === 0 || !targets.some(function (r) { return r.getAttribute("data-price-in-progress") === "true"; })) {
      stopFollowingPrice(productId);
      return;
    }
    if (document.hidden || priceInFlight) {
      startFollowingPrice(productId);
      return;
    }
    const seq = ++follow.seq;
    let response;
    let data = null;
    try {
      response = await fetch(options.priceUrl + "?productId=" + encodeURIComponent(productId), {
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
      stopFollowingPrice(productId);
      targets.forEach(function (r) {
        setPriceProgress(r, false);
        applyPriceRequest(r, { badges: [], message: messages.notFound, tone: "danger" });
      });
      return;
    }
    if (!data || typeof data.message !== "string") {
      startFollowingPrice(productId);
      return;
    }
    const under = data.inProgress === true;
    targets.forEach(function (r) {
      applyPrice(r, data);
      applyPriceRequest(r, data);
      setPriceProgress(r, under);
      detailChanged(r);
    });
    updateChoiceCounts();
    if (under) {
      startFollowingPrice(productId);
    } else {
      stopFollowingPrice(productId);
      if (data.message) announce(format(messages.productAnnouncement, [targets[0].getAttribute("data-product-name") || "", data.message]));
    }
  }

  async function sendPrice() {
    const row = priceRow;
    if (!row || !priceInput || priceInFlight) return;
    const productId = row.getAttribute("data-product-id");
    const name = row.getAttribute("data-product-name") || "";
    const targets = rowsOf(productId);
    // A check of this product's price still out was asked before this press: its answer is dropped.
    priceFollowOf(productId).seq++;
    setPriceFieldError("");
    setPriceAlert(messages.sending, "info");
    setPriceBusy(true);

    let result;
    try {
      const fields = { productId: productId, price: priceInput.value };
      fields[options.keyField || "idempotencyKey"] = row.getAttribute("data-price-key") || "";
      result = await postPrice(fields);
    } finally {
      setPriceBusy(false);
    }

    if (result.kind === "notFound") {
      setPriceAlert(messages.notFound, "danger");
      return;
    }
    if (result.kind !== "answer") {
      setPriceAlert(messages.noAnswer, "warning");
      return;
    }

    const answer = result.data;
    if (answer.nextKey) targets.forEach(function (r) { r.setAttribute("data-price-key", answer.nextKey); });
    if (answer.fieldError) {
      setPriceAlert("", "info");
      setPriceFieldError(answer.fieldError);
      priceInput.focus({ preventScroll: true });
      return;
    }
    if (answer.refused) {
      // Nothing was sent: the dialog stays open and says why.
      setPriceAlert(answer.message, answer.tone);
      announce(format(messages.productAnnouncement, [name, answer.message]));
      return;
    }

    targets.forEach(function (r) {
      applyPrice(r, answer);
      applyPriceRequest(r, answer);
      setPriceProgress(r, answer.inProgress === true);
      detailChanged(r);
    });
    updateChoiceCounts();
    if (answer.inProgress === true) {
      stopFollowingPrice(productId);
      startFollowingPrice(productId);
    } else {
      stopFollowingPrice(productId);
    }
    const modal = priceModal();
    if (modal) modal.hide();
    announce(format(messages.productAnnouncement, [name, answer.message]));
  }

  if (priceForm) {
    priceForm.addEventListener("submit", function (ev) {
      ev.preventDefault();
      if (priceSave && priceSave.getAttribute("aria-disabled") === "true") return;
      sendPrice();
    });
  }

  // A price request still under way when the page opened (or was reloaded) is followed again.
  rows.forEach(function (row) {
    if (row.getAttribute("data-price-in-progress") === "true") startFollowingPrice(row.getAttribute("data-product-id"));
  });

  // The page's context after Read again or Refresh: the search, the choice and the product put back, the product shown
  // whatever they say until the operator changes them, and the focus where the operator pressed. The address is then
  // cleaned, so a later reload starts as usual.
  (function restoreContext() {
    const params = new URLSearchParams(global.location.search);
    const query = params.get("q");
    const show = params.get("show");
    const product = params.get("product");
    const at = params.get("at");
    const category = params.get("category");
    const closed = params.getAll("closed");
    const kept = product ? rowsOf(product)[0] || null : null;
    if (query !== null || show !== null || product !== null || category !== null || closed.length > 0) {
      if (search && query) search.value = query;
      if (show && choices[show]) filters.forEach(function (input) { input.checked = input.value === show; });
      // A category the new read no longer has falls back to all of them.
      if (categorySelect && category && Array.prototype.some.call(categorySelect.options, function (o) { return o.value === category; })) {
        categorySelect.value = category;
      }
      sections.forEach(function (section) {
        setSectionOpen(section, closed.indexOf(section.getAttribute("data-section-title") || "") === -1);
      });
      // The product looked at stays in view: its category opens.
      if (kept) {
        const keptSection = kept.closest("[data-menu-section]");
        if (keptSection) setSectionOpen(keptSection, true);
      }
      applyFilters(kept ? product : null);
      ["q", "show", "category", "closed", "product", "at"].forEach(function (key) { params.delete(key); });
      const rest = params.toString();
      global.history.replaceState(global.history.state, "", global.location.pathname + (rest ? "?" + rest : "") + global.location.hash);
    }

    // The product looked at, else the first one followed, else the first one: the panel beside the list is never empty.
    const first = kept || rows.filter(isFollowed)[0] || rows[0] || null;
    if (first) select(first);
    if (!kept) return;
    const target = at === "page"
      ? root.querySelector(".wasla-menu__refresh")
      : (kept.querySelector("[data-product-reread]:not([hidden])") || kept.querySelector("[data-product-open]"));
    if (target) {
      target.focus({ preventScroll: true });
      if (at !== "page") kept.scrollIntoView({ block: "center", behavior: "instant" });
    }
  })();

  if (wide) {
    // Back to a wide screen with the sheet open: the panel shows the same product beside the list.
    wide.addEventListener("change", function () { renderDetail(); });
  }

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
    const duePrices = new Set();
    rows.forEach(function (row) {
      if (row.getAttribute("data-price-in-progress") === "true") duePrices.add(row.getAttribute("data-product-id"));
    });
    duePrices.forEach(function (productId) {
      stopFollowingPrice(productId);
      priceFollowOf(productId).since = Date.now();
      checkPrice(productId);
    });
  }

  document.addEventListener("visibilitychange", recheckUnderWay);
  global.addEventListener("online", recheckUnderWay);
})(window);
