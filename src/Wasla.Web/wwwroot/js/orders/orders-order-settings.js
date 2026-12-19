// Tenant order operational settings: auto approve, receipt creation timing, copy count.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O) return;

  const TIMING_ON_ACCEPTED = "OnAccepted";
  const TIMING_MANUAL = "Manual";
  const SELECTABLE_TIMINGS = [TIMING_ON_ACCEPTED, TIMING_MANUAL];

  let cachedSettings = {
    autoApproveNewOrders: false,
    autoPrintReceiptOnAutoApprove: false,
    receiptCreationTiming: TIMING_ON_ACCEPTED,
    receiptPrintCopyCount: 1
  };

  // Saves started on this page. A read that began before a save can answer after it with the older values.
  let savesStarted = 0;
  // Whether the screen holds an answer from the server yet (a read or a save).
  let serverAnswered = false;

  function getToken() {
    const f = document.getElementById("orderSettingsForm");
    if (!f) return null;
    const el = f.querySelector("input[name=\"__RequestVerificationToken\"]");
    return el ? el.value : null;
  }

  function normalizeTiming(value) {
    const code = String(value || "").trim();
    if (code === TIMING_ON_ACCEPTED || code === "onAccepted") return TIMING_ON_ACCEPTED;
    if (code === TIMING_MANUAL || code === "manual") return TIMING_MANUAL;
    return TIMING_ON_ACCEPTED;
  }

  function timingToAutoPrint(timing) {
    return normalizeTiming(timing) === TIMING_ON_ACCEPTED;
  }

  function resolveTimingFromSettings(settings) {
    if (settings && settings.receiptCreationTiming) {
      return normalizeTiming(settings.receiptCreationTiming);
    }
    return settings && settings.autoPrintReceiptOnAutoApprove ? TIMING_ON_ACCEPTED : TIMING_MANUAL;
  }

  function getSelectedTimingRadio() {
    const checked = document.querySelector("input[name=\"receiptCreationTiming\"]:checked");
    return checked ? checked : null;
  }

  function setTimingRadio(timing) {
    const normalized = normalizeTiming(timing);
    const safeTiming = SELECTABLE_TIMINGS.indexOf(normalized) >= 0 ? normalized : TIMING_ON_ACCEPTED;
    document.querySelectorAll("input[name=\"receiptCreationTiming\"]").forEach(function (el) {
      if (!el.disabled) {
        el.checked = el.value === safeTiming;
      }
    });
  }

  function setUi(settings) {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const autoApproveBadge = document.getElementById("autoApproveStatusBadge");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");

    const autoApproveEnabled = !!settings.autoApproveNewOrders;
    const timing = resolveTimingFromSettings(settings);
    const autoPrintEnabled = timing === TIMING_ON_ACCEPTED;
    const copyCount = settings.receiptPrintCopyCount || 1;

    cachedSettings = {
      autoApproveNewOrders: autoApproveEnabled,
      autoPrintReceiptOnAutoApprove: autoPrintEnabled,
      receiptCreationTiming: timing,
      receiptPrintCopyCount: copyCount
    };

    if (autoApproveToggle) autoApproveToggle.checked = autoApproveEnabled;
    if (document.getElementById("receiptCreationTimingGroup")) {
      setTimingRadio(timing);
    }
    if (copyCountSelect) copyCountSelect.value = String(copyCount);

    if (autoApproveBadge) {
      autoApproveBadge.textContent = autoApproveEnabled
        ? O.getMessage("ordersActive")
        : O.getMessage("ordersPassive");
      autoApproveBadge.classList.remove("text-bg-secondary", "text-bg-success");
      autoApproveBadge.classList.add(autoApproveEnabled ? "text-bg-success" : "text-bg-secondary");
    }

    // Order settings only reports the receipt choice; it is changed in Receipt and printer settings (WAS-301).
    const receiptCurrent = document.getElementById("autoReceiptCurrent");
    if (receiptCurrent) {
      const label = O.getMessage(autoPrintEnabled ? "receiptTimingOnAccepted" : "receiptTimingManual");
      receiptCurrent.textContent = String(O.getMessage("autoReceiptCurrent") || "{0}").replace("{0}", label);
    }

    // The controls show the saved configuration. Whether it operates yet is the server's answer ("effective"):
    // PendingSetup while the restaurant is still in setup. Only a server response carries it.
    if (settings.effective) {
      setPendingNote("autoApprovePendingSetup", settings.effective.autoApprove === "PendingSetup");
      setPendingNote("receiptAutomationPendingSetup", settings.effective.autoReceipt === "PendingSetup");
    }
  }

  function setPendingNote(id, pending) {
    const note = document.getElementById(id);
    if (note) note.hidden = !pending;
  }

  function readUi() {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");
    const timingRadio = getSelectedTimingRadio();

    const next = {
      autoApproveNewOrders: cachedSettings.autoApproveNewOrders,
      autoPrintReceiptOnAutoApprove: cachedSettings.autoPrintReceiptOnAutoApprove,
      receiptCreationTiming: cachedSettings.receiptCreationTiming,
      receiptPrintCopyCount: cachedSettings.receiptPrintCopyCount
    };

    if (autoApproveToggle) next.autoApproveNewOrders = !!autoApproveToggle.checked;
    if (timingRadio && !timingRadio.disabled) {
      next.receiptCreationTiming = normalizeTiming(timingRadio.value);
      next.autoPrintReceiptOnAutoApprove = timingToAutoPrint(next.receiptCreationTiming);
    }
    if (copyCountSelect) next.receiptPrintCopyCount = parseInt(copyCountSelect.value, 10) || 1;

    return next;
  }

  async function loadCurrent() {
    const savesBefore = savesStarted;
    try {
      const url = O.opts.orderSettingsUrl || "/orders/order-settings";
      const resp = await fetch(url, { headers: { "X-Requested-With": "XMLHttpRequest" } });
      if (!resp.ok) throw new Error("HTTP " + resp.status);
      const data = await resp.json();
      // A save started meanwhile: its own answer is newer, so this read leaves the screen alone.
      if (savesStarted !== savesBefore) return;
      serverAnswered = true;
      setUi(data);
    } catch (e) {
      if (O.isDebugEnabled()) O.debugWarn("Order settings loadCurrent failed", e);
      O.showOrdersWarning("order-settings-load-failed", O.getMessage("orderSettingsUpdateFailed"));
    }
  }

  function setControlsDisabled(disabled) {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");
    document.querySelectorAll("input[name=\"receiptCreationTiming\"]").forEach(function (el) {
      if (el.value === "OnPreparing") return;
      el.disabled = !!disabled;
    });
    if (copyCountSelect) copyCountSelect.disabled = !!disabled;
    // The switch stays enabled so it keeps keyboard focus; a change while saving is undone (see bind).
    if (autoApproveToggle) {
      if (disabled) autoApproveToggle.setAttribute("aria-busy", "true");
      else autoApproveToggle.removeAttribute("aria-busy");
    }
  }

  async function update(settings) {
    const url = O.opts.orderSettingsUrl || "/orders/order-settings";
    const token = getToken();

    const headers = { "X-Requested-With": "fetch" };
    if (token) headers["RequestVerificationToken"] = token;

    const body = new URLSearchParams();
    body.set("autoApproveNewOrders", settings.autoApproveNewOrders ? "true" : "false");
    body.set("autoPrintReceiptOnAutoApprove", settings.autoPrintReceiptOnAutoApprove ? "true" : "false");
    body.set("receiptPrintCopyCount", String(settings.receiptPrintCopyCount));

    const resp = await fetch(url, { method: "POST", headers: headers, body: body });
    if (!resp.ok) {
      let message = O.getMessage("orderSettingsUpdateFailed");
      try {
        const err = await resp.json();
        if (err && err.message) message = err.message;
      } catch (_) { /* ignore */ }
      throw new Error(message);
    }

    const data = await resp.json();
    serverAnswered = true;
    setUi(data);
  }

  // The result in the changed control's own row when the page has one (Order settings); otherwise the shared toast.
  function feedback(control, state, toastMessage) {
    if (O.settingsRowFeedback && O.settingsRowFeedback.show(control, state)) return;
    if (state === "saved") O.showSettingsSaveSuccess();
    else if (state === "failed") O.showSettingsSaveError(toastMessage);
  }

  function bind() {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");

    let saving = false;

    function onChange(ev) {
      const control = ev ? ev.target : null;
      if (saving) {
        // One save at a time: the control returns to what is being saved.
        setUi(cachedSettings);
        return;
      }
      const previous = Object.assign({}, cachedSettings);
      const next = readUi();
      setUi(next);
      saving = true;
      savesStarted++;
      setControlsDisabled(true);
      feedback(control, "saving");

      update(next).then(function () {
        feedback(control, "saved");
      }).catch(function (e) {
        if (O.isDebugEnabled()) O.debugWarn("Order settings update failed", e);
        setUi(previous);
        feedback(control, "failed", e && e.message ? e.message : O.getMessage("orderSettingsUpdateFailed"));
        // The page read was set aside for this save; read again so the screen shows what is saved.
        if (!serverAnswered) loadCurrent();
      }).finally(function () {
        saving = false;
        setControlsDisabled(false);
      });
    }

    if (autoApproveToggle) autoApproveToggle.addEventListener("change", onChange);
    document.querySelectorAll("input[name=\"receiptCreationTiming\"]").forEach(function (el) {
      if (el.disabled) return;
      el.addEventListener("change", onChange);
    });
    if (copyCountSelect) copyCountSelect.addEventListener("change", onChange);
  }

  document.addEventListener("DOMContentLoaded", function () {
    bind();
    loadCurrent();
  });
})(window);
