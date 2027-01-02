// The introduction of the own order channel (WAS-410): fills its two frames with the order page the server drew from the
// restaurant's own products, and says where they come from. The page is complete without it; when the picture cannot be
// fetched, its place is taken away and nothing is reported.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document, root.fetch.bind(root));
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  async function bind(doc, fetch) {
    const stage = doc.querySelector("[data-preview-stage]");
    if (!stage) return;

    let source;
    let page;
    try {
      // A session that ended answers with the sign-in page: it has no source, so it is never drawn here.
      const answer = await fetch(stage.getAttribute("data-preview-url"), { credentials: "same-origin" });
      source = answer.ok ? answer.headers.get("Wasla-Preview-Source") : null;
      page = source ? await answer.text() : null;
    } catch (e) {
      source = null;
    }
    if (!source) {
      stage.hidden = true;
      return;
    }

    stage.querySelectorAll("[data-preview-frame]").forEach(function (frame) {
      frame.addEventListener("load", function () { frame.setAttribute("data-ready", ""); });
      frame.srcdoc = page;
    });
    doc.querySelectorAll("[data-preview-source]").forEach(function (note) {
      note.hidden = note.getAttribute("data-preview-source") !== source;
    });
    doc.querySelectorAll("[data-preview-note]").forEach(function (note) { note.hidden = false; });
  }

  return { bind: bind };
});
