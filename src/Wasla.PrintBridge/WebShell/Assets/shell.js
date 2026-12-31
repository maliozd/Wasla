/*
 * Wasla Print Bridge desktop app: DOM wiring. Renders host messages with textContent only and sends
 * allowlisted commands. Nothing is stored in localStorage, sessionStorage or cookies. A command button is
 * held only until the host answers its own request; busy, success and failure always come from the host.
 */
(function () {
  'use strict';

  var model = window.WaslaPrintBridgeShell;
  var webview = window.chrome && window.chrome.webview;
  if (!model || !webview) {
    return;
  }

  var TOAST_MS = 6000;
  // How long "Saved" stays beside a change in the receipt settings, and its distance from the text in pixels.
  var SAVED_MARK_MS = 3000;
  var SAVED_MARK_GAP = 8;
  var MAX_CONTENTS = 100;
  var SEARCH_DEBOUNCE_MS = 300;
  // The next receipts are read when the end of the list is this close to the visible part.
  var LOAD_AHEAD_PX = 320;
  // An answer about a receipt counts only when the user has seen it: a second click never answers for the next one.
  var ANSWER_DELAY_MS = 500;
  // Arrow keys on a closed list choose every printer they pass; only the one the user stops at is saved.
  var PRINTER_SAVE_DELAY_MS = 400;
  var BUSY_FOR_COMMAND = {
    'engine.start': 'engine',
    'engine.stop': 'engine',
    'connection.test': 'connectionTest',
    'connection.openSetup': 'connectionSetup',
    'connection.reset': 'connectionReset',
    'printers.refresh': 'printersRefresh',
    'printer.save': 'printerSave',
    'printer.testPrint': 'testPrint',
    'history.reprint': 'reprint',
    'history.resolve': 'reprint',
    'settings.save': 'settingsSave',
    'theme.save': 'themeSave',
    'update.check': 'updateCheck',
    'update.start': 'updateStart',
    'update.cancel': 'updateCancel'
  };
  var OPS_INPUTS = { idle: 'ops-idle', busy: 'ops-busy', error: 'ops-error' };
  var AUTO_CUT_INPUTS = ['printer-auto-cut', 'setup-auto-cut'];
  var PREVIEW_LINES = { '80mm': 'Shell.ReceiptPreview.Wide', '58mm': 'Shell.ReceiptPreview.Narrow', text: 'Shell.ReceiptPreview.Text' };
  var PREVIEW_GAP = 16;        // free room around the sample receipt, in px as in shell.css
  var PREVIEW_LEAST = 192;     // it is never lower than that
  var RECEIPT_FORM_SELECTS = ['printer-receipt-form', 'setup-receipt-form'];
  var RECEIPT_FORM_TEXTS = { '80mm': 'Shell.Printer.ReceiptForm.Wide', '58mm': 'Shell.Printer.ReceiptForm.Narrow', text: 'Shell.Printer.ReceiptForm.Text' };
  var UPDATE_BUTTONS = { check: 'update-check', start: 'update-start', cancel: 'update-cancel' };

  var lastSequence = 0;
  var current = null;
  var activeTab = 'receipts';
  var setupRefreshed = false;  // the user asked for the printers again: the one wanted is not in the list
  var setup = null;            // the step of the first setup in the place of the receipts ('connect', 'printer'), or null
  var languageRequestPending = false;
  var pending = {};           // busy group -> request id awaiting the host's answer
  var quiet = {};              // request id -> true: the page's own refresh, answered without a message
  var printerWanted = null;    // the printer choice on its way to the host, { name, cut, form }; null shows the saved one
  var printerSent = null;      // the part of it the running request carries
  var printerJustSaved = null; // the printer the host confirmed while Settings is open
  var printerPlaces = [];      // where the last printer choice is seen as saved
  var themeSent = null;        // the choice the running request carries
  var themeWanted = null;      // the light or dark choice on its way to the host; null shows the saved one
  var testModeWanted = null;   // the test mode on its way to the host; null shows the saved one
  var opsDraft = null;         // the user's unsaved check intervals; null shows the saved values
  // The receipt list: `page` is the last block to include, so the same query also refreshes what is shown.
  var list = { page: 0, search: '', requestId: null, history: null };
  var chosen = null;           // the ref of the receipt picked in the list; null shows what the printer shows on its own
  var confirming = null;       // the ref whose reprint waits for a yes
  var onPaper = { ref: null, since: 0 }; // the receipt on the paper and when it got there
  // What the receipts say (WAS-362), kept while the page is open. A receipt whose content could not be read is asked for
  // again when it is chosen again or the connection changes.
  var contents = { byRef: {}, missing: {}, requestId: null, height: 0 };
  var paintings = {};          // what is on each canvas, by its id
  // The receipt settings (WAS-363): what the server has, what the user wants to have there, and unsaved texts.
  var receiptSettings = { saved: null, wanted: null, sent: null, texts: null, places: [], defaultFooters: {}, requestId: null, message: '' };
  // The sample receipt (WAS-396): what was asked for last and what is shown, each with the settings it is made of.
  var preview = { requestId: null, asked: null, shown: null };
  var toastTimer = null;
  var savedMark = { places: [], timer: null };
  var searchTimer = null;
  var printerTimer = null;

  function byId(id) {
    return document.getElementById(id);
  }

  function setText(element, value) {
    if (element.textContent !== value) {
      element.textContent = value;
    }
  }

  function send(type, payload) {
    webview.postMessage(model.createCommand(type, payload));
  }

  function sendTracked(type, extra) {
    var requestId = model.newRequestId();
    var group = BUSY_FOR_COMMAND[type];
    if (group) {
      pending[group] = requestId;
    }
    var payload = { requestId: requestId };
    Object.keys(extra || {}).forEach(function (key) { payload[key] = extra[key]; });
    send(type, payload);
    if (group) {
      // Safety net only: the host answers within its 30 s operation timeout.
      setTimeout(function () {
        if (pending[group] === requestId) {
          delete pending[group];
          forgetChoice(type);
          renderButtons();
        }
      }, 45000);
    }
    renderButtons();
    return requestId;
  }

  /** A choice the host did not save is taken back: the control shows the saved value again. */
  function forgetChoice(type) {
    if (type === 'printer.save') {
      printerWanted = null;
      printerSent = null;
      renderPrinter(current);
    } else if (type === 'settings.save') {
      testModeWanted = null;
      renderOperational(current);
    } else if (type === 'theme.save') {
      themeWanted = null;
      renderTheme(current);
    }
  }

  function isBusy(group) {
    return Boolean(pending[group]) || model.hostBusy(current, group);
  }

  // ---- rendering ---------------------------------------------------------------------------------------

  function renderStrings(snapshot) {
    var nodes = document.querySelectorAll('[data-i18n]');
    for (var i = 0; i < nodes.length; i += 1) {
      setText(nodes[i], model.text(snapshot, nodes[i].getAttribute('data-i18n')));
    }
    var labelled = document.querySelectorAll('[data-i18n-label]');
    for (var j = 0; j < labelled.length; j += 1) {
      labelled[j].setAttribute('aria-label', model.text(snapshot, labelled[j].getAttribute('data-i18n-label')));
    }
    var placeholders = document.querySelectorAll('[data-i18n-placeholder]');
    for (var k = 0; k < placeholders.length; k += 1) {
      placeholders[k].setAttribute('placeholder', model.text(snapshot, placeholders[k].getAttribute('data-i18n-placeholder')));
    }
    document.title = model.text(snapshot, 'Common.AppTitle');
  }

  function fillOptions(select, entries, signature) {
    if (select.getAttribute('data-signature') === signature) {
      return;
    }
    while (select.firstChild) {
      select.removeChild(select.firstChild);
    }
    entries.forEach(function (entry) {
      var option = document.createElement('option');
      option.value = entry.value;
      option.textContent = entry.label;
      if (entry.lang) {
        option.lang = entry.lang;
      }
      select.appendChild(option);
    });
    select.setAttribute('data-signature', signature);
  }

  function renderLanguages(snapshot) {
    var entries = snapshot.languages.map(function (l) { return { value: l.culture, label: l.nativeName, lang: l.culture }; });
    var signature = entries.map(function (e) { return e.value + '=' + e.label; }).join('|');
    var select = byId('settings-language');
    fillOptions(select, entries, signature);
    select.value = snapshot.culture;
    select.removeAttribute('aria-busy');
    languageRequestPending = false;
  }

  function renderTheme(snapshot) {
    byId('settings-theme').value = themeWanted !== null ? themeWanted : snapshot.theme;
  }

  /** Sends the newest choice; one made while a save runs follows its answer. */
  function saveTheme() {
    if (themeWanted !== null && !pending.themeSave) {
      themeSent = themeWanted;
      sendTracked('theme.save', { theme: themeWanted });
    }
  }

  function onThemeAnswered(succeeded) {
    if (succeeded && themeWanted !== themeSent) {
      saveTheme();
      return;
    }
    // The host's snapshot with the saved value follows a success; after a failure the saved one is shown again.
    themeWanted = null;
    if (!succeeded) {
      renderTheme(current);
    }
  }

  // ---- the printer and the receipt in it -----------------------------------------------------------------

  function renderPrinting(snapshot) {
    var p = snapshot.printing;
    byId('printing').setAttribute('data-tone', p.tone);
    byId('printing').setAttribute('data-state', p.state);
    setText(byId('printing-title'), p.title);
    setText(byId('printing-line'), p.line || '');
    byId('printing-line').hidden = p.line === null;
    byId('tool-test').hidden = !p.showTest;
    byId('tool-stop').hidden = !p.showStop;
    byId('tools').hidden = !p.showTest && !p.showStop;
    if (byId('tools').hidden) {
      setToolsOpen(false);
    }
  }

  function setToolsOpen(open) {
    byId('tools-toggle').setAttribute('aria-expanded', open ? 'true' : 'false');
    byId('tools-menu').hidden = !open;
  }

  function toolItems() {
    return Array.prototype.slice.call(document.querySelectorAll('#tools-menu [role="menuitem"]:not([hidden])'));
  }

  function wireTools() {
    var toggle = byId('tools-toggle');
    var menu = byId('tools-menu');
    toggle.addEventListener('click', function () {
      setToolsOpen(menu.hidden);
      if (!menu.hidden) {
        toolItems()[0].focus();
      }
    });
    menu.addEventListener('click', function (event) {
      var item = event.target.closest('[role="menuitem"]');
      if (item && item.getAttribute('aria-disabled') !== 'true') {
        toggle.focus();
        setToolsOpen(false);
      }
    }, true); // Before the item's own command, which marks it busy.
    byId('tools').addEventListener('keydown', function (event) {
      if (menu.hidden) {
        return;
      }
      var items = toolItems();
      var next = model.nextRowIndex(items.indexOf(document.activeElement), event.key, items.length);
      if (event.key === 'Escape') {
        // Only the menu closes; the receipt on the paper stays.
        event.stopPropagation();
        toggle.focus();
        setToolsOpen(false);
      } else if (next >= 0) {
        event.preventDefault();
        items[next].focus();
      }
    });
    byId('tools').addEventListener('focusout', function (event) {
      if (!byId('tools').contains(event.relatedTarget)) {
        setToolsOpen(false);
      }
    });
  }

  /** The new receipt slides out of the printer. Not while nobody sees it: it would play when the window comes back. */
  function showArrival(previous, snapshot) {
    var paper = byId('paper');
    if (activeTab !== 'receipts' || document.visibilityState !== 'visible'
      || !model.receiptArrived(previous, snapshot, currentView().receipt)) {
      return;
    }
    paper.removeAttribute('data-arriving');
    // Reading a size makes the browser start the movement again when one receipt follows another.
    paper.getBoundingClientRect();
    paper.setAttribute('data-arriving', 'true');
  }

  function currentView() {
    return model.nowView(current, list.history === null ? [] : list.history.items, chosen, confirming);
  }

  /** The paper, the text and the buttons under it, and the row of the receipt on the paper. */
  function renderNow() {
    if (!current) {
      return;
    }
    var view = currentView();
    if (!view.picked && confirming === null) {
      chosen = null;
    }
    var receipt = view.receipt;
    if (onPaper.ref !== (receipt === null ? null : receipt.ref)) {
      onPaper = { ref: receipt === null ? null : receipt.ref, since: Date.now() };
    }
    byId('paper-edge').hidden = !view.edge;
    byId('paper').hidden = receipt === null;
    if (receipt !== null) {
      byId('paper').setAttribute('data-tone', view.tone);
      setText(byId('paper-heading'), view.heading);
      setText(byId('paper-status-heading'), view.heading + ' · ');
      setText(byId('paper-number'), model.mainCode(receipt));
      byId('paper-number').setAttribute('data-size', model.mainCodeSize(receipt));
      setText(byId('paper-time'), receipt.time);
      setText(byId('paper-platform'), receipt.platform);
      setText(byId('paper-codes-text'), model.otherCodes(receipt));
      byId('paper-codes').hidden = model.otherCodes(receipt) === '';
      setText(byId('paper-status'), view.status);
      renderContent(receipt.ref);
    }
    setText(byId('now-message'), view.message);
    byId('now-message').hidden = view.message === '';
    renderNowButtons(view);
    markRow(receipt === null ? null : receipt.ref);
  }

  /**
   * The receipt on the paper, drawn or as text. While it is read the paper keeps its height, so the buttons under it do not
   * jump when the user goes through the list; without it the paper shows the number, the platform and the codes.
   */
  function renderContent(ref) {
    var known = Object.prototype.hasOwnProperty.call(contents.byRef, ref);
    var loading = !known && contents.missing[ref] !== true;
    var element = byId('paper-text');
    var reserve = loading && contents.height > 0;
    if (known && element.getAttribute('data-ref') !== ref) {
      element.scrollTop = 0;
    }
    element.setAttribute('data-ref', known ? ref : '');
    element.setAttribute('data-loading', loading ? 'true' : 'false');
    renderReceiptCopy(byId('paper-picture'), byId('paper-words'), known ? contents.byRef[ref].text : '', known ? contents.byRef[ref].picture : null);
    element.style.height = reserve ? contents.height + 'px' : '';
    element.hidden = !known && !reserve;
    byId('paper').setAttribute('data-content', known || reserve ? 'true' : 'false');
    if (known) {
      contents.height = element.scrollHeight;
    } else if (loading) {
      loadContent(ref);
    } else {
      contents.height = 0;
    }
  }

  /**
   * The drawn receipt over its words, which stay there for screen readers, or the words alone. Painted on a canvas, because
   * the page may load no image but its own files; in the text's colour, so also in the dark.
   */
  function renderReceiptCopy(canvas, words, text, picture) {
    setText(words, text);
    words.classList.toggle('pb-visually-hidden', picture !== null);
    canvas.hidden = picture === null;
    var colour = window.getComputedStyle(words).color;
    var painted = paintings[canvas.id];
    if (picture === null || (painted && painted.picture === picture && painted.colour === colour)) {
      return;
    }
    paintings[canvas.id] = { picture: picture, colour: colour };
    canvas.width = picture.width;
    canvas.height = picture.height;
    var bytes = Uint8Array.from(atob(picture.dots), function (c) { return c.charCodeAt(0); });
    canvas.getContext('2d').putImageData(
      new ImageData(model.pictureColours(picture, bytes, colour.match(/\d+/g).map(Number)), picture.width, picture.height), 0, 0);
  }

  /** One request at a time; the answer then asks for the receipt that is on the paper by that time. */
  function loadContent(ref) {
    if (contents.requestId !== null) {
      return;
    }
    contents.requestId = model.newRequestId();
    send('receipt.load', { requestId: contents.requestId, itemRef: ref });
  }

  function onContent(answer) {
    if (answer.requestId !== contents.requestId) {
      return;
    }
    contents.requestId = null;
    if (answer.text === null) {
      contents.missing[answer.itemRef] = true;
    } else {
      if (Object.keys(contents.byRef).length >= MAX_CONTENTS) {
        contents.byRef = {};
      }
      contents.byRef[answer.itemRef] = { text: answer.text.replace(/\s+$/, ''), picture: answer.picture };
    }
    renderNow();
  }

  /** Rebuilds the buttons only when they change, and keeps keyboard focus on the same or the first button. */
  function renderNowButtons(view) {
    var container = byId('now-actions');
    var signature = view.buttons.map(function (b) { return b.id + '=' + b.label; }).join('|');
    if (container.getAttribute('data-signature') === signature) {
      return;
    }
    var focused = container.contains(document.activeElement) ? document.activeElement.getAttribute('data-now') : null;
    container.replaceChildren.apply(container, view.buttons.map(createNowButton));
    container.setAttribute('data-signature', signature);
    container.hidden = view.buttons.length === 0;
    if (focused !== null) {
      (container.querySelector('[data-now="' + focused + '"]') || container.querySelector('button:not(.pb-button--quiet)')
        || container.querySelector('button') || byId('printing-title')).focus({ preventScroll: true });
    }
  }

  function createNowButton(spec) {
    var button = document.createElement('button');
    button.type = 'button';
    button.className = 'pb-button' + (spec.primary ? ' pb-button--primary' : '') + (spec.quiet ? ' pb-button--quiet' : '');
    button.textContent = spec.label;
    button.setAttribute('data-now', spec.id);
    if (spec.command) {
      button.setAttribute('data-command', spec.command);
      button.setAttribute('data-busy', BUSY_FOR_COMMAND[spec.command]);
    }
    if (spec.action) {
      button.setAttribute('data-action', spec.action);
    }
    button.addEventListener('click', function () {
      if (button.getAttribute('aria-disabled') === 'true') {
        return;
      }
      runNowAction(spec);
    });
    return button;
  }

  function focusNowButton(id) {
    var button = document.querySelector('#now-actions [data-now="' + id + '"]');
    if (button) {
      button.focus();
    }
  }

  function runNowAction(spec) {
    var receipt = currentView().receipt;
    switch (spec.id) {
      case 'back':
        choose(null);
        focusList();
        break;
      case 'reprint':
        // It stays on the paper until the user answers, also when a new receipt comes in meanwhile.
        chosen = receipt.ref;
        confirming = receipt.ref;
        renderNow();
        renderButtons();
        focusNowButton('confirmReprint');
        break;
      case 'cancelReprint':
        confirming = null;
        renderNow();
        renderButtons();
        focusNowButton('reprint');
        break;
      case 'confirmReprint':
        confirming = null;
        renderNow();
        sendTracked('history.reprint', { itemRef: receipt.ref });
        focusNowButton('reprint');
        break;
      case 'printed':
      case 'notPrinted':
        if (Date.now() - onPaper.since < ANSWER_DELAY_MS) {
          return;
        }
        // WAS-61: the user looked at the printer. Nothing is printed from here; the answer is only reported.
        sendTracked('history.resolve', { itemRef: receipt.ref, printed: spec.id === 'printed' });
        break;
      case 'choosePrinter':
        activateTab('settings', false);
        byId('printer-select').focus();
        break;
      case 'showUpdate':
        activateTab('settings', false);
        byId('update-title').scrollIntoView({ block: 'center' });
        byId('update-title').focus({ preventScroll: true });
        break;
      case 'testModeOff':
        testModeWanted = false;
        sendTracked('settings.save', model.operationalPayload(false, model.savedIntervals(current)));
        break;
      default:
        sendTracked(spec.command);
    }
  }

  function renderHelp(element, help) {
    setText(element, help.text);
    if (help.tone) {
      element.setAttribute('data-tone', help.tone);
    } else {
      element.removeAttribute('data-tone');
    }
  }

  function renderSwitchState(id, on) {
    var state = byId(id);
    state.setAttribute('data-on', on ? 'true' : 'false');
    setText(state, model.text(current, on ? 'Shell.Settings.On' : 'Shell.Settings.Off'));
  }

  function renderPrinter(snapshot) {
    var select = byId('printer-select');
    var saved = snapshot.printer.name;
    var entries = [{ value: '', label: model.text(snapshot, 'Shell.Printer.Placeholder') }];
    snapshot.printer.installed.forEach(function (name) { entries.push({ value: name, label: name }); });
    if (saved !== null && snapshot.printer.installed.indexOf(saved) < 0) {
      // Listed even when Windows does not report it, so the list never shows another printer as the saved one.
      entries.push({ value: saved, label: saved });
    }
    fillOptions(select, entries, entries.map(function (e) { return e.value; }).join('|') + '#' + entries[0].label);
    select.value = printerWanted !== null ? printerWanted.name : (saved || '');
    renderHelp(byId('printer-help'), model.printerHelp(snapshot, isBusy('printersRefresh')));
    byId('printer-scope').hidden = !model.printerListHelp(snapshot);
    byId('printers-refresh').hidden = !model.printerListHelp(snapshot);
    byId('printer-test').hidden = printerJustSaved === null || printerJustSaved !== saved || snapshot.dryRun;
    renderAutoCut(snapshot);
    renderReceiptForm(snapshot);
    renderPreview();
    renderSetupPrinters(snapshot);
  }

  /** The same choice as the list in Settings, with every printer in sight. */
  function renderSetupPrinters(snapshot) {
    var group = byId('setup-printers');
    var names = snapshot.printer.installed;
    var signature = JSON.stringify(names);
    if (group.getAttribute('data-signature') !== signature) {
      var focused = group.contains(document.activeElement) ? document.activeElement.value : null;
      group.replaceChildren.apply(group, names.map(createPrinterChoice));
      group.setAttribute('data-signature', signature);
      if (focused !== null) {
        (printerChoices().filter(function (c) { return c.value === focused; })[0] || printerChoices()[0] || byId('setup-title')).focus();
      }
    }
    var shown = printerWanted !== null ? printerWanted.name : snapshot.printer.name;
    printerChoices().forEach(function (choice) { choice.checked = choice.value === shown; });
    group.hidden = names.length === 0;
    // What is wrong with the choice; and where a missing printer may be, once the user has looked for it with Refresh.
    var problem = isBusy('printersRefresh') ? '' : model.setupPrinterProblem(snapshot);
    setText(byId('setup-printers-help'), problem);
    byId('setup-printers-help').hidden = problem === '';
    byId('setup-printers-note').hidden = problem === '' && !setupRefreshed;
    byId('setup-finish').setAttribute('data-enabled', model.setupCanFinish(snapshot) && printerWanted === null ? 'true' : 'false');
  }

  function printerChoices() {
    return Array.prototype.slice.call(document.querySelectorAll('#setup-printers input'));
  }

  function createPrinterChoice(name) {
    var label = document.createElement('label');
    var input = document.createElement('input');
    var text = document.createElement('bdi');
    label.className = 'pb-choice';
    input.type = 'radio';
    input.name = 'setup-printer';
    input.value = name;
    text.textContent = name;
    label.append(input, text);
    return label;
  }

  /**
   * Automatic cutting belongs to one printer queue: only the saved printer can show a saved choice, so choosing another
   * printer starts with it off and never carries the old queue's choice over.
   */
  function savedAutoCut(snapshot, printerName) {
    return printerName !== '' && printerName === snapshot.printer.name && snapshot.printer.autoCut === true;
  }

  // Like every control here it is never disabled (keyboard focus stays); without a printer it cannot be turned on.
  function renderAutoCut(snapshot) {
    var on = printerWanted !== null ? printerWanted.cut : savedAutoCut(snapshot, snapshot.printer.name || '');
    AUTO_CUT_INPUTS.forEach(function (id) {
      byId(id).checked = on;
      byId(id).setAttribute('aria-disabled', printerWanted === null && snapshot.printer.name === null ? 'true' : 'false');
    });
    renderSwitchState('printer-auto-cut-state', on);
  }

  /** Belongs to one printer queue too. Empty for a printer just chosen: the host asks its driver when it saves it. */
  function savedReceiptForm(snapshot, printerName) {
    return printerName !== '' && printerName === snapshot.printer.name ? snapshot.printer.receiptForm : '';
  }

  function shownReceiptForm(snapshot) {
    return printerWanted !== null ? (printerWanted.form || savedReceiptForm(snapshot, printerWanted.name)) : savedReceiptForm(snapshot, snapshot.printer.name || '');
  }

  function renderReceiptForm(snapshot) {
    var wanted = shownReceiptForm(snapshot);
    var entries = model.RECEIPT_FORMS.map(function (form) { return { value: form, label: model.text(snapshot, RECEIPT_FORM_TEXTS[form]) }; });
    RECEIPT_FORM_SELECTS.forEach(function (id) {
      fillOptions(byId(id), entries, entries.map(function (e) { return e.label; }).join('|'));
      byId(id).value = wanted;
      // Never disabled either: without a printer a choice is put back at once.
      byId(id).setAttribute('aria-disabled', printerWanted === null && snapshot.printer.name === null ? 'true' : 'false');
    });
  }

  function choosePrinter(name) {
    clearTimeout(printerTimer);
    // Another queue starts from its own saved choice (off unless it is the saved printer with cutting on).
    printerWanted = { name: name, cut: savedAutoCut(current, name), form: null };
    printerJustSaved = null;
    renderPrinter(current);
    renderButtons();
    printerTimer = setTimeout(savePrinter, PRINTER_SAVE_DELAY_MS);
  }

  /** Sends the newest printer choice, unless a save is running: its answer then sends what was chosen meanwhile. */
  function savePrinter() {
    clearTimeout(printerTimer);
    printerTimer = null;
    if (!current || printerWanted === null || pending.printerSave) {
      return;
    }
    if (printerWanted.name === current.printer.name && printerWanted.cut === savedAutoCut(current, printerWanted.name)
      && (printerWanted.form === null || printerWanted.form === savedReceiptForm(current, printerWanted.name))) {
      printerWanted = null;
      renderPrinter(current);
      return;
    }
    sendPrinter(printerWanted.name !== current.printer.name);
  }

  function sendPrinter(changesPrinter) {
    printerSent = { choice: printerWanted, changesPrinter: changesPrinter };
    sendTracked('printer.save', { name: printerWanted.name, autoCut: printerWanted.cut, receiptForm: printerWanted.form });
  }

  function onPrinterAnswered(succeeded) {
    var sent = printerSent;
    printerSent = null;
    if (sent && printerWanted !== null && printerWanted !== sent.choice) {
      // Chosen while the save was running. The snapshot shown may be older than that save, so it is not compared with it.
      clearTimeout(printerTimer);
      sendPrinter(sent.changesPrinter || printerWanted.name !== sent.choice.name);
      return;
    }
    if (!succeeded) {
      hideSavedMark();
      forgetChoice('printer.save');
      return;
    }
    if (sent && sent.changesPrinter) {
      printerJustSaved = sent.choice.name;
    }
    // The host's snapshot with the saved values follows its answer.
    printerWanted = null;
    if (activeTab === 'settings') {
      showSavedMark(printerPlaces);
    }
  }

  function renderSettings(snapshot) {
    setText(byId('connection-title'), snapshot.connection.title);
    setText(byId('connection-summary'), snapshot.connection.summary);
    var connect = byId('settings-open-setup');
    connect.setAttribute('data-i18n', model.setupLabelKey(snapshot));
    setText(connect, model.text(snapshot, model.setupLabelKey(snapshot)));
    renderOperational(snapshot);
    setText(byId('diagnostics-summary'), snapshot.diagnostics.summary);
    renderUpdate(snapshot);
  }

  // ---- receipt settings (WAS-363) ------------------------------------------------------------------------

  function setReceiptSettingsOpen(open) {
    hideSavedMark();
    byId('receipt-settings-toggle').setAttribute('aria-expanded', open ? 'true' : 'false');
    byId('receipt-settings-panel').hidden = !open;
    if (open) {
      loadReceiptSettings();
    }
  }

  /** Always from the server: they may have been changed in the web panel since the last look. */
  function loadReceiptSettings() {
    if (receiptSettings.requestId !== null) {
      return;
    }
    receiptSettings.message = '';
    receiptSettings.requestId = model.newRequestId();
    send('receiptSettings.load', { requestId: receiptSettings.requestId });
    renderReceiptSettings();
  }

  /** Sends what the user wants, unless a request is running: its answer then sends what was chosen meanwhile. */
  function saveReceiptSettings() {
    if (receiptSettings.requestId !== null || receiptSettings.wanted === null) {
      return;
    }
    receiptSettings.sent = receiptSettings.wanted;
    receiptSettings.requestId = model.newRequestId();
    var w = receiptSettings.wanted;
    send('receiptSettings.save', {
      requestId: receiptSettings.requestId,
      version: receiptSettings.saved.version,
      shown: w.shown,
      language: w.language,
      headerText: w.headerText,
      footerText: w.footerText,
      textSize: w.textSize
    });
    renderReceiptSettings();
  }

  /** @param at Where the change is seen as saved (showSavedMark). */
  function wantReceiptSettings(change, at) {
    receiptSettings.places = at;
    receiptSettings.wanted = change(receiptSettings.wanted || receiptSettings.saved);
    saveReceiptSettings();
    renderReceiptSettings();
  }

  function onReceiptSettings(answer) {
    if (answer.requestId !== receiptSettings.requestId) {
      return;
    }
    if (answer.outcome !== 'saved') {
      hideSavedMark();
    }
    var sent = receiptSettings.sent;
    receiptSettings.requestId = null;
    receiptSettings.sent = null;
    receiptSettings.defaultFooters = answer.defaultFooters;
    if (answer.settings !== null) {
      // The panel may have saved a text the page could not send back.
      receiptSettings.saved = model.withReceiptTexts(answer.settings, answer.settings.headerText, answer.settings.footerText);
    }
    if (answer.outcome === 'saved' && receiptSettings.wanted !== sent) {
      saveReceiptSettings();
      return;
    }
    if (sent !== null || answer.outcome === 'loaded') {
      // Saved, or not saved and taken back: the server's settings are shown again.
      receiptSettings.wanted = null;
    }
    if (answer.outcome === 'changed') {
      receiptSettings.texts = null;
    } else if ((answer.outcome === 'failed' || answer.outcome === 'unknown') && sent !== null && receiptSettings.texts === null) {
      // What the user typed is not lost with the save.
      receiptSettings.texts = { header: sent.headerText, footer: sent.footerText };
    }
    if (answer.outcome === 'unknown') {
      // What was read before may not be what the server has any more: the section says so and offers to read it again.
      receiptSettings.saved = null;
    }
    if (receiptSettings.texts !== null && receiptSettings.saved !== null
      && model.sameReceiptTexts(typedReceiptTexts(), receiptSettings.saved)) {
      receiptSettings.texts = null;
    }
    // Nothing to show yet: the section says why. Otherwise a message comes over the page, only not for "saved": that is seen
    // beside the change for a moment and read out once (owner, 2026-12-31).
    receiptSettings.message = receiptSettings.saved === null ? answer.message : '';
    renderReceiptSettings();
    if (receiptSettings.saved === null) {
      setText(byId('announcer'), answer.message);
    } else if (answer.outcome === 'saved') {
      setText(byId('announcer'), answer.message);
      showSavedMark(receiptSettings.places);
    } else if (answer.message !== '') {
      showToast(answer.message, 'error');
    }
  }

  /** Another restaurant has its own settings; and a section that could not read them tries again when Wasla is reached. */
  function followConnection(previous, snapshot) {
    var otherRestaurant = previous.connection.title !== snapshot.connection.title;
    if (otherRestaurant) {
      hideSavedMark();
      receiptSettings.saved = null;
      receiptSettings.wanted = null;
      receiptSettings.sent = null;
      receiptSettings.texts = null;
      receiptSettings.requestId = null;
    }
    var reached = previous.connection.state !== snapshot.connection.state && snapshot.connection.state === 'online';
    if ((otherRestaurant || reached) && receiptSettings.saved === null && !byId('receipt-settings-panel').hidden) {
      loadReceiptSettings();
    }
  }

  function typedReceiptTexts() {
    var t = receiptSettings.texts;
    return model.withReceiptTexts(receiptSettings.wanted || receiptSettings.saved, t.header, t.footer);
  }

  function renderReceiptSettings() {
    var shown = receiptSettings.wanted || receiptSettings.saved;
    var waiting = receiptSettings.requestId !== null;
    byId('receipt-settings-panel').setAttribute('aria-busy', waiting ? 'true' : 'false');
    byId('receipt-settings-state').hidden = shown !== null;
    byId('receipt-settings-form').hidden = shown === null;
    if (shown === null) {
      setText(byId('receipt-settings-message'), waiting ? model.text(current, 'Shell.ReceiptSettings.Loading') : receiptSettings.message);
      byId('receipt-settings-retry').hidden = waiting;
      return;
    }
    var boxes = document.querySelectorAll('[data-receipt-field]');
    for (var i = 0; i < boxes.length; i += 1) {
      boxes[i].checked = shown.shown.indexOf(boxes[i].getAttribute('data-receipt-field')) >= 0;
    }
    var languages = current.languages.map(function (l) { return { value: l.culture.slice(0, 2), label: l.nativeName, lang: l.culture }; });
    fillOptions(byId('receipt-language'), languages, languages.map(function (l) { return l.value; }).join('|'));
    byId('receipt-language').value = shown.language;
    byId('receipt-text-size').value = shown.textSize;
    // A picture has every letter; only the printer's own font may lack the Arabic ones.
    byId('receipt-language-help').hidden = shown.language !== 'ar' || current.printer.receiptForm !== 'text';
    var texts = receiptSettings.texts || { header: shown.headerText, footer: shown.footerText };
    [['receipt-header', texts.header], ['receipt-footer', texts.footer]].forEach(function (field) {
      if (byId(field[0]).value !== field[1]) {
        byId(field[0]).value = field[1];
      }
    });
    byId('receipt-texts-save').setAttribute('aria-disabled', receiptSettings.texts === null ? 'true' : 'false');
    renderPreview();
  }

  /** Behind a tick's own label or, where its column is too narrow, behind the title of its group or of the section. */
  function placesOfTick(box) {
    var label = box.nextElementSibling;
    var group = box.closest('.pb-check-group');
    return group
      ? [{ after: label, within: group }, { after: group.querySelector('.pb-check-title'), within: group }, { after: byId('receipt-settings-title') }]
      : [{ after: label }];
  }

  /** Behind the label of a list or a switch. */
  function placeOf(control) {
    return [{ after: document.querySelector('label[for="' + control.id + '"]') }];
  }

  function onReceiptTextsEdited() {
    receiptSettings.texts = { header: byId('receipt-header').value, footer: byId('receipt-footer').value };
    if (model.sameReceiptTexts(typedReceiptTexts(), receiptSettings.wanted || receiptSettings.saved)) {
      receiptSettings.texts = null;
    }
    byId('receipt-texts-save').setAttribute('aria-disabled', receiptSettings.texts === null ? 'true' : 'false');
    renderPreview();
  }

  // ---- the sample receipt (WAS-396) -----------------------------------------------------------------------

  /**
   * The sample receipt of the settings as the page shows them: also typed, also not saved yet. One request at a time; the
   * answer then asks for what is wanted by that time, so typing leaves no drawings behind and an old one replaces nothing.
   */
  function renderPreview() {
    var settings = receiptSettings.wanted || receiptSettings.saved;
    if (!current || settings === null) {
      return;
    }
    var wanted = receiptSettings.texts === null ? settings : typedReceiptTexts();
    wanted = {
      // Whose receipt it is, and the language of the invented order. A printer just chosen keeps the paper until the host knows its own.
      about: current.connection.title + '|' + current.culture,
      receiptForm: shownReceiptForm(current) || current.printer.receiptForm,
      shown: wanted.shown,
      language: wanted.language,
      headerText: wanted.headerText,
      footerText: wanted.footerText,
      textSize: wanted.textSize
    };
    document.querySelectorAll('[data-preview-line]').forEach(function (line) { setText(line, model.text(current, PREVIEW_LINES[wanted.receiptForm])); });
    if (byId('receipt-preview-box').getClientRects().length === 0) {
      // The section is closed, or the receipt is folded: nobody sees it.
      return;
    }
    fitPreview();
    if (preview.shown !== null) {
      renderReceiptCopy(byId('receipt-preview-picture'), byId('receipt-preview-words'), preview.shown.text, preview.shown.picture);
    }
    if (preview.requestId === null && (preview.asked === null || !model.samePreview(preview.asked, wanted))) {
      var requestId = model.newRequestId();
      send('receiptPreview.draw', Object.assign({ requestId: requestId }, wanted));
      // Only now is there an answer to wait for.
      preview.asked = wanted;
      preview.requestId = requestId;
    }
  }

  function onPreview(answer) {
    if (answer.requestId !== preview.requestId) {
      return;
    }
    var before = preview.shown;
    var failed = answer.text === null;
    preview.requestId = null;
    preview.shown = failed ? null : { made: preview.asked, text: answer.text.replace(/\s+$/, ''), picture: answer.picture };
    if (failed && byId('receipt-preview-message').hidden) {
      setText(byId('announcer'), model.text(current, 'Shell.ReceiptPreview.Failed'));
    }
    byId('receipt-preview-message').hidden = !failed;
    byId('receipt-preview-paper').hidden = failed;
    byId('receipt-preview-paper').setAttribute('data-form', preview.asked.receiptForm);
    renderPreview();
    if (before !== null && preview.shown !== null && model.previewFollows(before.made, preview.shown.made)) {
      showPreviewChange(before, preview.shown);
    }
  }

  /** Scrolls the sample receipt to what changed on it, unless that is in sight. Only the receipt moves, never the page. */
  function showPreviewChange(before, after) {
    var region = byId('receipt-preview-scroll');
    var picture = after.picture !== null;
    var place = picture ? model.pictureChange(before.picture, after.picture) : model.firstDifference(before.text, after.text);
    if (place === null || place === -1) {
      return;
    }
    var top;
    var height;
    if (picture) {
      var drawn = byId('receipt-preview-picture').getBoundingClientRect();
      top = drawn.top + place.top * drawn.height / after.picture.height;
      height = place.height * drawn.height / after.picture.height;
    } else {
      var words = byId('receipt-preview-words').firstChild;
      var letter = document.createRange();
      letter.setStart(words, Math.min(place, words.length - 1));
      letter.setEnd(words, letter.startOffset + 1);
      top = letter.getBoundingClientRect().top;
      height = letter.getBoundingClientRect().height;
    }
    var seen = region.getBoundingClientRect();
    height = Math.min(height, seen.height);
    if (top >= seen.top && top + height <= seen.bottom) {
      return;
    }
    // In the middle, so that what stands around it is seen too; at either end the receipt itself ends the way.
    region.scrollTop += top + height / 2 - (seen.top + seen.height / 2);
  }

  /**
   * Beside the settings the receipt takes the part of its column that is on the screen, so all of it can be scrolled to
   * wherever the page stands. In a narrow window it stands above them with a height of its own.
   */
  function fitPreview() {
    var box = byId('receipt-preview-box');
    if (byId('receipt-preview-toggle').getClientRects().length > 0) {
      box.style.maxBlockSize = '';
      return;
    }
    var page = byId('main').getBoundingClientRect();
    var column = byId('receipt-preview').getBoundingClientRect();
    var room = Math.min(page.bottom, column.bottom) - Math.max(page.top, column.top) - 2 * PREVIEW_GAP;
    box.style.maxBlockSize = Math.max(room, PREVIEW_LEAST) + 'px';
  }

  function wirePreview() {
    byId('receipt-preview-toggle').addEventListener('click', function (event) {
      var open = event.currentTarget.getAttribute('aria-expanded') !== 'true';
      event.currentTarget.setAttribute('aria-expanded', open ? 'true' : 'false');
      byId('receipt-preview').setAttribute('data-open', open ? 'true' : 'false');
      renderPreview();
    });
    byId('main').addEventListener('scroll', fitPreview, { passive: true });
    // Another size of the window or of the section, and the change between beside and above.
    var sizes = new ResizeObserver(renderPreview);
    sizes.observe(byId('main'));
    sizes.observe(byId('receipt-settings-form'));
    // The pictures have the colour of the text.
    window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', function () {
      if (current) {
        renderPreview();
        renderNow();
      }
    });
  }

  function wireReceiptSettings() {
    byId('receipt-settings-toggle').addEventListener('click', function (event) {
      if (current) {
        setReceiptSettingsOpen(event.currentTarget.getAttribute('aria-expanded') !== 'true');
      }
    });
    byId('receipt-settings-retry').addEventListener('click', loadReceiptSettings);
    document.querySelectorAll('[data-receipt-field]').forEach(function (box) {
      box.addEventListener('change', function () {
        wantReceiptSettings(function (settings) {
          return model.withReceiptField(settings, box.getAttribute('data-receipt-field'), box.checked);
        }, placesOfTick(box));
      });
    });
    byId('receipt-language').addEventListener('change', function (event) {
      wantReceiptSettings(function (settings) {
        return model.withReceiptLanguage(settings, event.target.value, receiptSettings.defaultFooters);
      }, placeOf(event.target));
    });
    byId('receipt-text-size').addEventListener('change', function (event) {
      wantReceiptSettings(function (settings) { return model.withReceipt(settings, { textSize: event.target.value }); }, placeOf(event.target));
    });
    byId('receipt-header').addEventListener('input', onReceiptTextsEdited);
    byId('receipt-footer').addEventListener('input', onReceiptTextsEdited);
    byId('receipt-texts-save').addEventListener('click', function (event) {
      if (event.currentTarget.getAttribute('aria-disabled') === 'true') {
        return;
      }
      var texts = receiptSettings.texts;
      receiptSettings.texts = null;
      wantReceiptSettings(function (settings) { return model.withReceiptTexts(settings, texts.header, texts.footer); }, [{ before: event.currentTarget }]);
    });
  }

  // ---- what was just saved -------------------------------------------------------------------------------

  /**
   * Shows "Saved" beside the last change in Settings, for a moment. One that is still seen moves there or stays.
   * @param places Where it may stand, the best place first.
   */
  function showSavedMark(places) {
    savedMark.places = places;
    setText(byId('saved-mark'), model.text(current, 'Shell.SavedMark'));
    byId('saved-mark').setAttribute('data-shown', 'true');
    clearTimeout(savedMark.timer);
    savedMark.timer = setTimeout(hideSavedMark, SAVED_MARK_MS);
    placeSavedMark();
  }

  function hideSavedMark() {
    clearTimeout(savedMark.timer);
    byId('saved-mark').removeAttribute('data-shown');
  }

  /**
   * Puts the mark behind the end of a text, at the first place with room for it, or before a button. Measured and not laid
   * out: in the flow it would move the page, and the labels are written anew with every snapshot. Again whenever the page
   * may have moved under it.
   */
  function placeSavedMark() {
    var mark = byId('saved-mark');
    if (!mark.hasAttribute('data-shown')) {
      return;
    }
    var places = savedMark.places.filter(function (place) { return (place.after || place.before).getClientRects().length > 0; });
    if (places.length === 0) {
      // Its section was closed or left before the answer came.
      hideSavedMark();
      return;
    }
    var page = byId('panel-settings').getBoundingClientRect();
    var rtl = document.documentElement.dir === 'rtl';
    function startOf(rect) { return rtl ? page.right - rect.right : rect.left - page.left; }
    function endOf(rect) { return startOf(rect) + rect.width; }
    places.some(function (place) {
      var line = place.before ? place.before.getBoundingClientRect() : lastLineOf(place.after);
      var start = place.before ? startOf(line) - SAVED_MARK_GAP - mark.offsetWidth : endOf(line) + SAVED_MARK_GAP;
      mark.style.insetInlineStart = start + 'px';
      mark.style.insetBlockStart = line.top + (line.height - mark.offsetHeight) / 2 - page.top + 'px';
      // The columns are three gaps apart: one of them stays free.
      return !place.within || start + mark.offsetWidth <= endOf(place.within.getBoundingClientRect()) + 2 * SAVED_MARK_GAP;
    });
  }

  /** The last line of a text. Words of two directions on it are two boxes, in the order they are read. */
  function lastLineOf(element) {
    var text = document.createRange();
    text.selectNodeContents(element);
    var boxes = Array.prototype.slice.call(text.getClientRects());
    var last = boxes[boxes.length - 1];
    var line = boxes.filter(function (box) { return Math.abs(box.top - last.top) < last.height / 2; });
    var left = Math.min.apply(null, line.map(function (box) { return box.left; }));
    var right = Math.max.apply(null, line.map(function (box) { return box.right; }));
    return { left: left, right: right, width: right - left, top: last.top, height: last.height };
  }

  function setAdvancedOpen(open) {
    byId('advanced-toggle').setAttribute('aria-expanded', open ? 'true' : 'false');
    byId('advanced-panel').hidden = !open;
  }

  // ---- updates (WAS-63) ----------------------------------------------------------------------------------

  /** The update row: host text and progress; the buttons follow in renderUpdateButtons. */
  function renderUpdate(snapshot) {
    var u = snapshot.update;
    byId('update-card').setAttribute('data-stage', u.stage);
    setText(byId('update-title-text'), u.title);
    setText(byId('update-detail'), u.detail);
    var tone = model.updateTone(u);
    var dot = byId('update-dot');
    dot.hidden = tone === null;
    dot.setAttribute('data-tone', tone || '');

    var downloading = u.stage === 'downloading' && u.downloadPercent !== null;
    var progress = byId('update-progress');
    progress.hidden = !downloading;
    byId('update-percent').hidden = !downloading;
    if (downloading) {
      progress.value = u.downloadPercent;
      progress.setAttribute('aria-valuetext', u.progress || '');
      setText(byId('update-percent'), u.progress || '');
    }

    [['start', model.updateStartLabelKey(snapshot)], ['check', model.updateCheckLabelKey(snapshot)]].forEach(function (label) {
      var button = byId(UPDATE_BUTTONS[label[0]]);
      button.setAttribute('data-i18n', label[1]);
      setText(button, model.text(snapshot, label[1]));
    });
  }

  /**
   * Shows only the update buttons the host offers (plus one whose request is still running) and keeps keyboard focus in
   * the row when the focused button goes away: on the next button shown, otherwise on the title.
   */
  function renderUpdateButtons() {
    var focused = document.activeElement;
    var lostFocus = false;
    var waiting = {};
    Object.keys(UPDATE_BUTTONS).forEach(function (name) {
      waiting[name] = Boolean(pending[BUSY_FOR_COMMAND['update.' + name]]);
    });
    var controls = model.updateButtons(current, waiting);
    Object.keys(UPDATE_BUTTONS).forEach(function (name) {
      var button = byId(UPDATE_BUTTONS[name]);
      var control = controls[name];
      if (control.hidden && button === focused) {
        lostFocus = true;
      }
      button.hidden = control.hidden;
      button.setAttribute('aria-disabled', control.disabled ? 'true' : 'false');
      if (control.busy) {
        button.setAttribute('aria-busy', 'true');
        button.setAttribute('aria-describedby', 'busy-hint');
      } else {
        button.removeAttribute('aria-busy');
        button.removeAttribute('aria-describedby');
      }
    });
    if (lostFocus) {
      (document.querySelector('#update-actions button:not([hidden])') || byId('update-title')).focus();
    }
  }

  // ---- operational settings ------------------------------------------------------------------------------

  function readIntervals() {
    return {
      idle: byId(OPS_INPUTS.idle).value,
      busy: byId(OPS_INPUTS.busy).value,
      error: byId(OPS_INPUTS.error).value
    };
  }

  /**
   * Shows the saved values (what the engine uses) unless the user is editing the intervals or just switched test mode.
   * A draft is dropped as soon as the host reports exactly those values as saved, so the form never claims a value the
   * host did not confirm.
   */
  function renderOperational(snapshot) {
    var o = snapshot.operational;
    var saved = model.savedIntervals(snapshot);
    if (opsDraft !== null && model.sameIntervals(opsDraft, saved)) {
      opsDraft = null;
    }
    var shown = opsDraft !== null ? opsDraft : saved;
    var limits = { idle: o.idlePoll, busy: o.busyPoll, error: o.errorPoll };
    Object.keys(OPS_INPUTS).forEach(function (name) {
      var input = byId(OPS_INPUTS[name]);
      input.setAttribute('min', String(limits[name].min));
      input.setAttribute('max', String(limits[name].max));
      setText(byId(OPS_INPUTS[name] + '-range'), limits[name].rangeLabel);
      if (input.value !== shown[name]) {
        input.value = shown[name];
      }
    });
    var testMode = testModeWanted !== null ? testModeWanted : o.testMode;
    byId('ops-test-mode').checked = testMode;
    renderSwitchState('ops-test-mode-state', testMode);
    renderOpsState();
  }

  function renderOpsState() {
    if (!current) {
      return;
    }
    var draft = opsDraft !== null ? opsDraft : model.savedIntervals(current);
    var invalid = model.invalidIntervals(draft, current.operational);
    Object.keys(OPS_INPUTS).forEach(function (name) {
      var input = byId(OPS_INPUTS[name]);
      var bad = invalid.indexOf(name) >= 0;
      input.setAttribute('aria-invalid', bad ? 'true' : 'false');
      // The allowed range is always part of the description; it is shown, with the error text, only while it is broken.
      byId(OPS_INPUTS[name] + '-range').setAttribute('data-shown', bad ? 'true' : 'false');
      input.setAttribute('aria-describedby', OPS_INPUTS[name] + '-range' + (bad ? ' ops-invalid' : ''));
    });
    var dirty = opsDraft !== null;
    byId('ops-invalid').hidden = invalid.length === 0;
    byId('ops-unsaved').hidden = !dirty || invalid.length > 0;
    byId('ops-save').setAttribute('data-enabled', dirty && invalid.length === 0 ? 'true' : 'false');
  }

  function onIntervalsEdited() {
    if (!current) {
      return;
    }
    var draft = readIntervals();
    opsDraft = model.sameIntervals(draft, model.savedIntervals(current)) ? null : draft;
    renderOpsState();
    renderButtons();
  }

  /** Applies enabled/busy state to every command button from host truth plus this page's own pending requests. */
  function renderButtons() {
    if (!current) {
      return;
    }
    var buttons = document.querySelectorAll('button[data-command], #ops-save, #setup-finish');
    for (var i = 0; i < buttons.length; i += 1) {
      var button = buttons[i];
      var action = button.getAttribute('data-action');
      var enabledAttr = button.getAttribute('data-enabled');
      var enabled = enabledAttr !== null ? enabledAttr === 'true' : (action ? model.flag(current, 'actions', action) : true);
      var group = button.getAttribute('data-busy');
      var busy = group ? isBusy(group) : false;
      button.setAttribute('aria-disabled', !enabled || busy ? 'true' : 'false');
      if (busy) {
        // The spinner is decorative; the description tells assistive technology the host is still working.
        button.setAttribute('aria-busy', 'true');
        button.setAttribute('aria-describedby', 'busy-hint');
      } else {
        button.removeAttribute('aria-busy');
        button.removeAttribute('aria-describedby');
      }
    }
    renderUpdateButtons();
  }

  function renderSnapshot(snapshot, previous) {
    document.documentElement.lang = snapshot.culture;
    document.documentElement.dir = snapshot.direction;
    renderStrings(snapshot);
    renderLanguages(snapshot);
    renderTheme(snapshot);
    if (previous !== null) {
      if (previous.connection.state !== snapshot.connection.state) {
        contents.missing = {};
      }
      followConnection(previous, snapshot);
    }
    var focusedTool = byId('tools').contains(document.activeElement) ? document.activeElement : null;
    renderPrinting(snapshot);
    renderNow();
    if (focusedTool !== null && focusedTool.closest('[hidden]')) {
      // The button with keyboard focus belongs to the state before; focus goes to what the printer offers now.
      (document.querySelector('#now-actions button') || byId('printing-title')).focus({ preventScroll: true });
    }
    showArrival(previous, snapshot);
    renderPrinter(snapshot);
    renderSettings(snapshot);
    showSetup(model.setupStep(snapshot, setup));
    renderButtons();
    placeSavedMark();
    byId('app').setAttribute('aria-busy', 'false');
    var printing = model.printingAnnouncement(previous, snapshot);
    if (printing) {
      setText(byId('announcer'), printing);
    }
    var update = model.updateAnnouncement(previous, snapshot);
    if (update) {
      setText(byId(update.assertive ? 'alert' : 'announcer'), update.text);
    }
    if (activeTab === 'receipts' && model.receiptsChanged(previous, snapshot)) {
      queryReceipts();
    }
  }

  // ---- first setup ----------------------------------------------------------------------------------------

  /** Shows a step of the first setup, or the app itself (null). Focus follows a step that takes the place of another. */
  function showSetup(step) {
    var changed = step !== setup;
    var hadFocus = byId('setup').contains(document.activeElement) || document.activeElement === document.body;
    setup = step;
    showPanels();
    if (step !== null) {
      setText(byId('setup-title'), model.text(current, step === 'connect' ? 'Shell.Setup.Page.Title' : 'Shell.Setup.Printer.Title'));
      setText(byId('setup-restaurant'), current.connection.title);
      byId('setup-connect').hidden = step !== 'connect';
      byId('setup-printer').hidden = step !== 'printer';
    }
    if (!changed) {
      return;
    }
    if (step === 'printer' && !isBusy('printersRefresh')) {
      quiet[sendTracked('printers.refresh')] = true;
    }
    if (hadFocus && byId('app').getAttribute('aria-busy') === 'false' && activeTab === 'receipts') {
      byId(step === null ? 'printing-title' : 'setup-title').focus({ preventScroll: true });
    }
  }

  /** The first setup stands where the receipts are, without the sections; Settings (from the tray) stays reachable. */
  function showPanels() {
    var inSetup = setup !== null && activeTab === 'receipts';
    if (byId('tabs').hidden && !inSetup) {
      // The sections come back after the first setup: at once, without the opening of the app's start.
      byId('app').removeAttribute('data-opening');
    }
    byId('app').setAttribute('data-setup', inSetup ? 'true' : 'false');
    byId('tabs').hidden = inSetup;
    byId('setup').hidden = !inSetup;
    byId('panel-receipts').hidden = inSetup || activeTab !== 'receipts';
    byId('panel-settings').hidden = activeTab !== 'settings';
  }

  function finishSetup() {
    showSetup(null);
    if (model.flag(current, 'actions', 'start')) {
      sendTracked('engine.start');
    }
  }

  // ---- the receipt list -----------------------------------------------------------------------------------

  function queryReceipts() {
    if (!current) {
      return;
    }
    list.requestId = model.newRequestId();
    byId('receipts-body').setAttribute('aria-busy', 'true');
    byId('receipts-loading').hidden = list.history !== null;
    send('history.query', { requestId: list.requestId, page: list.page, search: list.search });
  }

  /** Another search starts at its newest receipt. */
  function restartList() {
    list.page = 0;
    byId('receipts-body').scrollTop = 0;
    queryReceipts();
  }

  function onReceipts(history) {
    var searched = list.history !== null && (history.filtered || list.history.filtered) && history.total !== list.history.total;
    list.requestId = null;
    list.history = history;
    list.page = history.page;
    byId('receipts-body').setAttribute('aria-busy', 'false');
    byId('receipts-loading').hidden = true;
    setText(byId('receipts-empty'), history.empty || '');
    byId('receipts-empty').hidden = history.empty === null;
    renderRows(history);
    renderNow();
    renderButtons();
    if (searched) {
      setText(byId('announcer'), history.countLabel);
    }
    loadMoreWhenNear();
  }

  function renderRows(history) {
    var rows = byId('receipts-rows');
    rows.hidden = history.items.length === 0;
    var signature = JSON.stringify([current.culture, history.days, history.items]);
    if (rows.getAttribute('data-signature') === signature) {
      return;
    }
    var focused = rows.contains(document.activeElement) ? document.activeElement.getAttribute('data-ref') : null;
    var groups = model.dayGroups(history).map(function (group) {
      var section = document.createElement('div');
      section.setAttribute('role', 'group');
      section.setAttribute('aria-label', group.name + (group.note === '' ? '' : ', ' + group.note));
      var day = document.createElement('p');
      day.className = 'pb-day';
      day.setAttribute('aria-hidden', 'true');
      [['pb-day-name', group.name], ['pb-day-note', group.note]].forEach(function (part) {
        var span = document.createElement('span');
        span.className = part[0];
        span.textContent = part[1];
        day.appendChild(span);
      });
      section.replaceChildren.apply(section, [day].concat(group.items.map(createRow)));
      return section;
    });
    rows.replaceChildren.apply(rows, groups);
    rows.setAttribute('data-signature', signature);
    if (focused !== null) {
      (rowOf(focused) || rowElements()[0] || byId('printing-title')).focus({ preventScroll: true });
    }
  }

  function createRow(receipt) {
    var row = document.createElement('div');
    row.className = 'pb-receipt';
    row.setAttribute('role', 'option');
    row.setAttribute('aria-selected', 'false');
    row.setAttribute('aria-label', model.rowLabel(receipt));
    row.setAttribute('data-ref', receipt.ref);
    row.setAttribute('data-tone', model.receiptTone(receipt.status));
    row.tabIndex = -1;
    [['number', receipt.number], ['platform', receipt.platform], ['text', model.rowText(receipt)], ['time', receipt.time]].forEach(function (part) {
      var span = document.createElement('span');
      span.className = 'pb-receipt-' + part[0];
      // The codes read left to right in every language; a status is a word of the current one.
      var text = document.createElement('bdi');
      if (part[0] !== 'text' || receipt.status === 'printed') {
        text.dir = 'ltr';
      }
      text.textContent = part[1];
      span.appendChild(part[0] === 'platform' && receipt.logo !== null ? createLogo(receipt) : text);
      row.appendChild(span);
    });
    return row;
  }

  /** The platform's logo in place of its name, which stays as the logo's text and tooltip. */
  function createLogo(receipt) {
    var logo = document.createElement('img');
    logo.className = 'pb-platform-logo';
    logo.setAttribute('data-logo', receipt.logo);
    logo.src = model.platformLogo(receipt);
    logo.alt = receipt.platform;
    logo.title = receipt.platform;
    logo.draggable = false;
    return logo;
  }

  function rowElements() {
    return Array.prototype.slice.call(document.querySelectorAll('#receipts-rows [role="option"]'));
  }

  function rowOf(ref) {
    return document.querySelector('#receipts-rows [data-ref="' + ref + '"]');
  }

  /** Marks the row of the receipt on the paper. It, or the newest row, is the one Tab reaches. */
  function markRow(ref) {
    var rows = rowElements();
    var marked = ref === null ? null : rowOf(ref);
    rows.forEach(function (row) {
      row.setAttribute('aria-selected', row === marked ? 'true' : 'false');
      row.tabIndex = -1;
    });
    var reachable = marked || rows[0];
    if (reachable) {
      reachable.tabIndex = 0;
    }
  }

  function focusList() {
    (document.querySelector('#receipts-rows [tabindex="0"]') || byId('printing-title')).focus({ preventScroll: true });
  }

  /** Shows the receipt with this ref on the paper; null goes back to what the printer shows on its own. */
  function choose(ref) {
    chosen = ref;
    contents.missing = {};
    confirming = null;
    renderNow();
    renderButtons();
  }

  function onRowKey(event) {
    var row = event.target.closest('[role="option"]');
    if (!row) {
      return;
    }
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      choose(row.getAttribute('data-ref'));
      var first = document.querySelector('#now-actions button:not(.pb-button--quiet)') || document.querySelector('#now-actions button');
      if (first) {
        first.focus();
      }
      return;
    }
    var rows = rowElements();
    var next = model.nextRowIndex(rows.indexOf(row), event.key, rows.length);
    if (next < 0) {
      return;
    }
    event.preventDefault();
    choose(rows[next].getAttribute('data-ref'));
    rows[next].focus({ preventScroll: true });
    rows[next].scrollIntoView({ block: 'nearest' });
  }

  /** Reads the next receipts before the user reaches the end: the list scrolls by itself, or the page in a narrow window. */
  function loadMoreWhenNear() {
    var end = byId('receipts-end');
    if (list.history === null || !list.history.hasNext || list.requestId !== null || end.offsetParent === null) {
      return;
    }
    var bottom = Math.min(byId('receipts-body').getBoundingClientRect().bottom, byId('main').getBoundingClientRect().bottom);
    if (end.getBoundingClientRect().top <= bottom + LOAD_AHEAD_PX) {
      list.page = list.history.page + 1;
      queryReceipts();
    }
  }

  function setSearchOpen(open) {
    var toggle = byId('receipts-search-toggle');
    var input = byId('receipts-search');
    byId('log').setAttribute('data-searching', open ? 'true' : 'false');
    toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
    toggle.setAttribute('data-i18n-label', open ? 'Shell.Receipts.SearchClose' : 'PrintHistory.Search');
    toggle.setAttribute('aria-label', model.text(current, toggle.getAttribute('data-i18n-label')));
    input.hidden = !open;
    if (open) {
      input.focus();
      return;
    }
    clearTimeout(searchTimer);
    input.value = '';
    if (list.search !== '') {
      list.search = '';
      restartList();
    }
  }

  // ---- operation results ---------------------------------------------------------------------------------

  function showToast(message, tone) {
    if (!message) {
      return;
    }
    var toast = byId('toast');
    toast.setAttribute('data-tone', tone);
    setText(byId('toast-text'), message);
    toast.hidden = false;
    setText(byId(tone === 'error' ? 'alert' : 'announcer'), message);
    if (toastTimer) {
      clearTimeout(toastTimer);
    }
    toastTimer = setTimeout(function () { toast.hidden = true; }, TOAST_MS);
  }

  function handleOperation(result) {
    Object.keys(pending).forEach(function (group) {
      if (pending[group] === result.requestId) {
        delete pending[group];
      }
    });
    var succeeded = result.outcome === 'succeeded';
    if (result.operation === 'printer.save') {
      onPrinterAnswered(succeeded);
    } else if (result.operation === 'settings.save') {
      if (succeeded) {
        testModeWanted = null;
      } else {
        forgetChoice('settings.save');
      }
    } else if (result.operation === 'theme.save') {
      onThemeAnswered(succeeded);
    }
    if (result.operation === 'history.query' && result.requestId === list.requestId) {
      // The list could not be read; what is shown stays, and the next change tries again.
      list.requestId = null;
      byId('receipts-body').setAttribute('aria-busy', 'false');
      byId('receipts-loading').hidden = true;
    }
    if (result.operation === 'history.reprint' || result.operation === 'history.resolve') {
      if (succeeded && result.operation === 'history.resolve') {
        // Done with this receipt: the printer shows the next one to check, or the latest. A reprinted one stays on the
        // paper: another receipt in its place looks as if the wrong one was printed.
        chosen = null;
        renderNow();
      }
      if (activeTab === 'receipts') {
        queryReceipts();
      }
    }
    renderButtons();
    if (result.requestId !== null && quiet[result.requestId]) {
      delete quiet[result.requestId];
      return;
    }
    if (succeeded && result.operation === 'printer.save') {
      // The row itself says "Saved", so nothing covers the page; it is still announced.
      byId('toast').hidden = true;
      setText(byId('announcer'), result.message);
      return;
    }
    if (succeeded && result.operation === 'connection.openSetup' && setup !== null) {
      // The next step of the setup, or the printer, shows it.
      byId('toast').hidden = true;
      setText(byId('announcer'), result.message);
      return;
    }
    if (succeeded && result.operation === 'theme.save') {
      // The new colours are the answer.
      return;
    }
    if (succeeded && result.operation.indexOf('update.') === 0) {
      // The update row shows and announces the result (renderSnapshot).
      return;
    }
    showToast(result.message, model.outcomeTone(result.outcome));
  }

  // ---- navigation ----------------------------------------------------------------------------------------

  function tabButton(name) {
    return byId('tab-' + name);
  }

  function activateTab(name, moveFocus) {
    var opened = activeTab !== name;
    if (opened && activeTab === 'settings') {
      leaveSettings();
    } else if (opened) {
      choose(null);
    }
    activeTab = name;
    model.TABS.forEach(function (tab) {
      var selected = tab === name;
      var button = tabButton(tab);
      button.setAttribute('aria-selected', selected ? 'true' : 'false');
      button.tabIndex = selected ? 0 : -1;
    });
    showPanels();
    if (moveFocus) {
      tabButton(name).focus();
    }
    byId('main').scrollTop = 0;
    if (name === 'receipts' && opened) {
      queryReceipts();
    }
    if (name === 'settings' && opened && current && !isBusy('printersRefresh')) {
      // A printer added in Windows since the last look is listed without a button.
      quiet[sendTracked('printers.refresh')] = true;
    }
  }

  /** Unsaved intervals are not kept for a later visit, and "Saved" belongs to this one. */
  function leaveSettings() {
    printerJustSaved = null;
    opsDraft = null;
    receiptSettings.texts = null;
    setReceiptSettingsOpen(false);
    if (current) {
      renderPrinter(current);
      renderOperational(current);
      renderButtons();
    }
  }

  function wireTabs() {
    model.TABS.forEach(function (tab, index) {
      var button = tabButton(tab);
      button.addEventListener('click', function () { activateTab(tab, false); });
      button.addEventListener('keydown', function (event) {
        var next = model.nextTabIndex(index, event.key, model.TABS.length, document.documentElement.dir === 'rtl');
        if (next < 0) {
          return;
        }
        event.preventDefault();
        activateTab(model.TABS[next], true);
      });
    });
  }

  function wireCommands() {
    var buttons = document.querySelectorAll('button[data-command]');
    for (var i = 0; i < buttons.length; i += 1) {
      (function (button) {
        button.addEventListener('click', function () {
          if (button.getAttribute('aria-disabled') === 'true') {
            return;
          }
          sendTracked(button.getAttribute('data-command'));
        });
      })(buttons[i]);
    }

    window.addEventListener('resize', placeSavedMark);
    byId('printer-select').addEventListener('change', function (event) {
      if (!current) {
        return;
      }
      clearTimeout(printerTimer);
      var name = event.target.value;
      if (name === '') {
        // The placeholder is not a printer: the saved one stays.
        printerWanted = null;
        renderPrinter(current);
        return;
      }
      printerPlaces = placeOf(event.target);
      choosePrinter(name);
    });
    byId('setup-printers').addEventListener('change', function (event) { choosePrinter(event.target.value); });
    byId('setup-refresh').addEventListener('click', function () {
      setupRefreshed = true;
      renderPrinter(current);
    });
    byId('setup-finish').addEventListener('click', function (event) {
      if (event.currentTarget.getAttribute('aria-disabled') !== 'true') {
        finishSetup();
      }
    });
    AUTO_CUT_INPUTS.forEach(function (id) {
      byId(id).addEventListener('click', function (event) {
        if (!current || event.currentTarget.getAttribute('aria-disabled') === 'true') {
          event.preventDefault();
        }
      });
      byId(id).addEventListener('change', function (event) {
        printerPlaces = placeOf(event.target);
        printerWanted = {
          name: printerWanted !== null ? printerWanted.name : current.printer.name,
          cut: event.target.checked,
          form: printerWanted !== null ? printerWanted.form : null
        };
        renderPrinter(current);
        savePrinter();
      });
    });
    RECEIPT_FORM_SELECTS.forEach(function (id) {
      byId(id).addEventListener('change', function (event) {
        if (!current) {
          return;
        }
        printerPlaces = placeOf(event.target);
        if (printerWanted !== null || current.printer.name !== null) {
          var name = printerWanted !== null ? printerWanted.name : current.printer.name;
          printerWanted = {
            name: name,
            cut: printerWanted !== null ? printerWanted.cut : savedAutoCut(current, name),
            form: event.target.value
          };
        }
        renderPrinter(current);
        savePrinter();
      });
    });

    byId('ops-test-mode').addEventListener('click', function (event) {
      if (!current || isBusy('settingsSave')) {
        event.preventDefault();
      }
    });
    byId('ops-test-mode').addEventListener('change', function (event) {
      // Turning test mode on is confirmed by the host in a native dialog; the page cannot confirm it.
      testModeWanted = event.target.checked;
      renderSwitchState('ops-test-mode-state', testModeWanted);
      sendTracked('settings.save', model.operationalPayload(testModeWanted, model.savedIntervals(current)));
    });
    Object.keys(OPS_INPUTS).forEach(function (name) {
      byId(OPS_INPUTS[name]).addEventListener('input', onIntervalsEdited);
      byId(OPS_INPUTS[name]).addEventListener('change', onIntervalsEdited);
    });
    byId('ops-save').addEventListener('click', function (event) {
      if (event.currentTarget.getAttribute('aria-disabled') === 'true' || opsDraft === null) {
        return;
      }
      sendTracked('settings.save', model.operationalPayload(current.operational.testMode, opsDraft));
    });
    byId('advanced-toggle').addEventListener('click', function (event) {
      setAdvancedOpen(event.currentTarget.getAttribute('aria-expanded') !== 'true');
    });
    byId('toast-close').addEventListener('click', function () { byId('toast').hidden = true; });

    // Updates: each button sends only its command; the host decides the version, asks in a native dialog and answers.
    Object.keys(UPDATE_BUTTONS).forEach(function (name) {
      byId(UPDATE_BUTTONS[name]).addEventListener('click', function (event) {
        if (event.currentTarget.getAttribute('aria-disabled') === 'true') {
          return;
        }
        sendTracked('update.' + name);
      });
    });

    byId('settings-theme').addEventListener('change', function (event) {
      themeWanted = event.target.value;
      saveTheme();
    });
    byId('settings-language').addEventListener('change', function (event) {
      var culture = event.target.value;
      if (!current || languageRequestPending || culture === current.culture) {
        return;
      }
      // The host answers with a snapshot in the new (or, if saving failed, the old) language.
      // The picker stays enabled so keyboard focus is not lost while the host applies it.
      languageRequestPending = true;
      event.target.setAttribute('aria-busy', 'true');
      send('language.change', { culture: culture });
    });
  }

  function wireReceipts() {
    byId('receipts-search').addEventListener('input', function (event) {
      list.search = event.target.value.slice(0, 64);
      clearTimeout(searchTimer);
      searchTimer = setTimeout(restartList, SEARCH_DEBOUNCE_MS);
    });
    byId('receipts-search-toggle').addEventListener('click', function (event) {
      if (current) {
        setSearchOpen(event.currentTarget.getAttribute('aria-expanded') !== 'true');
      }
    });
    byId('receipts-rows').addEventListener('click', function (event) {
      var row = event.target.closest('[role="option"]');
      if (row) {
        choose(row.getAttribute('data-ref'));
        row.focus({ preventScroll: true });
      }
    });
    byId('receipts-rows').addEventListener('keydown', onRowKey);
    byId('panel-receipts').addEventListener('keydown', function (event) {
      if (event.key !== 'Escape' || !current) {
        return;
      }
      if (event.target === byId('receipts-search')) {
        setSearchOpen(false);
        byId('receipts-search-toggle').focus();
      } else if (confirming !== null) {
        runNowAction({ id: 'cancelReprint' });
      } else if (chosen !== null) {
        choose(null);
        focusList();
      }
    });
    byId('receipts-body').addEventListener('scroll', loadMoreWhenNear, { passive: true });
    byId('main').addEventListener('scroll', loadMoreWhenNear, { passive: true });
    window.addEventListener('resize', loadMoreWhenNear);
  }

  webview.addEventListener('message', function (event) {
    var message = model.readHostMessage(event.data, lastSequence);
    if (!message) {
      return;
    }
    lastSequence = message.sequence;
    if (message.kind === 'snapshot') {
      var previous = current;
      current = message.payload;
      renderSnapshot(current, previous);
    } else if (message.kind === 'operation') {
      handleOperation(message.payload);
    } else if (message.kind === 'history' && message.payload.requestId === list.requestId) {
      onReceipts(message.payload.history);
    } else if (message.kind === 'receiptContent') {
      onContent(message.payload);
    } else if (message.kind === 'receiptSettings') {
      onReceiptSettings(message.payload);
    } else if (message.kind === 'receiptPreview') {
      onPreview(message.payload);
    } else if (message.kind === 'navigate') {
      // The tray's Settings, or Settings after connecting without a printer.
      activateTab(message.payload.tab, true);
      if (message.payload.tab === 'settings' && model.flag(current, 'actions', 'configurePrinter')) {
        byId('printer-select').focus();
      }
    }
  });

  // Block drag-and-drop of files or links onto the page; the host also disables external drops.
  ['dragover', 'drop'].forEach(function (name) {
    window.addEventListener(name, function (event) {
      event.preventDefault();
    });
  });

  wireTabs();
  wireCommands();
  wireReceipts();
  wireReceiptSettings();
  wirePreview();
  wireTools();
  byId('paper').addEventListener('animationend', function () { byId('paper').removeAttribute('data-arriving'); });
  send('ui.ready');
})();
