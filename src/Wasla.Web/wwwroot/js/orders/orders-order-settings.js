// Tenant order operational settings: auto approve, preparation time, order numbering, receipt creation timing, copy count.
// A save sends only the setting that was changed, and its answer shows every setting as it is saved now. A save without a
// clear answer is never reported as "not saved" from memory: the saved settings are read, and if that fails too, the page
// says that it does not know.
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
  // Whether cachedSettings is what the server last answered, from a read or a save. Until then it holds this script's
  // defaults, and after a save whose result is not known it may be wrong.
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

  // The value in use is always shown: one that is not among the page's choices is added to them.
  function setPreparationMinutes(minutes) {
    const select = document.getElementById("preparationMinutesSelect");
    if (!select || !minutes) return;
    select.value = String(minutes);
    if (select.value === String(minutes)) return;
    const option = document.createElement("option");
    option.value = String(minutes);
    option.textContent = String(O.getMessage("preparationMinutes") || "{0}").replace("{0}", String(minutes));
    select.appendChild(option);
    select.value = option.value;
  }

  function toSettings(settings) {
    const timing = resolveTimingFromSettings(settings);
    return {
      autoApproveNewOrders: !!settings.autoApproveNewOrders,
      autoPrintReceiptOnAutoApprove: timing === TIMING_ON_ACCEPTED,
      receiptCreationTiming: timing,
      receiptPrintCopyCount: settings.receiptPrintCopyCount || 1,
      orderNumbering: settings.orderNumbering || null,
      trendyolGoPreparationMinutes: settings.trendyolGoPreparationMinutes || null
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
    setPreparationMinutes(cachedSettings.trendyolGoPreparationMinutes);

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
    if (copyCountSelect && copyCountSelect.value) controls.receiptPrintCopyCount = parseInt(copyCountSelect.value, 10) || 1;
    const numberingRadio = document.querySelector("input[name=\"orderNumbering\"]:checked");
    if (numberingRadio) controls.orderNumbering = numberingRadio.value;
    const preparationSelect = document.getElementById("preparationMinutesSelect");
    if (preparationSelect) controls.trendyolGoPreparationMinutes = parseInt(preparationSelect.value, 10);
    return controls;
  }

  // The one setting a control stands for, with the value it has now.
  function changeOf(control, controls) {
    const names = control.name === "orderNumbering" ? ["orderNumbering"]
      : control.name === "receiptCreationTiming" ? ["receiptCreationTiming", "autoPrintReceiptOnAutoApprove"]
        : control.id === "receiptPrintCopyCountSelect" ? ["receiptPrintCopyCount"]
          : control.id === "preparationMinutesSelect" ? ["trendyolGoPreparationMinutes"]
            : ["autoApproveNewOrders"];
    const change = {};
    names.forEach(function (name) { change[name] = controls[name]; });
    return change;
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
    setPreparationMinutes(controls.trendyolGoPreparationMinutes);
  }

  // Remembers exactly what the controls show, "nothing chosen yet" included, and returns what puts it back.
  function rememberControls() {
    const shown = Array.from(document.querySelectorAll(
      "#autoApproveToggle, #preparationMinutesSelect, #receiptPrintCopyCountSelect, input[name=\"receiptCreationTiming\"], input[name=\"orderNumbering\"]"
    )).map(function (el) {
      const property = el.type === "checkbox" || el.type === "radio" ? "checked" : "value";
      return { el: el, property: property, value: el[property] };
    });
    return function () {
      shown.forEach(function (control) { control.el[control.property] = control.value; });
    };
  }

  async function readSaved() {
    const url = O.opts.orderSettingsUrl || "/orders/order-settings";
    const resp = await fetch(url, { cache: "no-store", headers: { "X-Requested-With": "XMLHttpRequest" } });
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
      if (savesStarted !== savesBefore) return;
      // Receipt settings has a line of its own for this, with a button that reads again.
      const failed = document.getElementById("settingsLoadFailed");
      if (failed) failed.hidden = false;
      else O.showOrdersWarning("order-settings-load-failed", O.getMessage("settingsLoadFailed"));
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
    // The switch, the preparation time and the numbering choices stay enabled so they keep keyboard focus; a change while
    // saving is undone (see bind).
    [autoApproveToggle, document.getElementById("preparationMinutesSelect"), document.getElementById("orderNumberingChoices")].forEach(function (el) {
      if (!el) return;
      if (disabled) el.setAttribute("aria-busy", "true");
      else el.removeAttribute("aria-busy");
    });
  }

  // Sends one changed setting and nothing else: a page that has been open for a while must not put back what was changed
  // elsewhere. The numbering has a save of its own (WAS-358).
  // Resolves to "saved", "refused" (with the server's message, if it sent one), "told" (not saved: no internet or no
  // session, which the shared notice says) or "unclear": the server may have saved it.
  async function update(change) {
    const url = "orderNumbering" in change
      ? O.opts.orderNumberingUrl || "/orders/order-settings/numbering"
      : O.opts.orderSettingsUrl || "/orders/order-settings";
    const token = getToken();

    const headers = { "X-Requested-With": "fetch" };
    if (token) headers["RequestVerificationToken"] = token;

    const body = new URLSearchParams();
    Object.keys(change).forEach(function (name) {
      // The server derives the timing from the automatic receipt switch.
      if (name !== "receiptCreationTiming") body.set(name, String(change[name]));
    });

    const requests = global.WaslaRequests;
    requests.clearProblem();
    const answer = await requests.send(url, { method: "POST", headers: headers, body: body });
    if (requests.showProblem(answer.problem, { change: true })) return { result: "told" };
    if (answer.problem) {
      if (O.isDebugEnabled()) O.debugWarn("Order settings update got no answer", answer.error);
      return { result: "unclear" };
    }

    const resp = answer.response;
    if (resp.ok && !resp.redirected) {
      try {
        const data = await resp.json();
        serverAnswered = true;
        setUi(data);
        return { result: "saved" };
      } catch (e) {
        if (O.isDebugEnabled()) O.debugWarn("Order settings answer could not be read", e);
        return { result: "unclear" };
      }
    }

    if (!requests.isRefusal(resp)) return { result: "unclear" };
    let message = null;
    try {
      const err = await resp.json();
      if (err && err.message) message = err.message;
    } catch (_) { /* no message of its own */ }
    return { result: "refused", message: message };
  }

  // After a save without a clear answer: shows what is saved, and says whether the change is part of it.
  async function readBack(change) {
    try {
      const data = await readSaved();
      serverAnswered = true;
      setUi(data);
      const read = toSettings(data);
      const saved = Object.keys(change).every(function (name) { return read[name] === change[name]; });
      return saved ? "saved" : "failed";
    } catch (e) {
      if (O.isDebugEnabled()) O.debugWarn("Order settings could not be read after an unclear save", e);
      serverAnswered = false;
      return "unknown";
    }
  }

  // The result in the changed control's own row when the page has one (Order settings); otherwise the shared toast.
  function feedback(control, state, toastMessage) {
    if (O.settingsRowFeedback && O.settingsRowFeedback.show(control, state)) return;
    if (state === "saved") O.showSettingsSaveSuccess();
    else if (state === "failed") O.showSettingsSaveError(toastMessage || O.getMessage("orderSettingsUpdateFailed"));
    else if (state === "unknown") O.showSettingsSaveError(O.getMessage("settingsSaveUnknown"));
  }

  function bind() {
    const autoApproveToggle = document.getElementById("autoApproveToggle");
    const copyCountSelect = document.getElementById("receiptPrintCopyCountSelect");

    let saving = false;
    // The controls being saved while the saved settings are still unknown.
    let pendingControls = null;
    // Puts back what the controls showed before the change that is being saved.
    let showBefore = rememberControls();

    function onChange(ev) {
      const control = ev ? ev.target : null;
      if (saving) {
        // One save at a time: the control returns to what is being saved.
        if (pendingControls) setControls(pendingControls);
        else setUi(cachedSettings);
        return;
      }
      const controls = readControls();
      const change = changeOf(control, controls);
      const known = serverAnswered;
      // Where the screen returns when nothing was saved: what was saved before or, while that is not known, what the
      // controls showed before.
      const revertTo = known ? Object.assign({}, cachedSettings) : null;
      if (known) setUi(Object.assign({}, cachedSettings, change));
      else pendingControls = controls;
      saving = true;
      savesStarted++;
      setControlsDisabled(true);
      feedback(control, "saving");

      update(change).then(async function (answer) {
        if (answer.result === "unclear") {
          feedback(control, await readBack(change));
          return;
        }
        if (answer.result === "refused" || answer.result === "told") {
          if (revertTo) setUi(revertTo);
          else showBefore();
          feedback(control, answer.result === "told" ? "" : "failed", answer.message);
          // The saved settings are still unknown (the page read was set aside for this save): read them again, without
          // internet once the connection is back.
          if (!revertTo && answer.result === "told") global.addEventListener("online", loadCurrent, { once: true });
          else if (!revertTo) loadCurrent();
          return;
        }
        feedback(control, "saved");
      }).finally(function () {
        saving = false;
        pendingControls = null;
        setControlsDisabled(false);
        showBefore = rememberControls();
      });
    }

    if (autoApproveToggle) autoApproveToggle.addEventListener("change", onChange);
    document.querySelectorAll("input[name=\"receiptCreationTiming\"]").forEach(function (el) {
      if (el.disabled) return;
      el.addEventListener("change", onChange);
    });
    if (copyCountSelect) copyCountSelect.addEventListener("change", onChange);
    const preparationSelect = document.getElementById("preparationMinutesSelect");
    if (preparationSelect) preparationSelect.addEventListener("change", onChange);
    document.querySelectorAll("input[name=\"orderNumbering\"]").forEach(function (el) {
      el.addEventListener("change", onChange);
    });
  }

  O.orderSettings = { reload: loadCurrent };

  document.addEventListener("DOMContentLoaded", function () {
    bind();
    loadCurrent();
  });
})(window);
