// Orders sync settings toggle: tenant-managed enable/disable (does not control Worker process).
// Turning it off asks first in the shared confirmation dialog (WAS-301); turning it on is one click. The switch shows the
// saved state, and the page's "sync is off" notice follows it.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O) return;

  function getToken() {
    const f = document.getElementById("orderSyncSettingsForm");
    if (!f) return null;
    const el = f.querySelector("input[name=\"__RequestVerificationToken\"]");
    return el ? el.value : null;
  }

  function setUi(enabled) {
    const toggle = document.getElementById("orderSyncToggle");
    const badge = document.getElementById("orderSyncStatusBadge");
    const notice = document.getElementById("orderSyncOffNotice");
    if (toggle) toggle.checked = !!enabled;
    if (notice) notice.hidden = !!enabled;

    if (badge) {
      badge.textContent = enabled ? O.getMessage("ordersActive") : O.getMessage("ordersPassive");
      badge.classList.remove("text-bg-secondary", "text-bg-success");
      badge.classList.add(enabled ? "text-bg-success" : "text-bg-secondary");
    }
  }

  // The result in the switch's own row when the page has one; otherwise the shared toast.
  function feedback(toggle, state, toastMessage) {
    if (O.settingsRowFeedback && O.settingsRowFeedback.show(toggle, state)) return;
    if (state === "saved") O.showSettingsSaveSuccess(toastMessage);
    else if (state === "failed") O.showSettingsSaveError(toastMessage);
  }

  async function loadCurrent() {
    try {
      const url = O.opts.orderSyncSettingsUrl || "/orders/sync-settings";
      const resp = await fetch(url, { headers: { "X-Requested-With": "XMLHttpRequest" } });
      if (!resp.ok) throw new Error("HTTP " + resp.status);
      const data = await resp.json();
      setUi(!!data.orderSyncEnabled);
    } catch (e) {
      // Non-fatal: keep default UI and avoid breaking the Orders page.
      if (O.isDebugEnabled()) O.debugWarn("OrderSync loadCurrent failed", e);
      O.showOrdersWarning("order-sync-load-failed", O.getMessage("orderSyncUpdateFailed"));
    }
  }

  async function update(enabled) {
    const url = O.opts.orderSyncSettingsUrl || "/orders/sync-settings";
    const token = getToken();

    const headers = { "X-Requested-With": "fetch" };
    if (token) headers["RequestVerificationToken"] = token;

    const body = new URLSearchParams();
    body.set("enabled", enabled ? "true" : "false");

    const resp = await fetch(url, { method: "POST", headers: headers, body: body });
    if (!resp.ok) throw new Error("HTTP " + resp.status);
    const data = await resp.json();
    setUi(!!data.orderSyncEnabled);
    return !!data.orderSyncEnabled;
  }

  // Nothing is sent until the user confirms in the dialog they can see; without the dialog the switch stays on.
  function confirmTurningOff(toggle) {
    if (!toggle.hasAttribute("data-confirm-off")) return Promise.resolve(true);
    if (!global.WaslaConfirm || typeof global.WaslaConfirm.ask !== "function") return Promise.resolve(false);
    return global.WaslaConfirm.ask({
      title: O.getMessage("orderSyncConfirmOffTitle"),
      body: O.getMessage("orderSyncConfirmOffBody"),
      hint: O.getMessage("orderSyncConfirmOffHint"),
      confirmLabel: O.getMessage("orderSyncConfirmOffAccept"),
      confirmClass: "btn-danger",
      trigger: toggle
    });
  }

  function bind() {
    const toggle = document.getElementById("orderSyncToggle");
    if (!toggle) return;

    // While the question is open or the change is being saved, another change is undone at once. The switch is not
    // disabled meanwhile, so it keeps keyboard focus and the dialog can return focus to it.
    let busy = false;
    toggle.addEventListener("change", async function () {
      const next = !!toggle.checked;
      const previous = !next;
      if (busy) {
        toggle.checked = previous;
        return;
      }
      busy = true;
      try {
        if (!next) {
          // The switch keeps showing "on" while the question is open.
          toggle.checked = true;
          if (!await confirmTurningOff(toggle)) {
            setUi(true);
            return;
          }
          toggle.checked = false;
        }
        toggle.setAttribute("aria-busy", "true");
        feedback(toggle, "saving");
        const saved = await update(next);
        feedback(toggle, "saved", saved ? O.getMessage("orderSyncEnabledMessage") : O.getMessage("orderSyncDisabledMessage"));
      } catch (e) {
        if (O.isDebugEnabled()) O.debugWarn("OrderSync update failed", e);
        setUi(previous);
        feedback(toggle, "failed", O.getMessage("orderSyncUpdateFailed"));
      } finally {
        toggle.removeAttribute("aria-busy");
        busy = false;
      }
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    bind();
    loadCurrent();
  });
})(window);
