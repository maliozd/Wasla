// The setup page of the restaurant's own order page (WAS-410). Every state of the left side has an address, and every press on it
// is a link or a form; this script asks for the same addresses and puts only the left side in its place, so the preview beside it
// stays where it is. Besides that:
// - what is typed and not saved stays in this tab over a reload, a change of language and a look at another step;
// - a product or a category that was changed is saved when something else is pressed, and a refusal keeps the page where it is;
// - the preview follows the typing (setup-preview.js).
// A list under review is a page of its own here: its scripts (menu-import.js, menu-import-kept.js) keep it, only the preview follows,
// and nothing else that could be sent stands beside it.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  const STORAGE_KEY = "Wasla.setup.typed";
  const ANTIFORGERY = "__RequestVerificationToken";
  // The name typed for the restaurant's own domain: a row beside whatever step is open.
  const DOMAIN = "domain";
  const PHOTO = /^Photo\.(Small|Large|Source)$/;
  // As the stylesheet: below it the page is the second tab, and the keyboard of a phone must not open by itself.
  const WIDE = "(min-width: 768px)";

  // --- What is typed and not saved ---

  /** The fields of a form as they would be sent, without the token: the page that opens brings its own. */
  function typedFields(form) {
    return Array.from(new root.FormData(form)).filter(function (field) { return field[0] !== ANTIFORGERY && typeof field[1] === "string"; });
  }

  function readKept(win) {
    try {
      const kept = JSON.parse(win.sessionStorage.getItem(STORAGE_KEY));
      return kept && typeof kept === "object" ? kept : {};
    } catch (_) {
      return {};
    }
  }

  /** Keeps the fields of one form, or forgets them (null). A photo that does not fit is left out rather than the words. */
  function keep(win, key, fields) {
    const kept = readKept(win);
    if (fields) kept[key] = fields; else delete kept[key];
    try {
      win.sessionStorage.setItem(STORAGE_KEY, JSON.stringify(kept));
    } catch (_) {
      if (!fields || !fields.some(function (field) { return PHOTO.test(field[0]) && field[1]; })) return;
      keep(win, key, fields.filter(function (field) { return !/^Photo\./.test(field[0]); }));
    }
  }

  /** What one person typed in this tab is not for the next one who signs in. */
  function claim(win, user) {
    if (readKept(win).user === user) return;
    try { win.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({ user: user })); } catch (_) { /* nothing can be kept */ }
  }

  /** The fields that were changed since the form came. A name whose last value was taken away stands with null. */
  function changedFields(served, typed) {
    const of = function (fields, name) { return fields.filter(function (field) { return field[0] === name; }); };
    return Array.from(new Set(served.concat(typed).map(function (field) { return field[0]; })))
      .filter(function (name) { return JSON.stringify(of(served, name)) !== JSON.stringify(of(typed, name)); })
      .flatMap(function (name) { return of(typed, name).length ? of(typed, name) : [[name, null]]; });
  }

  /** What was changed here over what is stored now: a colleague may have saved the other fields meanwhile. */
  function over(stored, kept) {
    return stored.filter(function (field) { return !kept.some(function (own) { return own[0] === field[0]; }); })
      .concat(kept.filter(function (field) { return field[1] !== null; }));
  }

  /** The address of a state without what was only said once. */
  function lasting(address, base) {
    const url = new URL(address, base);
    url.searchParams.delete("saved");
    return url.pathname + url.search;
  }

  /** The one pair of times goes to every day when the week is opened, but not again over what was typed there since. */
  function copyHours(copied, opens, closes) {
    const pair = opens + "|" + closes;
    return copied === pair ? null : pair;
  }

  function bind(doc) {
    const page = doc.querySelector("[data-setup]");
    if (!page) return;
    const body = page.querySelector("[data-setup-body]");
    const requests = root.WaslaRequests;
    const messages = root.waslaOwnChannelMessages || {};
    const preview = root.WaslaSetupPreview ? root.WaslaSetupPreview.create(page) : null;
    const isWide = function () { return root.matchMedia(WIDE).matches; };

    let busy = false;
    let changed = false;
    let hours = null;
    // The open form as it is stored, the address of the state that is shown, and whether Back was pressed while another one was on its way.
    let served = null;
    let shownAt = null;
    let missed = false;

    const pane = function () { return body.querySelector("[data-setup-pane]"); };
    const openForm = function () { return body.querySelector("[data-setup-form]"); };
    const review = function () { return body.querySelector("[data-import-review]"); };

    // --- The form that is open ---

    /** A product is kept whole: it is saved only as the version it was typed on. A step has no version, so only its changes are. */
    const isWhole = function (form) { return form.hasAttribute("data-save-on-leave"); };

    function keepOpen() {
      const form = openForm();
      if (!form || !changed) return;
      const fields = isWhole(form) || !served ? typedFields(form) : changedFields(served, typedFields(form));
      keep(root, form.getAttribute("data-setup-form"), fields.length ? fields : null);
    }

    function showPreview(options) {
      if (!preview) return;
      const now = pane();
      preview.show(Object.assign({
        draft: now.getAttribute("data-preview"), form: openForm() || review(),
        product: now.getAttribute("data-product"), category: now.getAttribute("data-category"), saved: now.getAttribute("data-saved"), step: now.getAttribute("data-step")
      }, options));
    }

    /** What the scripts of the single parts do with a part that was just put in. */
    function bindPane() {
      const now = pane();
      root.WaslaOwnChannelPage.bindParts(now);
      root.WaslaProductForm.bind(now);
      root.WaslaProductPhoto.bind(now);
      root.WaslaShareCard.bind(now);
      bindDomain(now);
      if (root.WaslaChoiceRule) root.WaslaChoiceRule.show(now);

      const same = now.querySelector("[data-same-hours]");
      const days = Array.from(now.querySelectorAll(".wasla-setup__week [data-day]"));
      if (!same) return;
      const opens = now.querySelector(".wasla-setup__every [data-opens]");
      const closes = now.querySelector(".wasla-setup__every [data-closes]");
      hours = same.checked && !changed ? null : copyHours(null, opens.value, closes.value);
      same.addEventListener("change", function () {
        const pair = same.checked ? null : copyHours(hours, opens.value, closes.value);
        if (pair === null) return;
        hours = pair;
        days.forEach(function (day) {
          day.querySelector("[data-opens]").value = opens.value;
          day.querySelector("[data-closes]").value = closes.value;
          day.dispatchEvent(new root.Event("input"));
        });
      });
    }

    /** The name stays in this tab while it is typed, and another name makes the answer to the last one disappear. */
    function bindDomain(now) {
      const field = now.querySelector("[data-domain-name]");
      if (!field) return;
      const kept = readKept(root)[DOMAIN];
      if (kept && !field.value) {
        field.value = kept[0][1];
        field.closest("details").open = true;
      }
      field.addEventListener("input", function () {
        keep(root, DOMAIN, field.value.trim() ? [[field.name, field.value]] : null);
        const answer = now.querySelector("[data-domain-answer]");
        if (answer) answer.remove();
      });
    }

    // --- Another state of the left side ---

    function parse(html) {
      return new root.DOMParser().parseFromString(html, "text/html").querySelector("[data-setup-pane]");
    }

    /** Asks for a state. Null when there is none to show: then it was said why, or the browser is on its way elsewhere. */
    async function ask(address, form, onlyLooks) {
      const saves = !!form && !onlyLooks;
      const result = await requests.send(address, {
        method: form ? "POST" : "GET", body: form, headers: { "X-Requested-With": "XMLHttpRequest" }, cache: "no-store"
      });
      if (requests.showProblem(result.problem, { change: saves })) return null;
      if (result.problem || result.response.status >= 500) {
        root.WaslaToast.error(saves ? requests.saveUnknownText() : messages.failed);
        return null;
      }
      const next = parse(await result.response.text());
      if (next) return { pane: next, address: result.response.redirected || !form ? result.response.url : null, refused: !!form && !result.response.redirected };
      // Another page: the right ended, or a page of its own.
      if (result.response.ok && result.response.redirected) root.location.assign(result.response.url);
      else root.location.reload();
      return null;
    }

    /** The same state with what this tab kept of its form. */
    async function withKept(state) {
      const form = state.pane.querySelector("[data-setup-form]");
      const fields = form && readKept(root)[form.getAttribute("data-setup-form")];
      if (!fields) return state;
      const stored = typedFields(form);
      const data = new root.FormData();
      (isWhole(form) ? fields : over(stored, fields))
        .concat([["look", "true"], [ANTIFORGERY, form.querySelector("[name='" + ANTIFORGERY + "']").value]])
        .forEach(function (field) { data.append(field[0], field[1]); });
      const typed = await ask(form.getAttribute("action"), data, true);
      return typed ? { pane: typed.pane, address: state.address, refused: false, typed: true, stored: stored } : state;
    }

    function put(state, options) {
      const before = pane();
      const wasOpen = before.getAttribute("data-step");
      const wasState = before.getAttribute("data-state");
      changed = state.refused || !!state.typed;
      body.replaceChildren(doc.adoptNode(state.pane));
      const now = pane();
      // A refused form shows what was typed; what is stored is still what it was.
      if (!state.refused) served = state.stored || (openForm() && typedFields(openForm()));
      // A step that is opened unfolds; the same step with another form in it stands still.
      now.classList.toggle("is-still", wasOpen === now.getAttribute("data-step"));
      if (state.address) {
        const address = lasting(state.address, root.location.href);
        if (options.push !== false && address !== root.location.pathname + root.location.search) root.history.pushState(null, "", address);
        shownAt = address;
        followLanguage(address);
      }
      showEye(now);
      bindPane();
      if (now.getAttribute("data-success")) root.WaslaToast.success(now.getAttribute("data-success"));
      if (now.getAttribute("data-error")) root.WaslaToast.error(now.getAttribute("data-error"));
      place(now, options, wasOpen !== now.getAttribute("data-step") || wasState !== now.getAttribute("data-state"));
      showPreview({ moved: true });
    }

    function showEye(now) {
      const seen = page.querySelector("[data-seen]");
      seen.firstElementChild.className = "bi " + now.getAttribute("data-eye");
      seen.lastElementChild.textContent = now.getAttribute("data-seen-text");
    }

    /** The language links come back to the state that is open. */
    function followLanguage(address) {
      doc.querySelectorAll("a[href*='returnUrl=']").forEach(function (link) {
        link.setAttribute("href", link.getAttribute("href").replace(/returnUrl=[^&#]*/, "returnUrl=" + encodeURIComponent(address)));
      });
    }

    function settle(element, block, behavior) {
      if (element) element.scrollIntoView({ block: block || "nearest", behavior: behavior || (root.matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth") });
    }

    /** Where the focus goes: the field to correct, the opened form, the thing that was pressed, or the step that opened. */
    function place(now, options, isOther) {
      const wrong = now.querySelector("[aria-invalid='true']") || now.querySelector("[data-form-refused]");
      if (wrong) {
        const folded = wrong.closest("details:not([open])");
        if (folded) folded.open = true;
        wrong.focus({ preventScroll: true });
        settle(wrong, "center");
        return;
      }
      const form = now.querySelector("[data-save-on-leave]");
      const moved = options.from && options.from.indexOf("move-") === 0;
      if (form && !moved) {
        const field = form.querySelector("[data-setup-focus]");
        if (!options.stays) showForm(form);
        // On a phone the keyboard would cover the form that just opened; the focus still goes there, for a screen reader.
        const onField = isWide() || form.matches(".wasla-setup__name");
        if (!onField) form.tabIndex = -1;
        (onField ? field : form).focus({ preventScroll: true });
        return;
      }
      const again = options.from && now.querySelector("[data-from='" + options.from + "']");
      if (again) {
        again.focus({ preventScroll: true });
        settle(now.querySelector(".is-saved") || again);
        return;
      }
      if (!isOther) return;
      const title = now.querySelector("[data-setup-title]") || now.querySelector("[data-own-channel-state] button");
      if (title) title.focus({ preventScroll: true });
      if (now.getAttribute("data-state") === "Setup" || !now.querySelector(".wasla-setup__step.is-open")) root.scrollTo({ top: 0 });
      showOpen(now);
    }

    function showForm(form, behavior) {
      settle(form, form.offsetHeight > root.innerHeight * 0.7 ? "start" : "nearest", behavior);
    }

    /** Brings the open step into view. It is measured once it has unfolded. */
    function showOpen(now) {
      const open = now.querySelector(".wasla-setup__step.is-open");
      if (open) Promise.allSettled(open.getAnimations({ subtree: true }).map(function (animation) { return animation.finished; })).then(function () {
        if (!open.isConnected) return;
        const at = open.getBoundingClientRect();
        if (at.top > root.innerHeight * 0.45 || at.top < 0) settle(open, "start");
      });
    }

    function setBusy(value) {
      busy = value;
      if (value) body.setAttribute("aria-busy", "true"); else body.removeAttribute("aria-busy");
      if (!value && missed) follow();
    }

    /** Back and Forward: the state follows the address. When it cannot, the address goes back to the state that is shown. */
    async function follow() {
      missed = busy;
      if (busy) return;
      await go(root.location.href, null, { push: false });
      if (!busy && shownAt && shownAt !== root.location.pathname + root.location.search) root.history.pushState(null, "", shownAt);
    }

    /**
     * Goes to another state. A changed product or category is saved first: what was typed is not lost by pressing beside it, and when
     * it cannot be saved the page says so and stays.
     */
    async function go(address, form, options) {
      if (busy) return;
      setBusy(true);
      let saved = null;
      try {
        const left = openForm();
        if (left && !options.leaves && changed && left.hasAttribute("data-save-on-leave")) {
          saved = await ask(left.getAttribute("action"), new root.FormData(left));
          if (!saved) return;
          if (saved.refused) { put(saved, {}); return; }
          keep(root, left.getAttribute("data-setup-form"), null);
          changed = false;
        } else if (left && options.forgets) {
          keep(root, left.getAttribute("data-setup-form"), null);
          changed = false;
        } else {
          keepOpen();
        }

        let state = await ask(address, form);
        if (!state) {
          // What was saved on the way is shown as saved: a form that stayed would save it a second time.
          if (saved) put(saved, {});
          return;
        }
        if (options.saves && !state.refused) {
          keep(root, options.saves, null);
          changed = false;
        }
        if (!state.refused) state = await withKept(state);
        put(state, options);
      } finally {
        setBusy(false);
      }
    }

    // --- Presses ---

    const isPlain = function (event) { return event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey; };

    body.addEventListener("click", function (event) {
      const link = event.target.closest("a[href]");
      if (!link || event.defaultPrevented || !isPlain(event) || link.target || link.hasAttribute("download") || review()) return;
      if (link.hasAttribute("data-import-copy")) {
        // The platform's answer takes a moment; the page that shows the list comes after it.
        link.setAttribute("aria-disabled", "true");
        link.classList.add("is-fetching");
        link.textContent = messages.fetching;
        return;
      }
      const url = new URL(link.href, root.location.href);
      if (url.origin !== root.location.origin || url.pathname !== page.getAttribute("data-setup")) return;
      event.preventDefault();
      const form = link.closest("[data-setup-form]");
      const cancels = link.hasAttribute("data-setup-cancel");
      go(url.href, null, { from: cancels && form ? form.getAttribute("data-back") : link.getAttribute("data-from"), leaves: cancels, forgets: cancels });
    });

    /** What is asked before a press is carried out; null for everything else. */
    function question(button) {
      if (button.hasAttribute("data-stop")) return { title: messages.confirmStopTitle, body: messages.confirmStopBody, confirmLabel: messages.stop, confirmClass: "btn-danger" };
      if (!button.hasAttribute("data-product-remove")) return null;
      return { title: messages.confirmRemoveTitle, body: messages.confirmRemoveBody, identity: { primary: button.getAttribute("data-product-remove") }, confirmLabel: messages.remove, confirmClass: "btn-danger" };
    }

    body.addEventListener("submit", async function (event) {
      const form = event.target;
      if (event.defaultPrevented || form.matches("[data-import-review]")) return;
      event.preventDefault();
      if (busy) return;
      const button = event.submitter;
      const asked = button && question(button);
      if (asked && !await root.WaslaConfirm.ask(Object.assign({ trigger: button }, asked))) return;
      // The button's own name and value belong to what is sent.
      const data = new root.FormData(form, button && button.form === form ? button : undefined);
      const isOpenForm = form.hasAttribute("data-setup-form");
      const removes = !!button && button.hasAttribute("data-product-remove");
      go(button && button.hasAttribute("formaction") ? button.formAction : form.action, data, {
        from: (button && (button.getAttribute("data-from") || button.getAttribute("data-back"))) || form.getAttribute("data-back"),
        leaves: isOpenForm || removes, forgets: removes, saves: isOpenForm ? form.getAttribute("data-setup-form") : form.getAttribute("data-keep")
      });
    });

    body.addEventListener("keydown", function (event) {
      if (event.isComposing) return;
      const form = event.target.closest("[data-save-on-leave]");
      if (event.key === "Escape" && form && form.querySelector("[data-setup-cancel]")) {
        event.preventDefault();
        form.querySelector("[data-setup-cancel]").click();
      } else if (event.key === "Enter" && event.target.matches("[data-options] input")) {
        // Enter in the list of options writes the next one; it does not save the product.
        event.preventDefault();
        event.target.closest("[data-group]").querySelector("[data-add-option]").click();
      }
    });

    // --- Typing ---

    function onTyped(event) {
      const form = openForm();
      if (form && form.contains(event.target)) {
        changed = true;
        showPreview({ field: event.target.name });
      } else if (review() && event.type === "change" && review().contains(event.target)) {
        showPreview({});
      }
    }
    body.addEventListener("input", onTyped);
    body.addEventListener("change", function (event) { if (review()) onTyped(event); });
    body.addEventListener("click", function (event) {
      // Adding or removing an option group is a change as well; in a list, taking a product in or out.
      if (event.target.closest("[data-remove-group], [data-remove-option]")) { changed = true; showPreview({}); }
      if (review() && event.target.closest("[data-toggle], [data-leave], [data-import-all], [data-off-sale-add]")) showPreview({});
    });
    // product-photo.js says what the field shows whenever it is drawn, the first time as well.
    body.addEventListener("productphoto", function (event) {
      const form = openForm();
      const isNew = !!form.querySelector("[data-photo-small]").value;
      const isRemoved = form.querySelector("[data-photo-removed]").value === "true";
      if (event.target.hasAttribute("data-photo-drawn") || isNew || isRemoved) {
        if (event.target.hasAttribute("data-photo-drawn")) changed = true;
        showPreview({});
      }
      event.target.setAttribute("data-photo-drawn", "");
    });
    body.addEventListener("toggle", function (event) {
      if (!event.target.matches("[data-option-groups]") || !event.target.open) return;
      if (!event.target.querySelector("[data-group]")) event.target.querySelector("[data-add-group]").click();
    }, true);

    // --- The page on a phone is the second tab ---

    page.addEventListener("click", function (event) {
      const tab = event.target.closest("[data-setup-view]");
      if (!tab) return;
      event.preventDefault();
      const showsPage = tab.getAttribute("data-setup-view") === "page";
      page.classList.toggle("is-page", showsPage);
      page.querySelectorAll("[data-setup-view]").forEach(function (link) { if (link === tab) link.setAttribute("aria-current", "page"); else link.removeAttribute("aria-current"); });
      root.scrollTo({ top: 0 });
      if (showsPage && preview) preview.shown();
    });

    // --- Leaving, and coming back ---

    doc.addEventListener("visibilitychange", function () { if (doc.hidden) keepOpen(); });
    root.addEventListener("pagehide", keepOpen);
    root.addEventListener("popstate", function () {
      if (root.location.pathname === page.getAttribute("data-setup") && !review()) follow();
    });
    root.addEventListener("pageshow", function (event) {
      if (event.persisted && body.querySelector(".is-fetching")) root.location.reload();
    });

    if (preview) preview.bind();
    if (review()) {
      showPreview({ moved: true });
      return;
    }
    const first = pane();
    // After a reload, or Back to this page, the browser brings the old place back, the last time when everything has loaded. A page
    // that had gone to its open form meanwhile would jump, and a press would land beside what it was meant for.
    const comesBack = ["reload", "back_forward"].includes((root.performance.getEntriesByType("navigation")[0] || {}).type);
    // A refused form that came as a whole page shows values that are not saved.
    changed = !!first.querySelector("[aria-invalid='true'], [data-form-refused]");
    served = !changed && openForm() ? typedFields(openForm()) : null;
    claim(root, page.getAttribute("data-user"));
    bindPane();
    const address = lasting(root.location.href, root.location.href);
    if (root.location.pathname === page.getAttribute("data-setup")) {
      root.history.replaceState(root.history.state, "", address + root.location.hash);
      shownAt = address;
      followLanguage(address);
    }
    if (!changed && openForm() && readKept(root)[openForm().getAttribute("data-setup-form")]) {
      // Until it is there nothing is typed in the stored values.
      setBusy(true);
      body.inert = true;
      withKept({ pane: first, address: null }).finally(function () { body.inert = false; }).then(function (state) {
        if (state.typed) put(state, { stays: comesBack }); else showPreview({ moved: true });
      }).finally(function () { setBusy(false); });
    } else if (first.getAttribute("data-preview")) {
      showPreview({ moved: true });
    }
    if (comesBack) return;
    // Under a finished page an open step starts below the window, for example after a change of language.
    const form = first.querySelector("[data-save-on-leave]");
    if (form) showForm(form, "instant"); else showOpen(first);
  }

  return { STORAGE_KEY: STORAGE_KEY, readKept: readKept, keep: keep, claim: claim, changedFields: changedFields, over: over, lasting: lasting, copyHours: copyHours, bind: bind };
});
