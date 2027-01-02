// The menu import's review page keeps its work over a reload, a tab the phone threw away, a change of language, Back and Forward
// (WAS-425, WAS-426). The server stores nothing before the approval, so the form's fields, the sealed list among them, stay in
// this tab (sessionStorage). The page's address becomes one that can be loaded again; what opens there posts the fields back.
// - Written when the page is hidden or left, which is the last thing a phone tells a tab before it throws it away.
// - Gone when the list was added, is refused as lost, is left with "Cancel" or "Menu", or when a new list is read.
// - Without storage, or with a list that does not fit, the page keeps nothing and works as it does without this script.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root);
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const STORAGE_KEY = "Wasla.menuImport";
  // The page that opens brings its own.
  const ANTIFORGERY = "__RequestVerificationToken";
  // A review page that never arrives (no connection, an error) is asked for again by the person, but not for ever.
  const MOST_TRIES = 3;

  function clear(win) {
    try { win.sessionStorage.removeItem(STORAGE_KEY); } catch (_) { /* nothing could be kept */ }
  }

  function read(win) {
    try {
      const work = JSON.parse(win.sessionStorage.getItem(STORAGE_KEY));
      return work && Array.isArray(work.fields) ? work : null;
    } catch (_) {
      return null;
    }
  }

  /** False when it is not kept. Then nothing is: an older state must not come back in its place. */
  function write(win, work) {
    try {
      win.sessionStorage.setItem(STORAGE_KEY, JSON.stringify(work));
      return true;
    } catch (_) {
      clear(win);
      return false;
    }
  }

  function keepReview(win, form) {
    const doc = win.document;
    const address = form.getAttribute("action");
    let leaving = false;

    function keep() {
      const fields = Array.from(new win.FormData(form)).filter(function (field) { return field[0] !== ANTIFORGERY; });
      return write(win, { fields: fields, top: win.scrollY || 0 });
    }

    function onLeave() {
      if (leaving) clear(win); else keep();
    }

    const before = read(win);
    if (before && before.tries) win.scrollTo(0, before.top || 0);
    if (!keep()) return;

    // The answer to a sent form cannot be loaded again; this address can. The language menu comes back to it as well.
    win.history.replaceState(win.history.state, "", address + win.location.hash);
    doc.querySelectorAll("a[href*='returnUrl=']").forEach(function (link) {
      link.setAttribute("href", link.getAttribute("href").replace(/returnUrl=[^&#]*/, "returnUrl=" + encodeURIComponent(address)));
    });

    doc.addEventListener("click", function (event) {
      const opensHere = event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey;
      leaving = opensHere && !!event.target.closest("[data-import-leave]");
    });
    doc.addEventListener("visibilitychange", function () { if (doc.hidden) onLeave(); });
    win.addEventListener("pagehide", onLeave);
    // Back to a page the browser still had: after an approval or a cancellation its list is over.
    win.addEventListener("pageshow", function (event) {
      if (!event.persisted) return;
      leaving = false;
      if (!read(win)) win.location.reload();
    });
  }

  function restore(win, form) {
    const work = read(win);
    const tries = ((work && work.tries) || 0) + 1;
    if (!work || tries > MOST_TRIES) {
      clear(win);
      win.location.replace(form.getAttribute("data-lost"));
      return;
    }

    write(win, { fields: work.fields, top: work.top, tries: tries });
    work.fields.forEach(function (field) {
      const input = win.document.createElement("input");
      input.type = "hidden";
      input.name = field[0];
      input.value = field[1];
      form.appendChild(input);
    });
    // Sent before this page has finished loading, so the review takes its place and Back does not lead here.
    form.submit();
  }

  function bind(win) {
    const doc = win.document;
    if (doc.querySelector("[data-import-over]")) clear(win);
    const review = doc.querySelector("[data-import-review]");
    if (review) keepReview(win, review);
    const waiting = doc.querySelector("[data-import-restore]");
    if (waiting) restore(win, waiting);
  }

  return { STORAGE_KEY: STORAGE_KEY, MOST_TRIES: MOST_TRIES, read: read, bind: bind };
});
