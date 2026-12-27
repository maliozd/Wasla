// Order settings page bootstrap (WAS-301): the notification modal button, the summary of the saved notification
// settings, and the result line beside each switch. Every text comes from the page's localized messages.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.notificationSettings) return;

  const doc = document;

  function format(template) {
    const args = Array.prototype.slice.call(arguments, 1);
    return String(template || "").replace(/\{(\d+)\}/g, function (m, i) {
      return args[i] != null ? String(args[i]) : m;
    });
  }

  // The result of saving a switch, shown in its row: "saving", "saved", "failed", "unknown" or "" (nothing). Returns false when the
  // control has no result line, so the caller reports the result its own way.
  function showRowFeedback(control, state) {
    const row = control && typeof control.closest === "function" ? control.closest("[data-settings-row]") : null;
    const line = row ? row.querySelector("[data-settings-feedback]") : null;
    if (!line) return false;
    const text = state ? line.getAttribute("data-label-" + state) : "";
    line.textContent = text || "";
    line.setAttribute("data-state", state || "");
    line.hidden = !text;
    return true;
  }

  O.settingsRowFeedback = { show: showRowFeedback };

  function lang() {
    const el = doc.documentElement;
    return (el && el.getAttribute && el.getAttribute("lang")) || undefined;
  }

  function highlightColorLabel(color) {
    const key = /^#[0-9a-f]{6}$/i.test(color || "") ? "custom" : String(color || "yellow").toLowerCase();
    return O.getMessage("highlightColor." + key) || O.getMessage("highlightColor.custom");
  }

  function highlightBehaviorLabel(behavior) {
    const label = O.getMessage("highlightBehavior." + (behavior || "fade")) || O.getMessage("highlightBehavior.fade");
    // Read as the second half of "Highlight: Yellow, soft fade".
    try {
      return label.toLocaleLowerCase(lang());
    } catch (_) {
      return label.toLowerCase();
    }
  }

  // The saved notification settings in three short values: sound, browser notification, highlight.
  function renderNotificationSummary(settings) {
    const list = doc.getElementById("notificationSettingsSummary");
    if (!list || !settings || typeof list.querySelector !== "function") return;
    const sound = settings.newOrderSoundEnabled
      ? format(O.getMessage("notificationSummarySoundOn"), settings.newOrderSoundRepeatCount)
      : O.getMessage("notificationSummarySoundOff");
    const browser = settings.showBrowserNotification
      ? O.getMessage("notificationSummaryBrowserOn")
      : O.getMessage("notificationSummaryBrowserOff");
    const highlight = format(
      O.getMessage("notificationSummaryHighlight"),
      highlightColorLabel(settings.newOrderHighlightColor),
      highlightBehaviorLabel(settings.newOrderHighlightBehavior));
    [["sound", sound], ["browser", browser], ["highlight", highlight]].forEach(function (pair) {
      const item = list.querySelector("[data-notification-summary=\"" + pair[0] + "\"]");
      if (item) item.textContent = pair[1] || "";
    });
    list.hidden = false;
  }

  function bindNotificationSettingsButton() {
    const btn = doc.getElementById("notificationSettingsBtn");
    if (!btn) return;

    btn.addEventListener("click", function () {
      O.notificationSettings.show(btn);
    });
  }

  // Applied after the first load and again after every save of the shared modal.
  doc.addEventListener("wasla:notification-settings-applied", function (ev) {
    renderNotificationSummary(ev && ev.detail ? ev.detail.settings : null);
  });

  doc.addEventListener("DOMContentLoaded", function () {
    bindNotificationSettingsButton();
    if (typeof O.notificationSettings.load === "function") {
      O.notificationSettings.load();
    }
  });
})(window);
