// The preview beside the setup (WAS-410): the restaurant's own order page in a frame. Without an open form it is the page as it is
// stored; with one, the form is sent to the preview's address and comes back as the page with what is typed. Nothing of it is stored.
// The next page is loaded behind the one that is shown and takes its place when it is ready: nothing flickers, the basket and the
// place on the page stay (storefront-preview.js), and the focus stays in the form.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaSetupPreview = api;
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  const WAIT_MS = 250;
  const PHOTO = /^Photo\.(Small|Large|Source)$/;

  /** The fields the preview needs. A photo is not sent: the page comes back with a place for it. */
  function fieldsOf(form, request) {
    const data = form ? new root.FormData(form) : new root.FormData();
    const small = data.get("Photo.Small");
    const removed = data.get("Photo.Remove") === "true";
    Array.from(data.keys()).filter(function (name) { return PHOTO.test(name); }).forEach(function (name) { data.delete(name); });
    data.set("for", request.draft);
    if (request.product) data.set("product", request.product);
    if (request.category) data.set("category", request.category);
    if (small) data.set("photo", "true"); else if (removed) data.set("photo", "false");
    return data;
  }

  /** The photo that is only in the form stands where the page left its place. */
  function withPhoto(html, form) {
    const value = function (name) { const input = form && form.elements.namedItem(name); return input && input.value ? "data:image/jpeg;base64," + input.value : null; };
    const small = value("Photo.Small");
    return small ? html.replaceAll("about:blank#draft-large", value("Photo.Large")).replaceAll("about:blank#draft-small", small) : html;
  }

  function create(page) {
    const doc = page.ownerDocument;
    const address = page.getAttribute("data-preview-url");
    const frame = page.querySelector("[data-preview-place]");
    const dialog = page.querySelector("[data-setup-window]");
    const large = page.querySelector("[data-window-place]");
    const enlarge = page.querySelector("[data-setup-enlarge]");

    let wish = null;
    let timer = null;
    let loading = null;
    let html = null;
    let hint = null;
    // What was pressed on the page, carried from one page to the next.
    let pressed = null;

    const shownIn = function (place) { return place.querySelector("iframe:not([data-next])"); };
    const pageIn = function (iframe) {
      try { return (iframe && iframe.contentWindow && iframe.contentWindow.WaslaStorefrontPreview) || null; } catch (_) { return null; }
    };

    function put(place, state) {
      place.querySelectorAll("iframe[data-next]").forEach(function (old) { old.remove(); });
      const next = doc.createElement("iframe");
      next.setAttribute("data-next", "");
      next.title = page.querySelector("[data-setup-window]").getAttribute("aria-label");
      next.inert = true;
      next.addEventListener("load", function () {
        if (!next.hasAttribute("data-next") || !next.isConnected) return;
        const focused = doc.activeElement;
        const before = shownIn(place);
        const was = pageIn(before);
        const kept = state || (was ? was.state() : null);
        const api = pageIn(next);
        if (api) api.apply(kept, hint);
        next.removeAttribute("data-next");
        next.inert = false;
        if (before) before.remove();
        // A window that opens inside the page takes the focus with it; the person is still in the form.
        if (focused && focused !== before && focused !== doc.activeElement && focused.isConnected) focused.focus({ preventScroll: true });
        place.dispatchEvent(new root.CustomEvent("previewshown", { bubbles: true }));
      });
      next.srcdoc = html;
      place.append(next);
    }

    async function load() {
      timer = null;
      const request = wish;
      if (loading) loading.abort();
      const own = loading = new root.AbortController();
      try {
        const response = request.draft
          ? await root.fetch(address, { method: "POST", body: fieldsOf(request.form, request), signal: own.signal, cache: "no-store" })
          : await root.fetch(address, { signal: own.signal, cache: "no-store" });
        // A preview that cannot be made keeps the last one; what is wrong is said when the form is saved.
        if (!response.ok || response.redirected) return;
        const text = await response.text();
        if (loading !== own) return;
        html = request.draft ? withPhoto(text, request.form) : text;
        hint = { step: request.step, field: request.field || null, moved: !!request.moved, saved: request.saved || null };
        put(frame, null);
      } catch (_) { /* no connection, or a newer one is on its way */ }
    }

    /** moved: another state was opened. field: the field that was typed in. */
    function show(request) {
      // A state that was opened and typed in before its page came keeps what the page should do about the opening.
      wish = wish && timer && wish.moved && !request.moved ? Object.assign({}, request, { moved: true }) : request;
      root.clearTimeout(timer);
      timer = root.setTimeout(load, request.moved ? 0 : WAIT_MS);
    }

    function bind() {
      enlarge.hidden = false;
      enlarge.addEventListener("click", async function () {
        const was = pageIn(shownIn(frame));
        pressed = was ? was.state() : null;
        if (!html) html = await root.fetch(address, { cache: "no-store" }).then(function (r) { return r.ok ? r.text() : null; }, function () { return null; });
        if (!html) return;
        hint = null;
        dialog.showModal();
        put(large, pressed);
      });
      const close = function () { dialog.close(); };
      dialog.querySelector("[data-setup-window-close]").addEventListener("click", close);
      dialog.addEventListener("click", function (event) { if (event.target === dialog) close(); });
      dialog.addEventListener("close", function () {
        const was = pageIn(shownIn(large));
        pressed = was ? was.state() : null;
        large.replaceChildren();
        hint = null;
        put(frame, pressed);
      });
    }

    return {
      show: show,
      bind: bind,
      /** The phone's second tab was opened: the page is as tall as it can be only now. A page that was pressed on since stays as it is. */
      shown: function () {
        const api = pageIn(shownIn(frame));
        const state = api && api.state();
        if (!state) return;
        api.apply(state, state.status === null ? hint : null);
        // The one that is on its way still needs it.
        if (!frame.querySelector("iframe[data-next]")) hint = null;
      }
    };
  }

  return { fieldsOf: fieldsOf, withPhoto: withPhoto, create: create };
});
