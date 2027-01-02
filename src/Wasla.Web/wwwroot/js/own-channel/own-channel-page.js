// What the own order channel's pages share (WAS-412, WAS-415). Every page works without it: it sends a form once, copies the address, says
// when a day ends on the next one and opens a refused form at the field to correct.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) {
    root.WaslaOwnChannelPage = api;
    api.bind(root.document);
  }
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  /** What a day's two times mean beyond "from" and "to". They are HH:mm, so their text order is their time order. */
  function hoursNote(opens, closes) {
    if (!opens || !closes || closes > opens) return null;
    return closes === opens ? "allDay" : "nextDay";
  }

  function messages() {
    return root.waslaOwnChannelMessages || {};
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
  }

  function bindDays(scope) {
    scope.querySelectorAll("[data-day]").forEach(function (day) {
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

  /** The parts that the setup page puts in anew with every state (setup.js). */
  function bindParts(scope) {
    bindDays(scope);
    scope.querySelectorAll("[data-copy]").forEach(bindCopy);
  }

  function bind(doc) {
    doc.addEventListener("submit", sendOnce);
    root.addEventListener("pageshow", function (event) {
      if (event.persisted) doc.querySelectorAll(".wasla-own-channel form[aria-busy]").forEach(function (form) { setBusy(form, false); });
    });
    // A list under review can have many fields to correct, so it opens at the summary that links to them.
    const field = doc.querySelector("[data-menu-import]") ? null : doc.querySelector(".wasla-own-channel [aria-invalid='true']");
    const refused = field || doc.querySelector(".wasla-own-channel [data-form-refused]");
    if (refused) refused.focus();
  }

  return { hoursNote: hoursNote, bindParts: bindParts, bind: bind };
});
