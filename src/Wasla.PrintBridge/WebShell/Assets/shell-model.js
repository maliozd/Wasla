/*
 * Wasla Print Bridge desktop app: message contract (version 9) and pure view helpers.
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

  var VERSION = 9;
  var SNAPSHOT_UPDATED = 'snapshot.updated';
  var OPERATION_RESULT = 'operation.result';
  var HISTORY_RESULT = 'history.result';
  var RECEIPT_CONTENT = 'receipt.content';
  var RECEIPT_SETTINGS_RESULT = 'receiptSettings.result';
  var RECEIPT_PREVIEW_RESULT = 'receiptPreview.result';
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
    'printer.save': ['requestId', 'name', 'autoCut', 'receiptForm'],
    'printer.testPrint': ['requestId'],
    'history.query': ['requestId', 'page', 'search'],
    'history.reprint': ['requestId', 'itemRef'],
    'history.resolve': ['requestId', 'itemRef', 'printed'],
    'receipt.load': ['requestId', 'itemRef'],
    'receiptSettings.load': ['requestId'],
    'receiptSettings.save': ['requestId', 'version', 'shown', 'language', 'headerText', 'footerText', 'textSize'],
    'receiptPreview.draw': ['requestId', 'receiptForm', 'shown', 'language', 'headerText', 'footerText', 'textSize'],
    'logs.openFolder': ['requestId'],
    'settings.save': ['requestId', 'testMode', 'idlePollSeconds', 'busyPollSeconds', 'errorPollSeconds'],
    'theme.save': ['requestId', 'theme'],
    // WAS-63: the host installs the version its own last check found; the page never names a version or a path.
    'update.check': ['requestId'],
    'update.start': ['requestId'],
    'update.cancel': ['requestId']
  };
  // Without a receiptForm the host asks the driver of a printer that has none saved.
  var OPTIONAL_FIELDS = { search: true, receiptForm: true };
  // A receipt without a header or a message of its own is a choice too, so these are sent empty.
  var EMPTY_FIELDS = { headerText: true, footerText: true };
  // The host's envelope for seconds fields (ShellMessageContract.MinSecondsField/MaxSecondsField); the real ranges
  // arrive in every snapshot and are enforced again by the host.
  var SECONDS_ENVELOPE = { min: 0, max: 86400 };

  var CONNECTION_STATES = ['online', 'connecting', 'offline', 'error', 'notConfigured', 'stopped'];
  // Mirrors ShellPrintingStates, ShellPrintingTones, ShellPrintingActions and ShellReceiptStatuses on the host.
  var PRINTING_STATES = ['on', 'connecting', 'stopped', 'testMode', 'unreachable', 'problem', 'notConnected', 'reconnect',
    'disabled', 'printerNotChosen', 'printerNotFound', 'printerUnavailable', 'updating', 'service'];
  var PRINTING_TONES = ['ok', 'attention', 'paused', 'quiet'];
  var PRINTING_ACTIONS = ['start', 'connect', 'reconnect', 'choosePrinter', 'retry', 'testModeOff', 'showUpdate'];
  var PRINTER_STATES = ['ready', 'notConfigured', 'notFound', 'dryRun', 'unavailable'];
  var RECEIPT_STATUSES = ['printed', 'printing', 'pending', 'failed', 'unreported', 'skipped', 'uncertain'];
  var THEMES = ['system', 'light', 'dark'];
  // Mirrors ReceiptFieldNames, ReceiptLanguageCodes, ReceiptTextSizes, ReceiptTemplateLimits and
  // ShellReceiptSettingsOutcomes on the host.
  var RECEIPT_FIELDS = ['waslaLogo', 'restaurantName', 'platformName', 'receivedTime', 'paymentMethod', 'customerName', 'customerPhone',
    'deliveryAddress', 'productNotes', 'productOptions', 'subtotal', 'discount', 'deliveryFee', 'footerMessage'];
  // How receipts go to the printer (ReceiptForms on the host): a picture for its paper, or plain text.
  var RECEIPT_FORMS = ['80mm', '58mm', 'text'];
  // About a line of the drawn receipt.
  var RECEIPT_LINE_DOTS = 48;
  var RECEIPT_LANGUAGES = ['tr', 'en', 'ar', 'ru'];
  var RECEIPT_TEXT_SIZES = ['extraSmall', 'small', 'normal', 'large', 'extraLarge'];
  var RECEIPT_TEXT_LIMITS = { header: 60, footer: 160 };
  var RECEIPT_SETTINGS_OUTCOMES = ['loaded', 'saved', 'changed', 'failed', 'unknown'];
  var OUTCOMES = ['succeeded', 'failed', 'busy', 'duplicate', 'rejected', 'cancelled'];
  var ACTION_FLAGS = ['start', 'stop', 'testPrint', 'checkConnection', 'reconnect', 'configurePrinter', 'resetConnection'];
  var BUSY_FLAGS = ['engine', 'connectionTest', 'connectionReset', 'printersRefresh', 'printerSave', 'testPrint', 'reprint',
    'connectionSetup', 'settingsSave'];
  var TABS = ['receipts', 'settings'];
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

  // The files Wasla Web serves for these platforms, linked into the app.
  var PLATFORM_LOGOS = {
    'trendyol-go': 'platforms/uber-eats-trendyol-go-06c167.svg',
    yemeksepeti: 'platforms/yemeksepeti.svg'
  };

  function isReceipt(value) {
    return isObject(value)
      && isString(value.ref) && ITEM_REF.test(value.ref)
      && isString(value.day)
      && typeof value.today === 'boolean'
      && isString(value.time)
      && isString(value.number)
      && isString(value.codes)
      && isString(value.platform)
      && (value.logo === null || Object.prototype.hasOwnProperty.call(PLATFORM_LOGOS, value.logo))
      && RECEIPT_STATUSES.indexOf(value.status) >= 0
      && isString(value.statusLabel)
      && isOptionalString(value.detail)
      && typeof value.canReprint === 'boolean'
      && typeof value.canResolve === 'boolean';
  }

  function isPrintingAction(value) {
    return isObject(value)
      && PRINTING_ACTIONS.indexOf(value.id) >= 0
      && isString(value.label)
      && typeof value.primary === 'boolean';
  }

  function isPrinting(value) {
    return isObject(value)
      && PRINTING_STATES.indexOf(value.state) >= 0
      && PRINTING_TONES.indexOf(value.tone) >= 0
      && isString(value.title) && value.title !== ''
      && isOptionalString(value.line)
      && isOptionalString(value.message)
      && (value.action === null || isPrintingAction(value.action))
      && typeof value.paperEdge === 'boolean'
      && typeof value.showTest === 'boolean'
      && typeof value.showStop === 'boolean';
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
      && isString(value.connection.title)
      && isString(value.connection.summary)
      && isPrinting(value.printing)
      && isObject(value.printer)
      && isOptionalString(value.printer.name)
      && PRINTER_STATES.indexOf(value.printer.state) >= 0
      && isString(value.printer.label)
      && isStringList(value.printer.installed)
      && typeof value.printer.autoCut === 'boolean'
      && RECEIPT_FORMS.indexOf(value.printer.receiptForm) >= 0
      && typeof value.printer.userOnly === 'boolean'
      && (value.lastReceipt === null || isReceipt(value.lastReceipt))
      && (value.receiptToCheck === null || isReceipt(value.receiptToCheck))
      && isString(value.receiptsVersion)
      && isFlagMap(value.actions, ACTION_FLAGS)
      && isFlagMap(value.busy, BUSY_FLAGS)
      && isDiagnostics(value.diagnostics)
      && typeof value.dryRun === 'boolean'
      && isOperational(value.operational)
      && isUpdate(value.update)
      && THEMES.indexOf(value.theme) >= 0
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

  function isHistoryResult(value) {
    if (!isObject(value) || !isString(value.requestId) || !isObject(value.history)) {
      return false;
    }
    var h = value.history;
    return isCount(h.page)
      && isCount(h.pageSize)
      && isCount(h.total)
      && typeof h.hasNext === 'boolean'
      && typeof h.filtered === 'boolean'
      && isString(h.countLabel)
      && isOptionalString(h.empty)
      && Array.isArray(h.days)
      && h.days.every(function (d) { return isObject(d) && isString(d.day) && isString(d.countLabel); })
      && Array.isArray(h.items)
      && h.items.length <= (h.page + 1) * h.pageSize
      && h.items.every(isReceipt);
  }

  function isReceiptContent(value) {
    return isObject(value) && isString(value.requestId) && isString(value.itemRef) && isOptionalString(value.text)
      && (value.picture === null || (value.text !== null && isPicture(value.picture)));
  }

  /** Without a text the sample receipt could not be made. */
  function isReceiptPreview(value) {
    return isObject(value) && isString(value.requestId) && isOptionalString(value.text)
      && (value.picture === null || (value.text !== null && isPicture(value.picture)));
  }

  /** The drawn receipt: its size in dots, and the dots as the host's base64 of one bit each. */
  function isPicture(value) {
    return isObject(value)
      && isCount(value.width) && value.width > 0 && value.width % 8 === 0
      && isCount(value.height) && value.height > 0
      && isString(value.dots) && value.dots.length === Math.ceil(value.width / 8 * value.height / 3) * 4;
  }

  /** The picture's black dots in the colour [red, green, blue], everything else transparent: four numbers a dot. */
  function pictureColours(picture, bytes, colour) {
    var colours = new Uint8ClampedArray(picture.width * picture.height * 4);
    for (var dot = 0; dot < picture.width * picture.height; dot += 1) {
      if (bytes[dot >> 3] & (0x80 >> (dot & 7))) {
        colours.set([colour[0], colour[1], colour[2], 255], dot * 4);
      }
    }
    return colours;
  }

  /** Where two texts begin to differ, or -1. */
  function firstDifference(a, b) {
    var end = Math.min(a.length, b.length);
    for (var i = 0; i < end; i += 1) {
      if (a[i] !== b[i]) {
        return i;
      }
    }
    return a.length === b.length ? -1 : end;
  }

  /**
   * Where a sample receipt changed, in rows of dots, or null: the first row that is not the same any more, and as many as
   * were added there, at least a line. The pictures are of one paper.
   */
  function pictureChange(before, after) {
    var at = firstDifference(before.dots, after.dots);
    // Base64: four characters are three bytes, of eight dots each.
    return at < 0 ? null : {
      top: Math.floor(Math.floor(at * 3 / 4) / (after.width / 8)),
      height: Math.max(RECEIPT_LINE_DOTS, after.height - before.height)
    };
  }

  /**
   * Whether the sample receipt goes to what changed. A tick or a text belongs to one place on it; another language, size or
   * paper changes all of it, and then it stays where the user looks.
   */
  function previewFollows(before, after) {
    return ['about', 'receiptForm', 'language', 'textSize'].every(function (key) { return before[key] === after[key]; });
  }

  function samePreview(a, b) {
    return previewFollows(a, b) && sameReceiptTexts(a, b) && a.shown.join() === b.shown.join();
  }

  function isReceiptSettings(value) {
    return isObject(value)
      && isString(value.version) && value.version !== ''
      && isReceiptFieldList(value.shown)
      && RECEIPT_LANGUAGES.indexOf(value.language) >= 0
      && isString(value.headerText)
      && isString(value.footerText)
      && RECEIPT_TEXT_SIZES.indexOf(value.textSize) >= 0;
  }

  function isReceiptFieldList(value) {
    return Array.isArray(value) && value.every(function (name, index) {
      return RECEIPT_FIELDS.indexOf(name) >= 0 && value.indexOf(name) === index;
    });
  }

  function isReceiptSettingsResult(value) {
    return isObject(value)
      && isString(value.requestId)
      && RECEIPT_SETTINGS_OUTCOMES.indexOf(value.outcome) >= 0
      && isString(value.message)
      // Only a failure and a lost answer come without the settings.
      && (value.outcome === 'failed' || value.outcome === 'unknown' ? value.settings === null : isReceiptSettings(value.settings))
      && isStringMap(value.defaultFooters);
  }

  function isNavigate(value) {
    return isObject(value) && TABS.indexOf(value.tab) >= 0;
  }

  var VALIDATORS = {};
  VALIDATORS[SNAPSHOT_UPDATED] = { kind: 'snapshot', check: isSnapshot };
  VALIDATORS[OPERATION_RESULT] = { kind: 'operation', check: isOperationResult };
  VALIDATORS[HISTORY_RESULT] = { kind: 'history', check: isHistoryResult };
  VALIDATORS[RECEIPT_CONTENT] = { kind: 'receiptContent', check: isReceiptContent };
  VALIDATORS[RECEIPT_SETTINGS_RESULT] = { kind: 'receiptSettings', check: isReceiptSettingsResult };
  VALIDATORS[RECEIPT_PREVIEW_RESULT] = { kind: 'receiptPreview', check: isReceiptPreview };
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
      case 'theme':
        return THEMES.indexOf(value) >= 0;
      case 'name':
        return isString(value) && value.length > 0 && value.length <= 256 && value.trim() === value && !CONTROL.test(value);
      case 'page':
        return Number.isSafeInteger(value) && value >= 0 && value <= 1000;
      case 'search':
        return isString(value) && value.length <= 64 && !CONTROL.test(value);
      case 'itemRef':
        return isString(value) && ITEM_REF.test(value);
      case 'version':
        return isString(value) && value.length > 0 && value.length <= 64 && !CONTROL.test(value);
      case 'shown':
        return isReceiptFieldList(value);
      case 'language':
        return RECEIPT_LANGUAGES.indexOf(value) >= 0;
      case 'receiptForm':
        return RECEIPT_FORMS.indexOf(value) >= 0;
      case 'textSize':
        return RECEIPT_TEXT_SIZES.indexOf(value) >= 0;
      case 'headerText':
        return isString(value) && value.length <= RECEIPT_TEXT_LIMITS.header && !CONTROL.test(value);
      case 'footerText':
        return isString(value) && value.length <= RECEIPT_TEXT_LIMITS.footer && !CONTROL.test(value.replace(/\n/g, ''));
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
      if (value === undefined || value === null || (value === '' && !EMPTY_FIELDS[field])) {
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
    return { text: sentences([b.title, b.detail]), assertive: b.stage === 'failed' };
  }

  function sameReceipt(a, b) {
    return a !== null && b !== null && a.ref === b.ref;
  }

  /** The receipt the printer shows on its own: one to check first, otherwise today's latest; none while something is wrong. */
  function receiptInPrinter(snapshot) {
    if (snapshot.printing.state !== 'on') {
      return null;
    }
    return snapshot.receiptToCheck || snapshot.lastReceipt;
  }

  /**
   * Whether the receipt on the paper has just come from the printer: a new latest receipt, or the reprint of the receipt
   * the user chose, which has another handle and the same codes.
   */
  function receiptArrived(previous, next, shown) {
    var last = next.lastReceipt;
    if (previous === null || last === null || shown === null) {
      return false;
    }
    // Without an earlier receipt it counts only when the printer was ready for one: not when the app has just found the
    // service again.
    var isNew = previous.lastReceipt === null ? previous.printing.state === 'on' : previous.lastReceipt.ref !== last.ref;
    return isNew && (shown.ref === last.ref || (shown.number === last.number && shown.codes === last.codes));
  }

  /** The receipt chosen in the list, as the host last described it, or null when it is not shown any more. */
  function findReceipt(snapshot, items, ref) {
    if (ref === null) {
      return null;
    }
    var known = [snapshot.lastReceipt, snapshot.receiptToCheck].concat(items);
    for (var i = 0; i < known.length; i += 1) {
      if (known[i] !== null && known[i].ref === ref) {
        return known[i];
      }
    }
    return null;
  }

  /** The settings with one part of the receipt shown or not, in the host's order. */
  function withReceiptField(settings, name, shown) {
    return withReceipt(settings, {
      shown: RECEIPT_FIELDS.filter(function (f) { return f === name ? shown : settings.shown.indexOf(f) >= 0; })
    });
  }

  /** Another language also changes the message at the end, unless the restaurant wrote its own. */
  function withReceiptLanguage(settings, language, defaultFooters) {
    var isDefault = settings.footerText === '' || Object.keys(defaultFooters).some(function (key) {
      return defaultFooters[key] === settings.footerText;
    });
    return withReceipt(settings, {
      language: language,
      footerText: isDefault && isString(defaultFooters[language]) ? defaultFooters[language] : settings.footerText
    });
  }

  /** One line without what no command accepts: control characters, as pasted from a PDF, and halves of a character. */
  function oneLine(text) {
    return text.replace(/[\s\p{Cc}\p{Cs}]+/gu, ' ').trim();
  }

  /** The two texts as the host accepts them: one line, and at most the footer's own lines. */
  function withReceiptTexts(settings, header, footer) {
    return withReceipt(settings, {
      headerText: oneLine(header).slice(0, RECEIPT_TEXT_LIMITS.header),
      footerText: footer.split(/\r?\n/)
        .map(oneLine)
        .filter(function (line) { return line !== ''; })
        .join('\n').slice(0, RECEIPT_TEXT_LIMITS.footer)
    });
  }

  function withReceipt(settings, changes) {
    var next = {};
    ['version', 'shown', 'language', 'headerText', 'footerText', 'textSize'].forEach(function (key) {
      next[key] = Object.prototype.hasOwnProperty.call(changes, key) ? changes[key] : settings[key];
    });
    return next;
  }

  function sameReceiptTexts(a, b) {
    return a.headerText === b.headerText && a.footerText === b.footerText;
  }

  function button(id, label, options) {
    var o = options || {};
    return {
      id: id,
      label: label,
      primary: o.primary === true,
      quiet: o.quiet === true,
      command: o.command || null,
      action: o.action || null
    };
  }

  // What the host's step does: a command (with the host flag that allows it) or a place in Settings.
  var PRINTING_STEPS = {
    start: { command: 'engine.start', action: 'start' },
    connect: { command: 'connection.openSetup' },
    reconnect: { command: 'connection.openSetup' },
    retry: { command: 'connection.test', action: 'checkConnection' },
    testModeOff: { command: 'settings.save' },
    choosePrinter: {},
    showUpdate: {}
  };

  /**
   * Everything under and on the printer: a receipt with what can be done about it, or the host's message with its one
   * step. `chosen` is the ref picked in the list (null shows what the printer shows on its own); `confirming` is the ref
   * whose reprint waits for a yes.
   */
  function nowView(snapshot, items, chosen, confirming) {
    var own = receiptInPrinter(snapshot);
    var picked = findReceipt(snapshot, items, chosen);
    if (picked === null || sameReceipt(picked, own)) {
      picked = null;
    }
    var receipt = picked || own;
    if (receipt === null) {
      var step = snapshot.printing.action;
      return {
        receipt: null,
        picked: false,
        edge: snapshot.printing.paperEdge,
        heading: '',
        status: '',
        tone: '',
        message: snapshot.printing.message || '',
        buttons: step === null ? [] : [button(step.id, step.label, {
          primary: step.primary,
          command: PRINTING_STEPS[step.id].command,
          action: PRINTING_STEPS[step.id].action
        })]
      };
    }

    var isLast = sameReceipt(receipt, snapshot.lastReceipt);
    var buttons = [];
    var message = receipt.detail || '';
    if (receipt.canReprint && confirming === receipt.ref) {
      message = text(snapshot, 'Shell.History.ConfirmReprint');
      buttons.push(button('cancelReprint', text(snapshot, 'Shell.Action.Cancel')));
      buttons.push(button('confirmReprint', text(snapshot, 'Shell.Action.Print'), { primary: true, command: 'history.reprint' }));
    } else {
      if (picked !== null) {
        // The way back says where it leads: to the latest receipt, or just back to a message or a receipt to check.
        var toLast = own !== null && sameReceipt(own, snapshot.lastReceipt) && !own.canResolve;
        buttons.push(button('back', text(snapshot, toLast ? 'Shell.Receipts.BackToLast' : 'Shell.Receipts.Back'), { quiet: true }));
      }
      if (receipt.canResolve) {
        buttons.push(button('notPrinted', text(snapshot, 'Shell.History.NotPrinted'), { command: 'history.resolve' }));
        buttons.push(button('printed', text(snapshot, 'Shell.History.Printed'), { command: 'history.resolve' }));
      } else if (receipt.canReprint) {
        buttons.push(button('reprint', text(snapshot, 'Shell.Action.Reprint'), { command: 'history.reprint' }));
      }
    }

    return {
      receipt: receipt,
      picked: picked !== null,
      edge: false,
      // The time on the paper is today's unless the heading names another day.
      heading: (receipt.canResolve
        ? text(snapshot, 'JobStatus.Uncertain')
        : text(snapshot, isLast ? 'Shell.Receipts.Last' : 'Shell.Receipts.Chosen')) + (receipt.today ? '' : ' · ' + receipt.day.split(' · ')[0]),
      status: receipt.canResolve ? text(snapshot, 'Shell.Receipts.DidItPrint') : receipt.statusLabel,
      tone: receiptTone(receipt.status),
      message: message,
      buttons: buttons
    };
  }

  /** Colour only where the user has to look; the words always say the same. */
  function receiptTone(status) {
    return { failed: 'danger', uncertain: 'attention', pending: 'attention', unreported: 'attention' }[status] || '';
  }

  /** The row's third column: the platform's codes, or what is wrong with the receipt. */
  function rowText(receipt) {
    return receipt.status === 'printed' ? receipt.codes : receipt.statusLabel;
  }

  /** The file of the platform's logo, or null for a platform the app has no logo for: its name is shown then. */
  function platformLogo(receipt) {
    return receipt.logo === null ? null : PLATFORM_LOGOS[receipt.logo];
  }

  // The host joins the platform's codes with this.
  var CODE_SEPARATOR = ' · ';

  /** The large text on the paper: the restaurant's own number, or the platform's first code for an order without one. */
  function mainCode(receipt) {
    return receipt.number !== '' ? receipt.number : receipt.codes.split(CODE_SEPARATOR)[0];
  }

  /** The codes under the platform's name: those that are not already the large text. */
  function otherCodes(receipt) {
    return receipt.number !== '' ? receipt.codes : receipt.codes.split(CODE_SEPARATOR).slice(1).join(CODE_SEPARATOR);
  }

  /** How large that text can be and still fit beside the time. */
  function mainCodeSize(receipt) {
    var length = mainCode(receipt).length;
    if (length <= 3) {
      return 'xl';
    }
    if (length <= 4) {
      return 'l';
    }
    return length <= 6 ? 'm' : 's';
  }

  /** What a row says to assistive technology: everything on it, in reading order, with its status always in words. */
  function rowLabel(receipt) {
    return [receipt.number, receipt.platform, receipt.codes, receipt.statusLabel, receipt.time]
      .filter(function (part) { return part !== ''; })
      .join(', ');
  }

  /**
   * The rows under their day headings, newest first. A heading is the day's name, then what is less important: the date
   * of yesterday and the number of all receipts of that day, shown or not.
   */
  function dayGroups(history) {
    var groups = [];
    history.items.forEach(function (item) {
      if (groups.length === 0 || groups[groups.length - 1].day !== item.day) {
        var parts = item.day.split(' · ');
        var known = history.days.filter(function (d) { return d.day === item.day; });
        groups.push({
          day: item.day,
          name: parts[0],
          note: parts.slice(1).concat(known.map(function (d) { return d.countLabel; })).join(' · '),
          items: []
        });
      }
      groups[groups.length - 1].items.push(item);
    });
    return groups;
  }

  /** Where the arrow keys lead in the list. Returns -1 for other keys and past either end. */
  function nextRowIndex(index, key, count) {
    var next = { ArrowDown: index + 1, ArrowUp: index - 1, Home: 0, End: count - 1 }[key];
    return next === undefined || next < 0 || next >= count ? -1 : next;
  }

  /**
   * The step of the first setup to show, or null for the app itself. The host's state decides; `shown` is the step on the
   * page now. A printer is saved as soon as it is chosen, so that step stays until the user finishes it (test receipt,
   * automatic cutting, another choice). Anything that needs the printer's own message ends it.
   */
  function setupStep(snapshot, shown) {
    var state = snapshot.printing.state;
    if (state === 'notConnected') {
      return 'connect';
    }
    if (state === 'printerNotChosen') {
      return 'printer';
    }
    return shown === 'printer' && ['reconnect', 'disabled', 'updating', 'service'].indexOf(state) < 0 ? 'printer' : null;
  }

  /** What keeps the printer step from working, in the words of the printer row in Settings, or an empty text. */
  function setupPrinterProblem(snapshot) {
    var help = printerHelp(snapshot, false);
    return help.tone === 'warning' ? help.text : '';
  }

  /** Whether the printer step can be finished: a printer is saved. */
  function setupCanFinish(snapshot) {
    return snapshot.printing.state !== 'printerNotChosen' && snapshot.printer.name !== null;
  }

  /** The label of the button that opens the native connection dialog, matching what the dialog will do. */
  function setupLabelKey(snapshot) {
    if (snapshot.connection.state === 'notConfigured') {
      return 'Shell.Action.Connect';
    }
    return flag(snapshot, 'actions', 'reconnect') ? 'Shell.Action.Reconnect' : 'Shell.Action.ChangeConnection';
  }

  /** The line under the receipt printer: the most useful thing to know about the choice. */
  function printerHelp(snapshot, refreshing) {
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

  /**
   * What to announce when the printer changes: what is happening and what to do, or a receipt that waits for a check.
   * A periodic refresh and each new receipt say nothing.
   */
  function printingAnnouncement(previous, next) {
    var p = next.printing;
    if (!previous || previous.culture !== next.culture || previous.printing.state !== p.state || previous.printing.title !== p.title
        || (p.state !== 'on' && previous.printing.message !== p.message)) {
      return sentences([p.title, p.message]);
    }
    if (next.receiptToCheck !== null && !sameReceipt(previous.receiptToCheck, next.receiptToCheck)) {
      return sentences([text(next, 'JobStatus.Uncertain') + ': ' + mainCode(next.receiptToCheck), text(next, 'Shell.Receipts.DidItPrint')]);
    }
    return null;
  }

  function sentences(parts) {
    return parts
      .filter(function (part) { return isString(part) && part !== ''; })
      // A text that already ends its sentence gets no second full stop.
      .map(function (part) { return /[.…?!؟]$/.test(part) ? part : part + '.'; })
      .join(' ');
  }

  /** The list is read again only when a receipt changed (or the day, or the language), not on every snapshot. */
  function receiptsChanged(previous, next) {
    return !previous || previous.receiptsVersion !== next.receiptsVersion || previous.culture !== next.culture;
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

  return {
    VERSION: VERSION,
    COMMANDS: Object.keys(COMMANDS),
    CONNECTION_STATES: CONNECTION_STATES.slice(),
    UPDATE_STAGES: UPDATE_STAGES.slice(),
    UPDATE_FAILURES: UPDATE_FAILURES.slice(),
    PRINTING_STATES: PRINTING_STATES.slice(),
    PRINTING_TONES: PRINTING_TONES.slice(),
    PRINTING_ACTIONS: PRINTING_ACTIONS.slice(),
    RECEIPT_STATUSES: RECEIPT_STATUSES.slice(),
    RECEIPT_FORMS: RECEIPT_FORMS.slice(),
    TABS: TABS.slice(),
    readHostMessage: readHostMessage,
    createCommand: createCommand,
    newRequestId: newRequestId,
    withReceipt: withReceipt,
    withReceiptField: withReceiptField,
    withReceiptLanguage: withReceiptLanguage,
    withReceiptTexts: withReceiptTexts,
    sameReceiptTexts: sameReceiptTexts,
    receiptArrived: receiptArrived,
    pictureColours: pictureColours,
    firstDifference: firstDifference,
    pictureChange: pictureChange,
    previewFollows: previewFollows,
    samePreview: samePreview,
    nowView: nowView,
    receiptTone: receiptTone,
    rowText: rowText,
    platformLogo: platformLogo,
    rowLabel: rowLabel,
    mainCode: mainCode,
    otherCodes: otherCodes,
    mainCodeSize: mainCodeSize,
    dayGroups: dayGroups,
    nextRowIndex: nextRowIndex,
    setupLabelKey: setupLabelKey,
    setupStep: setupStep,
    setupPrinterProblem: setupPrinterProblem,
    setupCanFinish: setupCanFinish,
    printerHelp: printerHelp,
    savedPrinterMissing: savedPrinterMissing,
    printerListHelp: printerListHelp,
    savedIntervals: savedIntervals,
    sameIntervals: sameIntervals,
    invalidIntervals: invalidIntervals,
    operationalPayload: operationalPayload,
    printingAnnouncement: printingAnnouncement,
    receiptsChanged: receiptsChanged,
    nextTabIndex: nextTabIndex,
    outcomeTone: outcomeTone,
    hostBusy: hostBusy,
    updateControl: updateControl,
    updateButtons: updateButtons,
    updateStartLabelKey: updateStartLabelKey,
    updateCheckLabelKey: updateCheckLabelKey,
    updateTone: updateTone,
    updateAnnouncement: updateAnnouncement,
    flag: flag,
    text: text
  };
});
