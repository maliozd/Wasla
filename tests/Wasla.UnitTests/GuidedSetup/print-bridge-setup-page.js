// Shared test harness (not a test file): one Print Bridge setup page with the real print-bridge-setup.js and the real
// wasla-guided-setup.js panel logic, a fake DOM, a fake network and manual timers.
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { addRequests } = require("../Web/wasla-requests-in-page.js");

const root = path.join(__dirname, "..", "..", "..", "src", "Wasla.Web", "wwwroot", "js");
const setupSource = fs.readFileSync(path.join(root, "print-bridge", "print-bridge-setup.js"), "utf8");
const guided = require(path.join(root, "wasla-guided-setup.js"));

const WEB_PANEL_URL = "https://tenant.wasla.local/";
const TOKEN = "raw-device-token-shown-once";
const NEW_DEVICE_URL = "/print-bridge/setup/manual-device";
const REGENERATE_URL = "/print-bridge/devices/dev-2/regenerate-token";
const READINESS_URL = "/guided-setup/section-status?section=print-bridge";
const CONNECTION_URL = "/print-bridge/setup/devices/dev-1/connection";
const SESSION_URL = "/print-bridge/setup/session";
const STATUS_URL = "/print-bridge/setup/session/s1/status";
const DOWNLOAD_URL = "/print-bridge/download/package";
const PROTOCOL_URL = "wasla-printbridge://setup?server=x&code=hidden";
const WINDOWS = { platform: "Win32", userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" };

const CHECK_MS = 2000;

const MESSAGES = {
  copied: "Copied",
  copyFailed: "Copy failed",
  manualTokenFailed: "The token action could not be completed.",
  manualTokenNoAnswer: "No answer was received. No second device will be created.",
  expired: "This setup link has expired.",
  failed: "Setup failed.",
  tokenRegenerateTitle: "Regenerate this device's token?",
  tokenRegenerateMessage: "The old token stops working immediately.",
  tokenRegenerateAction: "Regenerate token",
  tokenRegenerating: "Regenerating",
  resultUnknownTitle: "Unknown",
  tokenUncertain: "The token may have changed.",
  reconnectConfirmTitle: "Create a new connection?",
  reconnectConfirmAction: "Start connection",
  createNewDeviceToken: "Create a device token",
  createReconnectToken: "Create a new token for the selected device",
  tokenCreatedFor: "Device token created for {0}.",
  oldTokenInvalidAfterRegenerate: "The old token is no longer valid.",
  webPanelUrlCopied: "Wasla Web Panel URL copied.",
  deviceTokenCopied: "Device token copied.",
  showToken: "Show token",
  hideToken: "Hide token",
  manualNotConnectedYet: "Creating or copying the token doesn't connect Print Bridge.",
  manualVerified: "Wasla verified the Print Bridge connection.",
  manualStillWaiting: "Wasla hasn't verified the connection yet.",
  downloadStarted: "Your download should start now.",
  connected: "Print Bridge connected successfully.",
  savedUnverified: "Saved, not verified.",
  sessionError: "Could not start.",
  openButton: "Open and connect Wasla Print Bridge",
  waiting: "Waiting…",
  starting: "Opening…"
};

class FakeEvent {
  constructor(type, init) { this.type = type; this.detail = init && init.detail; }
}

class FakeFormData {
  constructor() { this.entries = []; }
  append(name, value) { this.entries.push([name, String(value)]); }
  toString() { return this.entries.map(([n, v]) => n + "=" + v).join("&"); }
}

function element(id, focused, init = {}) {
  const listeners = {};
  const classes = new Set(init.classes || []);
  const attributes = {};
  const el = {
    id,
    value: init.value || "",
    textContent: "",
    innerHTML: init.innerHTML || "",
    href: init.href || "",
    disabled: false,
    checked: !!init.checked,
    hidden: !!init.hidden,
    attributes,
    get className() { return [...classes].join(" "); },
    set className(v) { classes.clear(); String(v).split(/\s+/).filter(Boolean).forEach((c) => classes.add(c)); },
    classList: {
      add: (c) => classes.add(c),
      remove: (c) => classes.delete(c),
      toggle: (c, on) => ((on === undefined ? !classes.has(c) : on) ? classes.add(c) : classes.delete(c)),
      contains: (c) => classes.has(c)
    },
    addEventListener: (name, fn) => { (listeners[name] ||= []).push(fn); },
    /** Fires the listeners; returns whether one of them prevented the default action. */
    fire: (name) => {
      let prevented = false;
      (listeners[name] || []).forEach((fn) => fn({ preventDefault() { prevented = true; } }));
      return prevented;
    },
    click() { return el.fire("click"); },
    focus() { focused.push(id); },
    scrollIntoView() {},
    querySelector: (selector) => (init.children && init.children[selector]) || null,
    setAttribute: (n, v) => { attributes[n] = String(v); },
    getAttribute: (n) => (n in attributes ? attributes[n] : null)
  };
  return el;
}

/** The guided Print Bridge panel exactly as the partial renders it (unconnected). */
function guidedPanel() {
  const attributes = {
    "data-guided-setup-panel": "print-bridge",
    "data-guided-setup-state": "not-ready",
    "data-guided-setup-status-url": READINESS_URL,
    "data-guided-setup-refresh-on": "wasla:print-bridge-setup-completed"
  };
  const parts = [
    { when: "not-ready", hidden: false, label: "set-up-later" },
    { when: "ready", hidden: true, label: "get-to-know-your-device" }
  ].map((p) => Object.assign(p, { getAttribute: (n) => (n === "data-guided-setup-when" ? p.when : null) }));
  return {
    parts,
    getAttribute: (n) => (n in attributes ? attributes[n] : null),
    setAttribute: (n, v) => { attributes[n] = String(v); },
    classList: { toggle() {} },
    querySelectorAll: () => parts
  };
}

/**
 * One Print Bridge setup page. <firstInstall> renders it as the server does for a business without a device:
 * the linear first install, no setup-type choice and no reconnect, and the manual section hidden. <inGuide> adds the
 * guided-setup panel, for a user whose guided setup is at Print Bridge. <connections> are the server's answers about the
 * new device, in order; an answer that is missing says not connected.
 */
function page({
  readiness = [], connections = [], inGuide = true, statuses = [], issue = null, confirm = () => true, devices = [], canManageDevices = true,
  firstInstall = false, packageAvailable = true, navigator = WINDOWS, session = null, hash = "",
  // The browser tab's own storage: pass one page's to another page to stand for a reload.
  tabStorage = new Map()
} = {}) {
  const focused = [];
  const ids = [
    "printBridgeSetupMessageHost", "pbSetupServerUrl", "pbSetupCopyServerUrlBtn", "pbManualTokenActionBtn", "pbManualTokenActionText",
    "pbManualTokenResult", "pbManualTokenTitle", "pbManualTokenWarning", "pbManualTokenValue", "pbManualTokenToggleBtn",
    "pbManualTokenToggleText", "pbManualTokenToggleIcon", "pbManualCopyTokenBtn",
    "pbManualTokenError", "pbManualConnectionStatus", "pbManualCopyStatus", "pbAutoOpenBtn", "pbAutoOpenBtnText", "pbAutoRetryBtn",
    "pbAutoStatus", "pbAutoStatusText", "pbAutoSpinner", "pbAutoFallback", "pbManualSetupCollapse", "pbAutoUseManualLink"
  ];
  const firstInstallIds = [
    "pbStepDownload", "pbStepDownloadTitle", "pbNotWindowsNotice", "pbAlreadyInstalledBtn", "pbDownloadStatus",
    "pbStepPrepare", "pbStepPrepareTitle", "pbPreparedBtn", "pbStepConnect", "pbStepConnectTitle", "pbChooseManualBtn",
    "pbStepPrinter"
  ];
  if (firstInstall) {
    ids.push(...firstInstallIds);
    ids.push(packageAvailable ? "pbDownloadBtn" : "pbPackageMissingNotice");
  } else {
    // Only the ordinary page has the setup-type choice, the reconnect picker and the "open manual setup" link.
    ids.push("pbReconnectDeviceSection", "pbReconnectDeviceSelect", "pbReconnectDeviceGuidance", "pbOpenManualSetupLink");
  }
  if (firstInstall && !inGuide) ids.push("pbFirstInstallWaiting", "pbFirstInstallDone");
  // The server renders the device page link only for users that page's policy admits.
  if (canManageDevices) ids.push("pbManualManageDeviceLink");
  const hiddenClass = new Set(["pbManualTokenResult", "pbManualTokenWarning", "pbManualManageDeviceLink", "pbAutoStatus", "pbAutoFallback", "pbReconnectDeviceSection", "pbNotWindowsNotice"]);
  const hiddenAttribute = new Set(["pbStepPrepare", "pbStepConnect", "pbStepPrinter", "pbFirstInstallDone"]);
  const els = Object.fromEntries(ids.map((id) => [id, element(id, focused, {
    classes: hiddenClass.has(id) ? ["d-none"] : [],
    hidden: hiddenAttribute.has(id)
  })]));
  els.pbSetupServerUrl.value = WEB_PANEL_URL;
  els.pbManualCopyTokenBtn.className = "btn btn-outline-secondary";
  els.pbManualTokenValue.type = "password";
  els.pbManualTokenToggleText.textContent = MESSAGES.showToken;
  els.pbManualTokenToggleIcon.className = "bi bi-eye";
  if (els.pbDownloadBtn) els.pbDownloadBtn.href = DOWNLOAD_URL;
  if (els.pbOpenManualSetupLink) els.pbOpenManualSetupLink.href = "#pbManualSetup";
  els.pbAutoUseManualLink.href = "#pbManualSetup";
  const manualHeader = element("pbManualSetupHeader", focused);
  els.pbManualSetup = element("pbManualSetup", focused, { hidden: firstInstall, children: { ".accordion-button": manualHeader } });
  els.printBridgeSetupConfig = {
    textContent: JSON.stringify({
      serverUrl: WEB_PANEL_URL,
      sessionCreateUrl: SESSION_URL,
      manualDeviceCreateUrl: NEW_DEVICE_URL,
      firstInstall,
      regenerateTokenUrlTemplate: "/print-bridge/devices/{id}/regenerate-token",
      deviceConnectionUrlTemplate: "/print-bridge/setup/devices/{id}/connection",
      devices,
      messages: MESSAGES
    })
  };
  const radios = firstInstall ? {} : {
    new: element("pbSetupModeNew", focused, { checked: true }),
    reconnect: element("pbSetupModeReconnect", focused)
  };
  if (radios.new) { radios.new.value = "new"; radios.reconnect.value = "reconnect"; }

  const panel = guidedPanel();
  const listeners = {};
  const events = [];
  const doc = {
    readyState: "loading",
    getElementById: (id) => els[id] || null,
    querySelector: (selector) => {
      if (selector === 'input[name="__RequestVerificationToken"]') return { value: "antiforgery" };
      if (selector === 'input[name="pbSetupMode"]:checked') return Object.values(radios).find((r) => r.checked) || null;
      return null;
    },
    querySelectorAll: (selector) => {
      if (selector.includes("data-guided-setup-panel")) return inGuide ? [panel] : [];
      if (selector === 'input[name="pbSetupMode"]') return Object.values(radios);
      if (selector === 'a[href="#pbManualSetup"]') return [els.pbOpenManualSetupLink, els.pbAutoUseManualLink].filter(Boolean);
      return [];
    },
    addEventListener: (name, fn) => { (listeners[name] ||= []).push(fn); },
    dispatchEvent: (event) => {
      events.push({ type: event.type, detail: event.detail });
      (listeners[event.type] || []).forEach((fn) => fn(event));
      return true;
    }
  };

  const requests = [];
  const reply = (ok, body, status = ok ? 200 : 400) => Promise.resolve({ ok, status, json: () => Promise.resolve(body) });
  const fetch = (url, init = {}) => {
    requests.push({ url, method: init.method || "GET", headers: init.headers || {}, body: init.body ? String(init.body) : "" });
    if (url === NEW_DEVICE_URL || url === REGENERATE_URL) {
      const result = issue ? issue(url, String(init.body || "")) : { ok: true, body: { success: true, deviceId: "dev-1", deviceName: "Print Bridge", token: TOKEN, detailsUrl: "/print-bridge/devices/dev-1" } };
      return result instanceof Error ? Promise.reject(result) : reply(result.ok, result.body, result.status);
    }
    if (url === READINESS_URL) {
      const next = readiness.length ? readiness.shift() : { current: true, ready: false };
      return next instanceof Error ? Promise.reject(next) : reply(true, next);
    }
    if (url === CONNECTION_URL) {
      const next = connections.length ? connections.shift() : { connected: false };
      return next instanceof Error ? Promise.reject(next) : reply(true, next);
    }
    if (url === SESSION_URL) {
      const result = session ? session() : { ok: true, body: { success: true, protocolUrl: PROTOCOL_URL, statusUrl: STATUS_URL } };
      return result instanceof Error ? Promise.reject(result) : reply(result.ok, result.body, result.status);
    }
    if (typeof statuses === "function") return reply(true, statuses(url));
    if (url === STATUS_URL) return reply(true, statuses.length ? statuses.shift() : { success: true, status: "Pending" });
    throw new Error("unexpected request " + url);
  };

  const timers = new Map();
  let nextTimer = 1;
  const pageTimers = [];
  const clipboard = [];
  const confirms = [];
  const runResults = [];
  const asked = (options) => options.identity && options.identity.primary ? options.title + " | " + options.identity.primary : options.title;
  const winListeners = {};
  const win = {
    addEventListener: (name, fn) => { (winListeners[name] ||= []).push(fn); },
    location: { hash, href: "" },
    crypto: globalThis.crypto,
    sessionStorage: {
      getItem: (key) => (tabStorage.has(key) ? tabStorage.get(key) : null),
      setItem: (key, value) => { tabStorage.set(key, String(value)); },
      removeItem: (key) => { tabStorage.delete(key); }
    },
    // Stands in for the shared dialog: records what was asked and answers with the test's choice. The real dialog is
    // covered by OrderActionConfirmBrowserTests.
    WaslaConfirm: {
      ask: (options) => { confirms.push(asked(options)); return Promise.resolve(confirm()); },
      run: (options) => {
        confirms.push(asked(options));
        if (!confirm()) return Promise.resolve(false);
        return Promise.resolve().then(() => options.action()).then((result) => { runResults.push(result); return true; });
      }
    },
    fetch,
    navigator,
    CustomEvent: FakeEvent,
    setTimeout: (fn) => { const id = nextTimer++; timers.set(id, fn); return id; },
    clearTimeout: (id) => timers.delete(id)
  };
  const intervals = new Map();

  addRequests({ window: win, document: doc, fetch });
  // What the shared helper was asked to say, and where: its own drawing is covered by wasla-requests.test.js.
  const problems = [];
  win.WaslaRequests.showProblem = (problem, options) => {
    if (problem !== "offline" && problem !== "signedOut") return false;
    problems.push([problem, options.container ? options.container.id : null]);
    return true;
  };
  vm.runInNewContext(setupSource, {
    window: win, document: doc, fetch, CustomEvent: FakeEvent, URLSearchParams, FormData: FakeFormData,
    setInterval: (fn) => { const id = nextTimer++; intervals.set(id, fn); return id; },
    clearInterval: (id) => intervals.delete(id),
    setTimeout: (fn, ms) => { const id = nextTimer++; pageTimers.push({ id, fn, ms }); return id; },
    clearTimeout: (id) => { const at = pageTimers.findIndex((t) => t.id === id); if (at >= 0) pageTimers.splice(at, 1); },
    Uint8Array,
    navigator: { clipboard: { writeText: (text) => { clipboard.push(text); return Promise.resolve(); } } }
  });
  guided.watchPanels(doc, win);
  (listeners.DOMContentLoaded || []).forEach((fn) => fn());

  const settle = async () => { for (let i = 0; i < 4; i++) await new Promise((resolve) => setImmediate(resolve)); };
  return {
    els, panel, manualHeader, requests, problems, events, win, clipboard, confirms, runResults, focused, radios,
    async issueToken() { els.pbManualTokenActionBtn.click(); await settle(); },
    /** Runs every pending guided-panel timer (one readiness read each). */
    async tick() { const fns = [...timers.values()]; timers.clear(); for (const fn of fns) fn(); await settle(); },
    async tickIntervals() { for (const fn of [...intervals.values()]) fn(); await settle(); },
    /** Runs the setup script's own timeouts (e.g. the automatic flow's "didn't open?" fallback after 6 s). */
    async runPageTimers(ms) { for (const t of pageTimers.splice(0).filter((t) => ms === undefined || t.ms === ms)) t.fn(); await settle(); },
    /** Runs the page's next question about the new device, if one is planned. */
    async nextCheck() {
      const at = pageTimers.findIndex((t) => t.ms === CHECK_MS);
      if (at >= 0) pageTimers.splice(at, 1)[0].fn();
      await settle();
    },
    checksPlanned: () => pageTimers.filter((t) => t.ms === CHECK_MS).length,
    connectionReads: () => requests.filter((r) => r.url === CONNECTION_URL).length,
    async windowEvent(name, event = {}) { (winListeners[name] || []).forEach((fn) => fn(event)); await settle(); },
    async raise(type) { doc.dispatchEvent(new FakeEvent(type)); await settle(); },
    async chooseReconnect(deviceId) {
      radios.new.checked = false;
      radios.reconnect.checked = true;
      els.pbReconnectDeviceSelect.value = deviceId || "";
      radios.reconnect.fire("change");
      await settle();
    },
    pendingTimers: () => timers.size,
    readinessReads: () => requests.filter((r) => r.url === READINESS_URL).length,
    panelState: () => panel.getAttribute("data-guided-setup-state"),
    visible: () => panel.parts.filter((p) => !p.hidden).map((p) => p.label),
    status: () => els.pbManualConnectionStatus.textContent,
    message: () => els.printBridgeSetupMessageHost.innerHTML,
    manualError: () => els.pbManualTokenError.textContent,
    /** The setup attempt id of every token request, in order. */
    attempts: () => requests.filter((r) => r.url === NEW_DEVICE_URL).map((r) => new URLSearchParams(r.body).get("setupAttemptId")),
    tabStorage,
    settle
  };
}

module.exports = {
  guided, page, FakeEvent, MESSAGES, WINDOWS,
  WEB_PANEL_URL, TOKEN, NEW_DEVICE_URL, REGENERATE_URL, READINESS_URL, CONNECTION_URL, SESSION_URL, STATUS_URL, DOWNLOAD_URL, PROTOCOL_URL
};
