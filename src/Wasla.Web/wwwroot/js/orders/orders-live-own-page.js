// Live Screen: the restaurant's own order page is closed (WAS-410). Each snapshot says whether it is; this script only shows it. Opening
// the page again is sent from here, because leaving the screen would end its full screen and its permission to play the bell.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  /** The server's clock when the page was open again. Its header has whole seconds and may be one behind, so two more count as before it. */
  function momentOf(response) {
    return Date.parse(response.headers.get("Date")) + 2000;
  }

  /** An older answer may still say "closed" after the page was opened again, so only a snapshot of a later moment counts. */
  function isClosed(snapshot, reopenedAt) {
    return snapshot.ownPageStopped === true && !(reopenedAt !== null && Date.parse(snapshot.serverTimeUtc) <= reopenedAt);
  }

  function bind(doc) {
    const chip = doc.querySelector("[data-own-page-chip]");
    if (!chip) return;
    const form = chip.querySelector("form");
    let reopenedAt = null;

    doc.addEventListener("wasla:live-rendered", function (event) {
      const snapshot = event.detail;
      if (!snapshot || typeof snapshot.ownPageStopped !== "boolean") return;
      chip.hidden = !isClosed(snapshot, reopenedAt);
    });

    if (form) form.addEventListener("submit", async function (event) {
      event.preventDefault();
      const button = form.querySelector("button");
      if (button.disabled) return;
      button.disabled = true;
      const result = await root.WaslaRequests.send(form.action, {
        method: "POST", body: new root.FormData(form), headers: { "X-Requested-With": "XMLHttpRequest" }
      });
      button.disabled = false;
      if (result.response && result.response.status === 204) {
        reopenedAt = momentOf(result.response);
        chip.hidden = true;
        return;
      }
      if (!root.WaslaRequests.showProblem(result.problem, { change: true })) root.WaslaToast.error(form.getAttribute("data-failed"));
    });
  }

  return { momentOf: momentOf, isClosed: isClosed, bind: bind };
});
