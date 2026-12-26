/*
 * Wasla Print Bridge desktop app: message contract (version 6) and pure view helpers.
 * No DOM access here, so the same file runs in WebView2 and under `node --test`.
 * The page only renders host messages; it never derives or simulates connection, engine or print state,
 * and it never treats a command as successful until the host answers.
 */
(function (root, factory) {
  'use strict';
  var api = factory();
  if (typeof module === 'object' && module.exports) {
    module.exports = api;
  } else {
    root.WaslaPrintBridgeShell = api;
  }
})(typeof self !== 'undefined' ? self : this, function () {
  'use strict';

  var VERSION = 6;
  var SNAPSHOT_UPDATED = 'snapshot.updated';
  var OPERATION_RESULT = 'operation.result';
  var HISTORY_RESULT = 'history.result';
  var UI_NAVIGATE = 'ui.navigate';

  // Mirrors ShellMessageContract.Commands on the host: command -> allowed payload fields.
  var COMMANDS = {
    'ui.ready': [],
    'snapshot.request': [],
    'language.change': ['culture'],
    'engine.start': ['requestId'],
    'engine.stop': ['requestId'],
    'connection.test': ['requestId'],
    'connection.openSetup': ['requestId'],
    'connection.reset': ['requestId'],
    'printers.refresh': ['requestId'],
    'printer.save': ['requestId', 'name', 'autoCut'],
    'printer.testPrint': ['requestId'],
    'history.query': ['requestId', 'range', 'page', 'search'],
    'history.reprint': ['requestId', 'itemRef'],
    'history.resolve': ['requestId', 'itemRef', 'printed'],
    'logs.openFolder': ['requestId'],
    'settings.save': ['requestId', 'testMode', 'idlePollSeconds', 'busyPollSeconds', 'errorPollSeconds'],
    // WAS-63: the host installs the version its own last check found; the page never names a version or a path.
    'update.check': ['requestId'],
    'update.start': ['requestId'],
    'update.cancel': ['requestId']
  };
  var OPTIONAL_FIELDS = { search: true };
  // The host's envelope for seconds fields (ShellMessageContract.MinSecondsField/MaxSecondsField); the real ranges
  // arrive in every snapshot and are enforced again by the host.
  var SECONDS_ENVELOPE = { min: 0, max: 86400 };

  var CONNECTION_STATES = ['online', 'connecting', 'offline', 'error', 'notConfigured', 'stopped'];
  var ENGINE_STATES = ['running', 'stopped'];
  var PRINTER_STATES = ['ready', 'notConfigured', 'notFound', 'dryRun', 'unavailable'];
  var JOB_STATUSES = ['pending', 'printing', 'printed', 'failed', 'skipped', 'uncertain'];
  var OUTCOMES = ['succeeded', 'failed', 'busy', 'duplicate', 'rejected', 'cancelled'];
  var HISTORY_RANGES = ['today', 'last7Days', 'last30Days'];
  var ACTION_FLAGS = ['start', 'stop', 'testPrint', 'checkConnection', 'reconnect', 'configurePrinter', 'resetConnection'];
  var BUSY_FLAGS = ['engine', 'connectionTest', 'connectionReset', 'printersRefresh', 'printerSave', 'testPrint', 'reprint',
    'connectionSetup', 'settingsSave'];
  var TABS = ['overview', 'history', 'settings'];
  var OPERATIONAL_FIELDS = ['idle', 'busy', 'error'];
  // Mirrors ShellUpdateStages and ShellUpdateFailures on the host.
  var UPDATE_STAGES = ['unavailable', 'unsupported', 'idle', 'checking', 'upToDate', 'available', 'downloading', 'verifying',
    'waitingForPrinting', 'ready', 'opening', 'setupOpen', 'installing', 'succeeded', 'notApplied', 'cancelled', 'failed'];
  var UPDATE_FAILURES = ['download', 'verification', 'printingInProgress', 'interrupted', 'expired', 'storage',
    'unexpectedVersion', 'setup'];
  var UPDATE_ACTIONS = ['check', 'start', 'cancel'];
  // The page's busy groups of the update commands -> the flag in snapshot.update.busy.
  var UPDATE_BUSY = { updateCheck: 'check', updateStart: 'start', updateCancel: 'cancel' };
  var UPDATE_RETRY_STAGES = ['failed', 'notApplied', 'cancelled'];
  var WHOLE_NUMBER = /^\d{1,6}$/;

  var REQUEST_ID = /^[A-Za-z0-9][A-Za-z0-9-]{7,63}$/;
  var ITEM_REF = /^h[0-9a-f]{16}$/;
  var CONTROL = /[\u0000-\u001f\u007f-\u009f]/;

  function isObject(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
  }

  function isString(value) {
    return typeof value === 'string';
  }

  function isOptionalString(value) {
    return value === null || typeof value === 'string';
  }

  function isCount(value) {
    return Number.isSafeInteger(value) && value >= 0;
  }

  function isFlagMap(value, names) {
    return isObject(value) && names.every(function (name) {
      return typeof value[name] === 'boolean';
    });
  }

  function isStringMap(value) {
    return isObject(value) && Object.keys(value).every(function (key) {
      return isString(value[key]);
    });
  }

  function isStringList(value) {
    return Array.isArray(value) && value.every(isString);
  }

  function isLanguageList(value) {
    return Array.isArray(value) && value.length > 0 && value.every(function (item) {
      return isObject(item) && isString(item.culture) && isString(item.nativeName);
    });
  }

  function isJob(value) {
    return isObject(value)
      && JOB_STATUSES.indexOf(value.status) >= 0
      && isString(value.statusLabel)
      && isString(value.order)
      && isString(value.typeLabel)
      && isString(value.time);
  }

  function isDiagnostics(value) {
    return isObject(value) && isString(value.summary);
  }

  function isSecondsSetting(value) {
    return isObject(value)
      && isCount(value.value)
      && isCount(value.min)
      && isCount(value.max)
      && value.min <= value.max
      && isString(value.rangeLabel);
  }

  function isOperational(value) {
    return isObject(value)
      && typeof value.testMode === 'boolean'
      && isSecondsSetting(value.idlePoll)
      && isSecondsSetting(value.busyPoll)
      && isSecondsSetting(value.errorPoll);
  }

  function isUpdate(value) {
    return isObject(value)
      && isString(value.installedVersion)
      && typeof value.supported === 'boolean'
      && UPDATE_STAGES.indexOf(value.stage) >= 0
      && isString(value.title) && value.title !== ''
      && isString(value.detail)
      && isOptionalString(value.availableVersion)
      && isOptionalString(value.targetVersion)
      && (value.downloadPercent === null || (isCount(value.downloadPercent) && value.downloadPercent <= 100))
      && isOptionalString(value.progress)
      // A failure group comes exactly with the failed stage.
      && (value.stage === 'failed' ? UPDATE_FAILURES.indexOf(value.failure) >= 0 : value.failure === null)
      && isFlagMap(value.actions, UPDATE_ACTIONS)
      && isFlagMap(value.busy, UPDATE_ACTIONS);
  }

  function isSnapshot(value) {
    return isObject(value)
      && isString(value.culture)
      && (value.direction === 'ltr' || value.direction === 'rtl')
      && isObject(value.connection)
      && CONNECTION_STATES.indexOf(value.connection.state) >= 0
      && isString(value.connection.label)
      && isString(value.connection.detail)
      && isString(value.connection.title)
      && isString(value.connection.summary)
      && isObject(value.engine)
      && ENGINE_STATES.indexOf(value.engine.state) >= 0
      && isString(value.engine.label)
      && isObject(value.device)
      && isString(value.device.name)
      && isObject(value.printer)
      && isOptionalString(value.printer.name)
      && PRINTER_STATES.indexOf(value.printer.state) >= 0
      && isString(value.printer.label)
      && isStringList(value.printer.installed)
      && typeof value.printer.autoCut === 'boolean'
      && typeof value.printer.userOnly === 'boolean'
      && isObject(value.activity)
      && isOptionalString(value.activity.lastContact)
      && isOptionalString(value.activity.lastPrint)
      && isCount(value.activity.jobsToday)
      && isCount(value.activity.failedToday)
      && isCount(value.activity.needsCheck)
      && (value.lastJob === null || isJob(value.lastJob))
      && isFlagMap(value.actions, ACTION_FLAGS)
      && isFlagMap(value.busy, BUSY_FLAGS)
      && isDiagnostics(value.diagnostics)
      && typeof value.dryRun === 'boolean'
      && isOperational(value.operational)
      && isUpdate(value.update)
      && isLanguageList(value.languages)
      && isStringMap(value.strings);
  }

  function isOperationResult(value) {
    return isObject(value)
      && (value.requestId === null || isString(value.requestId))
      && Object.prototype.hasOwnProperty.call(COMMANDS, value.operation)
      && OUTCOMES.indexOf(value.outcome) >= 0
      && isString(value.message);
  }

  function isHistoryItem(value) {
    return isObject(value)
      && isString(value.ref) && ITEM_REF.test(value.ref)
      && isString(value.time)
      && isString(value.order)
      && isString(value.platform)
      && isString(value.printer)
      && JOB_STATUSES.indexOf(value.status) >= 0
      && isString(value.statusLabel)
      && isOptionalString(value.detail)
      && typeof value.canReprint === 'boolean'
      && typeof value.canResolve === 'boolean';
  }

  function isHistoryResult(value) {
    if (!isObject(value) || !isString(value.requestId) || !isObject(value.history)) {
      return false;
    }
    var h = value.history;
    return HISTORY_RANGES.indexOf(h.range) >= 0
      && isCount(h.page)
      && isCount(h.pageSize)
      && isCount(h.total)
      && typeof h.hasPrevious === 'boolean'
      && typeof h.hasNext === 'boolean'
      && typeof h.filtered === 'boolean'
      && isString(h.pageLabel)
      && Array.isArray(h.items)
      && h.items.length <= h.pageSize
      && h.items.every(isHistoryItem);
  }

  function isNavigate(value) {
    return isObject(value) && TABS.indexOf(value.tab) >= 0;
  }

  var VALIDATORS = {};
  VALIDATORS[SNAPSHOT_UPDATED] = { kind: 'snapshot', check: isSnapshot };
  VALIDATORS[OPERATION_RESULT] = { kind: 'operation', check: isOperationResult };
  VALIDATORS[HISTORY_RESULT] = { kind: 'history', check: isHistoryResult };
  VALIDATORS[UI_NAVIGATE] = { kind: 'navigate', check: isNavigate };

  /**
   * Validates a host message. Returns { kind, sequence, payload } for a newer, well-formed message,
   * otherwise null (unknown type, wrong version, stale or duplicate sequence, malformed payload).
   */
  function readHostMessage(data, lastSequence) {
    if (!isObject(data) || data.version !== VERSION || !Object.prototype.hasOwnProperty.call(VALIDATORS, data.type)) {
      return null;
    }
    if (!Number.isSafeInteger(data.sequence) || data.sequence <= lastSequence) {
      return null;
    }
    var validator = VALIDATORS[data.type];
    if (!validator.check(data.payload)) {
      return null;
    }
    return { kind: validator.kind, sequence: data.sequence, payload: data.payload };
  }

  function validField(name, value) {
    switch (name) {
      case 'requestId':
        return isString(value) && REQUEST_ID.test(value);
      case 'culture':
        return isString(value) && value.length > 0;
      case 'name':
        return isString(value) && value.length > 0 && value.length <= 256 && value.trim() === value && !CONTROL.test(value);
      case 'range':
        return HISTORY_RANGES.indexOf(value) >= 0;
      case 'page':
        return Number.isSafeInteger(value) && value >= 0 && value <= 1000;
      case 'search':
        return isString(value) && value.length <= 64 && !CONTROL.test(value);
      case 'itemRef':
        return isString(value) && ITEM_REF.test(value);
      case 'testMode':
      case 'printed':
      case 'autoCut':
        return typeof value === 'boolean';
      case 'idlePollSeconds':
      case 'busyPollSeconds':
      case 'errorPollSeconds':
        return Number.isSafeInteger(value) && value >= SECONDS_ENVELOPE.min && value <= SECONDS_ENVELOPE.max;
      default:
        return false;
    }
  }

  /** Serializes one allowlisted command with only its allowed fields. Throws for anything outside the contract. */
  function createCommand(type, payload) {
    if (!Object.prototype.hasOwnProperty.call(COMMANDS, type)) {
      throw new Error('Unsupported Print Bridge shell command.');
    }
    var source = isObject(payload) ? payload : {};
    var body = {};
    COMMANDS[type].forEach(function (field) {
      var value = source[field];
      if (value === undefined || value === null || value === '') {
        if (OPTIONAL_FIELDS[field]) {
          return;
        }
        throw new Error(type + ' requires ' + field + '.');
      }
      if (!validField(field, value)) {
        throw new Error(type + ' has an invalid ' + field + '.');
      }
      body[field] = value;
    });
    return JSON.stringify({ version: VERSION, type: type, payload: body });
  }

  /** Request ids make repeated clicks idempotent on the host. */
  function newRequestId(random) {
    var generate = random || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID.bind(crypto) : null);
    if (!generate) {
      throw new Error('No secure random source.');
    }
    return generate();
  }

  function flag(snapshot, group, name) {
    return Boolean(snapshot && snapshot[group] && snapshot[group][name] === true);
  }

  /** Whether the host reports a busy group: the update commands report theirs in snapshot.update.busy. */
  function hostBusy(snapshot, group) {
    if (Object.prototype.hasOwnProperty.call(UPDATE_BUSY, group)) {
      return Boolean(snapshot && snapshot.update && snapshot.update.busy[UPDATE_BUSY[group]] === true);
    }
    return flag(snapshot, 'busy', group);
  }

  /**
   * One update button (check, start or cancel). It is shown while the host offers it, and stays shown, inactive and
   * busy, while its request is still running (pending in the page or busy in the host), so focus is not lost mid-request.
   */
  function updateControl(snapshot, name, pending) {
    var group = 'update' + name.charAt(0).toUpperCase() + name.slice(1);
    var offered = flag(snapshot && snapshot.update, 'actions', name);
    var busy = pending === true || hostBusy(snapshot, group);
    return { hidden: !offered && !busy, disabled: !offered || busy, busy: busy };
  }

  /** After a failed or unapplied attempt the start button says "Try again". */
  function updateStartLabelKey(snapshot) {
    return UPDATE_RETRY_STAGES.indexOf(snapshot.update.stage) >= 0 ? 'Shell.Update.Retry' : 'Shell.Update.Start';
  }

  /** The first check of a session says what it does; later ones say "Check again". */
  function updateCheckLabelKey(snapshot) {
    return snapshot.update.stage === 'idle' ? 'Shell.Update.Check' : 'Shell.Update.CheckAgain';
  }

  /**
   * The update buttons to show. While a newer version waits to be installed, Update is the only choice; after a failed
   * attempt a new check stays possible too, because the server may offer another version by then.
   */
  function updateButtons(snapshot, pending) {
    var controls = {};
    UPDATE_ACTIONS.forEach(function (name) {
      controls[name] = updateControl(snapshot, name, pending[name] === true);
    });
    if (snapshot.update.stage === 'available' && !controls.start.hidden && !controls.check.busy) {
      controls.check.hidden = true;
    }
    return controls;
  }

  /**
   * The dot before the update title: amber where the user has something to do, green after an update, red when only
   * Wasla support can help, none otherwise. The title always says the same in words.
   */
  function updateTone(update) {
    if (update.stage === 'failed') {
      return update.failure === 'unexpectedVersion' ? 'danger' : 'warning';
    }
    if (update.stage === 'succeeded') {
      return 'success';
    }
    if (update.stage === 'setupOpen' || update.stage === 'ready' || update.stage === 'notApplied') {
      return 'warning';
    }
    return null;
  }

  /**
   * What to announce when the update row changes: its text, politely for progress and results, as an alert for a
   * failure. Download percentages are not announced (the progress bar carries them), nor is the first render or a
   * language change.
   */
  function updateAnnouncement(previous, next) {
    if (!previous || !next || previous.culture !== next.culture) {
      return null;
    }
    var a = previous.update;
    var b = next.update;
    if (b.stage === 'idle' || (a.stage === b.stage && a.title === b.title && a.detail === b.detail)) {
      return null;
    }
    // A title that already ends its sentence ("Checking…") gets no second full stop.
    var title = /[.…]$/.test(b.title) ? b.title : b.title + '.';
    return { text: b.detail === '' ? title : title + ' ' + b.detail, assertive: b.stage === 'failed' };
  }

  /**
   * The context actions next to the connection state, most relevant first. Every error state offers a next step.
   * Returns ids from: connect, reconnect, configurePrinter, checkConnection, start, showDiagnostics.
   */
  function heroActions(snapshot) {
    var state = snapshot.connection.state;
    var failing = state === 'error' || state === 'offline';
    if (flag(snapshot, 'actions', 'reconnect')) {
      if (state === 'notConfigured') {
        return ['connect'];
      }
      return failing ? ['reconnect', 'showDiagnostics'] : ['reconnect'];
    }
    if (flag(snapshot, 'actions', 'configurePrinter')) {
      return ['configurePrinter'];
    }
    if (failing) {
      return flag(snapshot, 'actions', 'checkConnection') ? ['checkConnection', 'showDiagnostics'] : ['showDiagnostics'];
    }
    if (snapshot.engine.state === 'stopped' && flag(snapshot, 'actions', 'start')) {
      return ['start'];
    }
    return [];
  }

  /** The engine toggle in the action bar: Stop while running, Start otherwise (enabled only when allowed). */
  function engineToggle(snapshot) {
    var running = snapshot.engine.state === 'running';
    return {
      command: running ? 'engine.stop' : 'engine.start',
      labelKey: running ? 'Button.StopListening' : 'Button.StartListening',
      enabled: running ? flag(snapshot, 'actions', 'stop') : flag(snapshot, 'actions', 'start'),
      busy: flag(snapshot, 'busy', 'engine')
    };
  }

  /** The label of the button that opens the native connection dialog, matching what the dialog will do. */
  function setupLabelKey(snapshot) {
    if (snapshot.connection.state === 'notConfigured') {
      return 'Shell.Action.Connect';
    }
    return flag(snapshot, 'actions', 'reconnect') ? 'Shell.Action.Reconnect' : 'Shell.Action.ChangeConnection';
  }

  /**
   * The line under the receipt printer: the most useful thing to know about the choice. `justSaved` is the printer the
   * host confirmed while this page was open; "Saved" is shown only while it is still the saved one.
   */
  function printerHelp(snapshot, justSaved, refreshing) {
    var printer = snapshot.printer;
    if (printer.installed.length === 0 && !refreshing) {
      return { text: text(snapshot, 'Shell.Printer.NoneInstalled'), tone: 'warning' };
    }
    if (printer.userOnly) {
      return { text: printer.label, tone: 'warning' };
    }
    if (savedPrinterMissing(snapshot)) {
      return { text: text(snapshot, 'Shell.Printer.SavedNotInstalled'), tone: 'warning' };
    }
    if (justSaved !== null && justSaved === printer.name) {
      return { text: text(snapshot, 'Shell.Printer.Saved'), tone: 'success' };
    }
    return { text: text(snapshot, 'Shell.Printer.SavedOnChoice'), tone: null };
  }

  function savedPrinterMissing(snapshot) {
    var printer = snapshot.printer;
    return printer.name !== null && printer.installed.length > 0 && printer.installed.indexOf(printer.name) < 0;
  }

  /** Whether the user may be looking for a printer that is not listed: then the list's limits and Refresh are shown. */
  function printerListHelp(snapshot) {
    return snapshot.printer.name === null || snapshot.printer.installed.length === 0 || savedPrinterMissing(snapshot);
  }

  /** The saved check intervals in the form's shape (inputs hold text). */
  function savedIntervals(snapshot) {
    var o = snapshot.operational;
    return {
      idle: String(o.idlePoll.value),
      busy: String(o.busyPoll.value),
      error: String(o.errorPoll.value)
    };
  }

  function sameIntervals(a, b) {
    return a.idle === b.idle && a.busy === b.busy && a.error === b.error;
  }

  /**
   * The draft fields that are not whole numbers inside the ranges the host sent. The host checks again with the
   * same validator, so this only gives immediate feedback.
   */
  function invalidIntervals(draft, operational) {
    var limits = { idle: operational.idlePoll, busy: operational.busyPoll, error: operational.errorPoll };
    return OPERATIONAL_FIELDS.filter(function (name) {
      var text = String(draft[name]).trim();
      if (!WHOLE_NUMBER.test(text)) {
        return true;
      }
      var value = Number(text);
      return value < limits[name].min || value > limits[name].max;
    });
  }

  /** The settings.save payload: test mode and valid check intervals are always saved together. */
  function operationalPayload(testMode, intervals) {
    return {
      testMode: testMode === true,
      idlePollSeconds: Number(String(intervals.idle).trim()),
      busyPollSeconds: Number(String(intervals.busy).trim()),
      errorPollSeconds: Number(String(intervals.error).trim())
    };
  }

  /** Announce only real connection changes, not every periodic refresh. */
  function shouldAnnounce(previous, next) {
    if (!next) {
      return false;
    }
    if (!previous) {
      return true;
    }
    return previous.connection.state !== next.connection.state
      || previous.connection.label !== next.connection.label
      || previous.culture !== next.culture;
  }

  function announcement(snapshot) {
    var detail = snapshot.connection.detail;
    return detail ? snapshot.connection.label + '. ' + detail : snapshot.connection.label;
  }

  /** History is re-queried only when print activity changed, not on every snapshot. */
  function historyChanged(previous, next) {
    if (!previous || !next) {
      return Boolean(next);
    }
    var a = previous.activity;
    var b = next.activity;
    var jobA = previous.lastJob;
    var jobB = next.lastJob;
    return a.lastPrint !== b.lastPrint
      || a.jobsToday !== b.jobsToday
      || a.failedToday !== b.failedToday
      || a.needsCheck !== b.needsCheck
      || (jobA === null) !== (jobB === null)
      || (jobA !== null && jobB !== null && (jobA.order !== jobB.order || jobA.status !== jobB.status || jobA.time !== jobB.time))
      || previous.culture !== next.culture;
  }

  /** Roving focus for the tab list. Arrow keys follow the reading direction. Returns -1 for other keys. */
  function nextTabIndex(index, key, count, rtl) {
    var forward = rtl ? 'ArrowLeft' : 'ArrowRight';
    var backward = rtl ? 'ArrowRight' : 'ArrowLeft';
    if (key === forward) {
      return (index + 1) % count;
    }
    if (key === backward) {
      return (index - 1 + count) % count;
    }
    if (key === 'Home') {
      return 0;
    }
    if (key === 'End') {
      return count - 1;
    }
    return -1;
  }

  /** Status colour family; every badge also carries its text label, so colour is never the only signal. */
  function printerTone(state) {
    return { ready: 'success', dryRun: 'info', notConfigured: 'warning', notFound: 'danger', unavailable: 'warning' }[state] || 'neutral';
  }

  function jobTone(status) {
    return { printed: 'success', printing: 'info', pending: 'warning', failed: 'danger', uncertain: 'warning' }[status] || 'neutral';
  }

  function outcomeTone(outcome) {
    if (outcome === 'succeeded') {
      return 'success';
    }
    if (outcome === 'failed' || outcome === 'rejected') {
      return 'error';
    }
    return 'info';
  }

  function text(snapshot, key) {
    var value = snapshot.strings[key];
    return isString(value) ? value : '';
  }

  /** Values the page shows when the host has nothing to report. */
  function orDash(snapshot, value) {
    return isString(value) && value.length > 0 ? value : text(snapshot, 'Common.Dash');
  }

  return {
    VERSION: VERSION,
    COMMANDS: Object.keys(COMMANDS),
    CONNECTION_STATES: CONNECTION_STATES.slice(),
    UPDATE_STAGES: UPDATE_STAGES.slice(),
    UPDATE_FAILURES: UPDATE_FAILURES.slice(),
    TABS: TABS.slice(),
    readHostMessage: readHostMessage,
    createCommand: createCommand,
    newRequestId: newRequestId,
    heroActions: heroActions,
    engineToggle: engineToggle,
    setupLabelKey: setupLabelKey,
    printerHelp: printerHelp,
    savedPrinterMissing: savedPrinterMissing,
    printerListHelp: printerListHelp,
    savedIntervals: savedIntervals,
    sameIntervals: sameIntervals,
    invalidIntervals: invalidIntervals,
    operationalPayload: operationalPayload,
    shouldAnnounce: shouldAnnounce,
    announcement: announcement,
    historyChanged: historyChanged,
    nextTabIndex: nextTabIndex,
    outcomeTone: outcomeTone,
    printerTone: printerTone,
    jobTone: jobTone,
    hostBusy: hostBusy,
    updateControl: updateControl,
    updateButtons: updateButtons,
    updateStartLabelKey: updateStartLabelKey,
    updateCheckLabelKey: updateCheckLabelKey,
    updateTone: updateTone,
    updateAnnouncement: updateAnnouncement,
    flag: flag,
    text: text,
    orDash: orDash
  };
});
