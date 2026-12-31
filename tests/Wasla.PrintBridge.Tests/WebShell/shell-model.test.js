'use strict';

// Node tests for the WebView2 Print Bridge app model (node --test). The fixture is the same one the C#
// tests compare against the host serializer, so both ends agree on the snapshot shape.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const model = require('../../../src/Wasla.PrintBridge/WebShell/Assets/shell-model.js');
const fixture = JSON.parse(fs.readFileSync(path.join(__dirname, 'shell-snapshot.fixture.json'), 'utf8'));

const REQUEST_ID = 'a1b2c3d4-0000-4000-8000-00000000000a';

function message(overrides) {
  const copy = JSON.parse(JSON.stringify(fixture));
  if (overrides) {
    overrides(copy);
  }
  return copy;
}

function snapshot(overrides) {
  return message((m) => { if (overrides) { overrides(m.payload); } }).payload;
}

/** The fixture shows a problem, so that every field has a value; here printing works. */
function printing(overrides) {
  return snapshot((p) => {
    p.connection.state = 'online';
    Object.assign(p.printing, { state: 'on', tone: 'ok', message: null, action: null });
    p.receiptToCheck = null;
    if (overrides) { overrides(p); }
  });
}

function receipt(overrides) {
  return Object.assign(JSON.parse(JSON.stringify(fixture.payload.lastReceipt)), overrides);
}

const REF = 'h00000000000000';

/** Receipts 1, 2, 3… of the list, each with its own handle. */
function receipts(count, overrides) {
  return Array.from({ length: count }, (_, i) => receipt(Object.assign({
    ref: REF + String(i + 1).padStart(2, '0'), number: String(40 - i), codes: 'x7kd-26' + String(i + 10)
  }, overrides)));
}

function operationMessage(payload, sequence) {
  return {
    version: 9,
    type: 'operation.result',
    sequence: sequence || 2,
    payload: Object.assign({ requestId: REQUEST_ID, operation: 'printer.testPrint', outcome: 'succeeded', message: 'Test çıktısı gönderildi.' }, payload)
  };
}

function historyMessage(history, sequence) {
  return {
    version: 9,
    type: 'history.result',
    sequence: sequence || 3,
    payload: {
      requestId: REQUEST_ID,
      history: Object.assign({
        days: [{ day: 'Bugün', countLabel: '1 fiş' }],
        page: 0,
        pageSize: 20,
        total: 1,
        hasNext: false,
        filtered: false,
        countLabel: '1 fiş',
        empty: null,
        items: [receipt()]
      }, history)
    }
  };
}

test('accepts a well-formed host snapshot', () => {
  const result = model.readHostMessage(message(), 0);

  assert.equal(result.kind, 'snapshot');
  assert.equal(result.sequence, 1);
  assert.equal(result.payload.connection.state, 'offline');
  assert.equal(result.payload.printing.state, 'unreachable');
  assert.equal(result.payload.lastReceipt.number, '47');
  assert.equal(result.payload.receiptToCheck.status, 'uncertain');
  assert.deepEqual(result.payload.printer.installed, ['Microsoft Print to PDF', 'POS-58']);
});

test('accepts operation and history results', () => {
  assert.equal(model.readHostMessage(operationMessage(), 1).kind, 'operation');
  assert.equal(model.readHostMessage(historyMessage(), 1).kind, 'history');
  for (const outcome of ['succeeded', 'failed', 'busy', 'duplicate', 'rejected', 'cancelled']) {
    assert.notEqual(model.readHostMessage(operationMessage({ outcome }), 1), null, outcome);
  }
  assert.notEqual(model.readHostMessage(historyMessage({ items: [], total: 0, countLabel: '0 fiş', empty: 'Fiş yok.' }), 1), null);
});

test('drops stale and repeated sequences for every host message type', () => {
  assert.equal(model.readHostMessage(message(), 1), null);
  assert.equal(model.readHostMessage(message(), 5), null);
  assert.equal(model.readHostMessage(operationMessage({}, 2), 2), null);
  assert.equal(model.readHostMessage(historyMessage({}, 3), 5), null);
  assert.notEqual(model.readHostMessage(message((m) => { m.sequence = 6; }), 5), null);
});

test('rejects other versions, types and envelopes', () => {
  const cases = [
    null,
    'snapshot.updated',
    [],
    message((m) => { m.version = 1; }),
    message((m) => { m.version = 2; }),
    // Version 3 had no update section and no update commands (WAS-63 raised it to 4).
    message((m) => { m.version = 3; }),
    // Version 4 had no automatic-cut choice in printer.save or the snapshot (raised to 5).
    message((m) => { m.version = 4; }),
    // Version 5 had a Printer tab, no restaurant name, one text per update stage and a diagnostics table (raised to 6).
    message((m) => { m.version = 5; }),
    // Version 6 had an overview, history pages one at a time and an action bar (raised to 7).
    message((m) => { m.version = 6; }),
    // Version 7 had no light or dark choice, no receipt content and no receipt settings (raised to 8).
    message((m) => { m.version = 7; }),
    // Version 8 had no receipt form in printer.save or the snapshot (raised to 9).
    message((m) => { m.version = 8; }),
    message((m) => { m.version = 10; }),
    message((m) => { m.version = '8'; }),
    message((m) => { m.type = 'snapshot.request'; }),
    message((m) => { m.type = 'eval'; }),
    message((m) => { m.sequence = '2'; }),
    message((m) => { m.sequence = 1.5; }),
    message((m) => { delete m.payload; })
  ];

  for (const candidate of cases) {
    assert.equal(model.readHostMessage(candidate, 0), null, JSON.stringify(candidate));
  }
});

const FOOTERS = { tr: 'Teşekkürler.', en: 'Thank you.', ar: 'شكرًا', ru: 'Спасибо.' };

function receiptSettings(overrides) {
  return Object.assign({ version: 'v1', shown: ['restaurantName', 'subtotal'], language: 'tr', headerText: '', footerText: FOOTERS.tr, textSize: 'normal' }, overrides);
}

test('accepts a receipt with and without content, and the receipt settings', () => {
  const host = (type, payload) => model.readHostMessage({ version: 9, type, sequence: 2, payload }, 1);
  const answer = (overrides) => host('receiptSettings.result',
    Object.assign({ requestId: REQUEST_ID, outcome: 'loaded', message: '', settings: receiptSettings(), defaultFooters: FOOTERS }, overrides));

  const content = (text, picture) => host('receipt.content', { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef', text, picture });
  assert.equal(content('Siparis: 47', null).kind, 'receiptContent');
  assert.equal(content(null, null).kind, 'receiptContent');
  assert.equal(content(5, null), null);
  assert.equal(content('Siparis: 47'), null);
  // The drawn receipt (WAS-332): one bit a dot.
  const picture = { width: 8, height: 2, dots: 'gX4=' };
  assert.equal(content('Siparis: 47', picture).kind, 'receiptContent');
  for (const change of [{ width: 9 }, { width: 0 }, { height: 0 }, { height: 9 }, { dots: 'gX4' }, { dots: null }]) {
    assert.equal(content('Siparis: 47', { ...picture, ...change }), null, JSON.stringify(change));
  }
  assert.equal(content(null, picture), null);
  const colours = Array.from(model.pictureColours(picture, Uint8Array.from([0x81, 0x7e]), [10, 20, 30]));
  assert.deepEqual(colours.slice(0, 8), [10, 20, 30, 255, 0, 0, 0, 0]);
  assert.deepEqual(colours.filter((_, i) => i % 4 === 3).map((a) => (a === 255 ? '#' : '.')).join(''), '#......#.######.');

  assert.equal(answer().kind, 'receiptSettings');
  assert.equal(answer({ outcome: 'failed', message: 'Olmadı.', settings: null }).kind, 'receiptSettings');
  assert.equal(answer({ outcome: 'unknown', message: 'Bilinmiyor.', settings: null }).kind, 'receiptSettings');
  for (const wrong of [
    { settings: null },
    { outcome: 'unknown' },
    { outcome: 'failed' },
    { outcome: 'maybe' },
    { settings: receiptSettings({ version: '' }) },
    { settings: receiptSettings({ shown: ['subtotal', 'subtotal'] }) },
    { settings: receiptSettings({ shown: ['token'] }) },
    { settings: receiptSettings({ language: 'de' }) }
  ]) {
    assert.equal(answer(wrong), null, JSON.stringify(wrong));
  }
});

test('a text with control characters or half a character can still be drawn and saved', () => {
  for (const pasted of ['\u0001', '\u001b', '\u007f', '\u0085', '\u009f', '\ud83d', '\ude00', '\u0001 \u0085']) {
    const settings = model.withReceiptTexts(receiptSettings(), `${pasted}Lale${pasted}Kebap${pasted}`, `Afiyet${pasted}olsun\n${pasted}\nBekleriz${pasted}`);

    assert.deepEqual([settings.headerText, settings.footerText], ['Lale Kebap', 'Afiyet olsun\nBekleriz'], JSON.stringify(pasted));
    assert.doesNotThrow(() => model.createCommand('receiptSettings.save', { requestId: REQUEST_ID, ...settings }));
    assert.doesNotThrow(() => model.createCommand('receiptPreview.draw', { requestId: REQUEST_ID, receiptForm: '80mm', ...settings }));
  }
  assert.equal(model.withReceiptTexts(receiptSettings(), 'Lale 😀', '').headerText, 'Lale 😀');
});

test('the sample receipt is asked for with the settings shown and answered as text, as a picture or not at all', () => {
  const sample = (text, picture) => model.readHostMessage({ version: 9, type: 'receiptPreview.result', sequence: 1, payload: { requestId: REQUEST_ID, text, picture } }, 0);
  const picture = { width: 8, height: 2, dots: 'gX4=' };
  assert.equal(sample('Siparis: 48', picture).kind, 'receiptPreview');
  assert.equal(sample('Siparis: 48', null).kind, 'receiptPreview');
  assert.equal(sample(null, null).kind, 'receiptPreview');
  assert.equal(sample(null, picture), null);
  assert.equal(sample('Siparis: 48', { ...picture, height: 9 }), null);

  // Only what the contract names is sent; no version, because nothing is changed.
  const wanted = { about: 'Lale|tr-TR', receiptForm: '80mm', shown: [], language: 'tr', headerText: '', footerText: '', textSize: 'normal' };
  const { about, ...sent } = wanted;
  assert.deepEqual(JSON.parse(model.createCommand('receiptPreview.draw', { requestId: REQUEST_ID, ...wanted })).payload, { requestId: REQUEST_ID, ...sent });
  assert.throws(() => model.createCommand('receiptPreview.draw', { requestId: REQUEST_ID, ...wanted, receiptForm: 'A4' }));
});

test('the sample receipt goes to a part or a text that changed, not after another language, size or paper', () => {
  const start = { about: 'Lale|tr-TR', receiptForm: '80mm', shown: ['subtotal'], language: 'tr', headerText: '', footerText: '', textSize: 'normal' };
  for (const change of [{ shown: [] }, { headerText: 'Lale' }, { footerText: 'Bekleriz' }]) {
    assert.equal(model.samePreview(start, { ...start, ...change }), false, JSON.stringify(change));
    assert.equal(model.previewFollows(start, { ...start, ...change }), true, JSON.stringify(change));
  }
  for (const change of [{ about: 'Lale|en-US' }, { receiptForm: '58mm' }, { language: 'ru' }, { textSize: 'large' }]) {
    assert.equal(model.samePreview(start, { ...start, ...change }), false, JSON.stringify(change));
    assert.equal(model.previewFollows(start, { ...start, ...change }), false, JSON.stringify(change));
  }
  assert.equal(model.samePreview(start, { ...start, shown: ['subtotal'] }), true);
});

test('finds where the sample receipt changed', () => {
  assert.equal(model.firstDifference('ab', 'ab'), -1);
  assert.equal(model.firstDifference('ab', 'axb'), 1);
  assert.equal(model.firstDifference('ab', 'abc'), 2);

  // 24 dots a row are three bytes, four characters: rows 0, 1, 2 and so on.
  const picture = (...rows) => ({ width: 24, height: rows.length, dots: Buffer.from(rows.flatMap((r) => [r, r, r])).toString('base64') });
  const before = picture(1, 2, 3, 4);
  assert.equal(model.pictureChange(before, picture(1, 2, 3, 4)), null);
  assert.deepEqual(model.pictureChange(before, picture(1, 2, 9, 4)), { top: 2, height: 48 });
  // A line switched off: where it was. Switched on: as much as came.
  assert.deepEqual(model.pictureChange(before, picture(1, 3, 4)), { top: 1, height: 48 });
  assert.deepEqual(model.pictureChange(before, picture(1, 2, ...Array(60).fill(7), 3, 4)), { top: 2, height: 60 });
  assert.deepEqual(model.pictureChange(before, picture(1, 2, 3)), { top: 3, height: 48 });
});

test('changes one part of the receipt settings and keeps the others', () => {
  const start = receiptSettings();

  assert.deepEqual(model.withReceiptField(start, 'platformName', true).shown, ['restaurantName', 'platformName', 'subtotal']);
  assert.deepEqual(model.withReceiptField(start, 'waslaLogo', true).shown, ['waslaLogo', 'restaurantName', 'subtotal']);
  assert.deepEqual(model.withReceiptField(start, 'subtotal', false), receiptSettings({ shown: ['restaurantName'] }));
  assert.deepEqual(start, receiptSettings());

  // The message of the old language goes with it; the restaurant's own stays.
  assert.deepEqual(model.withReceiptLanguage(start, 'ru', FOOTERS), receiptSettings({ language: 'ru', footerText: FOOTERS.ru }));
  assert.equal(model.withReceiptLanguage(receiptSettings({ footerText: '' }), 'en', FOOTERS).footerText, FOOTERS.en);
  assert.equal(model.withReceiptLanguage(receiptSettings({ footerText: 'Yine bekleriz' }), 'ru', FOOTERS).footerText, 'Yine bekleriz');

  const texts = model.withReceiptTexts(start, '  Lale \t Lokantası ', 'Bir  iki\r\n\n  üç ');
  assert.deepEqual([texts.headerText, texts.footerText], ['Lale Lokantası', 'Bir iki\nüç']);
  assert.deepEqual(model.withReceiptTexts(start, 'a'.repeat(70), 'b'.repeat(200)).headerText.length, 60);
  assert.equal(model.withReceiptTexts(start, '', 'b'.repeat(200)).footerText.length, 160);
  assert.equal(model.sameReceiptTexts(model.withReceiptTexts(start, ' ', FOOTERS.tr + ' '), start), true);
  // What it makes, the contract accepts, empty texts included.
  const empty = JSON.parse(model.createCommand('receiptSettings.save', Object.assign({ requestId: REQUEST_ID }, receiptSettings({ shown: [], footerText: '' }))));
  assert.deepEqual(empty.payload, { requestId: REQUEST_ID, version: 'v1', shown: [], language: 'tr', headerText: '', footerText: '', textSize: 'normal' });
  assert.doesNotThrow(() => model.createCommand('receiptSettings.save', Object.assign({ requestId: REQUEST_ID }, texts)));
  assert.throws(() => model.createCommand('receiptSettings.save', Object.assign({ requestId: REQUEST_ID }, texts, { footerText: 'a\tb' })));

  for (const textSize of ['extraSmall', 'small', 'normal', 'large', 'extraLarge']) {
    const chosen = model.withReceipt(start, { textSize });
    assert.deepEqual([chosen.textSize, chosen.footerText], [textSize, start.footerText]);
    assert.doesNotThrow(() => model.createCommand('receiptSettings.save', Object.assign({ requestId: REQUEST_ID }, chosen)));
  }
  assert.throws(() => model.createCommand('receiptSettings.save', Object.assign({ requestId: REQUEST_ID }, start, { textSize: 'huge' })));
  assert.throws(() => model.createCommand('theme.save', { requestId: REQUEST_ID, theme: 'blue' }));
});

test('rejects snapshots the page cannot render truthfully', () => {
  const cases = [
    (p) => { delete p.theme; },
    (p) => { p.theme = 'blue'; },
    (p) => { p.connection.state = 'printing'; },
    (p) => { p.connection.state = 'ONLINE'; },
    (p) => { delete p.printing; },
    (p) => { p.printing.state = 'paused'; },
    (p) => { p.printing.tone = 'red'; },
    (p) => { p.printing.title = ''; },
    (p) => { p.printing.title = null; },
    (p) => { delete p.printing.line; },
    (p) => { p.printing.message = 7; },
    (p) => { p.printing.action = 'retry'; },
    (p) => { p.printing.action.id = 'reboot'; },
    (p) => { p.printing.action.label = null; },
    (p) => { p.printing.action.primary = 'yes'; },
    (p) => { p.printing.paperEdge = null; },
    (p) => { delete p.printing.showTest; },
    (p) => { p.printing.showStop = 1; },
    (p) => { p.direction = 'auto'; },
    (p) => { p.printer.state = 'busy'; },
    (p) => { p.printer.name = 42; },
    (p) => { p.printer.installed = 'POS-58'; },
    (p) => { p.printer.installed = [1]; },
    (p) => { delete p.printer.autoCut; },
    (p) => { p.printer.autoCut = 'false'; },
    (p) => { delete p.printer.receiptForm; },
    (p) => { p.printer.receiptForm = '110mm'; },
    (p) => { delete p.lastReceipt; },
    (p) => { p.lastReceipt.status = 'queued'; },
    (p) => { p.lastReceipt.ref = '4b6f0c8e-1f8a-4f5e-9d9e-0f3a9c000001'; },
    (p) => { p.lastReceipt.number = 47; },
    (p) => { p.receiptToCheck.canResolve = 'true'; },
    (p) => { delete p.receiptToCheck; },
    (p) => { p.receiptsVersion = 3; },
    (p) => { p.actions.start = 'true'; },
    (p) => { delete p.actions.testPrint; },
    (p) => { delete p.busy.testPrint; },
    (p) => { p.printer.userOnly = 'false'; },
    (p) => { delete p.connection.title; },
    (p) => { p.connection.summary = null; },
    (p) => { p.diagnostics.summary = 42; },
    (p) => { delete p.diagnostics; },
    (p) => { p.dryRun = 'false'; },
    (p) => { delete p.operational; },
    (p) => { p.operational.testMode = 'false'; },
    (p) => { p.operational.idlePoll.value = '5'; },
    (p) => { p.operational.busyPoll.min = 70; },
    (p) => { delete p.operational.errorPoll.rangeLabel; },
    (p) => { delete p.busy.connectionSetup; },
    (p) => { p.busy.settingsSave = 'no'; },
    (p) => { p.languages = []; },
    (p) => { p.strings['Common.AppTitle'] = { html: '<b>x</b>' }; },
    (p) => { p.strings = null; }
  ];

  for (const mutate of cases) {
    assert.equal(model.readHostMessage(message((m) => mutate(m.payload)), 0), null, mutate.toString());
  }
});

test('rejects malformed operation and history results', () => {
  const cases = [
    operationMessage({ operation: 'host.exec' }),
    operationMessage({ outcome: 'maybe' }),
    operationMessage({ message: 7 }),
    operationMessage({ requestId: 12 }),
    historyMessage({ days: null }),
    historyMessage({ days: [{ day: 'Bugün' }] }),
    historyMessage({ page: -1 }),
    historyMessage({ pageSize: 0 }),
    historyMessage({ hasNext: 'true' }),
    historyMessage({ countLabel: 1 }),
    historyMessage({ empty: undefined }),
    historyMessage({ items: [receipt({ ref: '../etc' })] }),
    historyMessage({ items: [receipt({ canReprint: 'yes' })] }),
    historyMessage({ items: [receipt({ logo: '../evil' })] }),
    historyMessage({ items: [receipt({ logo: 'toString' })] }),
    historyMessage({ items: [receipt({ today: 'yes' })] }),
    historyMessage({ items: [receipt({ detail: 5 })] }),
    // More rows than the blocks asked for.
    historyMessage({ pageSize: 2, total: 3, items: receipts(3) })
  ];

  for (const candidate of cases) {
    assert.equal(model.readHostMessage(candidate, 0), null, JSON.stringify(candidate.payload));
  }
});

test('a list holds every block up to the one it was asked for', () => {
  assert.notEqual(model.readHostMessage(historyMessage({ page: 1, pageSize: 2, total: 3, items: receipts(3) }), 1), null);
});

test('accepts every state the host can send and a day without receipts', () => {
  for (const state of ['online', 'connecting', 'offline', 'error', 'notConfigured', 'stopped']) {
    assert.notEqual(model.readHostMessage(message((m) => { m.payload.connection.state = state; }), 0), null, state);
  }
  assert.notEqual(model.readHostMessage(message((m) => { m.payload.lastReceipt = null; m.payload.receiptToCheck = null; m.payload.printing.line = null; m.payload.printer.name = null; m.payload.printer.installed = []; }), 0), null);
  // WAS-216: an offline, paused or failing printer as Windows reports it.
  assert.notEqual(model.readHostMessage(message((m) => { m.payload.printer.state = 'unavailable'; }), 0), null);
  assert.deepEqual(model.CONNECTION_STATES, ['online', 'connecting', 'offline', 'error', 'notConfigured', 'stopped']);
  for (const state of model.PRINTING_STATES) {
    assert.notEqual(model.readHostMessage(message((m) => { Object.assign(m.payload.printing, { state, message: null, action: null }); }), 0), null, state);
  }
  for (const status of model.RECEIPT_STATUSES) {
    assert.notEqual(model.readHostMessage(message((m) => { m.payload.lastReceipt.status = status; }), 0), null, status);
  }
});

test('creates only allowlisted, versioned commands with their allowed fields', () => {
  assert.deepEqual(JSON.parse(model.createCommand('ui.ready')), { version: 9, type: 'ui.ready', payload: {} });
  assert.deepEqual(JSON.parse(model.createCommand('snapshot.request', { tab: 'settings' })), { version: 9, type: 'snapshot.request', payload: {} });
  assert.deepEqual(
    JSON.parse(model.createCommand('language.change', { culture: 'ar-SA', extra: 'ignored' })),
    { version: 9, type: 'language.change', payload: { culture: 'ar-SA' } });
  assert.deepEqual(
    JSON.parse(model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: true, path: 'C:\\x' })),
    { version: 9, type: 'printer.save', payload: { requestId: REQUEST_ID, name: 'POS-58', autoCut: true } });
  assert.deepEqual(
    JSON.parse(model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: false })),
    { version: 9, type: 'printer.save', payload: { requestId: REQUEST_ID, name: 'POS-58', autoCut: false } });
  // The receipt's form (WAS-332) goes along when the user chose one; without it the host asks the printer's driver.
  for (const receiptForm of ['80mm', '58mm', 'text']) {
    assert.deepEqual(
      JSON.parse(model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: false, receiptForm })).payload,
      { requestId: REQUEST_ID, name: 'POS-58', autoCut: false, receiptForm });
  }
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: false, receiptForm: 'A4' }), /invalid receiptForm/);
  assert.deepEqual(
    JSON.parse(model.createCommand('history.query', { requestId: REQUEST_ID, page: 2, search: '' })),
    { version: 9, type: 'history.query', payload: { requestId: REQUEST_ID, page: 2 } });
  assert.deepEqual(
    JSON.parse(model.createCommand('history.reprint', { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef', jobId: 'x' })),
    { version: 9, type: 'history.reprint', payload: { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef' } });
  assert.deepEqual(model.COMMANDS, [
    'ui.ready', 'snapshot.request', 'language.change',
    'engine.start', 'engine.stop', 'connection.test', 'connection.openSetup', 'connection.reset',
    'printers.refresh', 'printer.save', 'printer.testPrint', 'history.query', 'history.reprint', 'history.resolve',
    'receipt.load', 'receiptSettings.load', 'receiptSettings.save', 'receiptPreview.draw',
    'logs.openFolder', 'settings.save', 'theme.save', 'update.check', 'update.start', 'update.cancel'
  ]);
  // WAS-61: the user's check of a receipt whose paper outcome is unknown; printed must be a boolean, false included.
  assert.deepEqual(
    JSON.parse(model.createCommand('history.resolve', { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef', printed: false, jobId: 'x' })),
    { version: 9, type: 'history.resolve', payload: { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef', printed: false } });
  assert.throws(() => model.createCommand('history.resolve', { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef', printed: 'yes' }), /invalid printed/);
  assert.throws(() => model.createCommand('history.resolve', { requestId: REQUEST_ID, itemRef: 'h0123456789abcdef' }), /requires printed/);
  assert.deepEqual(
    JSON.parse(model.createCommand('connection.openSetup', { requestId: REQUEST_ID, serverUrl: 'https://x.test' })),
    { version: 9, type: 'connection.openSetup', payload: { requestId: REQUEST_ID } });
  assert.deepEqual(
    JSON.parse(model.createCommand('settings.save', {
      requestId: REQUEST_ID, testMode: false, idlePollSeconds: 5, busyPollSeconds: 1, errorPollSeconds: 15, maxJobsPerPoll: 10
    })),
    { version: 9, type: 'settings.save', payload: { requestId: REQUEST_ID, testMode: false, idlePollSeconds: 5, busyPollSeconds: 1, errorPollSeconds: 15 } });
});

test('settings.save carries only typed whole numbers and a boolean', () => {
  const valid = { requestId: REQUEST_ID, testMode: true, idlePollSeconds: 5, busyPollSeconds: 1, errorPollSeconds: 15 };
  const cases = [
    [{ testMode: 'true' }, /invalid testMode/],
    [{ testMode: 1 }, /invalid testMode/],
    [{ idlePollSeconds: '5' }, /invalid idlePollSeconds/],
    [{ idlePollSeconds: 1.5 }, /invalid idlePollSeconds/],
    [{ busyPollSeconds: -1 }, /invalid busyPollSeconds/],
    [{ errorPollSeconds: 86401 }, /invalid errorPollSeconds/],
    [{ errorPollSeconds: undefined }, /requires errorPollSeconds/]
  ];
  for (const [change, expected] of cases) {
    assert.throws(() => model.createCommand('settings.save', Object.assign({}, valid, change)), expected, JSON.stringify(change));
  }
  assert.throws(() => model.createCommand('connection.openSetup'), /requires requestId/);
});

test('accepts tab requests from the host only for known tabs', () => {
  const navigate = (tab, sequence) => ({ version: 9, type: 'ui.navigate', sequence: sequence || 4, payload: { tab } });

  assert.deepEqual(model.readHostMessage(navigate('receipts'), 1), { kind: 'navigate', sequence: 4, payload: { tab: 'receipts' } });
  assert.notEqual(model.readHostMessage(navigate('settings'), 1), null);
  for (const tab of ['overview', 'history', 'logs', 'printer', 'Settings', '', '../receipts', null, 3]) {
    assert.equal(model.readHostMessage(navigate(tab), 1), null, String(tab));
  }
  assert.equal(model.readHostMessage(navigate('receipts', 2), 2), null);
  assert.notEqual(model.readHostMessage(operationMessage({ requestId: null, operation: 'connection.openSetup' }), 1), null);
});

test('the connection button says what the native dialog will do', () => {
  assert.equal(model.setupLabelKey(snapshot()), 'Shell.Action.ChangeConnection');
  assert.equal(model.setupLabelKey(snapshot((p) => { p.connection.state = 'notConfigured'; p.actions.reconnect = true; })), 'Shell.Action.Connect');
  assert.equal(model.setupLabelKey(snapshot((p) => { p.connection.state = 'error'; p.actions.reconnect = true; })), 'Shell.Action.Reconnect');
});

test('check intervals are checked against the ranges the host sent, and saved together with test mode', () => {
  const s = snapshot();
  const saved = model.savedIntervals(s);

  assert.deepEqual(saved, { idle: '5', busy: '1', error: '15' });
  assert.equal(model.sameIntervals(saved, { idle: '5', busy: '1', error: '15' }), true);
  assert.equal(model.sameIntervals(saved, Object.assign({}, saved, { error: '16' })), false);
  assert.deepEqual(model.invalidIntervals(saved, s.operational), []);
  assert.deepEqual(model.invalidIntervals({ idle: '0', busy: '61', error: '300' }, s.operational), ['idle', 'busy']);
  assert.deepEqual(model.invalidIntervals({ idle: '', busy: '1.5', error: '1e2' }, s.operational), ['idle', 'busy', 'error']);
  assert.deepEqual(model.invalidIntervals({ idle: ' 30 ', busy: '60', error: '1' }, s.operational), []);
  assert.deepEqual(
    model.operationalPayload(true, { idle: ' 30 ', busy: '2', error: '45' }),
    { testMode: true, idlePollSeconds: 30, busyPollSeconds: 2, errorPollSeconds: 45 });
  // The test-mode switch saves the intervals already in use.
  assert.deepEqual(
    model.operationalPayload(false, saved),
    { testMode: false, idlePollSeconds: 5, busyPollSeconds: 1, errorPollSeconds: 15 });
});

test('the line under the printer says the one thing that matters now', () => {
  const s = snapshot();
  const line = (candidate, refreshing) => model.printerHelp(candidate, refreshing === true);

  assert.deepEqual(line(s), { text: s.strings['Shell.Printer.SavedOnChoice'], tone: null });

  const missing = snapshot((p) => { p.printer.name = 'Gone'; p.printer.state = 'notFound'; });
  assert.deepEqual(line(missing), { text: s.strings['Shell.Printer.SavedNotInstalled'], tone: 'warning' });
  const userOnly = snapshot((p) => { p.printer.name = 'Mine'; p.printer.state = 'notFound'; p.printer.userOnly = true; p.printer.label = 'Only for you'; });
  assert.deepEqual(line(userOnly), { text: 'Only for you', tone: 'warning' });
  const none = snapshot((p) => { p.printer.installed = []; });
  assert.deepEqual(line(none), { text: s.strings['Shell.Printer.NoneInstalled'], tone: 'warning' });
  // While Windows is asked for the list, an empty one means nothing yet.
  assert.deepEqual(line(none, true), { text: s.strings['Shell.Printer.SavedOnChoice'], tone: null });

  assert.equal(model.printerListHelp(s), false);
  for (const candidate of [missing, userOnly, none, snapshot((p) => { p.printer.name = null; })]) {
    assert.equal(model.printerListHelp(candidate), true);
  }
});

test('refuses commands or fields outside the contract', () => {
  for (const type of ['host.exec', 'Start', 'snapshot.updated', '', undefined, 'UI.READY']) {
    assert.throws(() => model.createCommand(type), /Unsupported/, String(type));
  }
  assert.throws(() => model.createCommand('language.change'), /culture/);
  assert.throws(() => model.createCommand('language.change', { culture: 7 }), /culture/);
  assert.throws(() => model.createCommand('engine.start'), /requestId/);
  assert.throws(() => model.createCommand('engine.start', { requestId: 'x' }), /invalid requestId/);
  assert.throws(() => model.createCommand('logs.openFolder', { requestId: REQUEST_ID + '/..' }), /invalid requestId/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID }), /requires name/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: ' POS-58', autoCut: false }), /invalid name/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'a\nb', autoCut: false }), /invalid name/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'P'.repeat(257), autoCut: false }), /invalid name/);
  // The automatic-cut choice is always named, and only as a boolean.
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58' }), /requires autoCut/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: 'true' }), /invalid autoCut/);
  assert.throws(() => model.createCommand('printer.save', { requestId: REQUEST_ID, name: 'POS-58', autoCut: 1 }), /invalid autoCut/);
  assert.throws(() => model.createCommand('history.query', { requestId: REQUEST_ID, page: -1 }), /invalid page/);
  assert.throws(() => model.createCommand('history.query', { requestId: REQUEST_ID, page: 1001 }), /invalid page/);
  assert.throws(() => model.createCommand('history.query', { requestId: REQUEST_ID, page: 0, search: 'x'.repeat(65) }), /invalid search/);
  assert.throws(() => model.createCommand('history.reprint', { requestId: REQUEST_ID, itemRef: 'job-1' }), /invalid itemRef/);
});

test('commands stay well under the host size limit', () => {
  assert.ok(model.createCommand('printer.save', { requestId: 'r'.repeat(64), name: 'P'.repeat(256), autoCut: true }).length < 1024);
  assert.ok(model.createCommand('history.query', { requestId: 'r'.repeat(64), page: 1000, search: 'x'.repeat(64) }).length < 1024);
});

test('request ids come from the secure random source', () => {
  assert.equal(model.newRequestId(() => REQUEST_ID), REQUEST_ID);
  assert.match(model.newRequestId(), /^[0-9a-f-]{36}$/);
});

// ---- the printer, the paper under it and the list ---------------------------------------------------------

const ids = (view) => view.buttons.map((b) => b.id);
const primary = (view) => view.buttons.filter((b) => b.primary).map((b) => b.id);

test('while printing works the paper shows the latest receipt, and it can be printed again', () => {
  const s = printing();
  const view = model.nowView(s, [], null, null);

  assert.equal(view.receipt.ref, s.lastReceipt.ref);
  assert.equal(view.picked, false);
  assert.equal(view.heading, s.strings['Shell.Receipts.Last']);
  assert.equal(view.status, s.lastReceipt.statusLabel);
  assert.equal(view.message, '');
  assert.deepEqual(ids(view), ['reprint']);
  // Nothing on a working screen asks for attention.
  assert.deepEqual(primary(view), []);
});

test('a day without receipts and every problem show the message of the host with its one step', () => {
  const quiet = model.nowView(printing((p) => { p.lastReceipt = null; p.printing.message = 'Bugün henüz fiş yok.'; }), [], null, null);
  assert.deepEqual([quiet.receipt, quiet.edge, quiet.message, ids(quiet)], [null, false, 'Bugün henüz fiş yok.', []]);

  const steps = {
    start: ['engine.start', 'start'], connect: ['connection.openSetup', null], reconnect: ['connection.openSetup', null],
    choosePrinter: [null, null], retry: ['connection.test', 'checkConnection'], testModeOff: ['settings.save', null], showUpdate: [null, null]
  };
  assert.deepEqual(Object.keys(steps).sort(), model.PRINTING_ACTIONS.slice().sort());
  for (const [id, [command, action]] of Object.entries(steps)) {
    // The latest receipt and one to check exist, but what stops printing matters more.
    const view = model.nowView(snapshot((p) => { p.printing.action = { id, label: 'Do it', primary: id === 'start' }; }), [], null, null);

    assert.equal(view.receipt, null, id);
    assert.equal(view.message, fixture.payload.printing.message, id);
    assert.deepEqual(view.buttons, [{ id, label: 'Do it', primary: id === 'start', quiet: false, command, action }], id);
    if (command !== null) {
      assert.ok(model.COMMANDS.includes(command), command);
    }
  }

  assert.equal(model.nowView(snapshot((p) => { p.printing.paperEdge = true; }), [], null, null).edge, true);
});

test('a receipt that needs a check comes before the latest one and asks one question', () => {
  const s = printing((p) => { p.receiptToCheck = snapshot().receiptToCheck; });
  const view = model.nowView(s, [], null, null);

  assert.equal(view.receipt.ref, s.receiptToCheck.ref);
  assert.equal(view.heading, s.strings['JobStatus.Uncertain']);
  assert.equal(view.status, s.strings['Shell.Receipts.DidItPrint']);
  assert.equal(view.tone, 'attention');
  assert.equal(view.message, s.receiptToCheck.detail);
  assert.deepEqual(view.buttons.map((b) => [b.id, b.command]), [['notPrinted', 'history.resolve'], ['printed', 'history.resolve']]);
  // Neither answer is suggested.
  assert.deepEqual(primary(view), []);
});

test('a receipt chosen in the list stays on the paper, with the way back', () => {
  const s = printing();
  const items = receipts(3);
  const view = model.nowView(s, items, items[1].ref, null);

  assert.deepEqual([view.receipt.ref, view.picked, view.heading], [items[1].ref, true, s.strings['Shell.Receipts.Chosen']]);
  assert.deepEqual(ids(view), ['back', 'reprint']);
  assert.equal(view.buttons[0].label, s.strings['Shell.Receipts.BackToLast']);
  assert.equal(view.buttons[0].quiet, true);

  // Choosing the receipt that is on the paper anyway changes nothing.
  assert.equal(model.nowView(s, items, s.lastReceipt.ref, null).picked, false);
  // A choice that is not in the list any more falls back to the printer's own receipt.
  assert.equal(model.nowView(s, items, 'hffffffffffffffff', null).receipt.ref, s.lastReceipt.ref);
  // From a problem, or from a receipt to check, the way back does not promise the latest receipt.
  for (const other of [snapshot(), printing((p) => { p.receiptToCheck = snapshot().receiptToCheck; })]) {
    assert.equal(model.nowView(other, items, items[1].ref, null).buttons[0].label, s.strings['Shell.Receipts.Back']);
  }
});

test('a receipt that did not print says why and is not printed again from here', () => {
  const s = printing();
  const failed = receipt({ ref: REF + '09', status: 'failed', statusLabel: 'Basılmadı', detail: 'Yazıcı fişi almadı.', canReprint: false });
  const view = model.nowView(s, [failed], failed.ref, null);

  assert.deepEqual([view.status, view.tone, view.message, ids(view)], ['Basılmadı', 'danger', 'Yazıcı fişi almadı.', ['back']]);
});

test('printing again is asked once more, on the same receipt even when a newer one arrives', () => {
  const s = printing();
  const items = receipts(2);
  const asked = model.nowView(s, items, items[0].ref, items[0].ref);

  assert.equal(asked.message, s.strings['Shell.History.ConfirmReprint']);
  assert.deepEqual(ids(asked), ['cancelReprint', 'confirmReprint']);
  assert.deepEqual(primary(asked), ['confirmReprint']);
  assert.equal(asked.buttons[1].command, 'history.reprint');

  const newer = printing((p) => { p.lastReceipt = receipt({ ref: 'haaaaaaaaaaaaaaaa', number: '48' }); });
  assert.equal(model.nowView(newer, items, items[0].ref, items[0].ref).receipt.ref, items[0].ref);
  // The question belongs to one receipt only, and never to one that cannot be printed again.
  assert.deepEqual(ids(model.nowView(s, items, items[1].ref, items[0].ref)), ['back', 'reprint']);
  const waiting = printing((p) => { Object.assign(p.lastReceipt, { status: 'pending', canReprint: false }); });
  assert.deepEqual(ids(model.nowView(waiting, [], null, waiting.lastReceipt.ref)), []);
});

test('every page label the printer needs arrives from the host', () => {
  for (const key of ['Shell.Receipts.Last', 'Shell.Receipts.Chosen', 'Shell.Receipts.BackToLast', 'Shell.Receipts.Back', 'Shell.Receipts.DidItPrint',
    'JobStatus.Uncertain', 'Shell.Action.Reprint', 'Shell.Action.Print', 'Shell.Action.Cancel', 'Shell.History.Printed',
    'Shell.History.NotPrinted', 'Shell.History.ConfirmReprint']) {
    assert.notEqual(model.text(snapshot(), key), '', key);
  }
});

test('a row shows the codes, or what is wrong; assistive technology always hears both', () => {
  assert.equal(model.rowText(receipt()), '10482213907 · 2K7');
  assert.equal(model.rowText(receipt({ status: 'failed', statusLabel: 'Basılmadı' })), 'Basılmadı');
  assert.equal(model.rowText(receipt({ status: 'pending', statusLabel: 'Bekliyor' })), 'Bekliyor');
  assert.equal(model.rowLabel(receipt({ statusLabel: 'Yazıcıya gönderildi' })), '47, Trendyol Go, 10482213907 · 2K7, Yazıcıya gönderildi, 14:31');
  assert.equal(model.rowLabel(receipt({ number: '', codes: 'x7kd-2614', statusLabel: 'Basılmadı' })), 'Trendyol Go, x7kd-2614, Basılmadı, 14:31');

  // Colour only where the user has to look.
  const tones = Object.fromEntries(model.RECEIPT_STATUSES.map((status) => [status, model.receiptTone(status)]));
  assert.deepEqual(tones, {
    printed: '', printing: '', pending: 'attention', failed: 'danger', unreported: 'attention', skipped: '', uncertain: 'attention'
  });
});

test('a row has the logo of a platform the app knows, and otherwise its name', () => {
  assert.equal(model.platformLogo(receipt()), 'platforms/uber-eats-trendyol-go-06c167.svg');
  assert.equal(model.platformLogo(receipt({ logo: 'yemeksepeti' })), 'platforms/yemeksepeti.svg');
  assert.equal(model.platformLogo(receipt({ logo: null })), null);
});

test('the large text on the paper is the own order number, or the first code of an order without one', () => {
  assert.deepEqual([model.mainCode(receipt()), model.otherCodes(receipt()), model.mainCodeSize(receipt())], ['47', '10482213907 · 2K7', 'xl']);
  const old = receipt({ number: '' });
  assert.deepEqual([model.mainCode(old), model.otherCodes(old), model.mainCodeSize(old)], ['10482213907', '2K7', 's']);
  const single = receipt({ number: '', codes: 'x7kd-2614' });
  assert.deepEqual([model.mainCode(single), model.otherCodes(single)], ['x7kd-2614', '']);
  for (const [number, size] of [['999', 'xl'], ['1000', 'l'], ['10483', 'm'], ['104831', 'm'], ['1048312', 's']]) {
    assert.equal(model.mainCodeSize(receipt({ number })), size, number);
  }
});

test('a receipt arrives when it is new, or the reprint of the one on the paper', () => {
  const old = receipt({ ref: REF + '01', number: '46', codes: 'x7kd-2599' });
  const last = receipt({ ref: REF + '02', number: '47', codes: 'x7kd-2600' });
  const again = receipt({ ref: REF + '03', number: '46', codes: 'x7kd-2599' });
  const state = (lastReceipt, on) => ({ lastReceipt, printing: { state: on === false ? 'service' : 'on' } });

  assert.equal(model.receiptArrived(state(old), state(last), last), true);
  assert.equal(model.receiptArrived(state(null), state(last), last), true);
  assert.equal(model.receiptArrived(state(last), state(again), old), true);
  assert.equal(model.receiptArrived(state(old), state(last), old), false);
  assert.equal(model.receiptArrived(state(last), state(last), last), false);
  // The first state of the page, and the service found again, show what was printed before.
  assert.equal(model.receiptArrived(null, state(last), last), false);
  assert.equal(model.receiptArrived(state(null, false), state(last), last), false);
  assert.equal(model.receiptArrived(state(last), state(null), null), false);
});

test('the list is grouped by day, with the date of yesterday and the number of receipts beside the name', () => {
  const items = [receipt({ day: 'Bugün' }), receipt({ day: 'Bugün' }), receipt({ day: 'Dün · 25 Aralık' }), receipt({ day: '24 Aralık' })];
  const days = [{ day: 'Bugün', countLabel: '2 fiş' }, { day: 'Dün · 25 Aralık', countLabel: '47 fiş' }];

  assert.deepEqual(model.dayGroups({ items, days }).map((g) => [g.name, g.note, g.items.length]), [['Bugün', '2 fiş', 2], ['Dün', '25 Aralık · 47 fiş', 1], ['24 Aralık', '', 1]]);
  assert.deepEqual(model.dayGroups({ items: [], days: [] }), []);
});

test('the arrow keys move through the list and stop at its ends', () => {
  assert.equal(model.nextRowIndex(0, 'ArrowDown', 3), 1);
  assert.equal(model.nextRowIndex(2, 'ArrowDown', 3), -1);
  assert.equal(model.nextRowIndex(0, 'ArrowUp', 3), -1);
  assert.equal(model.nextRowIndex(1, 'Home', 3), 0);
  assert.equal(model.nextRowIndex(1, 'End', 3), 2);
  for (const key of ['ArrowRight', 'Enter', ' ', 'Tab']) {
    assert.equal(model.nextRowIndex(1, key, 3), -1, key);
  }
  assert.equal(model.nextRowIndex(-1, 'End', 0), -1);
});

test('tab keyboard navigation follows the reading direction', () => {
  assert.deepEqual(model.TABS, ['receipts', 'settings']);
  assert.equal(model.nextTabIndex(0, 'ArrowRight', 3, false), 1);
  assert.equal(model.nextTabIndex(2, 'ArrowRight', 3, false), 0);
  assert.equal(model.nextTabIndex(0, 'ArrowLeft', 3, false), 2);
  assert.equal(model.nextTabIndex(0, 'ArrowLeft', 3, true), 1);
  assert.equal(model.nextTabIndex(1, 'ArrowRight', 3, true), 0);
  assert.equal(model.nextTabIndex(2, 'Home', 3, false), 0);
  assert.equal(model.nextTabIndex(1, 'End', 3, true), 2);
  assert.equal(model.nextTabIndex(1, 'Tab', 3, false), -1);
  assert.equal(model.nextTabIndex(1, 'Enter', 3, false), -1);
});

test('announces what changed at the printer, not each refresh or receipt', () => {
  const first = printing();
  const offline = snapshot((p) => { p.receiptToCheck = null; });
  const check = printing((p) => { p.receiptToCheck = snapshot().receiptToCheck; });

  assert.equal(model.printingAnnouncement(null, first), first.printing.title + '.');
  assert.equal(model.printingAnnouncement(first, printing((p) => { p.lastReceipt.ref = REF + '77'; p.busy.testPrint = true; })), null);
  // The first receipt of the day replaces the hint without a word.
  assert.equal(model.printingAnnouncement(printing((p) => { p.printing.message = 'Bugün henüz fiş yok.'; }), first), null);
  assert.equal(model.printingAnnouncement(first, offline), offline.printing.title + '. ' + offline.printing.message);
  assert.equal(model.printingAnnouncement(offline, offline), null);
  assert.equal(
    model.printingAnnouncement(offline, snapshot((p) => { p.receiptToCheck = null; p.printing.message = 'Another reason'; })),
    offline.printing.title + '. Another reason.');
  assert.equal(model.printingAnnouncement(offline, first), first.printing.title + '.');
  assert.equal(model.printingAnnouncement(first, printing((p) => { p.culture = 'ar-SA'; })), first.printing.title + '.');

  assert.equal(
    model.printingAnnouncement(first, check),
    check.strings['JobStatus.Uncertain'] + ': 45. ' + check.strings['Shell.Receipts.DidItPrint']);
  assert.equal(model.printingAnnouncement(check, check), null);
  assert.equal(model.printingAnnouncement(check, first), null);
});

test('the list is read again only when a receipt, the day or the language changed', () => {
  const first = snapshot();

  assert.equal(model.receiptsChanged(null, first), true);
  assert.equal(model.receiptsChanged(first, snapshot((p) => { p.busy.engine = true; p.printing.state = 'on'; })), false);
  assert.equal(model.receiptsChanged(first, snapshot((p) => { p.receiptsVersion = 'FFFFFFFFFFFFFFFF'; })), true);
  assert.equal(model.receiptsChanged(first, snapshot((p) => { p.culture = 'en-US'; })), true);
});

test('the outcome of a command decides the tone of its message', () => {
  assert.equal(model.outcomeTone('succeeded'), 'success');
  assert.equal(model.outcomeTone('rejected'), 'error');
  assert.equal(model.outcomeTone('failed'), 'error');
  assert.equal(model.outcomeTone('busy'), 'info');
  assert.equal(model.outcomeTone('cancelled'), 'info');
});

test('a missing text is empty, never a raw key', () => {
  const s = snapshot();

  assert.equal(model.text(s, 'Missing.Key'), '');
  assert.equal(model.text(s, 'Settings.Language'), 'Dil');
});

// ---- updates (WAS-63) -------------------------------------------------------------------------------------

function withUpdate(update) {
  return snapshot((p) => { Object.assign(p.update, update); });
}

test('accepts every update stage the host can send, and a failure group only with the failed stage', () => {
  assert.deepEqual(model.UPDATE_STAGES, [
    'unavailable', 'unsupported', 'idle', 'checking', 'upToDate', 'available', 'downloading', 'verifying',
    'waitingForPrinting', 'ready', 'opening', 'setupOpen', 'installing', 'succeeded', 'notApplied', 'cancelled', 'failed'
  ]);
  for (const stage of model.UPDATE_STAGES.filter((s) => s !== 'failed')) {
    assert.notEqual(model.readHostMessage(message((m) => { m.payload.update.stage = stage; }), 0), null, stage);
  }
  for (const failure of model.UPDATE_FAILURES) {
    assert.notEqual(model.readHostMessage(message((m) => { Object.assign(m.payload.update, { stage: 'failed', failure }); }), 0), null, failure);
  }
  assert.notEqual(model.readHostMessage(message((m) => {
    Object.assign(m.payload.update, { stage: 'downloading', downloadPercent: 100, progress: '100%', targetVersion: '1.0.1', availableVersion: '1.0.1' });
  }), 0), null);
});

test('rejects update sections the page cannot render truthfully', () => {
  const cases = [
    (u) => { delete u.installedVersion; },
    (u) => { u.supported = 'true'; },
    (u) => { u.stage = 'installed'; },
    (u) => { u.stage = 'Downloading'; },
    (u) => { u.title = null; },
    (u) => { u.title = ''; },
    (u) => { delete u.detail; },
    (u) => { u.availableVersion = 101; },
    (u) => { u.downloadPercent = 101; },
    (u) => { u.downloadPercent = -1; },
    (u) => { u.downloadPercent = 4.5; },
    (u) => { u.downloadPercent = '40'; },
    (u) => { u.progress = 40; },
    // A failure code, or a failure group without the failed stage, or the failed stage without its group.
    (u) => { u.stage = 'failed'; u.failure = 'hashMismatch'; },
    (u) => { u.stage = 'failed'; u.failure = 'HashMismatch'; },
    (u) => { u.stage = 'failed'; u.failure = null; },
    (u) => { u.failure = 'download'; },
    (u) => { delete u.actions.cancel; },
    (u) => { u.actions.start = 1; },
    (u) => { delete u.busy.check; },
    (u) => { u.busy = null; }
  ];
  for (const mutate of cases) {
    assert.equal(model.readHostMessage(message((m) => mutate(m.payload.update)), 0), null, mutate.toString());
  }
  assert.equal(model.readHostMessage(message((m) => { delete m.payload.update; }), 0), null);
});

test('update commands carry only a request id: the page never names a version, a path or an attempt', () => {
  for (const type of ['update.check', 'update.start', 'update.cancel']) {
    assert.deepEqual(
      JSON.parse(model.createCommand(type, { requestId: REQUEST_ID, version: '9.9.9', path: 'C:\\setup.exe', attemptId: 'x', arguments: '/quiet' })),
      { version: 9, type, payload: { requestId: REQUEST_ID } });
    assert.throws(() => model.createCommand(type), /requires requestId/);
    assert.throws(() => model.createCommand(type, { requestId: 'x' }), /invalid requestId/);
  }
  assert.throws(() => model.createCommand('update.prepare', { requestId: REQUEST_ID }), /Unsupported/);
  for (const operation of ['update.check', 'update.start', 'update.cancel']) {
    for (const outcome of ['succeeded', 'failed', 'busy', 'rejected', 'cancelled']) {
      assert.notEqual(model.readHostMessage(operationMessage({ operation, outcome, message: '' }), 1), null, operation + ' ' + outcome);
    }
  }
});

test('update buttons are shown when the host offers them, and stay while their request runs', () => {
  const idle = snapshot();
  assert.deepEqual(model.updateControl(idle, 'check', false), { hidden: false, disabled: false, busy: false });
  assert.deepEqual(model.updateControl(idle, 'start', false), { hidden: true, disabled: true, busy: false });
  assert.deepEqual(model.updateControl(idle, 'cancel', false), { hidden: true, disabled: true, busy: false });

  // Clicked: the page waits for the host's answer; the host then reports its own busy flag.
  assert.deepEqual(model.updateControl(idle, 'check', true), { hidden: false, disabled: true, busy: true });
  const checking = withUpdate({ stage: 'checking', actions: { check: false, start: false, cancel: false }, busy: { check: true, start: false, cancel: false } });
  assert.deepEqual(model.updateControl(checking, 'check', false), { hidden: false, disabled: true, busy: true });
  assert.equal(model.hostBusy(checking, 'updateCheck'), true);
  assert.equal(model.hostBusy(checking, 'updateStart'), false);
  assert.equal(model.hostBusy(checking, 'engine'), false);

  const downloading = withUpdate({ stage: 'downloading', downloadPercent: 40, progress: '40%', actions: { check: false, start: false, cancel: true } });
  assert.deepEqual(model.updateControl(downloading, 'cancel', false), { hidden: false, disabled: false, busy: false });
  assert.deepEqual(model.updateControl(downloading, 'start', false), { hidden: true, disabled: true, busy: false });

  // An unsigned (development) copy offers nothing at all.
  const unsupported = withUpdate({ stage: 'unsupported', supported: false, actions: { check: false, start: false, cancel: false } });
  for (const name of ['check', 'start', 'cancel']) {
    assert.equal(model.updateControl(unsupported, name, false).hidden, true, name);
  }
});

test('after a failed or unapplied attempt the start button says try again', () => {
  for (const stage of ['failed', 'notApplied', 'cancelled']) {
    assert.equal(model.updateStartLabelKey(withUpdate({ stage, failure: stage === 'failed' ? 'download' : null })), 'Shell.Update.Retry', stage);
  }
  for (const stage of ['available', 'idle', 'upToDate']) {
    assert.equal(model.updateStartLabelKey(withUpdate({ stage })), 'Shell.Update.Start', stage);
  }
});

test('the check button says check again once a check was made', () => {
  assert.equal(model.updateCheckLabelKey(snapshot()), 'Shell.Update.Check');
  for (const stage of ['upToDate', 'succeeded', 'cancelled', 'notApplied']) {
    assert.equal(model.updateCheckLabelKey(withUpdate({ stage })), 'Shell.Update.CheckAgain', stage);
  }
});

test('a newer version offers one button; after a failure a new check stays possible', () => {
  const shown = (candidate, pending) => {
    const buttons = model.updateButtons(candidate, pending || {});
    return ['start', 'check', 'cancel'].filter((name) => !buttons[name].hidden);
  };
  const both = { check: true, start: true, cancel: false };

  assert.deepEqual(shown(snapshot()), ['check']);
  assert.deepEqual(shown(withUpdate({ stage: 'available', actions: both })), ['start']);
  assert.deepEqual(shown(withUpdate({ stage: 'available', actions: both }), { check: true }), ['start', 'check']);
  assert.deepEqual(shown(withUpdate({ stage: 'failed', failure: 'download', actions: both })), ['start', 'check']);
  assert.deepEqual(shown(withUpdate({ stage: 'downloading', actions: { check: false, start: false, cancel: true } })), ['cancel']);
  assert.deepEqual(shown(withUpdate({ stage: 'installing', actions: { check: false, start: false, cancel: false } })), []);
});

test('the update dot marks only what needs the user or ended an update', () => {
  assert.equal(model.updateTone({ stage: 'failed', failure: 'download' }), 'warning');
  assert.equal(model.updateTone({ stage: 'failed', failure: 'unexpectedVersion' }), 'danger');
  assert.equal(model.updateTone({ stage: 'succeeded', failure: null }), 'success');
  for (const stage of ['setupOpen', 'ready', 'notApplied']) {
    assert.equal(model.updateTone({ stage, failure: null }), 'warning', stage);
  }
  for (const stage of ['idle', 'upToDate', 'available', 'checking', 'downloading', 'verifying', 'waitingForPrinting', 'opening', 'installing', 'cancelled', 'unsupported', 'unavailable']) {
    assert.equal(model.updateTone({ stage, failure: null }), null, stage);
  }
});

test('update changes are announced politely, failures as an alert, never each percent', () => {
  const idle = snapshot();
  const checking = withUpdate({ stage: 'checking', title: 'Checking for updates…', detail: 'Version 1.0.0 is installed.' });
  const texts = { stage: 'downloading', title: 'Downloading version 1.0.1', detail: 'Printing continues meanwhile.' };
  const downloading = withUpdate(Object.assign({ downloadPercent: 10, progress: '10%' }, texts));
  const further = withUpdate(Object.assign({ downloadPercent: 55, progress: '55%' }, texts));
  const failed = withUpdate({ stage: 'failed', failure: 'verification', title: 'The download could not be verified', detail: 'The file was deleted. Nothing was installed.' });
  const arabic = snapshot((p) => { p.culture = 'ar-SA'; Object.assign(p.update, { stage: 'failed', failure: 'download', title: 'x' }); });

  assert.equal(model.updateAnnouncement(null, idle), null);
  assert.deepEqual(model.updateAnnouncement(idle, checking), { text: 'Checking for updates… Version 1.0.0 is installed.', assertive: false });
  assert.deepEqual(model.updateAnnouncement(idle, downloading), { text: 'Downloading version 1.0.1. Printing continues meanwhile.', assertive: false });
  assert.equal(model.updateAnnouncement(downloading, further), null);
  assert.deepEqual(model.updateAnnouncement(further, failed), { text: 'The download could not be verified. The file was deleted. Nothing was installed.', assertive: true });
  assert.equal(model.updateAnnouncement(failed, idle), null);
  assert.equal(model.updateAnnouncement(idle, arabic), null);
});

test('the first setup follows the host, and its printer step stays until it is finished', () => {
  const at = (state, name) => snapshot((p) => { p.printing.state = state; p.printer.name = name === undefined ? 'POS-58' : name; });
  assert.equal(model.setupStep(at('notConnected'), null), 'connect');
  assert.equal(model.setupStep(at('printerNotChosen', null), 'connect'), 'printer');
  // Saved, but not finished: the step stays whatever the printer does meanwhile.
  for (const state of ['stopped', 'on', 'connecting', 'testMode', 'printerUnavailable', 'unreachable']) {
    assert.equal(model.setupStep(at(state), 'printer'), 'printer', state);
    // A connected computer with a printer never sees a setup, also right after connecting.
    assert.equal(model.setupStep(at(state), null), null, state);
    assert.equal(model.setupStep(at(state), 'connect'), null, state);
  }
  // What only the printer's own message can explain.
  for (const state of ['reconnect', 'disabled', 'updating', 'service']) {
    assert.equal(model.setupStep(at(state), 'printer'), null, state);
  }
  assert.equal(model.setupCanFinish(at('printerNotChosen', null)), false);
  assert.equal(model.setupCanFinish(at('stopped')), true);
  assert.equal(model.setupPrinterProblem(snapshot()), '');
  assert.notEqual(model.setupPrinterProblem(snapshot((p) => { p.printer.installed = []; })), '');
});

test('the model script uses no DOM, storage, network or dynamic code', () => {
  const source = fs.readFileSync(require.resolve('../../../src/Wasla.PrintBridge/WebShell/Assets/shell-model.js'), 'utf8');

  for (const forbidden of ['document.', 'localStorage', 'sessionStorage', 'fetch(', 'XMLHttpRequest', 'eval(', 'new Function', 'innerHTML']) {
    assert.equal(source.includes(forbidden), false, forbidden);
  }
});
