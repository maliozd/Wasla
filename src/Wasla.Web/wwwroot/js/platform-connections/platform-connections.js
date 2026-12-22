// A platform connection's edit page: the order intake switch saves at once (Owner only; server enforced), and the
// removal confirmation posts once. The switch's Active/Passive words follow the switch in CSS.
(function (global) {
  "use strict";

  function getCsrfToken() {
    const f = document.querySelector("form[data-pc-antiforgery]");
    if (!f) return null;
    const el = f.querySelector("input[name=\"__RequestVerificationToken\"]");
    return el ? el.value : null;
  }

  function toastSuccess(msg) {
    if (global.WaslaToast && typeof global.WaslaToast.success === "function") {
      global.WaslaToast.success(msg, { key: "platform-connection-toggle" });
    }
  }

  function toastError(msg) {
    if (global.WaslaToast && typeof global.WaslaToast.error === "function") {
      global.WaslaToast.error(msg, { key: "platform-connection-toggle" });
    }
  }

  async function postToggle(id, isActive) {
    const token = getCsrfToken();
    const body = new URLSearchParams();
    body.set("isActive", isActive ? "true" : "false");

    const headers = { "X-Requested-With": "XMLHttpRequest" };
    if (token) headers["RequestVerificationToken"] = token;

    const resp = await fetch("/platform-connections/" + encodeURIComponent(id) + "/toggle-active", {
      method: "POST",
      headers: headers,
      body: body
    });

    let payload = null;
    try { payload = await resp.json(); } catch (_) { /* ignore */ }
    return { resp: resp, payload: payload };
  }

  function initToggles() {
    document.querySelectorAll(".pc-active-toggle").forEach(function (toggle) {
      toggle.addEventListener("change", async function () {
        const id = toggle.getAttribute("data-connection-id");
        if (!id) return;

        const previous = !toggle.checked;
        toggle.disabled = true;
        try {
          const result = await postToggle(id, toggle.checked);
          if (!result.resp.ok || !result.payload || result.payload.succeeded !== true) {
            toggle.checked = previous;
            toastError((global.platformConnectionsMessages && global.platformConnectionsMessages.toggleFailed) || "Toggle failed");
            return;
          }

          // The header's state was derived on the server for the saved switch; it no longer applies until the page is
          // read again, so it steps aside rather than show a stale state.
          document.querySelectorAll("[data-pc-state-badge]").forEach(function (badge) { badge.hidden = true; });
          toastSuccess((global.platformConnectionsMessages && global.platformConnectionsMessages.toggled) || "Updated");
        } catch (_) {
          toggle.checked = previous;
          toastError((global.platformConnectionsMessages && global.platformConnectionsMessages.toggleFailed) || "Toggle failed");
        } finally {
          toggle.disabled = false;
        }
      });
    });
  }

  // The removal dialog posts once: a second click while the first request is under way would answer "already
  // removed" over the first request's result. The server stays idempotent either way.
  function initRemoveConfirmations() {
    document.querySelectorAll("form[data-connection-remove-form]").forEach(function (form) {
      form.addEventListener("submit", function (event) {
        if (form.getAttribute("data-submitted") === "true") {
          event.preventDefault();
          return;
        }
        form.setAttribute("data-submitted", "true");
        const button = form.querySelector("[data-connection-remove-confirm]");
        if (button) button.setAttribute("aria-disabled", "true");
      });
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    initToggles();
    initRemoveConfirmations();
  });
})(window);

