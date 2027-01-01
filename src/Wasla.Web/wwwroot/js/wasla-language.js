// The other open tabs follow a language change (WAS-405). The language is one cookie of this browser and address
// (CultureCookie.cs), and the texts come from the server, so a tab follows by loading its own address again.
// - How a tab hears of it: the page that opens in the new language writes it to localStorage, which tells the other tabs of
//   the same address and no one else. A tab that was asleep looks at the cookie when it is shown again.
// - A tab waits while something would be lost: an open dialog, side window or menu, a message still showing, typed text that
//   is not saved, a press, a request that changes something, or a page that is already leaving.
// - It asks for its own address first and loads again only when the answer is a page in the new language. Without a
//   connection, after the session has ended, or for an address that no longer opens, the page stays as it is.
// Nothing is looked at while a page loads, so tabs cannot send each other round in circles.
// _LanguageFollow.cshtml says which pages load it. In the markup: data-language-stays keeps a page as it is while the element
// is shown, and data-saves-itself marks controls whose change is saved at once.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaLanguage = api.start(root);
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const STORAGE_KEY = "Wasla.language";
  const LOOK_AGAIN_MS = 1000;
  // What a click or a key started (a dialog that is still being fetched, an answer still being shown) is over by then.
  const QUIET_MS = 3000;
  const NO_ANSWER_RETRY_MS = 30000;
  // A page that is leaving stays for as long as the server takes, for example while a restaurant is being set up. A
  // download looks the same and leaves the page open, so it does not count for ever.
  const LEAVING_MS = 300000;
  const OPEN = [
    "[data-language-stays]:not(.d-none):not([hidden])",
    ".modal.show", ".offcanvas.show", ".offcanvas.showing", ".dropdown-menu.show", "dialog[open]",
    "[data-wasla-nav=\"trigger\"][aria-expanded=\"true\"]",
    ".wasla-toast", "[data-request-notice]",
    // Orders picked for a courier (Deliveries).
    "[data-pick][aria-pressed=\"true\"]"
  ].join(",");

  /** The language of ASP.NET Core's culture cookie ("c=tr-TR|uic=tr-TR"), or null. */
  function cookieLanguage(cookies) {
    const cookie = /(?:^|;\s*)\.AspNetCore\.Culture=([^;]+)/.exec(cookies || "");
    if (!cookie) return null;
    try {
      const language = /(?:^|\|)uic=([^|]+)/.exec(decodeURIComponent(cookie[1]));
      return language ? language[1] : null;
    } catch (_) {
      return null;
    }
  }

  /** Whether the control shows something else than the page brought. */
  function isChanged(control) {
    if (control.type === "checkbox" || control.type === "radio") return control.checked !== control.defaultChecked;
    if (control.type === "file") return !!(control.files && control.files.length);
    if (control.options) {
      const options = Array.prototype.slice.call(control.options);
      // Without a marked option the browser shows the first one.
      const brought = options.some(function (option) { return option.defaultSelected; });
      return options.some(function (option, i) { return option.selected !== (brought ? option.defaultSelected : i === 0); });
    }
    return control.value !== control.defaultValue;
  }

  function start(win) {
    const doc = win.document;
    const own = doc.documentElement.lang;
    const now = function () { return win.Date.now(); };
    const send = win.fetch;
    const holds = [];
    const lastWords = [];
    const changed = new Set();
    let changing = 0;
    let pressed = false;
    let usedAt = -Infinity;
    let leavingUntil = -Infinity;
    let timer = null;
    let asking = false;

    function hasUnsaved() {
      changed.forEach(function (control) {
        if (!control.isConnected || !isChanged(control)) changed.delete(control);
      });
      return changed.size > 0;
    }

    function isBusy() {
      return changing > 0 || pressed || now() - usedAt < QUIET_MS || now() < leavingUntil
        || !!doc.querySelector(OPEN) || hasUnsaved()
        || holds.some(function (hold) { return hold(); });
    }

    function wanted() {
      const language = cookieLanguage(doc.cookie);
      return language && language !== own ? language : null;
    }

    function lookIn(ms) {
      win.clearTimeout(timer);
      timer = win.setTimeout(look, ms);
    }

    function look() {
      win.clearTimeout(timer);
      const language = wanted();
      if (!language || asking) return;
      if (isBusy()) {
        lookIn(LOOK_AGAIN_MS);
        return;
      }

      asking = true;
      send.call(win, win.location.href, { cache: "no-store" }).then(function (answer) {
        // A redirect leads somewhere else, most often to the sign-in page.
        return answer.ok && !answer.redirected ? answer.text() : "";
      }).then(function (page) {
        asking = false;
        // Changed again meanwhile, or something was opened: from the beginning.
        if (wanted() !== language || isBusy()) {
          look();
          return;
        }
        if (!new RegExp("<html[^>]*\\slang=\"" + language.replace(/[^\w-]/g, "") + "\"").test(page)) return;
        lastWords.forEach(function (say) { say(); });
        win.location.reload();
      }, function () {
        asking = false;
        lookIn(NO_ANSWER_RETRY_MS);
      });
    }

    // Every request that changes something goes through here, whichever script sends it: leaving the page would cut it off.
    if (typeof send === "function") {
      win.fetch = function (input, init) {
        const answer = send.apply(win, arguments);
        const method = String((init && init.method) || (input && input.method) || "GET").toUpperCase();
        if (method === "GET" || method === "HEAD") return answer;
        changing += 1;
        const done = function () {
          changing -= 1;
          usedAt = now();
        };
        answer.then(done, done);
        return answer;
      };
    }

    function onChange(event) {
      const control = event.target;
      if (control && control.closest && !control.closest("[data-saves-itself]") && "value" in control) changed.add(control);
    }

    function use() { usedAt = now(); }
    function release() {
      if (pressed) use();
      pressed = false;
    }

    doc.addEventListener("input", onChange, true);
    doc.addEventListener("change", onChange, true);
    doc.addEventListener("pointerdown", function () { pressed = true; }, true);
    doc.addEventListener("pointerup", release, true);
    doc.addEventListener("pointercancel", release, true);
    doc.addEventListener("keydown", use, true);
    win.addEventListener("blur", release);
    win.addEventListener("beforeunload", function () { leavingUntil = now() + LEAVING_MS; });

    win.addEventListener("storage", function (event) { if (event.key === STORAGE_KEY) look(); });
    doc.addEventListener("visibilitychange", function () { if (!doc.hidden) look(); });
    win.addEventListener("pageshow", function (event) {
      if (!event.persisted) return;
      leavingUntil = -Infinity;
      look();
    });

    // This page came in the language of the cookie: the other tabs hear of it when it is a new one.
    try {
      if (cookieLanguage(doc.cookie) === own && win.localStorage.getItem(STORAGE_KEY) !== own) {
        win.localStorage.setItem(STORAGE_KEY, own);
      }
    } catch (_) { /* storage blocked: the other tabs follow when they are shown again */ }

    return {
      /** hold() returns true while the page must not be loaded again. */
      holdWhile: function (hold) { holds.push(hold); },
      /** say() runs right before the page is loaded again. */
      beforeReload: function (say) { lastWords.push(say); }
    };
  }

  return { STORAGE_KEY: STORAGE_KEY, OPEN: OPEN, cookieLanguage: cookieLanguage, isChanged: isChanged, start: start };
});
