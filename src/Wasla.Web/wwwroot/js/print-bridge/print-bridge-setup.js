// Print Bridge setup page: automatic connection (open the app from the browser) and the manual connection with
// the Wasla Web Panel URL and a device token, the two values the app's Settings screen asks for.
(function () {
    "use strict";

    function readConfig() {
        var el = document.getElementById("printBridgeSetupConfig");
        if (!el) return {};
        try {
            return JSON.parse(el.textContent || "{}");
        } catch {
            return {};
        }
    }

    var cfg = readConfig();
    var messages = cfg.messages || {};

    function escapeHtml(value) {
        return String(value == null ? "" : value)
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;");
    }

    function showMessage(text, type) {
        var host = document.getElementById("printBridgeSetupMessageHost");
        if (!host) return;
        var cls = type === "danger" ? "alert-danger" : (type === "success" ? "alert-success" : "alert-info");
        host.innerHTML = '<div class="alert ' + cls + ' alert-dismissible small py-2" role="alert">' +
            escapeHtml(text) +
            '<button type="button" class="btn-close btn-close-sm" data-bs-dismiss="alert" aria-label="Close"></button></div>';
    }

    // No answer, a timeout or a server error is not proof of failure: the server may already have acted.
    function isUncertain(err) {
        return !err.status || err.status >= 500 || err.status === 408;
    }

    function postForm(url, fields) {
        var token = antiForgeryToken();
        var headers = { "X-Requested-With": "fetch" };
        if (token) headers["RequestVerificationToken"] = token;

        var body = new URLSearchParams();
        if (token) body.set("__RequestVerificationToken", token);
        Object.keys(fields || {}).forEach(function (key) {
            body.set(key, fields[key]);
        });

        window.WaslaRequests.clearProblem();
        return window.WaslaRequests.send(url, { method: "POST", headers: headers, body: body, credentials: "same-origin" })
            .then(function (answer) {
                if (answer.problem) {
                    var unanswered = new Error(answer.problem);
                    unanswered.problem = answer.problem;
                    throw unanswered;
                }
                var resp = answer.response;
                return resp.json().catch(function () { return {}; }).then(function (json) {
                    if (!resp.ok) {
                        var err = new Error((json && json.message) || messages.manualTokenFailed || "Request failed");
                        err.response = json;
                        err.status = resp.status;
                        throw err;
                    }
                    return json;
                });
            });
    }

    /** One polite announcement per copy; the button itself shows the visible feedback. */
    function announceCopy(text) {
        var status = document.getElementById("pbManualCopyStatus");
        if (status) status.textContent = text || "";
    }

    /** What went wrong in the manual connection, beside its buttons: the page's top may be out of sight there. */
    function showManualError(text) {
        var error = document.getElementById("pbManualTokenError");
        if (error) error.textContent = text || "";
    }

    // The copy buttons that show "Copied" now: each one's own look and the timer that brings it back.
    var copiedButtons = new Map();

    function showCopied(button, label) {
        var own = copiedButtons.get(button);
        // A second press only shows it longer; it never takes "Copied" for the button's own look.
        if (own) clearTimeout(own.timer);
        else own = { html: button.innerHTML, className: button.className };
        copiedButtons.set(button, own);
        button.innerHTML = '<i class="bi bi-check2 me-1" aria-hidden="true"></i>' + escapeHtml(label);
        button.classList.add("btn-success");
        button.classList.remove("btn-outline-secondary");
        own.timer = setTimeout(function () {
            button.innerHTML = own.html;
            button.className = own.className;
            copiedButtons.delete(button);
        }, 1800);
    }

    function copyText(text, button, successMessage, announcement) {
        if (!text) return Promise.reject(new Error("empty"));

        function onSuccess() {
            announceCopy(announcement);
            if (button) showCopied(button, successMessage || messages.copied || "Copied");
        }

        if (navigator.clipboard && navigator.clipboard.writeText) {
            return navigator.clipboard.writeText(text).then(onSuccess);
        }

        var ta = document.createElement("textarea");
        ta.value = text;
        ta.setAttribute("readonly", "");
        ta.style.position = "absolute";
        ta.style.left = "-9999px";
        document.body.appendChild(ta);
        ta.select();
        try {
            document.execCommand("copy");
            onSuccess();
            return Promise.resolve();
        } catch (e) {
            return Promise.reject(e);
        } finally {
            document.body.removeChild(ta);
        }
    }

    function bindCopyButtons() {
        var serverInput = document.getElementById("pbSetupServerUrl");
        var copyServerBtn = document.getElementById("pbSetupCopyServerUrlBtn");
        if (copyServerBtn && serverInput) {
            copyServerBtn.addEventListener("click", function () {
                copyText(serverInput.value, copyServerBtn, messages.copied, messages.webPanelUrlCopied).catch(function () {
                    showManualError(messages.copyFailed || "Copy failed");
                });
            });
        }

        var tokenInput = document.getElementById("pbManualTokenValue");
        var copyTokenBtn = document.getElementById("pbManualCopyTokenBtn");
        if (copyTokenBtn && tokenInput) {
            copyTokenBtn.addEventListener("click", function () {
                copyText(tokenInput.value, copyTokenBtn, messages.copied, messages.deviceTokenCopied).catch(function () {
                    showManualError(messages.copyFailed || "Copy failed");
                });
            });
        }
    }

    // --- Automatic setup (browser-to-application) ---

    // The setups this page started and still watches, newest last. "Try again" starts another one while the app may still
    // finish the one before, so all are watched: any success ends the flow, and otherwise only the newest one speaks.
    var watchedSetups = [];
    var startingSetup = false;
    var pollTimer = null;
    var fallbackTimer = null;

    function antiForgeryToken() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : "";
    }

    function setStatus(text) {
        var box = document.getElementById("pbAutoStatus");
        var label = document.getElementById("pbAutoStatusText");
        if (label) label.textContent = text || "";
        if (box) box.classList.remove("d-none");
    }

    function stopSpinner() {
        var spinner = document.getElementById("pbAutoSpinner");
        if (spinner) spinner.classList.add("d-none");
    }

    function showFallback() {
        var fb = document.getElementById("pbAutoFallback");
        if (fb) fb.classList.remove("d-none");
        // In the first install the manual connection opens only when the user chooses it ("Didn't it open?", or
        // "Connect manually" in this fallback); the ordinary page keeps opening it here.
        if (!cfg.firstInstall) expandManualSetupSection(false);
    }

    function clearFallbackTimer() {
        if (fallbackTimer) { clearTimeout(fallbackTimer); fallbackTimer = null; }
    }

    function finish(text, type) {
        clearFallbackTimer();
        if (watchedSetups.length === 0 && pollTimer) { clearInterval(pollTimer); pollTimer = null; }
        stopSpinner();
        setStatus(text);
        // The first install shows a success as its own last step.
        if (type && !(cfg.firstInstall && type === "success")) showMessage(text, type);
    }

    /** The server has confirmed that the new device reached Wasla: the first install shows its end. */
    function announceConnected() {
        if (!cfg.firstInstall || firstInstallStage === 3) return;

        // The step that had the keyboard goes away, so the focus moves on with it; anywhere else it stays.
        var active = document.activeElement;
        var focusMoves = !active || active === document.body || ["pbStepConnect", "pbManualSetup"].some(function (id) {
            var step = document.getElementById(id);
            return !!step && typeof step.contains === "function" && step.contains(active);
        });

        showStage(3, false);
        var announcement = document.getElementById("pbFirstInstallAnnouncement");
        if (announcement) announcement.textContent = messages.connected || "";
        if (focusMoves) {
            // With the drawing in sight: that the plug is in and the printer's lamp on is the page's answer.
            focusStep("pbFirstInstallDoneTitle", true);
            var scene = document.getElementById("pbFirstInstallScene");
            if (scene) scene.scrollIntoView({ block: "nearest" });
        }
        describeConnectedDevice("");
        readConnectedDeviceName();
    }

    /** The drawn receipt carries the time of the connection, and the device's name once it is known. */
    function describeConnectedDevice(name) {
        var label = document.getElementById("pbFirstInstallDevice");
        if (label) label.textContent = name;
        var receipt = document.getElementById("pbSceneDevice");
        if (!receipt) return;
        if (!connectedAt) connectedAt = new Date();
        var time = new Intl.DateTimeFormat(window.WaslaLocale.withLatinDigits(document.documentElement.lang), { hour: "2-digit", minute: "2-digit", timeZone: "Europe/Istanbul" }).format(connectedAt);
        var shown = name.length > 12 ? name.slice(0, 11).trim() + "…" : name;
        receipt.textContent = shown ? shown + " · " + time : time;
    }

    var connectedAt = null;

    /** Asked once. Without an answer, or with more than one connected device, the page names none. */
    function readConnectedDeviceName() {
        if (!cfg.deviceListUrl) return;
        fetch(cfg.deviceListUrl, { headers: { "Accept": "application/json" }, credentials: "same-origin", cache: "no-store" })
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                var connected = ((data && data.devices) || []).filter(function (device) { return device.isConnected; });
                if (connected.length === 1 && connected[0].name) describeConnectedDevice(connected[0].name);
            })
            .catch(function () { /* the name is not needed */ });
    }

    /** Without a success: the setup is no longer watched, and is reported only when no newer one was started. */
    function setupEnded(setup, text) {
        var newest = watchedSetups[watchedSetups.length - 1] === setup && !startingSetup;
        watchedSetups = watchedSetups.filter(function (watched) { return watched !== setup; });
        if (!newest) return;
        finish(text, "danger");
        showFallback();
    }

    function pollSetup(setup) {
        fetch(setup.statusUrl, { headers: { "Accept": "application/json" }, credentials: "same-origin" })
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                // An answer that comes after the flow has ended says nothing any more.
                if (!data || !data.success || watchedSetups.indexOf(setup) < 0) return;
                switch (data.status) {
                    case "Completed":
                        watchedSetups = [];
                        finish(data.connectionVerified ? messages.connected : messages.savedUnverified,
                            data.connectionVerified ? "success" : "info");
                        if (data.connectionVerified) announceConnected();
                        break;
                    case "Failed":
                        setupEnded(setup, data.message || messages.failed);
                        break;
                    case "Expired":
                        setupEnded(setup, messages.expired);
                        break;
                }
            })
            .catch(function () { /* keep polling */ });
    }

    function watchSetup(statusUrl) {
        watchedSetups.push({ statusUrl: statusUrl });
        if (!pollTimer) pollTimer = setInterval(function () { watchedSetups.slice().forEach(pollSetup); }, 2000);
    }

    function getSelectedSetupMode() {
        var checked = document.querySelector('input[name="pbSetupMode"]:checked');
        return checked ? checked.value : "new";
    }

    function getSelectedReconnectDeviceId() {
        var select = document.getElementById("pbReconnectDeviceSelect");
        return select ? select.value : "";
    }

    function validateReconnectSelection() {
        if (getSelectedSetupMode() !== "reconnect") return true;
        if (getSelectedReconnectDeviceId()) return true;
        updatePrimaryCtaState();
        var guidance = document.getElementById("pbReconnectDeviceGuidance");
        if (guidance) guidance.scrollIntoView({ behavior: "smooth", block: "nearest" });
        return false;
    }

    /** A new connection replaces the device's token only once the desktop app completes it, and the dialog says so. */
    function confirmAutomaticTokenReplacement(trigger) {
        if (getSelectedSetupMode() !== "reconnect") return Promise.resolve(true);
        if (!window.WaslaConfirm) return Promise.resolve(false);
        var device = getDeviceById(getSelectedReconnectDeviceId());
        return window.WaslaConfirm.ask({
            title: messages.reconnectConfirmTitle,
            body: messages.reconnectConfirm,
            identity: device ? { primary: getReconnectDisplayName(device), detail: normalizeReconnectText(device.machineName) } : null,
            confirmLabel: messages.reconnectConfirmAction,
            confirmClass: "btn-primary",
            initialFocus: "cancel",
            trigger: trigger
        });
    }

    function startAutomaticSetup(ev) {
        // One press starts one setup: a second one counts only once "Try again" is offered or the setup has ended.
        if (startingSetup || fallbackTimer) return;
        if (!validateReconnectSelection()) return;
        startingSetup = true;
        confirmAutomaticTokenReplacement(ev.currentTarget)
            .then(function (confirmed) { return confirmed ? createAutomaticSetupSession() : null; })
            .finally(function () { startingSetup = false; });
    }

    function createAutomaticSetupSession() {
        stopSpinnerReset();
        setStatus(messages.starting || "Opening…");

        var form = new FormData();
        form.append("__RequestVerificationToken", antiForgeryToken());
        var mode = getSelectedSetupMode();
        form.append("setupMode", mode);
        if (mode === "reconnect") {
            form.append("deviceId", getSelectedReconnectDeviceId());
            form.append("confirmReplaceActiveToken", "true");
        }

        window.WaslaRequests.clearProblem();
        return window.WaslaRequests.send(cfg.sessionCreateUrl, { method: "POST", body: form, credentials: "same-origin", headers: { "X-Requested-With": "fetch" } })
            .then(function (answer) {
                if (answer.problem) return { problem: answer.problem };
                return answer.response.json().then(function (j) { return { ok: answer.response.ok, body: j }; });
            })
            .then(function (res) {
                if (window.WaslaRequests.showProblem(res.problem, { container: document.getElementById("pbAutoStatus") })) {
                    // Said beside the button, in place of the status.
                    clearFallbackTimer();
                    stopSpinner();
                    setStatus("");
                    return;
                }
                if (!res.ok || !res.body || !res.body.success) {
                    finish((res.body && res.body.message) || messages.sessionError, "danger");
                    showFallback();
                    return;
                }

                setStatus(messages.waiting || "Waiting…");
                // Launch the desktop app via the custom protocol (no token in the URL).
                window.location.href = res.body.protocolUrl;

                watchSetup(res.body.statusUrl);
                // Browsers cannot confirm a protocol handler opened; offer fallback shortly.
                fallbackTimer = setTimeout(function () {
                    fallbackTimer = null;
                    showFallback();
                }, 6000);
            })
            .catch(function () {
                finish(messages.sessionError, "danger");
                showFallback();
            });
    }

    function stopSpinnerReset() {
        var spinner = document.getElementById("pbAutoSpinner");
        if (spinner) spinner.classList.remove("d-none");
        var fb = document.getElementById("pbAutoFallback");
        if (fb) fb.classList.add("d-none");
    }

    function bindAutomaticSetup() {
        var openBtn = document.getElementById("pbAutoOpenBtn");
        var retryBtn = document.getElementById("pbAutoRetryBtn");
        if (openBtn) openBtn.addEventListener("click", startAutomaticSetup);
        if (retryBtn) retryBtn.addEventListener("click", startAutomaticSetup);
    }

    function getDeviceById(deviceId) {
        var devices = cfg.devices || [];
        for (var i = 0; i < devices.length; i++) {
            if (String(devices[i].id) === String(deviceId)) return devices[i];
        }
        return null;
    }

    function normalizeReconnectText(value) {
        return (value || "").trim();
    }

    function getReconnectDisplayName(device) {
        var name = normalizeReconnectText(device.name);
        if (name) return name;
        return normalizeReconnectText(device.machineName);
    }

    function shouldShowReconnectMachineName(device) {
        var name = normalizeReconnectText(device.name);
        var machine = normalizeReconnectText(device.machineName);
        if (!machine || !name) return false;
        return name.localeCompare(machine, undefined, { sensitivity: "accent" }) !== 0;
    }

    function formatReconnectLastSeen(iso) {
        if (!iso) return messages.lastSeenNever || "—";
        try {
            var d = new Date(iso);
            if (isNaN(d.getTime())) return messages.lastSeenNever || "—";
            var now = new Date();
            var sameDay = d.getFullYear() === now.getFullYear()
                && d.getMonth() === now.getMonth()
                && d.getDate() === now.getDate();
            var time = d.toLocaleTimeString([], { numberingSystem: "latn", hour: "2-digit", minute: "2-digit" });
            if (sameDay) {
                return (messages.lastSeen || "Last seen") + ": " + (messages.today || "Today") + " " + time;
            }
            return (messages.lastSeen || "Last seen") + ": " + d.toLocaleString([], { calendar: "gregory", numberingSystem: "latn", dateStyle: "short", timeStyle: "short" });
        } catch (_) {
            return messages.lastSeenNever || "—";
        }
    }

    function updateReconnectDeviceDetails() {
        var details = document.getElementById("pbReconnectDeviceDetails");
        var titleEl = document.getElementById("pbReconnectDeviceTitle");
        var machineEl = document.getElementById("pbReconnectDeviceMachine");
        var badgesHost = document.getElementById("pbReconnectDeviceBadges");
        var lastSeenEl = document.getElementById("pbReconnectDeviceLastSeen");
        if (!details || !titleEl || !machineEl || !badgesHost || !lastSeenEl) return;

        var device = getDeviceById(getSelectedReconnectDeviceId());
        if (!device) {
            details.classList.add("d-none");
            titleEl.textContent = "";
            machineEl.textContent = "";
            machineEl.classList.add("d-none");
            badgesHost.innerHTML = "";
            lastSeenEl.textContent = "";
            return;
        }

        titleEl.textContent = getReconnectDisplayName(device);

        if (shouldShowReconnectMachineName(device)) {
            machineEl.textContent = (messages.reconnectMachineLabel || "Machine:") + " "
                + normalizeReconnectText(device.machineName);
            machineEl.classList.remove("d-none");
        } else {
            machineEl.textContent = "";
            machineEl.classList.add("d-none");
        }

        var activeBadge = device.isActive
            ? '<span class="badge rounded-pill text-bg-success">' + escapeHtml(messages.deviceActive || "Active") + '</span>'
            : '<span class="badge rounded-pill text-bg-secondary">' + escapeHtml(messages.devicePassive || "Passive") + '</span>';
        var statusBadge = '<span class="badge rounded-pill text-bg-light text-body border">' + escapeHtml(device.status || "") + '</span>';

        badgesHost.innerHTML = activeBadge + statusBadge;
        lastSeenEl.textContent = formatReconnectLastSeen(device.lastSeenAtUtc);
        details.classList.remove("d-none");
    }

    function updatePrimaryCtaLabel() {
        var label = document.getElementById("pbAutoOpenBtnText");
        if (!label) return;
        var reconnect = getSelectedSetupMode() === "reconnect";
        label.textContent = reconnect
            ? (messages.reconnectOpenButton || messages.openButton || "Open")
            : (messages.openButton || "Open");
    }

    function updatePrimaryCtaState() {
        var openBtn = document.getElementById("pbAutoOpenBtn");
        var guidance = document.getElementById("pbReconnectDeviceGuidance");
        if (!openBtn) return;

        var reconnect = getSelectedSetupMode() === "reconnect";
        var hasDevice = !!getSelectedReconnectDeviceId();
        var disabled = reconnect && !hasDevice;

        openBtn.disabled = disabled;
        openBtn.setAttribute("aria-disabled", disabled ? "true" : "false");
        if (guidance) guidance.classList.toggle("d-none", !reconnect || hasDevice);
        updatePrimaryCtaLabel();
        updateReconnectDeviceDetails();
    }

    function updateSetupModeUi() {
        var reconnect = getSelectedSetupMode() === "reconnect";
        var section = document.getElementById("pbReconnectDeviceSection");
        if (section) section.classList.toggle("d-none", !reconnect);
        var manualTokenText = document.getElementById("pbManualTokenActionText");
        if (manualTokenText) {
            manualTokenText.textContent = reconnect
                ? (messages.createReconnectToken || "Create a new token for the selected device")
                : (messages.createNewDeviceToken || "Create a device token");
        }
        updatePrimaryCtaState();
    }

    function bindSetupMode() {
        var radios = document.querySelectorAll('input[name="pbSetupMode"]');
        radios.forEach(function (radio) {
            radio.addEventListener("change", updateSetupModeUi);
        });
        var reconnectSelect = document.getElementById("pbReconnectDeviceSelect");
        if (reconnectSelect) {
            reconnectSelect.addEventListener("change", updatePrimaryCtaState);
        }
        updateSetupModeUi();
    }

    function expandManualSetupSection(scrollIntoView) {
        if (cfg.firstInstall) {
            // There it stands in place of the connect step, once the user has asked for it.
            if (firstInstallStage === 3) return;
            showStage(2, true);
            focusStep("pbManualSetupTitle");
            return;
        }

        var anchor = document.getElementById("pbManualSetup");
        var collapse = document.getElementById("pbManualSetupCollapse");
        if (collapse && window.bootstrap && window.bootstrap.Collapse) {
            bootstrap.Collapse.getOrCreateInstance(collapse).show();
        }
        if (scrollIntoView && anchor) {
            anchor.scrollIntoView({ behavior: "smooth", block: "start" });
        }
    }

    // --- First install (download, install, open and connect) ---

    /** Print Bridge is a Windows desktop app: phones, tablets and other systems get a notice instead. */
    function isWindowsDesktop(nav) {
        if (!nav) return false;
        var data = nav.userAgentData;
        var ua = nav.userAgent || "";
        if ((data && data.mobile) || /Android|iPhone|iPad|iPod|Mobile/i.test(ua)) return false;
        var platform = (data && data.platform) || nav.platform || "";
        return /^win/i.test(platform) || /Windows NT/i.test(ua);
    }

    // Where the first install stands: 0 download, 1 install and open, 2 connect, 3 connected.
    var firstInstallStage = 0;

    /** Shows one step alone and moves the drawing to it: the plug to its stop, and at the end into the printer. */
    function showStage(stage, manually) {
        firstInstallStage = stage;
        var shown = ["pbStepDownload", "pbStepPrepare", manually ? "pbManualSetup" : "pbStepConnect", "pbFirstInstallDone"][stage];
        ["pbStepDownload", "pbStepPrepare", "pbStepConnect", "pbManualSetup", "pbFirstInstallDone"].forEach(function (id) {
            var step = document.getElementById(id);
            if (step) step.hidden = id !== shown;
        });

        var scene = document.getElementById("pbFirstInstallScene");
        if (scene) scene.setAttribute("data-stage", String(stage));
        var cable = document.getElementById("pbSceneCable");
        if (cable) cable.setAttribute("d", cable.getAttribute("data-stage-" + stage));

        [1, 2, 3].forEach(function (number) {
            var stop = document.getElementById("pbStop" + number);
            if (!stop) return;
            stop.classList.toggle("is-done", number <= stage);
            stop.classList.toggle("is-next", number === stage + 1);
            if (number === stage + 1) stop.setAttribute("aria-current", "step");
            else stop.removeAttribute("aria-current");
        });
    }

    function focusStep(titleId, staysWhereItIs) {
        var title = document.getElementById(titleId);
        if (title && typeof title.focus === "function") title.focus({ preventScroll: !!staysWhereItIs });
    }

    function bindStep(buttonId, stage, titleId) {
        var button = document.getElementById(buttonId);
        if (!button) return;
        button.addEventListener("click", function () {
            showStage(stage, false);
            focusStep(titleId);
        });
    }

    /**
     * Nothing here runs on load except the Windows notice, and the way back to a setup that was left after its token was
     * made: it goes on at the manual step, where a new token is one click away. Each step appears after an explicit click, and focus
     * follows only that click. The download is the link's own navigation: no session, device or token is created,
     * and starting a download says nothing about installing. None of these buttons creates a session either: only
     * "Open Print Bridge and connect" does (the automatic flow above), and only the user's own choice opens the manual
     * way. The browser cannot tell when setup has finished or the app has started, so the user confirms it.
     */
    function bindFirstInstall() {
        if (!cfg.firstInstall) return;

        var notice = document.getElementById("pbNotWindowsNotice");
        if (notice && !isWindowsDesktop(window.navigator)) notice.classList.remove("d-none");
        if (cfg.continuesManually) showStage(2, true);

        bindStep("pbDownloadBtn", 1, "pbStepPrepareTitle");
        bindStep("pbPreparedBtn", 2, "pbStepConnectTitle");
        bindStep("pbAlreadyInstalledBtn", 2, "pbStepConnectTitle");
        bindStep("pbBackToDownloadBtn", 0, "pbStepDownloadTitle");
        bindStep("pbRetryAutomaticBtn", 2, "pbStepConnectTitle");

        ["pbDownloadBtn", "pbDownloadAgainLink"].forEach(function (id) {
            var link = document.getElementById(id);
            if (!link) return;
            link.addEventListener("click", function () {
                var status = document.getElementById("pbDownloadStatus");
                if (status) status.textContent = messages.downloadStarted || "";
            });
        });

        var manual = document.getElementById("pbChooseManualBtn");
        if (manual) {
            manual.addEventListener("click", function () {
                expandManualSetupSection(true);
            });
        }
    }

    function bindManualSectionLinks() {
        document.querySelectorAll('a[href="#pbManualSetup"]').forEach(function (link) {
            link.addEventListener("click", function (e) {
                e.preventDefault();
                expandManualSetupSection(true);
            });
        });

        // The first install shows no connection controls before its last step, whatever the address says.
        if (!cfg.firstInstall && window.location.hash === "#pbManualSetup") {
            expandManualSetupSection(true);
        }
    }

    // --- Manual connection (Wasla Web Panel URL + device token, pasted into the app's Settings) ---

    var manualTokenIssued = false;

    // One setup attempt has one device on the server, however often it is sent. Its random id is kept, also over a reload,
    // until a token has arrived. It is no secret: the server derives the device from it only for the signed-in restaurant.
    var setupAttemptKey = "wasla.print-bridge.setup-attempt";
    var setupAttemptId = null;

    function newSetupAttemptId() {
        var bytes = window.crypto.getRandomValues(new Uint8Array(16));
        var hex = Array.prototype.map.call(bytes, function (b) { return ("0" + b.toString(16)).slice(-2); }).join("");
        return hex.replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, "$1-$2-$3-$4-$5");
    }

    function currentSetupAttempt() {
        if (!setupAttemptId) {
            try { setupAttemptId = window.sessionStorage.getItem(setupAttemptKey); } catch (_) { /* this page view only */ }
        }
        if (!setupAttemptId) {
            setupAttemptId = newSetupAttemptId();
            try { window.sessionStorage.setItem(setupAttemptKey, setupAttemptId); } catch (_) { /* this page view only */ }
        }
        return setupAttemptId;
    }

    function endSetupAttempt() {
        setupAttemptId = null;
        try { window.sessionStorage.removeItem(setupAttemptKey); } catch (_) { /* nothing was kept */ }
    }

    function formatMessage(template, value) {
        return String(template || "").replace("{0}", value == null ? "" : String(value));
    }

    /**
     * Masks or reveals the token field. Only the field's type changes: the value stays where it is, the toggle's
     * own name says what it will do next ("Show token" / "Hide token"), and Copy works either way.
     */
    function setTokenMasked(masked) {
        var value = document.getElementById("pbManualTokenValue");
        var text = document.getElementById("pbManualTokenToggleText");
        var icon = document.getElementById("pbManualTokenToggleIcon");
        if (value) value.type = masked ? "password" : "text";
        if (text) text.textContent = masked ? (messages.showToken || "Show token") : (messages.hideToken || "Hide token");
        if (icon) icon.className = masked ? "bi bi-eye" : "bi bi-eye-slash";
    }

    function bindTokenToggle() {
        var toggle = document.getElementById("pbManualTokenToggleBtn");
        var value = document.getElementById("pbManualTokenValue");
        if (!toggle || !value) return;
        toggle.addEventListener("click", function () {
            setTokenMasked(value.type !== "password");
        });
    }

    function setManualStatus(text) {
        var status = document.getElementById("pbManualConnectionStatus");
        if (!status) return;
        if (status.textContent !== (text || "")) status.textContent = text || "";
        // The first install draws the wait beside its words.
        status.classList.toggle("is-waiting", !!cfg.firstInstall && !!text && text === messages.manualNotConnectedYet);
    }

    /**
     * Shows the token the server just issued. Its only copy on this page is the read-only field's value for this
     * page view: it is not stored, logged or put in any URL, and a reload cannot show it again. Issuing it says
     * nothing about the connection; only the server's answer about the device can report that (watchConnection).
     */
    function showManualToken(data, mode) {
        var result = document.getElementById("pbManualTokenResult");
        var value = document.getElementById("pbManualTokenValue");
        if (!result || !value) return;

        var title = document.getElementById("pbManualTokenTitle");
        var warning = document.getElementById("pbManualTokenWarning");
        var manage = document.getElementById("pbManualManageDeviceLink");
        var actionBtn = document.getElementById("pbManualTokenActionBtn");

        // Every new result starts masked, whatever the previous one showed.
        setTokenMasked(true);
        value.value = data.token;
        if (title) title.textContent = formatMessage(messages.tokenCreatedFor, data.deviceName);
        if (warning) {
            var replaced = mode === "reconnect";
            warning.textContent = replaced ? (messages.oldTokenInvalidAfterRegenerate || "") : "";
            warning.classList.toggle("d-none", !replaced);
        }
        if (manage && data.deviceId) {
            manage.href = data.detailsUrl || ("/print-bridge/devices/" + encodeURIComponent(data.deviceId));
            manage.classList.remove("d-none");
        }
        // One token per page view: another click must never silently replace it or add another device.
        if (actionBtn) actionBtn.classList.add("d-none");
        result.classList.remove("d-none");
        setManualStatus(messages.manualNotConnectedYet);
        if (title && typeof title.focus === "function") title.focus();

        // A replaced token says nothing yet: the device's last heartbeat may still be the old token's.
        if (mode !== "reconnect") watchConnection(data.deviceId);
    }

    /** Asks for the token once and shows it in its read-only field. */
    function issueManualToken(url, mode, fields) {
        return postForm(url, fields).then(function (data) {
            // Refusals come with an error status, so a 200 without a token is an answer that could not be read.
            if (!data || !data.success || !data.token) throw new TypeError(messages.manualTokenFailed);
            manualTokenIssued = true;
            showManualToken(data, mode);
        });
    }

    /** Creates the attempt's device, or gets a new token for it when the attempt is sent again. */
    function createManualDevice(url, isNewAttempt) {
        return issueManualToken(url, "new", { setupAttemptId: currentSetupAttempt() }).then(endSetupAttempt, function (err) {
            // Its device was used, removed or switched off since: this press starts a new setup.
            if (!isNewAttempt && err.response && err.response.attemptClosed) {
                endSetupAttempt();
                return createManualDevice(url, true);
            }
            throw err;
        });
    }

    function bindManualToken() {
        var actionBtn = document.getElementById("pbManualTokenActionBtn");
        if (!actionBtn) return;

        actionBtn.addEventListener("click", function () {
            if (manualTokenIssued || actionBtn.disabled) return;

            var mode = getSelectedSetupMode();
            if (mode === "reconnect") {
                if (!validateReconnectSelection()) return;
                var deviceId = getSelectedReconnectDeviceId();
                var device = getDeviceById(deviceId);
                if (!window.WaslaConfirm) return;
                // Replacing a device's token stops the old one at once, so the user confirms it for that device. The
                // dialog stays open until the server answers; the token is shown once on this page afterwards.
                var reconnectUrl = String(cfg.regenerateTokenUrlTemplate || "").replace("{id}", encodeURIComponent(deviceId));
                window.WaslaConfirm.run({
                    title: messages.tokenRegenerateTitle,
                    body: messages.tokenRegenerateMessage,
                    identity: device ? { primary: getReconnectDisplayName(device), detail: normalizeReconnectText(device.machineName) } : null,
                    confirmLabel: messages.tokenRegenerateAction,
                    pendingLabel: messages.tokenRegenerating,
                    confirmClass: "btn-danger",
                    initialFocus: "cancel",
                    trigger: actionBtn,
                    action: function () {
                        return issueManualToken(reconnectUrl, mode).then(function () {
                            return { close: true };
                        }).catch(function (err) {
                            // Nothing was sent or done: the page says why, above the dialog's place, with a way to sign in.
                            if (window.WaslaRequests.showProblem(err.problem, { change: true })) return { close: true };
                            // No answer: the old token may already be gone, and the new one was not received.
                            if (isUncertain(err)) return { title: messages.resultUnknownTitle, notice: messages.tokenUncertain, tone: "warning", hideBody: true };
                            return { notice: (err && err.message) || messages.manualTokenFailed, tone: "danger" };
                        });
                    }
                });
                return;
            }

            var url = cfg.manualDeviceCreateUrl;
            if (!url) return;

            actionBtn.disabled = true;
            showManualError("");
            createManualDevice(url, false)
                .catch(function (err) {
                    var place = document.getElementById("pbManualTokenError");
                    if (window.WaslaRequests.showProblem(err.problem, { change: true, container: place })) return;
                    showManualError(isUncertain(err) ? messages.manualTokenNoAnswer : ((err && err.message) || messages.manualTokenFailed));
                })
                .finally(function () {
                    actionBtn.disabled = false;
                });
        });
    }

    // A manual connection has no success message of its own: only the new device's first authenticated request proves it.
    // The page asks the server about that device every two seconds until it is connected, the page is hidden, or the
    // attempts run out (about 15 minutes).
    var CONNECTION_CHECK_MS = 2000;
    var CONNECTION_CHECKS = 450;
    var connectionWatch = null;

    function watchConnection(deviceId) {
        if (!deviceId || !cfg.deviceConnectionUrlTemplate) return;
        connectionWatch = {
            url: String(cfg.deviceConnectionUrlTemplate).replace("{id}", encodeURIComponent(deviceId)),
            left: CONNECTION_CHECKS,
            timer: null,
            paused: false
        };
        checkConnection(connectionWatch);
    }

    function checkConnection(watch) {
        watch.timer = null;
        watch.left -= 1;
        fetch(watch.url, { headers: { "Accept": "application/json" }, credentials: "same-origin", cache: "no-store" })
            .then(function (r) { return r.ok ? r.json() : null; })
            .catch(function () { return null; })
            .then(function (data) {
                if (connectionWatch !== watch) return;
                if (data && data.connected === true) {
                    connectionWatch = null;
                    setManualStatus(messages.manualVerified);
                    announceConnected();
                    return;
                }
                if (watch.left <= 0) {
                    connectionWatch = null;
                    setManualStatus(messages.manualStillWaiting);
                    return;
                }
                if (!watch.paused) watch.timer = setTimeout(function () { checkConnection(watch); }, CONNECTION_CHECK_MS);
            });
    }

    /** Nothing is asked while the page is away (left, or in the back/forward cache); a restored page goes on asking. */
    function bindConnectionWatch() {
        window.addEventListener("pagehide", function () {
            if (!connectionWatch) return;
            connectionWatch.paused = true;
            if (connectionWatch.timer) clearTimeout(connectionWatch.timer);
            connectionWatch.timer = null;
        });
        window.addEventListener("pageshow", function (event) {
            if (!event || !event.persisted || !connectionWatch || !connectionWatch.paused) return;
            connectionWatch.paused = false;
            checkConnection(connectionWatch);
        });
    }

    document.addEventListener("DOMContentLoaded", function () {
        bindCopyButtons();
        bindSetupMode();
        bindAutomaticSetup();
        bindManualToken();
        bindTokenToggle();
        bindConnectionWatch();
        bindManualSectionLinks();
        bindFirstInstall();
    });
})();
