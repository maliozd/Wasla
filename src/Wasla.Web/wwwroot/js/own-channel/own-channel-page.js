// What the own order channel's pages share (WAS-412, WAS-415). Every page works without it: it keeps the focus after a press in
// the menu, sends a form once, asks before stopping or removing, copies the address and says when a day ends on the next one.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  const FOCUS_KEY = "Wasla.ownChannel.menuFocus";

  /** What a day's two times mean beyond "from" and "to". They are HH:mm, so their text order is their time order. */
  function hoursNote(opens, closes) {
    if (!opens || !closes || closes > opens) return null;
    return closes === opens ? "allDay" : "nextDay";
  }

  /** Where the focus goes when a moved entry reached an end and its button does nothing now: to the opposite one. */
  function oppositeKey(key) {
    if (key.endsWith("-up")) return key.slice(0, -2) + "down";
    return key.endsWith("-down") ? key.slice(0, -4) + "up" : null;
  }

  function messages() {
    return root.waslaOwnChannelMessages || {};
  }

  /** Asks before the form is sent. options() is read at the press; null sends it without a question. */
  function confirmFirst(form, options) {
    let confirmed = false;
    form.addEventListener("submit", function (event) {
      const question = confirmed ? null : options();
      confirmed = false;
      if (!question) return;
      event.preventDefault();
      root.WaslaConfirm.ask(Object.assign({ trigger: event.submitter }, question)).then(function (yes) {
        if (!yes) return;
        confirmed = true;
        form.requestSubmit();
      });
    });
  }

  function setBusy(form, busy) {
    if (busy) form.setAttribute("aria-busy", "true"); else form.removeAttribute("aria-busy");
  }

  /** A second press while the first is on its way is not sent, so a double click changes things once. */
  function sendOnce(event) {
    const form = event.target;
    if (event.defaultPrevented || !form.closest(".wasla-own-channel")) return;
    if (form.getAttribute("aria-busy") === "true") {
      event.preventDefault();
      return;
    }
    setBusy(form, true);
    root.WaslaRequests.submissionStopped(function () { setBusy(form, false); });

    const key = event.submitter && event.submitter.getAttribute("data-menu-key");
    if (key) root.sessionStorage.setItem(FOCUS_KEY, key);
  }

  /** After a press in the menu the page is loaded again: the same button has the focus, so it can be pressed again. */
  function restoreMenuFocus(doc) {
    const key = root.sessionStorage.getItem(FOCUS_KEY);
    root.sessionStorage.removeItem(FOCUS_KEY);
    if (!key) return;
    const button = function (name) { return name && doc.querySelector("[data-menu-key=\"" + name + "\"]:not(:disabled)"); };
    const target = button(key) || button(oppositeKey(key));
    if (target) target.focus({ preventScroll: true });
  }

  function bindDays(doc) {
    doc.querySelectorAll("[data-day]").forEach(function (day) {
      const opens = day.querySelector("[data-opens]");
      const closes = day.querySelector("[data-closes]");
      const note = day.querySelector("[data-day-note]");
      function show() { note.textContent = messages()[hoursNote(opens.value, closes.value)] || ""; }
      day.addEventListener("input", show);
      show();
    });
  }

  function bindCopy(button) {
    button.addEventListener("click", function () {
      const copied = root.navigator.clipboard
        ? root.navigator.clipboard.writeText(button.getAttribute("data-copy"))
        : Promise.reject(new Error("no clipboard"));
      copied.then(
        function () { root.WaslaToast.success(messages().copied); },
        function () { root.WaslaToast.error(messages().copyFailed); });
    });
  }

  function bindState(doc) {
    const settings = doc.querySelector("[data-own-channel-form]");
    if (!settings) return;
    // A refused form shows values that are not saved.
    let unsaved = !!settings.querySelector("[data-form-refused]");
    settings.addEventListener("input", function () { unsaved = true; });

    const stop = doc.querySelector("[data-own-channel-state-form='stop']");
    if (stop) confirmFirst(stop, function () {
      const m = messages();
      return { title: m.confirmStopTitle, body: m.confirmStopBody, hint: unsaved ? m.unsaved : "", confirmLabel: m.stop, confirmClass: "btn-danger" };
    });
    const publish = doc.querySelector("[data-own-channel-state-form='publish']");
    if (publish) confirmFirst(publish, function () {
      const m = messages();
      return unsaved ? { title: m.confirmPublishTitle, body: m.unsaved, confirmLabel: m.publish } : null;
    });
  }

  function bind(doc) {
    bindState(doc);
    const remove = doc.querySelector("[data-product-remove]");
    if (remove) confirmFirst(remove, function () {
      const m = messages();
      return { title: m.confirmRemoveTitle, body: m.confirmRemoveBody, identity: { primary: remove.getAttribute("data-product-remove") }, confirmLabel: m.remove, confirmClass: "btn-danger" };
    });
    bindDays(doc);
    doc.querySelectorAll("[data-copy]").forEach(bindCopy);

    // On the document, so it runs after a form's own question.
    doc.addEventListener("submit", sendOnce);
    root.addEventListener("pageshow", function (event) {
      if (event.persisted) doc.querySelectorAll(".wasla-own-channel form[aria-busy]").forEach(function (form) { setBusy(form, false); });
    });

    if (doc.querySelector("[data-own-channel-menu]")) restoreMenuFocus(doc);
    // A refused form opens at the field to correct.
    const refused = doc.querySelector(".wasla-own-channel [aria-invalid='true']") || doc.querySelector(".wasla-own-channel [data-form-refused]");
    if (refused) refused.focus();
  }

  return { hoursNote: hoursNote, oppositeKey: oppositeKey, bind: bind };
});
