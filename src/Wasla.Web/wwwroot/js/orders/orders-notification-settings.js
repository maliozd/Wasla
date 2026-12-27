// Notification settings modal: load, save, status UI (WaslaOrders + O.audio).
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.audio) {
    return;
  }

  let notificationSettingsBindingsAbort = null;
  let isSavingNotificationSettings = false;
  let isOpeningNotificationSettings = false;

  function isHexColor(v) {
    if (!v) return false;
    const s = String(v).trim();
    return /^#[0-9a-fA-F]{6}$/.test(s);
  }

  function restartPreviewAnimation(el) {
    if (!el) return;
    el.classList.remove("preview-anim");
    // Force reflow.
    void el.offsetHeight;
    el.classList.add("preview-anim");
  }

  function clearPreviewClasses(preview) {
    preview.classList.remove(
      "highlight-behavior-fade",
      "highlight-behavior-pulse",
      "highlight-behavior-blink",
      "highlight-behavior-borderGlow",
      "highlight-behavior-none"
    );
  }

  function getSelectedHighlightColor() {
    const hidden = document.getElementById("NewOrderHighlightColor");
    const custom = document.getElementById("NewOrderHighlightColorCustom");
    const v = hidden ? String(hidden.value || "").trim() : "";
    if (isHexColor(v)) return v;
    // If custom color input exists and last chosen is custom, hidden will be hex. Otherwise ignore.
    if (!v && custom && isHexColor(custom.value)) return custom.value;
    return (v || "yellow").toLowerCase();
  }

  function setSelectedHighlightColor(value) {
    const hidden = document.getElementById("NewOrderHighlightColor");
    if (hidden) hidden.value = String(value || "");

    const swatches = document.querySelectorAll(".wasla-color-swatch[data-highlight-color]");
    swatches.forEach(function (b) {
      const c = (b.getAttribute("data-highlight-color") || "").toLowerCase();
      const chosen = !!c && String(value).toLowerCase() === c;
      b.classList.toggle("active", chosen);
      b.setAttribute("aria-pressed", chosen ? "true" : "false");
    });
    // A colour of the user's own is chosen through the custom chip, which holds the colour input.
    const custom = document.getElementById("NewOrderHighlightColorCustom");
    const customChip = custom && typeof custom.closest === "function" ? custom.closest("[data-highlight-custom]") : null;
    if (customChip) customChip.classList.toggle("active", isHexColor(value));
  }

  function updateHighlightPreview() {
    const preview = document.getElementById("newOrderHighlightPreview");
    if (!preview) return;

    const color = getSelectedHighlightColor();
    const behavior = (document.getElementById("NewOrderHighlightBehavior") && document.getElementById("NewOrderHighlightBehavior").value) || "fade";

    // The preview is the Board's New card: the same tones (orders-new-order-tones.js) for the chosen colour, the B2
    // amber for the default, on both cards; the effect plays on the arriving one.
    const states = typeof preview.closest === "function" ? preview.closest(".order-highlight-preview-states") : null;
    const tones = global.WaslaNewOrderTones;
    if (tones && typeof tones.applyTo === "function") tones.applyTo(states || preview, color);
    clearPreviewClasses(preview);
    preview.classList.add("highlight-behavior-" + behavior);

    restartPreviewAnimation(preview);
  }

  function parseHighlightDurationSeconds() {
    const el = document.getElementById("NewOrderHighlightDurationSeconds");
    const v = el ? parseInt(el.value, 10) : 30;
    if (isNaN(v) || v < 1) return 30;
    return v;
  }

  function getModalState() {
    const enabledHidden = document.getElementById("NewOrderSoundEnabled");
    const enabled = enabledHidden ? (enabledHidden.value === "true") : true;

    const soundSel = document.getElementById("newOrderSoundSelect");
    const nameFromSelect = soundSel && soundSel.value
      ? String(soundSel.value).toLowerCase()
      : (document.getElementById("NewOrderSoundName") && document.getElementById("NewOrderSoundName").value) || "bell1";
    const nameEl = document.getElementById("NewOrderSoundName");
    if (nameEl) nameEl.value = nameFromSelect;

    const repeat = parseInt((document.getElementById("NewOrderSoundRepeatCount") && document.getElementById("NewOrderSoundRepeatCount").value) || "3", 10);
    const volPct = parseInt((document.getElementById("NewOrderSoundVolumePercent") && document.getElementById("NewOrderSoundVolumePercent").value) || "100", 10);
    const showChk = document.getElementById("ShowBrowserNotification");

    const hb = document.getElementById("NewOrderHighlightBehavior");
    const newOrderHighlightColor = getSelectedHighlightColor();
    const newOrderHighlightBehavior = (hb && hb.value) ? String(hb.value) : "fade";
    const newOrderHighlightDurationSeconds = parseHighlightDurationSeconds();

    return {
      newOrderSoundEnabled: enabled,
      newOrderSoundName: nameFromSelect,
      newOrderSoundRepeatCount: isNaN(repeat) ? 3 : repeat,
      newOrderSoundVolumePercent: isNaN(volPct) ? 100 : volPct,
      showBrowserNotification: showChk ? showChk.checked === true : false,
      newOrderHighlightColor: newOrderHighlightColor,
      newOrderHighlightBehavior: newOrderHighlightBehavior,
      newOrderHighlightDurationSeconds: newOrderHighlightDurationSeconds
    };
  }

  function setModalEnabled(enabled) {
    const el = document.getElementById("NewOrderSoundEnabled");
    if (el) el.value = enabled ? "true" : "false";
  }

  function updateNotificationStatusUi(state) {
    const badge = document.getElementById("notificationStatusBadge");
    const help = document.getElementById("notificationStatusHelp");
    const warn = document.getElementById("notificationStatusWarning");
    if (!badge || !help || !warn) return;

    warn.classList.add("d-none");
    warn.textContent = "";

    const audioState = O.audio.getAudioState ? O.audio.getAudioState() : "unknown";
    if (!state.newOrderSoundEnabled) {
      badge.className = "wasla-notification-status wasla-notification-status--off";
      badge.textContent = O.getMessage("notificationsOff");
      help.textContent = O.getMessage("notificationsOffHelp");
    } else if (audioState === "blocked") {
      badge.className = "wasla-notification-status wasla-notification-status--waiting";
      badge.textContent = O.getMessage("waitingForAudio");
      help.textContent = O.getMessage("waitingForAudioHelp");
    } else {
      badge.className = "wasla-notification-status wasla-notification-status--on";
      badge.textContent = O.getMessage("notificationsOn");
      help.textContent = O.getMessage("notificationsOnHelp");
    }
  }

  /**
   * The browser's own permission state, in the localized words the modal carries, and in data-permission for its look
   * (a blocked one is shown as a warning); it never asks the browser.
   */
  function updateBrowserPermissionHelp() {
    const help = document.getElementById("browserNotificationPermissionHelp");
    if (!help) return;
    let permission = "unsupported";
    try {
      if ("Notification" in global) permission = global.Notification.permission || "default";
    } catch (e) { /* unsupported */ }
    const text = help.getAttribute("data-permission-" + permission) || help.getAttribute("data-permission-default") || "";
    if (help.textContent !== text) help.textContent = text;
    help.setAttribute("data-permission", permission);
  }

  function showModalWarning(text) {
    const warn = document.getElementById("notificationStatusWarning");
    if (!warn) return;
    warn.textContent = text;
    warn.classList.remove("d-none");
  }

  function selectNotificationSound(soundName) {
    const sel = document.getElementById("newOrderSoundSelect");
    if (sel) {
      var found = false;
      for (var i = 0; i < sel.options.length; i++) {
        if (sel.options[i].value && sel.options[i].value.toLowerCase() === String(soundName).toLowerCase()) {
          sel.selectedIndex = i;
          found = true;
          break;
        }
      }
      if (!found && sel.options.length) sel.selectedIndex = 0;
    }
    const hidden = document.getElementById("NewOrderSoundName");
    if (hidden) hidden.value = (sel && sel.value) ? sel.value : String(soundName);
  }

  function hideNotificationSettingsModal() {
    const modalEl = document.getElementById("notificationSettingsModal");
    if (!modalEl || !global.bootstrap || !global.bootstrap.Modal) return;
    const inst = global.bootstrap.Modal.getInstance(modalEl) || global.bootstrap.Modal.getOrCreateInstance(modalEl);
    if (inst) inst.hide();
  }

  function mergeDefaultNotificationState(json) {
    const n = json || {};
    return {
      newOrderSoundEnabled: n.newOrderSoundEnabled !== false,
      newOrderSoundName: (n.newOrderSoundName || "bell1").toLowerCase(),
      newOrderSoundRepeatCount: n.newOrderSoundRepeatCount != null ? n.newOrderSoundRepeatCount : 3,
      newOrderSoundVolumePercent: n.newOrderSoundVolumePercent != null ? n.newOrderSoundVolumePercent : 100,
      showBrowserNotification: !!n.showBrowserNotification,
      newOrderHighlightColor: n.newOrderHighlightColor || "yellow",
      newOrderHighlightBehavior: n.newOrderHighlightBehavior || "fade",
      newOrderHighlightDurationSeconds: n.newOrderHighlightDurationSeconds != null ? n.newOrderHighlightDurationSeconds : 30
    };
  }

  // The Live Screen starts reading orders only after this load (orders-live-display-page.js), so the whole operation,
  // the response body included, has the same limit as a Live Screen snapshot read (liveDataTimeoutMs, 15 s). After it
  // the page goes on without settings, exactly as after a failed load: no sound and no browser notification until
  // settings load; highlights use their defaults (WAS-129).
  const LOAD_TIMEOUT_MS = 15000;
  const TIMED_OUT = {};
  const SUPERSEDED = {};
  // Only the latest load may apply its result or report its failure: a newer load cancels the one in flight (its
  // request is aborted, its deadline cleared and its wait ended at once, so nothing that awaits it is held), and a
  // slower, older answer can never overwrite newer settings.
  let currentLoad = null;

  async function readNotificationSettings(signal) {
    const resp = await fetch(O.opts.notificationSettingsJsonUrl, { headers: { "X-Requested-With": "fetch" }, signal: signal });
    O.debugLog("Loading notification settings", {
      url: O.opts.notificationSettingsJsonUrl,
      status: resp.status
    });
    if (!resp.ok) return { ok: false, status: resp.status };
    return { ok: true, json: await resp.json() };
  }

  function loadNotificationSettings() {
    if (currentLoad) currentLoad.cancel();
    const load = { cancel: null, settled: null };
    currentLoad = load;
    load.settled = runNotificationSettingsLoad(load);
    return load.settled;
  }

  // The modal needs the saved settings. A load already in flight (the page's first one, started at DOMContentLoaded)
  // is awaited rather than cancelled and started again, so an early click never waits longer than that load's own
  // deadline. Only when no load is running does the modal start one.
  async function ensureNotificationSettingsLoaded() {
    if (O.state.notificationSettings) return;
    if (!currentLoad) {
      await loadNotificationSettings();
      return;
    }
    // A load that ends replaces currentLoad with null or a newer load before its promise settles.
    while (currentLoad && !O.state.notificationSettings) {
      await currentLoad.settled;
    }
  }

  async function runNotificationSettingsLoad(load) {
    const controller = typeof AbortController === "function" ? new AbortController() : null;
    const timeoutMs = O.opts.notificationSettingsTimeoutMs > 0 ? O.opts.notificationSettingsTimeoutMs : LOAD_TIMEOUT_MS;
    let timer = null;
    let end = null;
    const ended = new Promise(function (resolve) { end = resolve; });
    function stop(reason) {
      if (timer !== null) clearTimeout(timer);
      timer = null;
      end(reason);
      if (controller) controller.abort();
    }
    load.cancel = function () { stop(SUPERSEDED); };
    timer = setTimeout(function () { timer = null; stop(TIMED_OUT); }, timeoutMs);
    const read = readNotificationSettings(controller ? controller.signal : undefined);
    // A read still running after its load ended settles later; its result is never used.
    read.catch(function () { });
    try {
      // The race, not the abort, ends the wait: a request or body that ignores the abort cannot hold the page.
      const resp = await Promise.race([read, ended]);
      if (resp === SUPERSEDED || currentLoad !== load) return;
      if (resp === TIMED_OUT) {
        if (global.WaslaToast) {
          global.WaslaToast.error(O.getMessage("notificationSettingsLoadTimedOut"), { key: "notification-settings-load" });
        } else {
          O.showOrdersWarning("notification-settings-timeout", O.getMessage("notificationSettingsLoadTimedOut"));
        }
        O.debugWarn("Notification settings did not load within " + timeoutMs + " ms");
        return;
      }

      if (!resp.ok) {
        // The status stays in the debug log; operators get the localized message only (WAS-129).
        const base = O.getMessage("notificationSettingsLoadFailed");
        if (global.WaslaToast) {
          global.WaslaToast.error(base, { key: "notification-settings-load" });
        } else {
          O.showOrdersWarning("notification-settings-failed", base);
        }
        O.debugWarn("Notification settings request failed", resp.status);
        return;
      }

      const json = resp.json;
      O.debugLog("Notification settings JSON", json);

      const required = [
        "newOrderSoundEnabled",
        "newOrderSoundName",
        "newOrderSoundRepeatCount",
        "newOrderSoundVolumePercent",
        "showBrowserNotification"
      ];
      const missing = required.filter(function (k) { return !(k in json); });
      if (missing.length > 0) {
        O.showOrdersWarning("notification-settings-shape", O.getMessage("notificationSettingsUnexpectedFormat"));
        O.debugWarn("Notification settings JSON missing fields", { missing: missing, json: json });
      }

      O.state.notificationSettings = mergeDefaultNotificationState(json);
      if (O.audio && typeof O.audio.syncSoundEnableUi === "function") {
        O.audio.syncSoundEnableUi();
      }
      // The Live Screen paints its New cards in the chosen highlight colour (orders-live-store.js).
      if (typeof global.CustomEvent === "function" && typeof document.dispatchEvent === "function") {
        document.dispatchEvent(new global.CustomEvent("wasla:notification-settings-applied", {
          detail: { settings: O.state.notificationSettings }
        }));
      }
    } catch (error) {
      if (currentLoad !== load) return;
      if (global.WaslaToast) {
        global.WaslaToast.error(O.getMessage("notificationSettingsLoadException"), { key: "notification-settings-load-ex" });
      } else {
        O.showOrdersWarning("notification-settings-exception", O.getMessage("notificationSettingsLoadException"));
      }
      O.debugWarn("loadNotificationSettings failed", error);
    } finally {
      if (timer !== null) clearTimeout(timer);
      timer = null;
      if (currentLoad === load) currentLoad = null;
    }
  }

  function wireNotificationModalContent() {
    if (notificationSettingsBindingsAbort) {
      try { notificationSettingsBindingsAbort.abort(); } catch (e) { /* ignore */ }
    }
    notificationSettingsBindingsAbort = new AbortController();
    const signal = notificationSettingsBindingsAbort.signal;

    function on(el, evt, handler) {
      if (!el) return;
      el.addEventListener(evt, handler, { signal: signal });
    }

    const toggle = document.getElementById("NewOrderSoundEnabledToggle");
    if (toggle) {
      on(toggle, "change", function () {
        setModalEnabled(toggle.checked);
        updateNotificationStatusUi(getModalState());
      });
    }

    // Browser notifications are their own choice: turning them on is the one gesture that asks the browser for
    // permission. Testing or saving sound and highlight never asks.
    const browserNotification = document.getElementById("ShowBrowserNotification");
    if (browserNotification) {
      on(browserNotification, "change", async function () {
        if (browserNotification.checked) {
          await O.audio.maybeRequestBrowserNotificationPermission({ showBrowserNotification: true });
        }
        updateBrowserPermissionHelp();
      });
    }

    const soundSel = document.getElementById("newOrderSoundSelect");
    if (soundSel) {
      on(soundSel, "change", function () {
        selectNotificationSound(soundSel.value);
        updateNotificationStatusUi(getModalState());
      });
    }

    const stopPreviewBtn = document.getElementById("notificationPreviewStopSound");
    if (stopPreviewBtn) {
      on(stopPreviewBtn, "click", function () {
        if (O.audio && typeof O.audio.stopTestPreview === "function") {
          O.audio.stopTestPreview();
        }
      });
    }

    const testSelectedBtn = document.getElementById("testSelectedSoundBtn");
    if (testSelectedBtn) {
      on(testSelectedBtn, "click", async function () {
        const st = getModalState();
        if (O.audio && typeof O.audio.stopCurrentPreviewSound === "function") {
          O.audio.stopCurrentPreviewSound();
        }
        const opt = soundSel && soundSel.options[soundSel.selectedIndex];
        const url = opt && opt.getAttribute("data-sound-url");
        await O.audio.playSoundNow(st, url || null, "test");
        updateNotificationStatusUi(getModalState());
      });
    }

    // Highlight swatches + custom color
    document.querySelectorAll(".wasla-color-swatch[data-highlight-color]").forEach(function (btn) {
      on(btn, "click", function (e) {
        e.preventDefault();
        const c = btn.getAttribute("data-highlight-color") || "yellow";
        setSelectedHighlightColor(String(c).toLowerCase());
        updateHighlightPreview();
      });
    });

    const customColor = document.getElementById("NewOrderHighlightColorCustom");
    if (customColor) {
      on(customColor, "input", function () {
        const v = String(customColor.value || "").trim();
        if (isHexColor(v)) {
          setSelectedHighlightColor(v.toLowerCase());
          updateHighlightPreview();
        }
      });
    }

    const hb = document.getElementById("NewOrderHighlightBehavior");
    if (hb) on(hb, "change", updateHighlightPreview);
    const hd = document.getElementById("NewOrderHighlightDurationSeconds");
    if (hd) on(hd, "change", updateHighlightPreview);

    const form = document.getElementById("notificationSettingsForm");
    if (form) {
      on(form, "submit", async function (e) {
        e.preventDefault();
        await saveNotificationSettings("save");
        updateNotificationStatusUi(getModalState());
      });
    }

    // Stop preview sound when modal closes
    const modalEl = document.getElementById("notificationSettingsModal");
    if (modalEl) {
      on(modalEl, "hidden.bs.modal", function () {
        if (O.audio && typeof O.audio.stopTestPreview === "function") {
          O.audio.stopTestPreview();
        } else if (O.audio && typeof O.audio.stopCurrentPreviewSound === "function") {
          O.audio.stopCurrentPreviewSound();
        }
        if (notificationSettingsBindingsAbort) {
          try { notificationSettingsBindingsAbort.abort(); } catch (e) { /* ignore */ }
          notificationSettingsBindingsAbort = null;
        }
      });
    }

    updateHighlightPreview();
    updateBrowserPermissionHelp();
  }

  async function saveNotificationSettings() {
    if (isSavingNotificationSettings) return;
    const form = document.getElementById("notificationSettingsForm");
    const body = document.getElementById("notificationSettingsModalBody");
    if (!form || !body) return;

    const saveBtn = document.getElementById("saveNotificationsBtn");

    try {
      isSavingNotificationSettings = true;
      if (saveBtn) saveBtn.disabled = true;
      const state = getModalState();

      const fd = new FormData(form);
      fd.set("NewOrderSoundEnabled", state.newOrderSoundEnabled ? "true" : "false");
      fd.set("NewOrderSoundName", state.newOrderSoundName);
      fd.set("NewOrderHighlightColor", state.newOrderHighlightColor);
      fd.set("NewOrderHighlightBehavior", state.newOrderHighlightBehavior);
      fd.set("NewOrderHighlightDurationSeconds", String(state.newOrderHighlightDurationSeconds));

      const url = form.action;
      global.WaslaRequests.clearProblem();
      const answer = await global.WaslaRequests.send(url, { method: "POST", body: fd, headers: { "X-Requested-With": "fetch" } });
      // Shown inside the dialog, which holds the focus; the choices stay.
      if (global.WaslaRequests.showProblem(answer.problem, { change: true, container: body })) return;
      if (answer.problem) throw answer.error;
      const resp = answer.response;

      const ct = (resp.headers.get("content-type") || "").toLowerCase();
      if (resp.ok && ct.indexOf("application/json") >= 0) {
        var data = null;
        try { data = await resp.json(); } catch (e1) { data = null; }
        if (data && data.success) {
          await loadNotificationSettings();
          if (global.WaslaToast) {
            global.WaslaToast.success(O.getMessage("settingsSaved"), { key: "notification-settings-save" });
          }
          setTimeout(function () { hideNotificationSettingsModal(); }, 200);
          return;
        }
        if (global.WaslaToast) {
          global.WaslaToast.error(O.getMessage("settingsSaveFailed"), { key: "notification-settings-save" });
        }
        return;
      }

      if (!resp.ok) {
        const html = await resp.text();
        if (html) {
          body.innerHTML = html;
          wireNotificationModalContent();
        }
        if (global.WaslaToast) {
          global.WaslaToast.error(O.getMessage("settingsSaveFailed"), { key: "notification-settings-save" });
        }
        O.debugWarn("Notification settings save failed", resp.status);
        return;
      }

      const html = await resp.text();
      if (html) {
        body.innerHTML = html;
        wireNotificationModalContent();
      }
    } catch (error) {
      if (global.WaslaToast) {
        global.WaslaToast.error(O.getMessage("notificationSettingsSaveException"), { key: "notification-settings-save-ex" });
      } else {
        O.showOrdersWarning("notification-settings-save-exception", O.getMessage("notificationSettingsSaveException"));
      }
      O.debugWarn("saveNotificationSettings failed", error);
    } finally {
      isSavingNotificationSettings = false;
      if (saveBtn) saveBtn.disabled = false;
    }
  }

  async function openNotificationSettingsModal() {
    await ensureNotificationSettingsLoaded();

    global.WaslaRequests.clearProblem();
    const answer = await global.WaslaRequests.send(O.opts.notificationSettingsUrl, { headers: { "X-Requested-With": "fetch" } });
    // The dialog stays closed: without a session its content would be the sign-in page.
    if (global.WaslaRequests.showProblem(answer.problem)) return false;

    var resp;
    try {
      if (answer.problem) throw answer.error;
      resp = answer.response;
    } catch (error) {
      if (global.WaslaToast) {
        global.WaslaToast.error(O.getMessage("notificationSettingsModalOpenFailed"), { key: "notification-settings-open" });
      } else {
        O.showOrdersWarning("notification-settings-modal-failed", O.getMessage("notificationSettingsModalOpenFailed"));
      }
      O.debugWarn("Notification settings modal fetch failed", error);
      return false;
    }

    O.debugLog("Notification settings modal response", { status: resp.status });
    if (!resp.ok) {
      const base = O.getMessage("notificationSettingsModalOpenFailed");
      if (global.WaslaToast) {
        global.WaslaToast.error(base, { key: "notification-settings-open" });
      } else {
        O.showOrdersWarning("notification-settings-modal-http", base);
      }
      O.debugWarn("Notification settings modal HTTP failed", resp.status);
      return false;
    }

    const html = await resp.text();
    const body = document.getElementById("notificationSettingsModalBody");
    if (!body) return false;
    body.innerHTML = html;

    if (O.state.notificationSettings) {
      const m = O.state.notificationSettings;
      setModalEnabled(!!m.newOrderSoundEnabled);
      if (m.newOrderSoundName) selectNotificationSound(m.newOrderSoundName);
      const repeatSel = document.getElementById("NewOrderSoundRepeatCount");
      if (repeatSel) repeatSel.value = String(m.newOrderSoundRepeatCount || 3);
      const volSel = document.getElementById("NewOrderSoundVolumePercent");
      if (volSel) volSel.value = String(m.newOrderSoundVolumePercent != null ? m.newOrderSoundVolumePercent : 100);
      const showChk = document.getElementById("ShowBrowserNotification");
      if (showChk) showChk.checked = !!m.showBrowserNotification;
      const hlC = document.getElementById("NewOrderHighlightColor");
      if (hlC && m.newOrderHighlightColor) hlC.value = m.newOrderHighlightColor;
      const hlB = document.getElementById("NewOrderHighlightBehavior");
      if (hlB && m.newOrderHighlightBehavior) hlB.value = m.newOrderHighlightBehavior;
      const hlD = document.getElementById("NewOrderHighlightDurationSeconds");
      if (hlD && m.newOrderHighlightDurationSeconds != null) hlD.value = String(m.newOrderHighlightDurationSeconds);

      const custom = document.getElementById("NewOrderHighlightColorCustom");
      if (custom && m.newOrderHighlightColor && isHexColor(m.newOrderHighlightColor)) {
        custom.value = String(m.newOrderHighlightColor);
      }

      setSelectedHighlightColor(m.newOrderHighlightColor || "yellow");
    }

    wireNotificationModalContent();
    updateNotificationStatusUi(getModalState());
    return true;
  }

  /** Where focus goes when the modal closes: the control that opened it, or its menu's toggle once the menu closed. */
  function focusReturnTarget(trigger) {
    if (!trigger || typeof trigger.closest !== "function") return null;
    const menu = trigger.closest(".dropdown-menu");
    const dropdown = menu && menu.parentElement;
    return (dropdown && dropdown.querySelector("[data-bs-toggle=\"dropdown\"]")) || trigger;
  }

  /**
   * Loads the modal and shows it: the one way every page opens notification settings. A repeated request while it
   * opens is ignored; a failed load leaves the modal closed with the existing error message.
   */
  async function showNotificationSettingsModal(trigger) {
    if (isOpeningNotificationSettings) return;
    const modalEl = document.getElementById("notificationSettingsModal");
    const Modal = global.bootstrap && global.bootstrap.Modal;
    if (!modalEl || !Modal) return;

    isOpeningNotificationSettings = true;
    try {
      if (!await openNotificationSettingsModal()) return;
      const returnTo = focusReturnTarget(trigger);
      if (returnTo) {
        modalEl.addEventListener("hidden.bs.modal", function () {
          if (document.contains(returnTo)) returnTo.focus();
        }, { once: true });
      }
      Modal.getOrCreateInstance(modalEl).show();
    } finally {
      isOpeningNotificationSettings = false;
    }
  }

  O.notificationSettings = {
    load: loadNotificationSettings,
    openNotificationSettingsModal: openNotificationSettingsModal,
    show: showNotificationSettingsModal,
    getModalState: getModalState,
    setModalEnabled: setModalEnabled,
    updateNotificationStatusUi: updateNotificationStatusUi,
    showModalWarning: showModalWarning,
    selectNotificationSound: selectNotificationSound,
    saveNotificationSettings: saveNotificationSettings,
    mergeDefaultNotificationState: mergeDefaultNotificationState
  };
})(window);
