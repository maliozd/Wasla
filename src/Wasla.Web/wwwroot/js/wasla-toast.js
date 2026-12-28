// Wasla dependency-free toasts (Tenant UI).
(function (global) {
  "use strict";

  if (global.WaslaToast) return;

  // Long enough to look up from the work and read two lines; what went wrong stays longest.
  const DEFAULT_DURATION = { success: 4000, info: 5000, warning: 6000, error: 8000 };
  const MAX_VISIBLE = 3;
  const CLOSE_ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true" focusable="false">'
    + '<path d="M2.146 2.854a.5.5 0 1 1 .708-.708L8 7.293l5.146-5.147a.5.5 0 0 1 .708.708L8.707 8l5.147 5.146a.5.5 0 0 1-.708.708L8 8.707l-5.146 5.147a.5.5 0 0 1-.708-.708L7.293 8z"/></svg>';

  // The toast icons (WAS-351), drawn for Wasla in the tenant sidebar's selected-icon style: the drawing in the text
  // colour, its inner parts ("fill") in the toast's tone. Lines with no inner part ("band": a cross, the refresh
  // arrows) get a band of the tone under them. 24 px grid.
  const RECEIPT = "M6 3h12v18l-2-1.4-2 1.4-2-1.4-2 1.4-2-1.4-2 1.4z";
  const SPEAKER = "M11 5.5 6.5 9h-3v6h3l4.5 3.5z";
  const GLYPHS = {
    approve: {
      fill: '<circle cx="12" cy="12" r="9"/>',
      line: '<circle cx="12" cy="12" r="9"/><path d="m8 12.4 2.8 2.8L16 10"/>'
    },
    reject: {
      fill: '<circle cx="12" cy="12" r="9"/>',
      line: '<circle cx="12" cy="12" r="9"/><path d="M9.5 9.5l5 5M14.5 9.5l-5 5"/>'
    },
    // A serving cloche: the order is ready.
    ready: {
      fill: '<path d="M4.5 16a7.5 7.5 0 0 1 15 0z"/>',
      line: '<path d="M4.5 16a7.5 7.5 0 0 1 15 0"/><path d="M2.5 16h19"/><path d="M12 8.5V6.5M10.3 6.5h3.4"/><path d="M6 19h12"/>'
    },
    // A bag with a check: the order was handed over.
    delivered: {
      fill: '<path d="M5.5 8.5h13l-.9 11.1a1.6 1.6 0 0 1-1.6 1.4H8a1.6 1.6 0 0 1-1.6-1.4z"/>',
      line: '<path d="M5.5 8.5h13l-.9 11.1a1.6 1.6 0 0 1-1.6 1.4H8a1.6 1.6 0 0 1-1.6-1.4z"/><path d="M9 8.5V7a3 3 0 0 1 6 0v1.5"/><path d="m9.6 14.6 1.7 1.7 3.2-3.4"/>'
    },
    receipt: {
      fill: '<path d="' + RECEIPT + '"/>',
      line: '<path d="' + RECEIPT + '"/><path d="M9 7.5h6M9 11h6M9 14.5h3.5"/>'
    },
    receiptx: {
      fill: '<path d="' + RECEIPT + '"/>',
      line: '<path d="' + RECEIPT + '"/><path d="m10 8.5 4 4M14 8.5l-4 4"/>'
    },
    warning: {
      fill: '<path d="M10.3 4.2 2.5 17.6a2 2 0 0 0 1.7 3h15.6a2 2 0 0 0 1.7-3L13.7 4.2a2 2 0 0 0-3.4 0z"/>',
      line: '<path d="M10.3 4.2 2.5 17.6a2 2 0 0 0 1.7 3h15.6a2 2 0 0 0 1.7-3L13.7 4.2a2 2 0 0 0-3.4 0z"/><path d="M12 9.5v4"/><path d="M12 17h.01"/>'
    },
    error: {
      fill: '<path d="M8.3 3h7.4L21 8.3v7.4L15.7 21H8.3L3 15.7V8.3z"/>',
      line: '<path d="M8.3 3h7.4L21 8.3v7.4L15.7 21H8.3L3 15.7V8.3z"/><path d="M12 7.8v5"/><path d="M12 16.4h.01"/>'
    },
    info: {
      fill: '<circle cx="12" cy="12" r="9"/>',
      line: '<circle cx="12" cy="12" r="9"/><path d="M12 11v5"/><path d="M12 7.8h.01"/>'
    },
    bell: {
      fill: '<path d="M6 9.5a6 6 0 0 1 12 0c0 5 2.5 7.5 2.5 7.5h-17S6 14.5 6 9.5z"/>',
      line: '<path d="M6 9.5a6 6 0 0 1 12 0c0 5 2.5 7.5 2.5 7.5h-17S6 14.5 6 9.5z"/><path d="M10.2 20.5a2 2 0 0 0 3.6 0"/>'
    },
    soundoff: {
      fill: '<path d="' + SPEAKER + '"/>',
      band: '<path d="m15.5 9.5 5 5M20.5 9.5l-5 5"/>',
      line: '<path d="' + SPEAKER + '"/><path d="m15.5 9.5 5 5M20.5 9.5l-5 5"/>'
    },
    refresh: {
      band: '<path d="M20 12a8 8 0 0 0-14.3-4.9L4 9"/><path d="M4 12a8 8 0 0 0 14.3 4.9L20 15"/>',
      line: '<path d="M20 12a8 8 0 0 0-14.3-4.9L4 9"/><path d="M4 4.5V9h4.5"/><path d="M4 12a8 8 0 0 0 14.3 4.9L20 15"/><path d="M20 19.5V15h-4.5"/>'
    }
  };
  // Each type's own icon and tone; a caller may name another icon (options.icon) or tone (options.tone).
  const TYPE_LOOK = {
    success: { icon: "approve", tone: "success" },
    error: { icon: "error", tone: "danger" },
    warning: { icon: "warning", tone: "warning" },
    info: { icon: "info", tone: "info" }
  };
  const TONES = { success: true, danger: true, warning: true, info: true };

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

  function has(map, name) {
    return !!name && Object.prototype.hasOwnProperty.call(map, name);
  }

  function normalizeOptions(options) {
    const o = options || {};
    return {
      key: o.key ? String(o.key) : null,
      durationMs: typeof o.durationMs === "number" ? o.durationMs : null,
      icon: has(GLYPHS, o.icon) ? String(o.icon) : null,
      tone: has(TONES, o.tone) ? String(o.tone) : null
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
    // Only the toast's own leaving animation ends it; the time bar's animation ends at about the same moment.
    toastEl.addEventListener("animationend", function (e) {
      if (e.target === toastEl) cleanup();
    });
    // Fallback in case animationend doesn't fire
    setTimeout(cleanup, 250);
  }

  function iconMarkup(name) {
    const g = GLYPHS[name];
    // The presentation attributes keep the icon readable where wasla-toast.css does not style it.
    return '<svg xmlns="http://www.w3.org/2000/svg" width="26" height="26" viewBox="0 0 24 24" aria-hidden="true" focusable="false">'
      + (g.fill ? '<g class="wasla-toast__icon-fill" fill="currentColor" fill-opacity="0.2">' + g.fill + "</g>" : "")
      + (g.band ? '<g class="wasla-toast__icon-band" fill="none" stroke="currentColor" stroke-opacity="0.2" stroke-width="4.2" stroke-linecap="round" stroke-linejoin="round">' + g.band + "</g>" : "")
      + '<g class="wasla-toast__icon-line" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round">' + g.line + "</g>"
      + "</svg>";
  }

  function show(type, message, options) {
    const msg = String(message || "").trim();
    if (!msg) return;

    const opt = normalizeOptions(options);
    const duration = Math.max(300, opt.durationMs != null ? opt.durationMs : (DEFAULT_DURATION[type] || DEFAULT_DURATION.info));
    const look = TYPE_LOOK[type] || TYPE_LOOK.info;
    const icon = opt.icon || look.icon;

    if (opt.key) removeExistingWithKey(opt.key);

    const c = ensureContainer();

    const toast = document.createElement("div");
    toast.className = "wasla-toast wasla-toast--" + type;
    toast.setAttribute("role", "status");
    toast.setAttribute("aria-live", "polite");
    toast.setAttribute("data-tone", opt.tone || look.tone);
    if (opt.key) toast.setAttribute("data-key", opt.key);

    // Decorative: the message carries the meaning.
    const iconEl = document.createElement("span");
    iconEl.className = "wasla-toast__icon";
    iconEl.setAttribute("data-icon", icon);
    iconEl.innerHTML = iconMarkup(icon);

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

    // The time left, shrinking over the toast's duration (hidden under reduced motion).
    const timer = document.createElement("div");
    timer.className = "wasla-toast__timer";
    timer.setAttribute("aria-hidden", "true");
    timer.style.animationDuration = duration + "ms";

    toast.appendChild(iconEl);
    toast.appendChild(msgEl);
    toast.appendChild(closeBtn);
    toast.appendChild(timer);

    c.appendChild(toast);
    trimToMaxVisible();

    const t = setTimeout(function () {
      removeToast(toast);
    }, duration);

    // If removed early, clear timer
    toast.addEventListener("remove", function () { clearTimeout(t); });
  }

  global.WaslaToast = {
    success: function (message, options) { show("success", message, options); },
    error: function (message, options) { show("error", message, options); },
    warning: function (message, options) { show("warning", message, options); },
    info: function (message, options) { show("info", message, options); },
    // The place of the toasts, for a notice that must stand with them and not over or under them (wasla-requests.js).
    region: ensureContainer,
    // One of the toast icons as markup, for the Live Screen's toast that stays (orders-accept-toast.js).
    icon: function (name) { return has(GLYPHS, name) ? iconMarkup(name) : ""; }
  };
})(window);
