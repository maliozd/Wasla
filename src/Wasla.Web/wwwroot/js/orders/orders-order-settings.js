// Tenant order operational settings: auto approve, order numbering, receipt creation timing, copy count.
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
  // Whether the page has the saved settings yet, from a read or a save. Until then cachedSettings holds this script's
  // defaults, and a page sends values for settings it has no control for (Order settings: receipt timing and copies).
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

  function setNumberingRadio(value) {
    document.querySelectorAll("input[name=\"orderNumbering\"]").forEach(function (el) {
      el.checked = el.value === value;
    });
  }

  function toSettings(settings) {
    const timing = resolveTimingFromSettings(settings);
    return {
      autoApproveNewOrders: !!settings.autoApproveNewOrders,
      autoPrintReceiptOnAutoApprove: timing === TIMING_ON_ACCEPTED,
      receiptCreationTiming: timing,
      receiptPrintCopyCount: settings.receiptPrintCopyCount || 1,
      orderNumbering: settings.orderNumbering || null
    };
  }

  function setUi(settings) {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const autoApproveBadge = document.getElementById("autoApproveStatusBadge");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");

    cachedSettings = toSettings(settings);
    const autoApproveEnabled = cachedSettings.autoApproveNewOrders;
    const timing = cachedSettings.receiptCreationTiming;
    const autoPrintEnabled = cachedSettings.autoPrintReceiptOnAutoApprove;
    const copyCount = cachedSettings.receiptPrintCopyCount;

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

    if (cachedSettings.orderNumbering) setNumberingRadio(cachedSettings.orderNumbering);
    // Only a server response says whether a changed numbering still waits for its start (WAS-358).
    if ("orderNumberingPending" in settings) {
      const pendingNumbering = document.getElementById("orderNumberingPending");
      if (pendingNumbering) {
        pendingNumbering.querySelector("span").textContent = settings.orderNumberingPending || "";
        pendingNumbering.hidden = !settings.orderNumberingPending;
      }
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

  // The values of the controls this page has; a setting without a control on the page is left out.
  function readControls() {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");
    const timingRadio = getSelectedTimingRadio();

    const controls = {};
    if (autoApproveToggle) controls.autoApproveNewOrders = !!autoApproveToggle.checked;
    if (timingRadio && !timingRadio.disabled) {
      controls.receiptCreationTiming = normalizeTiming(timingRadio.value);
      controls.autoPrintReceiptOnAutoApprove = timingToAutoPrint(controls.receiptCreationTiming);
    }
    if (copyCountSelect) controls.receiptPrintCopyCount = parseInt(copyCountSelect.value, 10) || 1;
    const numberingRadio = document.querySelector("input[name=\"orderNumbering\"]:checked");
    if (numberingRadio) controls.orderNumbering = numberingRadio.value;
    return controls;
  }

  // Puts the controls back to the given values without touching the rest of the page.
  function setControls(controls) {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");
    if (autoApproveToggle && "autoApproveNewOrders" in controls) autoApproveToggle.checked = controls.autoApproveNewOrders;
    if ("receiptCreationTiming" in controls && document.getElementById("receiptCreationTimingGroup")) {
      setTimingRadio(controls.receiptCreationTiming);
    }
    if (copyCountSelect && "receiptPrintCopyCount" in controls) copyCountSelect.value = String(controls.receiptPrintCopyCount);
    if (controls.orderNumbering) setNumberingRadio(controls.orderNumbering);
  }

  async function readSaved() {
    const url = O.opts.orderSettingsUrl || "/orders/order-settings";
    const resp = await fetch(url, { headers: { "X-Requested-With": "XMLHttpRequest" } });
    if (!resp.ok) throw new Error("HTTP " + resp.status);
    return resp.json();
  }

  async function loadCurrent() {
    const savesBefore = savesStarted;
    try {
      const data = await readSaved();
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
    // The switch and the numbering choices stay enabled so they keep keyboard focus; a change while saving is undone
    // (see bind).
    [autoApproveToggle, document.getElementById("orderNumberingChoices")].forEach(function (el) {
      if (!el) return;
      if (disabled) el.setAttribute("aria-busy", "true");
      else el.removeAttribute("aria-busy");
    });
  }

  // The numbering has its own save, which carries nothing else, and no other save carries it (WAS-358): a page that has
  // been open for a while must not put back an older automatic approval with it, nor undo a numbering chosen elsewhere.
  async function update(settings, numberingChanged) {
    const url = numberingChanged
      ? O.opts.orderNumberingUrl || "/orders/order-settings/numbering"
      : O.opts.orderSettingsUrl || "/orders/order-settings";
    const token = getToken();

    const headers = { "X-Requested-With": "fetch" };
    if (token) headers["RequestVerificationToken"] = token;

    const body = new URLSearchParams();
    if (numberingChanged) {
      body.set("orderNumbering", settings.orderNumbering);
    } else {
      body.set("autoApproveNewOrders", settings.autoApproveNewOrders ? "true" : "false");
      body.set("autoPrintReceiptOnAutoApprove", settings.autoPrintReceiptOnAutoApprove ? "true" : "false");
      body.set("receiptPrintCopyCount", String(settings.receiptPrintCopyCount));
    }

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
    // The controls being saved while the saved settings are still unknown.
    let pendingControls = null;

    function onChange(ev) {
      const control = ev ? ev.target : null;
      if (saving) {
        // One save at a time: the control returns to what is being saved.
        if (pendingControls) setControls(pendingControls);
        else setUi(cachedSettings);
        return;
      }
      const controls = readControls();
      const known = serverAnswered;
      // Where the screen returns when the save fails: what was saved before, once that is known.
      let revertTo = known ? Object.assign({}, cachedSettings) : null;
      if (known) setUi(Object.assign({}, cachedSettings, controls));
      else pendingControls = controls;
      saving = true;
      savesStarted++;
      setControlsDisabled(true);
      feedback(control, "saving");

      // Before the saved settings are known, read them first, so the save keeps the settings this page has no control
      // for instead of sending this script's defaults for them.
      const ready = known
        ? Promise.resolve(Object.assign({}, cachedSettings, controls))
        : readSaved().then(function (data) {
          serverAnswered = true;
          revertTo = toSettings(data);
          return Object.assign({}, revertTo, controls);
        });

      const numberingChanged = !!control && control.name === "orderNumbering";
      ready.then(function (settings) { return update(settings, numberingChanged); }).then(function () {
        feedback(control, "saved");
      }).catch(function (e) {
        if (O.isDebugEnabled()) O.debugWarn("Order settings update failed", e);
        if (revertTo) setUi(revertTo);
        feedback(control, "failed", e && e.message ? e.message : O.getMessage("orderSettingsUpdateFailed"));
        // The saved settings are still unknown (the page read was set aside for this save): read them again.
        if (!serverAnswered) loadCurrent();
      }).finally(function () {
        saving = false;
        pendingControls = null;
        setControlsDisabled(false);
      });
    }

    if (autoApproveToggle) autoApproveToggle.addEventListener("change", onChange);
    document.querySelectorAll("input[name=\"receiptCreationTiming\"]").forEach(function (el) {
      if (el.disabled) return;
      el.addEventListener("change", onChange);
    });
    if (copyCountSelect) copyCountSelect.addEventListener("change", onChange);
    document.querySelectorAll("input[name=\"orderNumbering\"]").forEach(function (el) {
      el.addEventListener("change", onChange);
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    bind();
    loadCurrent();
  });
})(window);
