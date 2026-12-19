// Wasla dependency-free toasts (Tenant UI).
(function (global) {
  "use strict";

  if (global.WaslaToast) return;

  const DEFAULT_DURATION = { success: 1400, info: 1800, warning: 2200, error: 3000 };
  const MAX_VISIBLE = 3;
  const CLOSE_ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true" focusable="false">'
    + '<path d="M2.146 2.854a.5.5 0 1 1 .708-.708L8 7.293l5.146-5.147a.5.5 0 0 1 .708.708L8.707 8l5.147 5.146a.5.5 0 0 1-.708.708L8 8.707l-5.146 5.147a.5.5 0 0 1-.708-.708L7.293 8z"/></svg>';

  // Accessible names come localized from the layout that loads this script
  // (data-label-region, data-label-close on its script tag). Read while the script runs.
  const loader = document.currentScript;
  const REGION_LABEL = (loader && loader.getAttribute("data-label-region")) || "";
  const CLOSE_LABEL = (loader && loader.getAttribute("data-label-close")) || "";

  let container = null;

  function ensureContainer() {
    if (container) return container;
    const el = document.createElement("div");
    el.className = "wasla-toast-container";
    el.setAttribute("role", "region");
    if (REGION_LABEL) el.setAttribute("aria-label", REGION_LABEL);
    document.body.appendChild(el);
    container = el;
    return container;
  }

  function normalizeOptions(options) {
    const o = options || {};
    return {
      key: o.key ? String(o.key) : null,
      durationMs: typeof o.durationMs === "number" ? o.durationMs : null
    };
  }

  function removeExistingWithKey(key) {
    if (!key) return;
    const el = ensureContainer().querySelector(".wasla-toast[data-key=\"" + cssEscape(key) + "\"]");
    if (el) removeToast(el);
  }

  function cssEscape(s) {
    // Minimal escape for attribute selector usage
    return String(s).replace(/\\/g, "\\\\").replace(/"/g, "\\\"");
  }

  function trimToMaxVisible() {
    const list = ensureContainer().querySelectorAll(".wasla-toast");
    if (list.length <= MAX_VISIBLE) return;
    for (let i = 0; i < list.length - MAX_VISIBLE; i++) {
      removeToast(list[i]);
    }
  }

  function removeToast(toastEl) {
    if (!toastEl) return;
    if (toastEl.__leaving) return;
    toastEl.__leaving = true;
    toastEl.classList.add("is-leaving");
    const cleanup = function () {
      try {
        toastEl.remove();
      } catch (e) { /* ignore */ }
    };
    toastEl.addEventListener("animationend", cleanup, { once: true });
    // Fallback in case animationend doesn't fire
    setTimeout(cleanup, 250);
  }

  function show(type, message, options) {
    const msg = String(message || "").trim();
    if (!msg) return;

    const opt = normalizeOptions(options);
    const duration = opt.durationMs != null ? opt.durationMs : (DEFAULT_DURATION[type] || 1800);

    if (opt.key) removeExistingWithKey(opt.key);

    const c = ensureContainer();

    const toast = document.createElement("div");
    toast.className = "wasla-toast wasla-toast--" + type;
    toast.setAttribute("role", "status");
    toast.setAttribute("aria-live", "polite");
    if (opt.key) toast.setAttribute("data-key", opt.key);

    const msgEl = document.createElement("div");
    msgEl.className = "wasla-toast__message";
    msgEl.textContent = msg;

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "wasla-toast__close";
    if (CLOSE_LABEL) closeBtn.setAttribute("aria-label", CLOSE_LABEL);
    // The 16 px cross (Bootstrap Icons x-lg) as an inline SVG, so it needs no icon font on any page.
    closeBtn.innerHTML = CLOSE_ICON;
    closeBtn.addEventListener("click", function () {
      removeToast(toast);
    });

    toast.appendChild(msgEl);
    toast.appendChild(closeBtn);

    c.appendChild(toast);
    trimToMaxVisible();

    const t = setTimeout(function () {
      removeToast(toast);
    }, Math.max(300, duration));

    // If removed early, clear timer
    toast.addEventListener("remove", function () { clearTimeout(t); });
  }

  global.WaslaToast = {
    success: function (message, options) { show("success", message, options); },
    error: function (message, options) { show("error", message, options); },
    warning: function (message, options) { show("warning", message, options); },
    info: function (message, options) { show("info", message, options); }
  };
})(window);
