// Receipt and printer settings: the receipt's content, language and texts, with their preview.
// The settings can be changed and saved only once the saved ones are shown: a load that failed says so and offers to try
// again, and this script's defaults are never shown as saved. A save sends only what was changed on the page. Its answer
// brings the current values of the other settings, and what was typed meanwhile stays.
(function (global) {
  "use strict";

  const opts = global.waslaReceiptTemplateOptions || {};
  const O = global.WaslaOrders;

  const SUPPORTED_LANGUAGES = ["tr", "en", "ar", "ru"];

  function normalizeLanguage(value) {
    const code = String(value || "").trim().toLowerCase();
    if (SUPPORTED_LANGUAGES.indexOf(code) >= 0) return code;
    return opts.defaultReceiptLanguage || "tr";
  }

  function getDefaultFooter(language) {
    const footers = opts.defaultFooters || {};
    const lang = normalizeLanguage(language);
    return footers[lang] || footers.tr || "Thank you for your order.";
  }

  function isKnownDefaultFooter(text) {
    const value = String(text || "").trim();
    if (!value) return true;
    const footers = opts.defaultFooters || {};
    return Object.keys(footers).some(function (key) {
      return String(footers[key] || "").trim() === value;
    });
  }

  function receiptLabel(language, key, fallback) {
    const lang = normalizeLanguage(language);
    const labels = opts.receiptLabels || {};
    const map = labels[lang] || labels.tr || {};
    return map[key] || (labels.tr && labels.tr[key]) || fallback || key;
  }

  function defaultTemplate() {
    const lang = normalizeLanguage(opts.defaultReceiptLanguage);
    return {
      showWaslaLogo: true,
      showRestaurantName: true,
      showPlatformName: true,
      showReceivedTime: true,
      showCustomerName: true,
      showCustomerPhone: true,
      showDeliveryAddress: true,
      showProductNotes: true,
      showProductOptions: true,
      showSubtotal: true,
      showDiscount: true,
      showDeliveryFee: true,
      showPaymentMethod: false,
      showFooterMessage: true,
      receiptLanguage: lang,
      receiptHeaderText: "",
      receiptFooterText: getDefaultFooter(lang)
    };
  }

  function resolvePreviewHeader(template) {
    const custom = (template.receiptHeaderText || "").trim();
    if (custom) return custom;
    if (template.showRestaurantName) return (opts.tenantDisplayName || "").trim();
    return "";
  }

  let currentTemplate = defaultTemplate();
  // The settings as the server last answered them; null until it has.
  let savedTemplate = null;

  function msg(key, fallback) {
    return (opts.messages && opts.messages[key]) || fallback || key;
  }

  function getToken() {
    const f = document.getElementById("receiptTemplateSettingsForm");
    if (!f) return null;
    const el = f.querySelector("input[name=\"__RequestVerificationToken\"]");
    return el ? el.value : null;
  }

  function showSaveToast(text, type) {
    const message = String(text || "").trim();
    if (!message) return;

    if (global.WaslaToast) {
      const options = { key: "settings-save", durationMs: 3000 };
      if (type === "success" && global.WaslaToast.success) {
        global.WaslaToast.success(message, options);
        return;
      }
      if (global.WaslaToast.error) {
        global.WaslaToast.error(message, options);
        return;
      }
    }

    showTemplateMessage(message, type === "success" ? "success" : "danger");
  }

  function showTemplateMessage(text, type) {
    const host = document.getElementById("receiptTemplateMessageHost");
    if (!host) return;
    const cls = type === "danger" ? "alert-danger" : (type === "success" ? "alert-success" : "alert-info");
    host.innerHTML = "<div class=\"alert " + cls + " alert-dismissible fade show py-2 small mb-0\" role=\"alert\">"
      + escapeHtml(text)
      + "<button type=\"button\" class=\"btn-close btn-close-sm\" data-bs-dismiss=\"alert\" aria-label=\"Close\"></button></div>";
  }

  function escapeHtml(value) {
    return String(value)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function normalizeSingleLine(value, maxLen) {
    if (!value) return "";
    const normalized = String(value).trim().replace(/\s+/g, " ");
    return normalized.length > maxLen ? normalized.slice(0, maxLen) : normalized;
  }

  function formatEnabledCount(enabled, total) {
    const pattern = msg("enabledCount", "{0} of {1} enabled");
    return pattern.replace(/\{0\}/g, String(enabled)).replace(/\{1\}/g, String(total));
  }

  function updateAccordionEnabledCounts(template) {
    document.querySelectorAll(".wasla-receipt-accordion-item[data-receipt-settings]").forEach(function (item) {
      const raw = item.getAttribute("data-receipt-settings") || "";
      const keys = raw.split(",").map(function (s) { return s.trim(); }).filter(Boolean);
      const enabled = keys.filter(function (key) { return !!template[key]; }).length;
      const countEl = item.querySelector("[data-receipt-enabled-count]");
      if (countEl) {
        countEl.textContent = formatEnabledCount(enabled, keys.length);
      }
    });
  }

  function readTemplateFromUi() {
    const next = Object.assign({}, currentTemplate);
    document.querySelectorAll(".wasla-receipt-template-toggle").forEach(function (el) {
      const key = el.getAttribute("data-setting");
      if (!key || el.disabled) return;
      next[key] = !!el.checked;
    });

    const headerEl = document.getElementById("receiptHeaderText");
    const footerEl = document.getElementById("receiptFooterText");
    next.receiptHeaderText = headerEl ? normalizeSingleLine(headerEl.value, opts.headerMaxLength || 60) : "";
    next.receiptFooterText = footerEl ? String(footerEl.value || "").trim() : "";
    if (next.receiptFooterText.length > (opts.footerMaxLength || 160)) {
      next.receiptFooterText = next.receiptFooterText.slice(0, opts.footerMaxLength || 160);
    }
    const languageEl = document.getElementById("receiptLanguageSelect");
    next.receiptLanguage = languageEl ? normalizeLanguage(languageEl.value) : normalizeLanguage(currentTemplate.receiptLanguage);
    return next;
  }

  function syncReceiptLanguageUi(template) {
    const languageEl = document.getElementById("receiptLanguageSelect");
    if (languageEl) languageEl.value = normalizeLanguage(template.receiptLanguage);

    const noteEl = document.getElementById("receiptArabicPrinterNote");
    if (noteEl) {
      noteEl.classList.toggle("d-none", normalizeLanguage(template.receiptLanguage) !== "ar");
    }
  }

  function onReceiptLanguageChange(previousLang) {
    const languageEl = document.getElementById("receiptLanguageSelect");
    const footerEl = document.getElementById("receiptFooterText");
    if (!languageEl || !footerEl) return;

    const newLang = normalizeLanguage(languageEl.value);
    const currentFooter = String(footerEl.value || "").trim();
    const prevDefault = getDefaultFooter(previousLang);
    const wasDefault = !currentFooter
      || currentFooter === String(prevDefault).trim()
      || isKnownDefaultFooter(currentFooter);

    if (wasDefault) {
      footerEl.value = getDefaultFooter(newLang);
    }
  }

  function syncMessageFieldsState(template) {
    const footerEl = document.getElementById("receiptFooterText");
    const footerWrap = document.getElementById("receiptFooterFieldWrap");
    const enabled = !!template.showFooterMessage;
    if (footerEl) footerEl.disabled = !enabled;
    if (footerWrap) footerWrap.classList.toggle("wasla-receipt-message-field--muted", !enabled);
  }

  // The server's answer in the form the controls hold it.
  function fromAnswer(data) {
    if (!data || typeof data !== "object") throw new Error("Not a receipt settings answer.");
    const template = Object.assign(defaultTemplate(), data);
    template.receiptLanguage = normalizeLanguage(template.receiptLanguage);
    template.receiptHeaderText = template.receiptHeaderText || "";
    template.receiptFooterText = template.receiptFooterText || "";
    return template;
  }

  // keepTexts: the text fields typed in since the values were taken; they keep exactly what is in them.
  function applyTemplateToUi(template, keepTexts) {
    const keep = keepTexts || {};
    currentTemplate = template;
    document.querySelectorAll(".wasla-receipt-template-toggle").forEach(function (el) {
      const key = el.getAttribute("data-setting");
      if (!key) return;
      el.checked = !!currentTemplate[key];
    });

    const headerEl = document.getElementById("receiptHeaderText");
    const footerEl = document.getElementById("receiptFooterText");
    if (headerEl && !keep.receiptHeaderText) headerEl.value = currentTemplate.receiptHeaderText;
    if (footerEl && !keep.receiptFooterText) footerEl.value = currentTemplate.receiptFooterText;
    syncReceiptLanguageUi(currentTemplate);
    syncMessageFieldsState(currentTemplate);
    updateAccordionEnabledCounts(currentTemplate);
    renderPreview(currentTemplate);
  }

  function validateTemplate(template) {
    if ((template.receiptHeaderText || "").length > (opts.headerMaxLength || 60)) {
      return msg("headerTooLong", "Header is too long.");
    }
    if ((template.receiptFooterText || "").length > (opts.footerMaxLength || 160)) {
      return msg("footerTooLong", "Footer is too long.");
    }
    return null;
  }

  async function readSaved() {
    const url = opts.templateSettingsUrl || "/settings/receipt-printer/template-settings";
    const resp = await fetch(url, { cache: "no-store", headers: { "X-Requested-With": "XMLHttpRequest" } });
    if (!resp.ok) throw new Error("HTTP " + resp.status);
    return fromAnswer(await resp.json());
  }

  // "loading" and "failed" keep the controls closed: until the saved settings are here they would show something else.
  function setLoadState(state) {
    document.querySelectorAll("[data-receipt-template-part]").forEach(function (part) {
      part.hidden = state === "failed";
      part.inert = state !== "ready";
      part.classList.toggle("opacity-50", state !== "ready");
      if (state === "loading") part.setAttribute("aria-busy", "true");
      else part.removeAttribute("aria-busy");
    });
    const saveBtn = document.getElementById("saveReceiptTemplateBtn");
    if (saveBtn) saveBtn.disabled = state !== "ready";
    const failed = document.getElementById("settingsLoadFailed");
    if (failed && state === "failed") failed.hidden = false;
  }

  async function loadTemplate() {
    setLoadState("loading");
    try {
      savedTemplate = await readSaved();
    } catch (_) {
      setLoadState("failed");
      return;
    }
    applyTemplateToUi(savedTemplate);
    setLoadState("ready");
  }

  function textValues() {
    const headerEl = document.getElementById("receiptHeaderText");
    const footerEl = document.getElementById("receiptFooterText");
    return { receiptHeaderText: headerEl ? headerEl.value : "", receiptFooterText: footerEl ? footerEl.value : "" };
  }

  function changedKeys(from, to) {
    return Object.keys(defaultTemplate()).filter(function (key) { return from[key] !== to[key]; });
  }

  // The footer as the server stores it: each line on its own, without empty ones.
  function storedFooter(value) {
    const max = opts.footerMaxLength || 160;
    return String(value || "").split(/\r?\n/)
      .map(function (line) { return normalizeSingleLine(line, max); })
      .filter(Boolean).join("\n").slice(0, max);
  }

  function isSavedAs(answer, changes) {
    return Object.keys(changes).every(function (key) {
      return key === "receiptFooterText" ? storedFooter(changes[key]) === answer[key] : changes[key] === answer[key];
    });
  }

  // Shows the server's answer, except for what the page keeps: "kept" (changes that were not saved) and everything the
  // person changed since the values and texts were taken.
  function showAnswer(answer, takenValues, takenTexts, kept) {
    const now = readTemplateFromUi();
    const texts = textValues();
    const shown = Object.assign({}, answer, kept);
    const keepTexts = {};
    changedKeys(takenValues, now).forEach(function (key) { shown[key] = now[key]; });
    Object.keys(texts).forEach(function (key) {
      if (texts[key] !== takenTexts[key] || (kept && key in kept)) keepTexts[key] = true;
    });
    savedTemplate = answer;
    applyTemplateToUi(shown, keepTexts);
  }

  function setSaveButtonBusy(busy) {
    const saveBtn = document.getElementById("saveReceiptTemplateBtn");
    if (!saveBtn) return;
    if (busy) {
      if (!saveBtn.dataset.originalHtml) {
        saveBtn.dataset.originalHtml = saveBtn.innerHTML;
      }
      saveBtn.disabled = true;
      saveBtn.innerHTML = "<span class=\"spinner-border spinner-border-sm me-1\" role=\"status\" aria-hidden=\"true\"></span>"
        + escapeHtml(msg("saving", "Saving..."));
      return;
    }
    saveBtn.disabled = false;
    if (saveBtn.dataset.originalHtml) {
      saveBtn.innerHTML = saveBtn.dataset.originalHtml;
    }
  }

  async function saveTemplate() {
    // Without the saved settings the page does not know what was changed.
    if (!savedTemplate) return;
    const next = readTemplateFromUi();
    const texts = textValues();
    const validationError = validateTemplate(next);
    if (validationError) {
      showSaveToast(validationError, "error");
      return;
    }

    const url = opts.templateSettingsUrl || "/settings/receipt-printer/template-settings";
    const token = getToken();
    const headers = {
      "Content-Type": "application/json",
      "X-Requested-With": "fetch"
    };
    if (token) headers["RequestVerificationToken"] = token;

    // Only what was changed here; an emptied text goes as "". With no change the answer still brings the current values.
    const changes = {};
    changedKeys(savedTemplate, next).forEach(function (key) { changes[key] = next[key]; });

    setSaveButtonBusy(true);
    try {
      const requests = global.WaslaRequests;
      requests.clearProblem();
      const sent = await requests.send(url, { method: "POST", headers: headers, body: JSON.stringify(changes) });
      // No internet or no session: said there, nothing was saved, and the page keeps the changes.
      if (requests.showProblem(sent.problem, { change: true })) return;
      const resp = sent.response;
      let answer = null;
      try {
        if (resp && resp.ok && !resp.redirected) answer = fromAnswer(await resp.json());
      } catch (_) {
        // An answer that cannot be read: the settings may have been saved.
      }

      if (answer) {
        showAnswer(answer, next, texts);
        showSaveToast(msg("saved", "Saved."), "success");
        return;
      }

      // Turned down: nothing was saved, and the page keeps the changes.
      if (resp && requests.isRefusal(resp)) {
        let message = null;
        try {
          const err = await resp.json();
          if (err && err.message) message = err.message;
        } catch (_) { /* no message of its own */ }
        showSaveToast(message || msg("saveFailed", "Save failed."), "error");
        return;
      }

      try {
        answer = await readSaved();
      } catch (_) {
        showSaveToast(msg("saveUnknown", "It is not known whether this was saved."), "error");
        return;
      }

      const saved = isSavedAs(answer, changes);
      showAnswer(answer, next, texts, saved ? null : changes);
      if (saved) showSaveToast(msg("saved", "Saved."), "success");
      else showSaveToast(msg("saveFailed", "Save failed."), "error");
    } finally {
      setSaveButtonBusy(false);
    }
  }

  function previewLine(label, value) {
    if (!value) return "";
    return "<div class=\"wasla-receipt-preview-line\"><span class=\"wasla-receipt-preview-label\">" + escapeHtml(label) + "</span><span>" + escapeHtml(value) + "</span></div>";
  }

  function renderPreview(template) {
    const panel = document.getElementById("receiptPreviewPanel");
    if (!panel) return;

    const sample = opts.sample || {};
    const header = resolvePreviewHeader(template);
    const lang = normalizeLanguage(template.receiptLanguage);
    const L = function (key, fallback) { return receiptLabel(lang, key, fallback); };
    const rtlClass = lang === "ar" ? " wasla-receipt-preview-paper--rtl" : "";

    let html = "<div class=\"wasla-receipt-preview-paper" + rtlClass + "\"" + (lang === "ar" ? " dir=\"rtl\"" : "") + ">";

    if (header) {
      html += "<div class=\"wasla-receipt-preview-header\">" + escapeHtml(header) + "</div>";
      html += "<div class=\"wasla-receipt-preview-sep\"></div>";
    }

    // The platform's name alone, centred, with no label: as Print Bridge prints it (WAS-327).
    if (template.showPlatformName && sample.platform) {
      html += "<div class=\"wasla-receipt-preview-platform\">" + escapeHtml(sample.platform) + "</div>";
    }
    // The restaurant's own number, then the platform's codes below it, as Print Bridge prints them (WAS-358).
    html += previewLine(L("order", "Order"), sample.orderNumber);
    html += previewLine(L("platformCodes", "Platform"), sample.platformCodes);
    if (template.showReceivedTime) html += previewLine(L("received", "Received"), sample.receivedAt);

    const hasCustomer = template.showCustomerName || template.showCustomerPhone || template.showDeliveryAddress;
    if (hasCustomer) html += "<div class=\"wasla-receipt-preview-sep\"></div>";
    if (template.showCustomerName) html += previewLine(L("customer", "Customer"), sample.customerName);
    if (template.showCustomerPhone) {
      html += previewLine(L("phone", "Phone"), sample.customerPhone);
      html += previewLine(L("callCode", "Code"), sample.customerCallCode);
    }
    if (template.showDeliveryAddress) {
      html += previewLine(L("address", "Address"), sample.address);
      html += previewLine(L("doorCode", "Door code / bell"), sample.customerDoorCode);
      html += previewLine(L("addressDirections", "Address directions"), sample.addressDirections);
    }

    // The note for the whole order, in a block of its own right above the products, as Print Bridge prints it. One switch
    // shows it and the products' own notes.
    if (template.showProductNotes && sample.orderNote) {
      html += "<div class=\"wasla-receipt-preview-sep\"></div>";
      html += "<div class=\"wasla-receipt-preview-order-note\"><div>" + escapeHtml(L("orderNote", "Order note")) + ":</div><div>"
        + escapeHtml(sample.orderNote) + "</div></div>";
    }

    html += "<div class=\"wasla-receipt-preview-sep\"></div>";
    html += "<div class=\"wasla-receipt-preview-item\">2x " + escapeHtml(sample.itemName || "Sample item") + "</div>";
    html += previewLine("  " + L("line", "Line"), "120.00");
    if (template.showProductNotes) html += previewLine(L("note", "Note"), sample.itemNote);
    if (template.showProductOptions) html += previewLine("  +", sample.itemOption);

    html += "<div class=\"wasla-receipt-preview-sep\"></div>";
    if (template.showSubtotal) html += previewLine(L("subtotal", "Subtotal"), sample.subtotal);
    if (template.showDeliveryFee) html += previewLine(L("delivery", "Delivery"), sample.deliveryFee);
    if (template.showDiscount) html += previewLine(L("discount", "Discount"), sample.discount);
    // The VAT row goes with the subtotal: it explains why the lines above do not add up to the total.
    if (template.showSubtotal) html += previewLine(L("vat", "VAT"), sample.vat);
    html += previewLine(L("total", "TOTAL"), sample.total);
    if (template.showPaymentMethod) html += previewLine(L("payment", "Payment"), sample.paymentMethod);

    if (template.showFooterMessage && template.receiptFooterText) {
      html += "<div class=\"wasla-receipt-preview-sep\"></div>";
      html += "<div class=\"wasla-receipt-preview-footer\">" + escapeHtml(template.receiptFooterText).replace(/\n/g, "<br>") + "</div>";
    }

    html += "</div>";
    panel.innerHTML = html;
    renderPreOrderBlock(lang);
  }

  // The block Print Bridge prints at the top of a pre-order's receipt, in the receipt's language. It stands on a paper of
  // its own, because most orders have none and no switch hides it.
  function renderPreOrderBlock(lang) {
    const block = document.getElementById("receiptPreOrderPreview");
    if (block) block.textContent = ((opts.preOrderLines || {})[lang] || []).join("\n");
  }

  function bind() {
    document.querySelectorAll(".wasla-receipt-template-toggle, #receiptHeaderText, #receiptFooterText").forEach(function (el) {
      el.addEventListener("input", function () {
        const next = readTemplateFromUi();
        syncMessageFieldsState(next);
        updateAccordionEnabledCounts(next);
        renderPreview(next);
      });
      el.addEventListener("change", function () {
        const next = readTemplateFromUi();
        syncMessageFieldsState(next);
        updateAccordionEnabledCounts(next);
        renderPreview(next);
      });
    });

    const languageEl = document.getElementById("receiptLanguageSelect");
    if (languageEl) {
      languageEl.addEventListener("change", function () {
        const previousLang = normalizeLanguage(currentTemplate.receiptLanguage);
        onReceiptLanguageChange(previousLang);
        const next = readTemplateFromUi();
        currentTemplate = next;
        syncReceiptLanguageUi(next);
        syncMessageFieldsState(next);
        updateAccordionEnabledCounts(next);
        renderPreview(next);
      });
    }

    const saveBtn = document.getElementById("saveReceiptTemplateBtn");
    if (saveBtn) {
      saveBtn.addEventListener("click", function () {
        saveTemplate();
      });
    }

    const retryBtn = document.getElementById("settingsLoadRetryBtn");
    if (retryBtn) {
      retryBtn.addEventListener("click", function () {
        document.getElementById("settingsLoadFailed").hidden = true;
        // The receipt timing and the copy count come from a read of their own (orders-order-settings.js).
        if (O && O.orderSettings) O.orderSettings.reload();
        if (!savedTemplate) loadTemplate();
      });
    }
  }

  document.addEventListener("DOMContentLoaded", function () {
    bind();
    loadTemplate();
  });
})(window);
