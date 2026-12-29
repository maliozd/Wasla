const test = require("node:test");
const assert = require("node:assert/strict");
const store = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-store.js");
const detailModal = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-detail-modal.js");

function flush() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

function deferredFetch() {
  const state = { calls: 0, pending: null };
  state.fetch = function () {
    state.calls += 1;
    let resolve;
    let reject;
    const promise = new Promise(function (res, rej) {
      resolve = res;
      reject = rej;
    });
    const pending = { resolve: resolve, reject: reject };
    state.pending = pending;
    return promise;
  };
  state.abort = function () {
    if (state.pending) {
      const pending = state.pending;
      state.pending = null;
      pending.reject(new Error("aborted"));
    }
  };
  return state;
}

function clock() {
  let now = 0;
  let seq = 1;
  const timers = [];
  return {
    setTimeout: function (fn, ms) {
      const id = seq++;
      timers.push({ id: id, fn: fn, at: now + ms, cleared: false });
      return id;
    },
    clearTimeout: function (id) {
      timers.forEach(function (timer) {
        if (timer.id === id) timer.cleared = true;
      });
    },
    advance: async function (ms) {
      now += ms;
      const due = timers
        .filter(function (timer) { return !timer.cleared && !timer.ran && timer.at <= now; })
        .sort(function (a, b) { return a.at - b.at; });
      for (const timer of due) {
        timer.ran = true;
        timer.fn();
        await flush();
      }
    }
  };
}

function guid(n) {
  return "00000000-0000-4000-8000-" + String(n).padStart(12, "0");
}

function snapshot(ids, patch) {
  const body = {
    serverTimeUtc: "2026-09-23T08:00:00Z",
    todayOrderCount: ids.length,
    cancelledOrderCount: 0,
    orders: ids.map(function (id) {
      return {
        id: id,
        displayNumber: "TY",
        platform: "TrendyolYemek",
        status: "New",
        receivedAtUtc: "2026-09-23T07:00:00Z",
        deliveredAtUtc: null,
        customerName: "Ada",
        totalAmount: 10,
        items: [{ productName: "Lahmacun", quantity: 1, notes: null }]
      };
    })
  };
  return Object.assign(body, patch || {});
}

function harness() {
  const time = clock();
  const http = deferredFetch();
  const accepted = [];
  const statuses = [];
  const coordinator = store.createRefreshCoordinator({
    intervalMs: 10000,
    timeoutMs: 15000,
    maxBackoffMs: 30000,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    createAbortController: function () { return { abort: http.abort }; },
    fetchSnapshot: http.fetch,
    onStatus: function (status) { statuses.push(status); },
    onAccepted: function (body, meta) { accepted.push({ ids: body.orders.map(function (order) { return order.id; }), meta: meta }); }
  });
  return { time: time, http: http, accepted: accepted, statuses: statuses, coordinator: coordinator };
}

test("first snapshot is the notification baseline", async function () {
  const h = harness();
  const pending = h.coordinator.start();
  await flush();
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2), guid(3)]) });
  const result = await pending;
  assert.equal(result.applied, true);
  assert.equal(result.isBaseline, true);
  assert.deepEqual(result.newIds, []);
  assert.deepEqual(h.accepted[0].meta.newIds, []);
});

test("later snapshots report only ids absent from the baseline", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]) });
  await first;
  await h.time.advance(10000);
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2), guid(3)]) });
  await flush();
  assert.deepEqual(h.accepted[1].meta.newIds, [guid(3)]);
  assert.equal(h.accepted[1].meta.isBaseline, false);
});

test("one in-flight request coalesces a second refresh", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  const second = h.coordinator.requestRefresh();
  assert.equal(h.http.calls, 1);
  assert.equal(first, second);
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
  await first;
  await flush();
  assert.equal(h.http.calls, 2);
});

test("a response started before a mutation cannot overwrite the later snapshot", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  const resolveStale = h.http.pending.resolve;
  const endMutation = h.coordinator.beginMutation();
  resolveStale({ kind: "ok", snapshot: snapshot([guid(9)]) });
  await first;
  assert.equal(h.accepted.length, 0);

  endMutation();
  await flush();
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(4)]) });
  await flush();
  assert.deepEqual(h.accepted.map(function (item) { return item.ids; }), [[guid(4)]]);
});

test("a failed refresh keeps the last snapshot and backs off", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
  await first;

  await h.time.advance(10000);
  h.http.pending.resolve({ kind: "error" });
  await flush();
  assert.deepEqual(h.statuses.at(-1), "stale");
  assert.equal(h.accepted.length, 1);

  await h.time.advance(1999);
  assert.equal(h.http.calls, 2);
  await h.time.advance(1);
  assert.equal(h.http.calls, 3);
});

test("retry backoff is capped", function () {
  assert.equal(store.nextBackoffMs(0, 30000), 2000);
  assert.equal(store.nextBackoffMs(1, 30000), 4000);
  assert.equal(store.nextBackoffMs(4, 30000), 30000);
  assert.equal(store.nextBackoffMs(8, 30000), 30000);
});

test("an html 500 is retried and a login redirect stops the loop", async function () {
  const h = harness();
  let parsed = false;
  const serverError = store.classifyResponse(
    { ok: false, status: 500, redirected: false, headers: { get: function () { return "text/html; charset=utf-8"; } } },
    "<!DOCTYPE html><html><body>server error</body></html>",
    function () { parsed = true; return {}; });
  assert.equal(serverError.kind, "error");
  assert.equal(parsed, false);
  assert.equal(store.classifyResponse(
    { ok: false, status: 502, redirected: false, headers: { get: function () { return "text/html"; } } },
    "<html>bad gateway</html>",
    function () { throw new Error("parsed"); }).kind, "error");
  assert.equal(store.classifyResponse(
    { ok: false, status: 503, redirected: false, headers: { get: function () { return "application/json"; } } },
    "",
    function () { throw new Error("parsed"); }).kind, "error");

  const login = store.classifyResponse(
    { ok: true, status: 200, redirected: true, url: "https://sushi-m.wasla.local:7200/auth/login?ReturnUrl=%2Forders%2Flive-data", headers: { get: function () { return "text/html"; } } },
    "<!DOCTYPE html><html><body>login</body></html>",
    function () { parsed = true; return {}; });
  assert.equal(login.kind, "session");
  assert.equal(parsed, false);
  assert.equal(store.classifyResponse(
    { ok: false, status: 401, redirected: false, headers: { get: function () { return "application/json"; } } },
    "{\"message\":\"unauthorized\"}",
    JSON.parse).kind, "session");

  const pending = h.coordinator.start();
  await flush();
  h.http.pending.resolve({ kind: "session" });
  await pending;
  await h.time.advance(60000);
  assert.equal(h.http.calls, 1);
  assert.equal(h.statuses.at(-1), "session");
});

test("an incomplete payload is not an empty success", function () {
  const result = store.classifyResponse(
    { ok: true, status: 200, redirected: false, headers: { get: function () { return "application/json"; } } },
    "{\"serverTimeUtc\":\"2026-09-23T08:00:00Z\"}",
    JSON.parse);
  assert.equal(result.kind, "error");
});

test("unchanged signature comparison stays cheap for thousands of orders", function () {
  const orders = [];
  for (let i = 0; i < 5700; i++) {
    orders.push({
      id: "00000000-0000-0000-0000-" + String(i).padStart(12, "0"),
      displayNumber: "TY-" + i,
      platform: "TrendyolYemek",
      status: "New",
      receivedAtUtc: "2026-09-22T08:00:00Z",
      deliveredAtUtc: null,
      customerName: "Customer <b>" + i + "</b>",
      totalAmount: 120.5,
      items: [
        { productName: "Lahmacun <img>", quantity: 1, notes: "<script>alert(1)</script>" },
        { productName: "Ayran", quantity: 2, notes: null }
      ]
    });
  }
  const payloadBytes = Buffer.byteLength(JSON.stringify({ serverTimeUtc: "2026-09-23T08:00:00Z", orders: orders }));
  const started = process.hrtime.bigint();
  let same = true;
  for (let i = 0; i < orders.length; i++) {
    const left = store.orderContentSignature(orders[i], "2026-09-23T08:00:00Z");
    const right = store.orderContentSignature(orders[i], "2026-09-23T08:00:00Z");
    if (left !== right) same = false;
  }
  const elapsedMs = Number(process.hrtime.bigint() - started) / 1e6;
  const changedStarted = process.hrtime.bigint();
  orders[10].status = "Preparing";
  let changed = 0;
  for (let i = 0; i < orders.length; i++) {
    const before = store.orderContentSignature(
      i === 10 ? Object.assign({}, orders[i], { status: "New" }) : orders[i],
      "2026-09-23T08:00:00Z");
    const after = store.orderContentSignature(orders[i], "2026-09-23T08:00:00Z");
    if (before !== after) changed += 1;
  }
  const changedMs = Number(process.hrtime.bigint() - changedStarted) / 1e6;
  console.log(JSON.stringify({
    orders: orders.length,
    payloadBytes: payloadBytes,
    unchangedSignatureMs: Number(elapsedMs.toFixed(1)),
    changedSignatureMs: Number(changedMs.toFixed(1)),
    changedCards: changed
  }));
  assert.equal(same, true);
  assert.equal(changed, 1);
  assert.ok(payloadBytes > 1000000);
  assert.equal(store.orderContentSignature(orders[0]), store.orderContentSignature(orders[0]));
  assert.notEqual(
    store.elapsedMinutes("2026-09-23T08:00:00Z", orders[0].receivedAtUtc),
    store.elapsedMinutes("2026-09-23T08:01:00Z", orders[0].receivedAtUtc));
  assert.equal(store.orderContentSignature(orders[0]).indexOf("1440"), -1);
});

test("live screen money shows the lira symbol while the locale only changes number formatting", function () {
  const samples = [100, 1230.10, 98765.43];
  function assertLira(value) {
    assert.equal(value.indexOf("₺") >= 0, true);
    assert.equal(value.indexOf("TRY"), -1);
    assert.equal((value.match(/₺/g) || []).length, 1);
  }
  const tr = samples.map(function (amount) { return store.formatAmount(amount, "tr-TR"); });
  const en = samples.map(function (amount) { return store.formatAmount(amount, "en-US"); });
  const ar = samples.map(function (amount) { return store.formatAmount(amount, "ar-SA"); });
  const ru = samples.map(function (amount) { return store.formatAmount(amount, "ru-RU"); });
  assert.deepEqual(tr, ["₺100,00", "₺1.230,10", "₺98.765,43"]);
  assert.equal(en[1].indexOf("1,230.10") >= 0, true);
  assert.equal(en[0].indexOf("100.00") >= 0, true);
  [tr, en, ar, ru].forEach(function (values) {
    values.forEach(function (value) {
      assertLira(value);
      assert.equal(value.indexOf("$"), -1);
      assert.equal(value.toUpperCase().indexOf("SAR"), -1);
      assert.equal(value.indexOf("₽"), -1);
      assert.equal(value.indexOf("RUB"), -1);
    });
  });
  assert.notEqual(tr[1], en[1]);
  assert.equal(store.formatAmount(1230.1, "tr-TR"), store.formatAmount(1230.10, "tr-TR"));
});

test("summary and paging counts use the culture's digits and grouping", function () {
  assert.equal(store.formatCount(0, "tr-TR"), "0");
  assert.equal(store.formatCount(52, "tr-TR"), "52");
  assert.equal(store.formatCount(1250, "tr-TR"), "1.250");
  assert.equal(store.formatCount(1250, "en-US"), "1,250");
  assert.equal(store.formatCount(1250, "ru-RU").replace(/\s/g, ""), "1250");
  // Arabic counts use Arabic-Indic digits, like the prices on the same screen.
  assert.equal(store.formatCount(52, "ar-SA"), "٥٢");
  assert.equal(store.formatCount(1250, "ar-SA"), "١٬٢٥٠");
  assert.equal(store.formatCount(1250), "1.250", "Turkish without a culture");
});

test("snapshots apply only after every pending mutation settles", async function () {
  const h = harness();
  const endA = h.coordinator.beginMutation();
  const endB = h.coordinator.beginMutation();
  endA();
  await flush();
  assert.equal(h.http.calls, 0);
  endB();
  await flush();
  assert.equal(h.http.calls, 1);
  const preparing = snapshot([guid(1)]);
  preparing.orders[0].status = "Preparing";
  h.http.pending.resolve({ kind: "ok", snapshot: preparing });
  await flush();
  assert.equal(h.accepted.length, 1);
  assert.equal(h.accepted[0].ids[0], guid(1));
  assert.equal(preparing.orders[0].status, "Preparing");
});

test("the other mutation finish order still coalesces one read", async function () {
  const h = harness();
  const endA = h.coordinator.beginMutation();
  const endB = h.coordinator.beginMutation();
  endB();
  await flush();
  assert.equal(h.http.calls, 0);
  endA();
  await flush();
  assert.equal(h.http.calls, 1);
});

test("an in-flight snapshot cannot apply while another mutation is unresolved", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  h.coordinator.beginMutation();
  h.coordinator.beginMutation();
  await first;
  assert.equal(h.accepted.length, 0);
  assert.equal(h.http.calls, 1);
});

test("a classified html 500 keeps the last snapshot and retries", async function () {
  const time = clock();
  let mode = "ok";
  const http = { calls: 0 };
  const accepted = [];
  const coordinator = store.createRefreshCoordinator({
    intervalMs: 10000,
    timeoutMs: 15000,
    maxBackoffMs: 30000,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    createAbortController: function () { return { abort: function () {} }; },
    fetchSnapshot: function () {
      http.calls += 1;
      if (mode === "ok") return Promise.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
      return Promise.resolve(store.classifyResponse(
        { ok: false, status: 500, redirected: false, headers: { get: function () { return "text/html"; } } },
        "<html>500</html>",
        JSON.parse));
    },
    onStatus: function () {},
    onAccepted: function (body) { accepted.push(body.orders[0].id); }
  });
  await coordinator.start();
  await flush();
  assert.deepEqual(accepted, [guid(1)]);
  mode = "error";
  await time.advance(10000);
  assert.equal(accepted.length, 1);
  assert.equal(coordinator.lastSnapshot().orders[0].id, guid(1));
  await time.advance(2000);
  assert.equal(http.calls, 3);
});

test("a malformed snapshot does not move the notification baseline", async function () {
  const h = harness();
  const first = h.coordinator.start();
  await flush();
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
  await first;
  await h.time.advance(10000);
  h.http.pending.resolve({
    kind: "ok",
    snapshot: { serverTimeUtc: "not-a-date", orders: [{ id: guid(2) }], todayOrderCount: 0, cancelledOrderCount: 0 }
  });
  await flush();
  assert.equal(h.accepted.length, 1);
  await h.time.advance(2000);
  h.http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]) });
  await flush();
  assert.deepEqual(h.accepted[1].meta.newIds, [guid(2)]);
  assert.equal(h.accepted[1].meta.isBaseline, false);
});

test("a failed render does not consume new ids", async function () {
  const time = clock();
  const http = deferredFetch();
  const seen = [];
  let fail = false;
  const coordinator = store.createRefreshCoordinator({
    intervalMs: 10000,
    timeoutMs: 15000,
    maxBackoffMs: 30000,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    createAbortController: function () { return { abort: http.abort }; },
    fetchSnapshot: http.fetch,
    onStatus: function () {},
    onAccepted: function (_body, meta) {
      if (fail) throw new Error("render failed");
      seen.push(meta.newIds.slice());
    }
  });
  const first = coordinator.start();
  await flush();
  http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
  await first;
  fail = true;
  await time.advance(10000);
  http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]) });
  await flush();
  assert.deepEqual(seen, [[]]);
  fail = false;
  await time.advance(2000);
  http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]) });
  await flush();
  assert.deepEqual(seen[1], [guid(2)]);
});

test("a minute boundary updates elapsed labels without rebuilding item nodes", function () {
  const document = fakeDocument();
  const previousDocument = globalThis.document;
  globalThis.document = document;
  const host = document.createElement("div");
  host.id = "ordersLiveScreenHost";
  const orders = [];
  for (let i = 0; i < 5700; i++) {
    orders.push({
      id: guid(i),
      displayNumber: "TY-" + i,
      platform: "TrendyolYemek",
      status: "New",
      receivedAtUtc: "2026-09-22T08:00:00Z",
      deliveredAtUtc: null,
      customerName: "Customer <b>" + i + "</b>",
      totalAmount: 120.5,
      items: [
        { productName: "Lahmacun <img>", quantity: 1, notes: "<script>alert(1)</script>" },
        { productName: "Ayran", quantity: 2, notes: null }
      ]
    });
  }
  let browser;
  try {
  browser = store.attachBrowser({
    opts: {
      displayCulture: "tr-TR",
      timeZoneId: "Europe/Istanbul",
      canManageOrders: true,
      messages: {
        elapsedMinutes: "{0} dk",
        viewDetails: "Detay",
        statusNewBadge: "Yeni",
        platformTrendyolYemek: "Trendyol",
        ordersFullscreenCustomer: "Müşteri",
        ordersFullscreenTotal: "Tutar",
        ordersFullscreenReceived: "Saat",
        ordersActions: "İşlemler"
      }
    },
    state: {},
    getMessage: function (key) { return this.opts.messages[key] || key; },
    showMessage: function () {},
    debugWarn: function () {},
    table: {},
    audio: {}
  }, { document: document, performance: { now: function () { return Date.now(); } } }, store);

  const initialStarted = process.hrtime.bigint();
  browser.renderSnapshot({ serverTimeUtc: "2026-09-23T08:00:00Z", orders: orders, todayOrderCount: 1, cancelledOrderCount: 0 });
  const initialMs = Number(process.hrtime.bigint() - initialStarted) / 1e6;
  const card = host.querySelector('[data-order-id="' + guid(10) + '"]');
  const item = card.querySelector(".wasla-live-screen-card__item");
  const image = card.querySelector("img");
  const action = card.querySelector("[data-order-action]");
  const elapsed = card.querySelector("[data-elapsed]");
  const before = elapsed.textContent;
  const minuteStarted = process.hrtime.bigint();
  const diff = browser.renderSnapshot({ serverTimeUtc: "2026-09-23T08:01:00Z", orders: orders, todayOrderCount: 1, cancelledOrderCount: 0 });
  const minuteMs = Number(process.hrtime.bigint() - minuteStarted) / 1e6;
  console.log(JSON.stringify({
    orders: 5700,
    initialRenderMs: Number(initialMs.toFixed(1)),
    minuteBoundaryMs: Number(minuteMs.toFixed(1)),
    timeUpdates: diff.timeUpdates,
    changedCards: diff.changed
  }));
  assert.equal(diff.changed, 0);
  // One page of the group is rendered (WAS-5); every rendered card follows the minute.
  assert.equal(host.querySelectorAll(".wasla-live-screen-card").length, 100);
  assert.equal(diff.timeUpdates, 100);
  assert.equal(card.querySelector(".wasla-live-screen-card__item"), item);
  assert.equal(card.querySelector("img"), image);
  assert.equal(card.querySelector("[data-order-action]"), action);
  assert.notEqual(card.querySelector("[data-elapsed]").textContent, before);
  assert.equal(card.querySelector("[data-elapsed]"), elapsed);
  assert.equal(item.querySelector(".wasla-live-screen-card__note").textContent, "<script>alert(1)</script>");
  } finally {
    globalThis.document = previousDocument;
  }
});

// WAS-318: a customer pickup carries the "Gel Al" marker beside its platform on the Live Screen; other modes, an unknown
// mode and practice orders do not, and a refresh that changes the mode adds or removes the marker in place.
test("a pickup order shows the Gel Al marker, and a refresh keeps it in step with the order's mode", function () {
  const document = fakeDocument();
  const previousDocument = globalThis.document;
  globalThis.document = document;
  const host = document.createElement("div");
  host.id = "ordersLiveScreenHost";
  function order(n, mode, extra) {
    return Object.assign({
      id: guid(n),
      displayNumber: "YS-" + n,
      platform: "Yemeksepeti",
      status: "Preparing",
      receivedAtUtc: "2026-09-23T07:50:00Z",
      deliveredAtUtc: null,
      customerName: "Musteri " + n,
      totalAmount: 100,
      fulfillmentMode: mode,
      items: [{ productName: "Lahmacun", quantity: 1, notes: null }]
    }, extra || {});
  }
  function snapshot(orders) {
    return { serverTimeUtc: "2026-09-23T08:00:00Z", orders: orders, todayOrderCount: orders.length, cancelledOrderCount: 0 };
  }
  function marker(id) {
    const card = host.querySelector('[data-order-id="' + id + '"]');
    assert.ok(card, "card " + id);
    return card.querySelector("[data-fulfillment-badge]");
  }
  try {
    const browser = store.attachBrowser({
      opts: {
        displayCulture: "tr-TR",
        timeZoneId: "Europe/Istanbul",
        canManageOrders: true,
        messages: {
          elapsedMinutes: "{0} dk",
          viewDetails: "Detay",
          statusNewBadge: "Yeni",
          platformYemeksepeti: "Yemeksepeti",
          ordersFullscreenTotal: "Tutar",
          ordersActions: "İşlemler",
          demoBadge: "Deneme",
          fulfillmentPickup: "Gel Al",
          fulfillmentPickupHint: "Müşteri siparişi restorandan teslim alır"
        }
      },
      state: {},
      getMessage: function (key) { return this.opts.messages[key] || key; },
      showMessage: function () {},
      debugWarn: function () {},
      table: {},
      audio: {}
    }, { document: document, performance: { now: function () { return Date.now(); } } }, store);

    browser.renderSnapshot(snapshot([
      order(1, "CustomerPickup"),
      order(2, "PlatformCourier"),
      order(3, "RestaurantCourier"),
      order(4, null),
      order(5, "CustomerPickup", { isDemo: true })
    ]));

    const pickup = marker(guid(1));
    assert.ok(pickup);
    assert.equal(pickup.querySelector(".wasla-fulfillment-badge__text").textContent, "Gel Al");
    assert.equal(pickup.title, "Müşteri siparişi restorandan teslim alır");
    // The Board card gives the marker its own line under the head; the List row keeps it beside the platform.
    assert.ok(/wasla-live-card__fulfillment|orders-card-platform/.test(pickup.parentElement.className), pickup.parentElement.className);
    assert.equal(marker(guid(2)), null);
    assert.equal(marker(guid(3)), null);
    assert.equal(marker(guid(4)), null);
    assert.equal(marker(guid(5)), null);

    browser.renderSnapshot(snapshot([
      order(1, "PlatformCourier"),
      order(2, "CustomerPickup"),
      order(3, "RestaurantCourier"),
      order(4, null),
      order(5, "CustomerPickup", { isDemo: true })
    ]));

    assert.equal(marker(guid(1)), null);
    assert.ok(marker(guid(2)));
    assert.equal(host.querySelectorAll("[data-fulfillment-badge]").length, 1);
  } finally {
    globalThis.document = previousDocument;
  }
});

// WAS-320: a ready pickup the server says the restaurant completes offers "Picked up by customer"; any other ready order
// offers nothing. A refresh that changes the server's answer redraws the action.
test("a ready pickup the restaurant completes offers the handover, and only that order", function () {
  const document = fakeDocument();
  const previousDocument = globalThis.document;
  globalThis.document = document;
  const host = document.createElement("div");
  host.id = "ordersLiveScreenHost";
  function order(n, completes, extra) {
    return Object.assign({
      id: guid(n),
      displayNumber: "YS-" + n,
      platform: "Yemeksepeti",
      status: "ReadyForPickup",
      receivedAtUtc: "2026-09-23T07:50:00Z",
      deliveredAtUtc: null,
      customerName: "Musteri " + n,
      totalAmount: 100,
      fulfillmentMode: "CustomerPickup",
      restaurantCompletesPickup: completes,
      items: [{ productName: "Hardal Burger", quantity: 1, notes: null }]
    }, extra || {});
  }
  function snapshot(orders) {
    return { serverTimeUtc: "2026-09-23T08:00:00Z", orders: orders, todayOrderCount: orders.length, cancelledOrderCount: 0 };
  }
  function actions(id) {
    const card = host.querySelector('[data-order-id="' + id + '"]');
    assert.ok(card, "card " + id);
    return card.querySelectorAll("[data-order-action]").map(function (button) {
      return button.getAttribute("data-order-action") + ":" + button.textContent;
    });
  }
  try {
    const browser = store.attachBrowser({
      opts: {
        displayCulture: "tr-TR",
        timeZoneId: "Europe/Istanbul",
        canManageOrders: true,
        messages: {
          elapsedMinutes: "{0} dk",
          viewDetails: "Detay",
          statusNewBadge: "Yeni",
          platformYemeksepeti: "Yemeksepeti",
          ordersFullscreenTotal: "Tutar",
          ordersActions: "İşlemler",
          ordersMarkPickedUp: "Müşteriye teslim edildi",
          fulfillmentPickup: "Gel Al",
          fulfillmentPickupHint: "Müşteri siparişi restorandan teslim alır"
        }
      },
      state: {},
      getMessage: function (key) { return this.opts.messages[key] || key; },
      showMessage: function () {},
      debugWarn: function () {},
      table: {},
      audio: {}
    }, { document: document, performance: { now: function () { return Date.now(); } } }, store);

    browser.renderSnapshot(snapshot([
      order(1, true),
      order(2, false),
      order(3, true, { status: "Preparing" }),
      order(4, true, { isDemo: true })
    ]));

    assert.deepEqual(actions(guid(1)), ["mark-delivered:Müşteriye teslim edildi"]);
    assert.deepEqual(actions(guid(2)), []);
    assert.deepEqual(actions(guid(4)), []);

    browser.renderSnapshot(snapshot([
      order(1, false),
      order(2, true),
      order(3, true, { status: "Preparing" }),
      order(4, true, { isDemo: true })
    ]));

    assert.deepEqual(actions(guid(1)), []);
    assert.deepEqual(actions(guid(2)), ["mark-delivered:Müşteriye teslim edildi"]);
  } finally {
    globalThis.document = previousDocument;
  }
});

test("pending audio cannot delay polling or notify the same order again after a mutation", async function () {
  const time = clock();
  const http = deferredFetch();
  const document = fakeDocument();
  const previousDocument = globalThis.document;
  const previousFetch = globalThis.fetch;
  const host = document.createElement("div");
  host.id = "ordersLiveScreenHost";
  globalThis.document = document;
  globalThis.fetch = http.fetch;
  let finishAudio;
  let audioFinished = false;
  let soundCalls = 0;
  let browserNotifications = 0;
  const highlighted = [];
  const audio = new Promise(function (resolve) { finishAudio = resolve; });
  function respond(ids) {
    http.pending.resolve({
      ok: true, status: 200, redirected: false,
      headers: { get: function () { return "application/json"; } },
      text: async function () { return JSON.stringify(snapshot(ids)); }
    });
  }
  try {
    const browser = store.attachBrowser({
      opts: { displayCulture: "tr-TR", timeZoneId: "Europe/Istanbul" },
      state: { notificationSettings: { newOrderSoundEnabled: true, showBrowserNotification: true } },
      getMessage: function (key) { return key; },
      table: {
        markOrdersAsRecentlyNew: function (ids) { highlighted.push(ids.slice()); },
        applyNewOrderVisualState: function () {},
        scheduleNewOrderHighlightCleanup: function () {}
      },
      audio: {
        isSoundUnlocked: function () { return true; },
        playSoundNow: function () {
          soundCalls += 1;
          return audio.then(function () { audioFinished = true; });
        },
        showBrowserNotificationIfAllowed: function () { browserNotifications += 1; }
      }
    }, { setTimeout: time.setTimeout, clearTimeout: time.clearTimeout }, store);
    const baseline = browser.start();
    await flush();
    respond([guid(1)]);
    await baseline;
    assert.equal(soundCalls, 0);
    assert.equal(browserNotifications, 0);
    assert.deepEqual(highlighted, []);

    let accepted = false;
    const arrival = browser.requestRefresh().then(function (result) { accepted = result.applied; });
    await flush();
    respond([guid(1), guid(2)]);
    await flush();
    assert.equal(soundCalls, 1);
    assert.equal(accepted, true, "snapshot acceptance must finish while audio is pending");
    assert.equal(audioFinished, false);
    await arrival;

    const endMutation = browser.beginMutation();
    await time.advance(10000);
    assert.equal(http.calls, 2, "polling stays paused while the mutation is open");
    endMutation();
    await flush();
    assert.equal(http.calls, 3);
    respond([guid(1), guid(2)]);
    await flush();
    assert.equal(soundCalls, 1);
    assert.deepEqual(highlighted, [[guid(2)]]);

    await time.advance(10000);
    assert.equal(http.calls, 4, "scheduled polling must continue before audio finishes");
    respond([guid(1), guid(2)]);
    await flush();
    assert.equal(audioFinished, false);
    finishAudio();
    await flush();
    assert.equal(soundCalls, 1);
    assert.equal(browserNotifications, 1);
  } finally {
    finishAudio();
    await flush();
    globalThis.document = previousDocument;
    globalThis.fetch = previousFetch;
  }
});

for (const failure of ["throw", "reject"]) {
  test("notification " + failure + " preserves accepted state and the normal polling interval", async function () {
    const time = clock();
    const http = deferredFetch();
    const statuses = [];
    let notifications = 0;
    const coordinator = store.createRefreshCoordinator({
      setTimeout: time.setTimeout,
      clearTimeout: time.clearTimeout,
      createAbortController: function () { return { abort: http.abort }; },
      fetchSnapshot: http.fetch,
      onStatus: function (status) { statuses.push(status); },
      onAccepted: function () {},
      onNotify: function (body) {
        assert.equal(coordinator.lastSnapshot(), body);
        notifications += 1;
        if (failure === "throw") throw new Error("notification failed");
        return Promise.reject(new Error("notification failed"));
      }
    });
    const baseline = coordinator.start();
    await flush();
    http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1)]) });
    await baseline;
    assert.equal(notifications, 0);
    const arrival = coordinator.requestRefresh();
    await flush();
    const body = snapshot([guid(1), guid(2)]);
    http.pending.resolve({ kind: "ok", snapshot: body });
    assert.equal((await arrival).applied, true);
    await flush();
    assert.equal(coordinator.lastSnapshot(), body);
    assert.deepEqual(statuses, ["ok", "ok"]);
    await time.advance(9999);
    assert.equal(http.calls, 2);
    await time.advance(1);
    assert.equal(http.calls, 3);
    http.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]) });
    await flush();
    assert.equal(notifications, 1);
  });
}

function fakeDocument() {
  const byId = new Map();
  let doc;
  function El(tag) {
    this.tagName = String(tag || "div").toUpperCase();
    this.nodeType = 1;
    this.childNodes = [];
    this.parentElement = null;
    this.attrs = {};
    this.className = "";
    this.hidden = false;
  }
  El.prototype = {
    get children() {
      return this.childNodes.filter(function (node) { return node.nodeType === 1; });
    },
    get firstChild() { return this.childNodes[0] || null; },
    get firstElementChild() { return this.children[0] || null; },
    get nextElementSibling() {
      if (!this.parentElement) return null;
      const kids = this.parentElement.children;
      return kids[kids.indexOf(this) + 1] || null;
    },
    get classList() {
      const self = this;
      function names() { return self.className.split(/\s+/).filter(Boolean); }
      function write(list) { self.className = list.join(" "); }
      return {
        toggle: function (name, on) {
          const current = names();
          const has = current.indexOf(name) >= 0;
          const enable = on === undefined ? !has : !!on;
          const next = current.filter(function (item) { return item !== name; });
          if (enable) next.push(name);
          write(next);
        },
        add: function () {
          const next = names();
          for (let i = 0; i < arguments.length; i++) {
            if (next.indexOf(arguments[i]) < 0) next.push(arguments[i]);
          }
          write(next);
        },
        remove: function () {
          const drop = Array.prototype.slice.call(arguments);
          write(names().filter(function (name) { return drop.indexOf(name) < 0; }));
        },
        contains: function (name) { return names().indexOf(name) >= 0; }
      };
    },
    get style() {
      if (!this._style) {
        const props = {};
        this._style = {
          setProperty: function (name, value) { props[name] = String(value); },
          removeProperty: function (name) { delete props[name]; },
          getPropertyValue: function (name) { return props[name] || ""; }
        };
      }
      return this._style;
    },
    set textContent(value) {
      this.childNodes = [{ nodeType: 3, textContent: value == null ? "" : String(value), parentElement: this }];
    },
    get textContent() {
      return this.childNodes.map(function (node) { return node.textContent || ""; }).join("");
    },
    set id(value) {
      this._id = value;
      byId.set(value, this);
    },
    get id() { return this._id || ""; },
    setAttribute: function (name, value) { this.attrs[name] = String(value); },
    getAttribute: function (name) { return Object.prototype.hasOwnProperty.call(this.attrs, name) ? this.attrs[name] : null; },
    hasAttribute: function (name) { return Object.prototype.hasOwnProperty.call(this.attrs, name); },
    removeAttribute: function (name) { delete this.attrs[name]; },
    appendChild: function (node) {
      if (node.parentElement && node.parentElement.removeChild) node.parentElement.removeChild(node);
      node.parentElement = this;
      this.childNodes.push(node);
      return node;
    },
    removeChild: function (node) {
      if (node.contains && node.contains(doc.activeElement)) doc.activeElement = doc.body;
      const index = this.childNodes.indexOf(node);
      if (index >= 0) this.childNodes.splice(index, 1);
      node.parentElement = null;
      return node;
    },
    insertBefore: function (node, ref) {
      if (node.parentElement && node.parentElement.removeChild) node.parentElement.removeChild(node);
      node.parentElement = this;
      const index = ref ? this.childNodes.indexOf(ref) : -1;
      if (index < 0) this.childNodes.push(node);
      else this.childNodes.splice(index, 0, node);
      return node;
    },
    remove: function () {
      if (this.parentElement) this.parentElement.removeChild(this);
    },
    replaceWith: function (node) {
      const parent = this.parentElement;
      const index = parent.childNodes.indexOf(this);
      if (node.parentElement && node.parentElement.removeChild) node.parentElement.removeChild(node);
      node.parentElement = parent;
      parent.childNodes.splice(index, 1, node);
      this.parentElement = null;
    },
    contains: function (node) {
      while (node) { if (node === this) return true; node = node.parentElement; }
      return false;
    },
    closest: function (selector) {
      let node = this;
      while (node) { if (matches(node, selector)) return node; node = node.parentElement; }
      return null;
    },
    focus: function () { doc.activeElement = this; },
    addEventListener: function () {},
    querySelector: function (selector) { return queryAll(this, selector)[0] || null; },
    querySelectorAll: function (selector) { return queryAll(this, selector); }
  };
  function matchSimple(el, selector) {
    if (!selector) return false;
    if (selector.charAt(0) === "." && selector.indexOf("[") < 0) {
      return el.className.split(/\s+/).indexOf(selector.slice(1)) >= 0;
    }
    if (selector.charAt(0) === "[" && selector.charAt(selector.length - 1) === "]") {
      const body = selector.slice(1, -1);
      const eq = body.indexOf("=");
      if (eq < 0) return el.getAttribute(body) !== null;
      let expected = body.slice(eq + 1).trim();
      if ((expected.charAt(0) === '"' && expected.charAt(expected.length - 1) === '"') ||
          (expected.charAt(0) === "'" && expected.charAt(expected.length - 1) === "'")) {
        expected = expected.slice(1, -1);
      }
      return el.getAttribute(body.slice(0, eq).trim()) === expected;
    }
    if (selector.indexOf("[") >= 0 || selector.indexOf(".") > 0) {
      const tokens = selector.match(/(\.[a-zA-Z0-9_-]+|\[[^\]]+\]|[a-zA-Z][\w-]*)/g);
      if (tokens && tokens.join("") === selector) {
        return tokens.every(function (token) { return matchSimple(el, token); });
      }
    }
    return el.tagName === selector.toUpperCase();
  }
  function matches(el, selector) {
    const parts = selector.split(",");
    if (parts.length > 1) return parts.some(function (part) { return matches(el, part.trim()); });
    return matchSimple(el, selector.trim());
  }
  function walk(node, visit) {
    node.childNodes.forEach(function (child) {
      if (child.nodeType !== 1) return;
      visit(child);
      walk(child, visit);
    });
  }
  function queryAll(root, selector) {
    if (selector.indexOf(",") >= 0) {
      const seen = [];
      selector.split(",").forEach(function (part) {
        queryAll(root, part.trim()).forEach(function (node) {
          if (seen.indexOf(node) < 0) seen.push(node);
        });
      });
      return seen;
    }
    const parts = selector.trim().split(/\s+/);
    let current = [root];
    parts.forEach(function (part) {
      const next = [];
      current.forEach(function (node) {
        walk(node, function (desc) {
          if (matches(desc, part)) next.push(desc);
        });
      });
      current = next;
    });
    return current;
  }
  doc = {
    addEventListener: function () {},
    dispatchEvent: function () { return true; },
    createElement: function (tag) { return new El(tag); },
    createTextNode: function (text) { return { nodeType: 3, textContent: String(text), parentElement: null }; },
    getElementById: function (id) { return byId.get(id) || null; },
    documentElement: { lang: "tr-TR" }
  };
  doc.body = new El("body");
  doc.activeElement = doc.body;
  return doc;
}

function boardHarness(canManageOrders = true, extras) {
  const previous = globalThis.document;
  const doc = fakeDocument();
  globalThis.document = doc;
  const host = doc.createElement("div");
  host.id = "ordersLiveScreenHost";
  doc.body.appendChild(host);
  let view = "board";
  const options = extras || {};
  const browser = store.attachBrowser({
    opts: Object.assign({ displayCulture: options.culture || "tr-TR", timeZoneId: "Europe/Istanbul", canManageOrders }, options.opts),
    liveView: { getView: () => view },
    getMessage: options.getMessage || (key => key),
    liveDetailModal: options.liveDetailModal,
    acceptDeadline: options.acceptDeadline,
    acceptToast: options.acceptToast,
    audio: options.audio
  }, options.global || {}, store);
  return { doc, host, browser,
    view: value => { view = value; },
    card: id => host.querySelector('.wasla-live-screen-card[data-order-id="' + id + '"]'),
    restore: () => { globalThis.document = previous; }
  };
}

// WAS-319: after Ready a card offers what the server says the restaurant reports: its own courier's departure, then the
// delivery. The delivered button names the question it asks: whether the platform is told, or the order ends in Wasla.
test("the courier steps follow the server's answer for each order, and a practice order has none", () => {
  const h = boardHarness();
  const own = { restaurantReportsCourierSteps: true, restaurantCompletesDelivery: true };
  const inWasla = { restaurantCompletesDelivery: true, deliveryIsKnownOnlyToWasla: true };
  const ids = [1, 2, 3, 4, 5, 6, 7].map(guid);
  const statuses = ["ReadyForPickup", "ReadyForPickup", "OnTheWay", "OnTheWay", "OnTheWay", "ReadyForPickup", "OnTheWay"];
  const read = answers => {
    const body = snapshot(ids);
    body.orders.forEach((order, i) => Object.assign(order, { status: statuses[i], isDemo: i > 4 }, answers[i]));
    return body;
  };
  const steps = () => ids.map(id => h.host.querySelector('[data-order-id="' + id + '"]').querySelectorAll("[data-order-action]")
    .map(b => [b.getAttribute("data-order-action"), b.getAttribute("data-order-variant"), b.textContent].filter(Boolean).join("/")).join());
  const left = "hand-to-courier/ordersHandToCourier";
  const told = "mark-delivered/delivery/ordersMarkDelivered";
  const waslaOnly = "mark-delivered/delivery-in-wasla/ordersMarkDelivered";
  try {
    h.view("list");
    h.browser.renderSnapshot(read([own, inWasla, own, inWasla, {}, own, own]));
    assert.deepEqual(steps(), [left, "", told, waslaOnly, "", "", ""]);

    // The same statuses with another answer from the server: the cards follow it.
    h.browser.renderSnapshot(read([{}, own, inWasla, {}, own, own, own]));
    assert.deepEqual(steps(), ["", left, waslaOnly, "", told, "", ""]);

    // The Board's On the way box has one line per order, which opens the order: the step is in its window.
    h.view("board");
    h.browser.renderSnapshot(read([own, inWasla, own, inWasla, {}, own, own]));
    assert.deepEqual(steps(), [left, "", "", "", "", "", ""]);
  } finally { h.restore(); }
});

test("a snapshot whose courier steps are not yes or no is refused", () => {
  for (const field of ["restaurantReportsCourierSteps", "restaurantCompletesDelivery", "deliveryIsKnownOnlyToWasla"]) {
    const body = snapshot([guid(1)]);
    body.orders[0][field] = "true";
    assert.deepEqual(store.validateSnapshot(body), { ok: false, reason: field });
    body.orders[0][field] = true;
    assert.equal(store.validateSnapshot(body).ok, true);
  }
});

test("demo cards never change operational column counts or new-order notifications in any view", () => {
  const h = boardHarness();
  try {
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      const body = snapshot([guid(1), guid(2)]);
      body.orders[1].isDemo = true;
      h.browser.renderSnapshot(body);
      assert.equal(h.host.querySelectorAll("[data-board-count]").reduce((n, e) => n + Number(e.textContent), 0), 1);
      assert.deepEqual(store.collectNewIds(new Set([guid(1)]), body.orders, true), []);
      body.orders.push(Object.assign({}, body.orders[0], { id: guid(3) }));
      assert.deepEqual(store.collectNewIds(new Set([guid(1)]), body.orders, true), [guid(3)]);
    }
  } finally { h.restore(); }
});

test("Focus renders demo controls locally and leaves real detail loading available", () => {
  let reads = 0;
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => { reads++; return Promise.resolve(true); } } });
  try {
    h.view("focus");
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].isDemo = true;
    h.browser.renderSnapshot(body);
    h.browser.selectOrder(guid(1), true);
    assert.equal(reads, 0);
    const card = h.host.querySelector("[data-wasla-demo-card]");
    assert.ok(card);
    assert.equal(card.querySelector("[data-order-action]").getAttribute("data-wasla-demo"), "true");
    body.orders[0].status = "OnTheWay";
    h.browser.renderSnapshot(body);
    const onTheWay = h.host.querySelector("[data-wasla-demo-card]");
    assert.equal(onTheWay.getAttribute("data-order-status"), "OnTheWay");
    assert.equal(onTheWay.querySelector("[data-order-action]"), null, "the platform courier delivers; no restaurant action");
    h.browser.selectOrder(guid(2), true);
    assert.equal(reads, 1);
  } finally { h.restore(); }
});

test("A new practice order offers Approve but no Reject in Board, List or Focus; real orders keep Reject", () => {
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => Promise.resolve(true) } });
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].status = "New";
    body.orders[0].isDemo = true;
    body.orders[1].status = "New";
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      if (view === "focus") h.browser.selectOrder(guid(1), true);
      const demoActions = h.host.querySelectorAll("[data-order-action]")
        .filter(b => b.getAttribute("data-order-id") === guid(1))
        .map(b => b.getAttribute("data-order-action"));
      assert.deepEqual(demoActions, ["approve"], view + ": practice order is only approved");
      if (view !== "focus") {
        const realActions = h.host.querySelectorAll("[data-order-action]")
          .filter(b => b.getAttribute("data-order-id") === guid(2))
          .map(b => b.getAttribute("data-order-action"));
        assert.deepEqual(realActions, ["approve", "reject"], view + ": real orders are unchanged");
      }
    }
  } finally { h.restore(); }
});

test("Courier steps offer no manual Hand to courier or Delivered action in Board, List or Focus, real or demo", () => {
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => Promise.resolve(true) } });
  try {
    const body = snapshot([guid(1), guid(2), guid(3), guid(4), guid(5)]);
    body.orders[0].status = "OnTheWay";
    body.orders[1].status = "OnTheWay";
    body.orders[1].isDemo = true;
    body.orders[2].status = "Delivered";
    body.orders[3].status = "ReadyForPickup";
    body.orders[4].status = "Preparing";
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      if (view === "focus") h.browser.selectOrder(guid(2), true);
      const actions = h.host.querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action"));
      assert.equal(actions.indexOf("mark-delivered"), -1, view + " must not render mark-delivered");
      assert.equal(actions.indexOf("hand-to-courier"), -1, view + " must not render hand-to-courier");
      if (view !== "focus") assert.ok(actions.indexOf("mark-ready") >= 0, view + ": Mark ready stays the last restaurant action");
      for (const id of [guid(1), guid(2), guid(4)]) {
        const withActions = h.host.querySelectorAll("[data-order-action]").filter(b => b.getAttribute("data-order-id") === id);
        assert.equal(withActions.length, 0, view + ": courier-step order " + id + " has no restaurant action");
      }
      const delivered = h.host.querySelectorAll("[data-order-status='Delivered']");
      assert.ok(delivered.length > 0 || view === "focus", view + " still shows Delivered orders");
    }
  } finally { h.restore(); }
});

test("Board groups actual statuses, keeps item notes and authorized actions, and moves the same card with focus", () => {
  const h = boardHarness();
  try {
    const body = snapshot([1, 2, 3, 4, 5, 6].map(guid));
    const statuses = ["New", "New", "Preparing", "ReadyForPickup", "OnTheWay", "Delivered"];
    body.orders.forEach((o, i) => { o.status = statuses[i]; });
    body.orders[1].items[0].notes = "<script>not markup</script>";
    h.browser.renderSnapshot(body);
    const columns = h.host.querySelectorAll("[data-board-column]");
    assert.equal(columns.length, 5);
    assert.deepEqual(columns.map(c => c.querySelector("[data-board-count]").textContent), ["2", "1", "1", "1", "1"]);
    const cards = h.host.querySelectorAll(".wasla-live-screen-card");
    const accepted = cards[1];
    assert.equal(accepted.getAttribute("data-order-status"), "New");
    assert.equal(accepted.querySelector("[data-status-badge]").textContent, "statusNew");
    assert.deepEqual(accepted.querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action")), ["approve", "reject"]);
    assert.equal(cards[2].querySelector("[data-order-action]").getAttribute("data-order-action"), "mark-ready");
    assert.deepEqual(cards[0].querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action")), ["approve", "reject"]);
    assert.equal(accepted.querySelector(".wasla-live-screen-card__note").textContent, "<script>not markup</script>");
    assert.equal(h.host.querySelectorAll("script").length, 0);
    const item = accepted.querySelector(".wasla-live-screen-card__item");
    accepted.querySelector("[data-order-action]").focus();
    body.orders[1].status = "Preparing";
    const diff = h.browser.renderSnapshot(body);
    assert.equal(diff.changed, 1);
    assert.equal(accepted.parentElement.getAttribute("data-board-list"), "preparing");
    assert.equal(accepted.querySelector(".wasla-live-screen-card__item"), item);
    assert.equal(h.doc.activeElement, accepted.querySelector("[data-order-action]"));
    assert.equal(h.doc.activeElement.getAttribute("data-order-action"), "mark-ready");
    assert.equal(h.browser.renderSnapshot(body).moved, 0);

    const modalButton = h.doc.createElement("button");
    h.doc.body.appendChild(modalButton);
    modalButton.focus();
    body.orders[1].status = "ReadyForPickup";
    h.browser.renderSnapshot(body);
    assert.equal(h.doc.activeElement, modalButton, "polling must not steal focus from the modal");

    accepted.querySelector("[data-order-detail]").focus();
    body.orders = body.orders.filter(o => o.id !== guid(2) && o.id !== guid(6));
    assert.equal(h.browser.renderSnapshot(body).removed, 2);
    assert.equal(h.doc.activeElement, h.host, "removed orders leave a keyboard focus target");
    // Completed is a summary, closed by default: its count says 0 and its empty text shows once it is opened.
    assert.equal(columns[4].querySelector("[data-board-count]").textContent, "0");
    assert.equal(columns[4].querySelector("[data-board-empty]").hidden, true);
    h.browser.toggleSummary("completed");
    assert.equal(columns[4].querySelector("[data-board-empty]").hidden, false);
  } finally { h.restore(); }
});

test("Grouped list uses Board groups once, shows customer and address, and reuses unchanged rows", () => {
  const h = boardHarness(false);
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].status = "New";
    body.orders[1].status = "New";
    body.orders[0].customerName = "Ada";
    body.orders[0].customerAddress = "Ada Street 4";
    body.orders[0].customerNote = "Zili çalmayın, arayın.";
    body.orders[1].customerName = "Hidden Customer";
    body.orders[1].customerAddress = "   ";
    body.orders[1].customerNote = "   ";
    body.orders[1].items[0].notes = "<b>not html</b>";
    body.orders[1].items.push({ productName: "Ayran", quantity: 1, notes: "   " });
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 1);
    assert.equal(h.host.querySelectorAll("[data-order-note]").length, 1);
    const boardNote = h.host.querySelector("[data-order-note]");
    assert.equal(boardNote.querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");
    const boardBody = boardNote.parentElement;
    assert.equal(boardBody.className.indexOf("orders-card-body") >= 0, true);
    assert.equal(boardBody.children[0].className.indexOf("wasla-live-card__identity") >= 0, true);
    assert.equal(boardBody.children[1].className.indexOf("wasla-live-board-items") >= 0, true);
    assert.equal(boardBody.children[2], boardNote, "the order note follows the products");
    assert.equal(boardBody.children[3].className.indexOf("wasla-live-card__footer") >= 0, true);
    assert.equal(h.host.querySelector(".wasla-live-screen-card__items").contains(boardNote), false);
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 2);

    h.view("list");
    const switched = h.browser.renderSnapshot(body);
    assert.equal(switched.changed, 2);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-groups").length, 1);
    assert.equal(h.host.querySelectorAll(".orders-card-grid").length, 0);
    assert.equal(h.host.querySelectorAll("[data-board-column]").length, 5);
    const rows = h.host.querySelectorAll(".wasla-live-screen-card");
    assert.equal(rows.length, 2);
    assert.equal(new Set(rows.map(row => row.getAttribute("data-order-id"))).size, 2);
    assert.equal(rows[0].getAttribute("data-live-layout"), "list");
    assert.equal(rows[0].parentElement.getAttribute("data-board-list"), "new");
    assert.equal(rows[1].parentElement.getAttribute("data-board-list"), "new");
    assert.equal(rows[0].querySelector("[data-status-badge]"), null, "the group's heading names the status");
    assert.deepEqual(rows[0].children.map(part => part.className.split(" ").pop()),
      ["wasla-live-list-row__identity", "wasla-live-list-row__content", "wasla-live-list-row__customer", "wasla-live-list-row__actions"]);
    const identity = rows[0].querySelector(".wasla-live-list-row__identity");
    const headline = identity.firstElementChild;
    assert.deepEqual(headline.children.map(part => part.className.split(" ").pop()),
      ["wasla-live-screen-card__code", "orders-card-platform", "wasla-live-list-row__elapsed"], "the number, the platform, the waiting time");
    assert.equal(headline.contains(rows[0].querySelector("[data-elapsed]")), true);
    assert.equal(rows[0].querySelector(".wasla-live-list-row__meta").contains(rows[0].querySelector("[data-received]")), true);
    const timeLabel = rows[0].querySelector("[data-order-time-label]");
    assert.equal(timeLabel.textContent, "ordersFullscreenReceived");
    assert.equal(timeLabel.className.indexOf("visually-hidden") < 0, true, "an import time that stands in for the order time says so");
    const customer = rows[0].querySelector(".wasla-live-list-row__customer");
    assert.equal(customer.firstElementChild.className, "wasla-live-list-row__total");
    assert.equal(customer.firstElementChild.firstElementChild.textContent, "listTotal: ");
    assert.equal(customer.contains(rows[0].querySelector("[data-customer-name]")), true);
    assert.equal(rows[0].querySelector("[data-customer-name]").textContent, "Ada");
    assert.equal(rows[0].querySelector("[data-customer-address]").textContent, "Ada Street 4");
    assert.equal(rows[0].querySelector("[data-customer-address]").hidden, false);
    assert.equal(rows[1].querySelector("[data-customer-name]").textContent, "Hidden Customer");
    assert.equal(rows[1].querySelector("[data-customer-address]").hidden, true);
    const orderNote = rows[0].querySelector("[data-order-note]");
    assert.equal(orderNote !== null, true);
    assert.equal(rows[0].querySelector(".wasla-live-list-row__content").children[1], orderNote, "the order note follows the products");
    assert.equal(orderNote.querySelector(".wasla-live-list-row__order-note-label").textContent, "orderNote");
    assert.equal(orderNote.querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");
    assert.equal(rows[1].querySelector("[data-order-note]"), null);
    body.orders[0].customerNote = "   ";
    h.browser.renderSnapshot(body);
    assert.equal(rows[0].querySelector("[data-order-note]"), null);
    body.orders[0].customerNote = "Zili çalmayın, arayın.";
    h.browser.renderSnapshot(body);
    assert.equal(rows[0].querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");
    const note = rows[1].querySelector(".wasla-live-screen-card__note");
    assert.equal(note.textContent, "<b>not html</b>");
    assert.equal(note.children.length, 0);
    assert.equal(note.parentElement.children[note.parentElement.children.indexOf(note) - 1].textContent, "itemNote: ");
    assert.equal(rows[1].querySelectorAll(".wasla-live-screen-card__note").length, 1);
    assert.notEqual(rows[0].querySelector("[data-received]").textContent, "");
    assert.equal(h.host.querySelectorAll("[data-order-action]").length, 0);
    assert.equal(h.host.querySelectorAll("[data-order-detail]").length, 2);
    assert.equal(h.host.querySelector('[data-board-column="preparing"] [data-board-empty]').hidden, false);

    const row = id => h.host.querySelectorAll(".wasla-live-screen-card").find(el => el.getAttribute("data-order-id") === id);
    const item = rows[1].querySelector(".wasla-live-screen-card__item");
    const again = h.browser.renderSnapshot(body);
    assert.equal(again.changed, 0);
    assert.equal(again.moved, 0);
    assert.equal(row(guid(2)).querySelector(".wasla-live-screen-card__item"), item);

    body.serverTimeUtc = "2026-09-23T08:01:00Z";
    const minute = h.browser.renderSnapshot(body);
    assert.equal(minute.changed, 0);
    assert.equal(minute.timeUpdates, 2);
    assert.equal(row(guid(2)).querySelector(".wasla-live-screen-card__item"), item);
    assert.equal(row(guid(2)).querySelector("[data-order-detail]").parentElement, row(guid(2)).querySelector("[data-order-actions]").parentElement);
    body.orders[1].totalAmount = 1023.9;
    const priced = h.browser.renderSnapshot(body);
    assert.equal(priced.changed, 1);
    assert.equal(row(guid(2)).querySelector("[data-total]").textContent, "₺1.023,90");

    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll(".wasla-live-groups").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 1);
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 2);
    assert.equal(row(guid(1)).getAttribute("data-live-layout"), "board");
    assert.equal(row(guid(1)).querySelector("[data-customer-name]"), null);
    assert.equal(row(guid(1)).querySelector("[data-customer-address]"), null);
    assert.equal(row(guid(1)).textContent.indexOf("Ada") < 0, true);
    assert.equal(row(guid(1)).querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");
    h.view("list");
    h.browser.renderSnapshot(snapshot([]));
    assert.equal(h.host.querySelectorAll(".wasla-live-groups [data-board-column]").length, 0);
    assert.equal(h.host.querySelector(".wasla-live-empty").getAttribute("data-live-empty"), "none");
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
  } finally { h.restore(); }
});

test("Board places the order note after the products, before the total and actions, and keeps only elapsed time", () => {
  const h = boardHarness();
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].customerNote = "Güvenliğe bırakmayın, 3. kata çıkarabilir misiniz?";
    body.orders[0].items = [
      { productName: "Cacık", quantity: 1, notes: null },
      { productName: "Kuru Fasulye", quantity: 1, notes: "Yağı mümkünse az olsun." }
    ];
    body.orders[0].receivedAtUtc = "2026-09-22T16:30:00Z";
    body.orders[1].customerNote = null;
    h.browser.renderSnapshot(body);
    const card = h.card(guid(1));
    const classes = Array.from(card.querySelector(".orders-card-body").children).map(el => el.className);
    assert.deepEqual(classes.map(name => name.split(" ")[0]),
      ["wasla-live-card__identity", "wasla-live-board-items", "wasla-live-board-order-note", "wasla-live-card__footer"]);
    const note = card.querySelector("[data-order-note-text]");
    assert.equal(note.textContent, "Güvenliğe bırakmayın, 3. kata çıkarabilir misiniz?");
    assert.equal(note.title, note.textContent);
    assert.equal(card.querySelector(".wasla-live-board-items").contains(note), false);
    const item = card.querySelectorAll(".wasla-live-screen-card__item")[1];
    assert.equal(item.querySelector(".wasla-live-screen-card__product").textContent, "Kuru Fasulye");
    assert.equal(item.querySelector(".wasla-live-screen-card__note").textContent, "Yağı mümkünse az olsun.");
    assert.equal(card.querySelector("[data-received]"), null);
    assert.equal(card.querySelector("[data-received-row]"), null);
    assert.notEqual(card.querySelector("[data-elapsed]").textContent, "");
    assert.equal(card.textContent.indexOf("2026") < 0, true);
    assert.equal(card.querySelector("[data-status-badge]") !== null, true);
    assert.equal(card.querySelector("[data-total]") !== null, true);
    const plain = h.card(guid(2));
    assert.equal(plain.querySelector("[data-order-note]"), null);
    assert.equal(plain.querySelector("[data-received]"), null);
    assert.equal(plain.querySelector(".orders-card-body").children[0].className.indexOf("wasla-live-card__identity") >= 0, true);
    assert.equal(plain.querySelector(".orders-card-body").children[1].className.indexOf("wasla-live-board-items") >= 0, true);
    assert.equal(plain.querySelector(".orders-card-body").children[2].className.indexOf("wasla-live-card__footer") >= 0, true, "without a note the footer follows the products");
    assert.notEqual(plain.querySelector("[data-elapsed]").textContent, "");

    h.view("list");
    h.browser.renderSnapshot(body);
    const list = h.card(guid(1));
    assert.notEqual(list.querySelector("[data-received]"), null);
    assert.equal(list.querySelector("[data-order-note]").className.indexOf("wasla-live-list-row__order-note") >= 0, true);
    assert.equal(list.querySelector(".wasla-live-board-order-note"), null);
  } finally { h.restore(); }
});

test("Grouped list keeps lifecycle actions and moves a row without rebuilding its products", () => {
  const h = boardHarness(true);
  try {
    const body = snapshot([guid(1), guid(2)]);
    h.view("list");
    h.browser.renderSnapshot(body);
    const row = id => h.host.querySelectorAll(".wasla-live-screen-card").find(el => el.getAttribute("data-order-id") === id);
    const accepted = row(guid(2));
    const item = accepted.querySelector(".wasla-live-screen-card__item");
    assert.deepEqual(row(guid(1)).querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action")), ["approve", "reject"]);
    assert.equal(accepted.querySelector("[data-order-action]").getAttribute("data-order-action"), "approve");
    accepted.querySelector("[data-order-action]").focus();
    body.orders[1].status = "Preparing";
    const diff = h.browser.renderSnapshot(body);
    assert.equal(diff.changed, 1);
    assert.equal(row(guid(2)), accepted);
    assert.equal(accepted.parentElement.getAttribute("data-board-list"), "preparing");
    assert.equal(accepted.querySelector(".wasla-live-screen-card__item"), item);
    assert.equal(h.doc.activeElement.getAttribute("data-order-action"), "mark-ready");
    assert.equal(h.host.querySelector('[data-board-column="new"] [data-board-count]').textContent, "1");
    assert.equal(h.host.querySelector('[data-board-column="preparing"] [data-board-count]').textContent, "1");

    const modalButton = h.doc.createElement("button");
    h.doc.body.appendChild(modalButton);
    modalButton.focus();
    body.orders[1].status = "ReadyForPickup";
    h.browser.renderSnapshot(body);
    assert.equal(h.doc.activeElement, modalButton);
  } finally { h.restore(); }
});

test("view preference defaults to Board and preserves cards/list even when storage is unavailable", () => {
  const vm = require("node:vm");
  const fs = require("node:fs");
  const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-view.js"), "utf8");
  for (const saved of [null, "invalid", "board", "cards", "list", "focus", "throws"]) {
    let init;
    let rendered = 0;
    let written;
    const O = { opts: { pageMode: "liveDisplay" }, liveStore: { refreshView: () => rendered++ } };
    vm.runInNewContext(source, {
      window: { WaslaOrders: O },
      document: { getElementById: () => null, querySelectorAll: () => [], addEventListener: (name, fn) => { if (name === "DOMContentLoaded") init = fn; } },
      localStorage: { getItem: () => { if (saved === "throws") throw Error("denied"); return saved; }, setItem: (key, value) => { written = value; } }
    });
    init();
    assert.equal(O.liveView.getView(), saved === "list" || saved === "board" || saved === "focus" ? saved : "board");
    assert.equal(written, saved === "cards" ? "board" : undefined, "only a retired cards preference is migrated");
    O.liveView.setView("list");
    assert.equal(written, "list");
    assert.equal(rendered, 2);
  }
});

for (const count of [30, 5755]) {
  test("Board synthetic " + count + " orders retains all IDs and avoids unchanged DOM moves", () => {
    const h = boardHarness();
    try {
      const body = snapshot(Array.from({ length: count }, (_, i) => guid(i + 1)));
      const statuses = ["New", "New", "Preparing", "ReadyForPickup", "OnTheWay", "Delivered"];
      body.orders.forEach((o, i) => { o.status = statuses[i % 6]; });
      const start = performance.now();
      h.browser.renderSnapshot(body);
      const first = performance.now();
      const unchanged = h.browser.renderSnapshot(body);
      const next = performance.now();
      // Each group renders one page (WAS-5); the rest stays one "Show more" away.
      const groupSizes = {};
      body.orders.forEach(o => {
        const key = o.status === "New" ? "new" : o.status === "Preparing" ? "preparing"
          : o.status === "ReadyForPickup" ? "ready" : o.status === "OnTheWay" ? "on-the-way" : "completed";
        groupSizes[key] = (groupSizes[key] || 0) + 1;
      });
      const rendered = Object.values(groupSizes).reduce((sum, size) => sum + Math.min(size, 100), 0);
      // On the way and Completed are one summary line per order on the Board (3+2).
      assert.equal(h.host.querySelectorAll(".wasla-live-screen-card, .wasla-live-summary-row").length, rendered);
      assert.equal(unchanged.moved, 0);
      assert.equal(unchanged.changed, 0);
      assert.equal(unchanged.timeUpdates, 0);
      body.serverTimeUtc = "2026-09-23T08:01:00Z";
      const minute = h.browser.renderSnapshot(body);
      const end = performance.now();
      assert.equal(minute.timeUpdates, rendered);
      assert.equal(minute.changed, 0);
      assert.equal(minute.moved, 0);
      console.log(JSON.stringify({ fixture: "Board fake DOM (no layout/paint)", count, initialMs: +(first-start).toFixed(1), unchangedMs: +(next-first).toFixed(1), minuteMs: +(end-next).toFixed(1) }));
    } finally { h.restore(); }
  });
}

// WAS-5: a large active-order set renders one page per group; every order stays reachable through "Show more".
function largeBody(newCount, acceptedCount, extra) {
  const orders = [];
  for (let i = 0; i < newCount + acceptedCount; i++) {
    orders.push({
      id: guid(i + 1),
      displayNumber: "YS-" + (900000 + i),
      platform: "Yemeksepeti",
      status: "New",
      // Newest first in the group: order 1 is the newest.
      receivedAtUtc: new Date(Date.UTC(2026, 9, 14, 12, 0, 0) - i * 60000).toISOString(),
      deliveredAtUtc: null,
      customerName: "Zeynep",
      totalAmount: 10,
      items: [{ productName: "Lahmacun", quantity: 1, notes: null }]
    });
  }
  (extra || []).forEach(o => orders.push(o));
  return { serverTimeUtc: "2026-10-14T12:00:00Z", todayOrderCount: 53, cancelledOrderCount: 0, orders };
}

const pagingMessages = key => ({
  groupShowing: "Showing {0} of {1}",
  groupShowMore: "Show {0} more"
})[key] || key;

function renderedIds(h, selector) {
  return h.host.querySelectorAll(selector || ".wasla-live-screen-card").map(node => node.getAttribute("data-order-id"));
}

test("a large snapshot renders one page per group, says so, and keeps every order reachable", () => {
  const h = boardHarness(true, { getMessage: pagingMessages });
  try {
    const body = largeBody(5312, 438);
    const first = h.browser.renderSnapshot(body);
    const column = h.host.querySelector('[data-board-column="new"]');
    assert.equal(first.added, 100, "one page of the New column");
    assert.equal(column.querySelector("[data-board-count]").textContent, "5750", "the column still counts every order");
    const more = column.querySelector("[data-live-more]");
    assert.ok(more, "the column says it shows only part of its orders");
    assert.equal(more.querySelector("[data-live-more-status]").textContent, "Showing 100 of 5.750");
    const button = more.querySelector("[data-live-show-more]");
    assert.equal(button.tagName, "BUTTON");
    assert.equal(button.textContent, "Show 100 more");
    assert.equal(button.getAttribute("aria-describedby"), more.querySelector("[data-live-more-status]").id);
    assert.deepEqual(renderedIds(h), body.orders.slice(0, 100).map(o => o.id), "the newest orders come first");
    assert.equal(column.querySelector("[data-board-list]").querySelector("[data-live-more]"), null, "the list holds only orders");

    // Next page: the first page is kept as it was, nothing is rebuilt.
    const firstCard = h.card(guid(1));
    h.browser.showMoreInGroup("new");
    assert.equal(h.card(guid(1)), firstCard);
    assert.equal(renderedIds(h).length, 200);
    assert.equal(column.querySelector("[data-live-more-status]").textContent, "Showing 200 of 5.750");

    // Every order can be reached, each exactly once, and the control goes away at the end.
    while (column.querySelector("[data-live-show-more]")) h.browser.showMoreInGroup("new");
    const all = renderedIds(h);
    assert.equal(all.length, 5750);
    assert.equal(new Set(all).size, 5750);
    assert.deepEqual(all, body.orders.map(o => o.id));
    assert.equal(column.querySelector("[data-live-more]"), null);
  } finally { h.restore(); }
});

test("a restaurant-sized column renders as before, without a Show more control", () => {
  const h = boardHarness(true, { getMessage: pagingMessages });
  try {
    h.browser.renderSnapshot(largeBody(100, 0));
    assert.equal(renderedIds(h).length, 100);
    assert.equal(h.host.querySelector("[data-live-more]"), null);
  } finally { h.restore(); }
});

test("an unchanged large snapshot moves, rebuilds and re-creates nothing", () => {
  const h = boardHarness(true, { getMessage: pagingMessages });
  try {
    const body = largeBody(5312, 438);
    h.browser.renderSnapshot(body);
    const again = h.browser.renderSnapshot(JSON.parse(JSON.stringify(body)));
    assert.deepEqual([again.added, again.removed, again.changed, again.moved, again.timeUpdates], [0, 0, 0, 0, 0]);
  } finally { h.restore(); }
});

test("a new order enters the first page and the oldest rendered one moves behind Show more", () => {
  const h = boardHarness(true, { getMessage: pagingMessages });
  try {
    const body = largeBody(300, 0);
    h.browser.renderSnapshot(body);
    const fresh = Object.assign({}, body.orders[0], { id: guid(9999), displayNumber: "YS-NEW", receivedAtUtc: "2026-10-14T12:00:30Z" });
    const next = h.browser.renderSnapshot(Object.assign({}, body, { orders: [fresh].concat(body.orders) }));
    assert.equal(next.added, 1);
    assert.equal(next.removed, 1);
    assert.equal(renderedIds(h)[0], guid(9999));
    assert.equal(renderedIds(h).length, 100);
    assert.equal(h.card(guid(100)), null, "the 100th order now waits behind Show more");
    assert.equal(h.host.querySelector("[data-live-more-status]").textContent, "Showing 100 of 301");
  } finally { h.restore(); }
});

test("the focused card, the open details and the practice order stay rendered beyond the page", () => {
  let openId = null;
  const h = boardHarness(true, { getMessage: pagingMessages, liveDetailModal: { getOpenOrderId: () => openId } });
  try {
    const demo = { id: guid(8888), displayNumber: "DEMO", platform: "Yemeksepeti", status: "New", isDemo: true,
      receivedAtUtc: "2026-10-01T12:00:00Z", deliveredAtUtc: null, customerName: "Demo", totalAmount: 1, items: [] };
    const body = largeBody(300, 0, [demo]);
    h.browser.renderSnapshot(body);
    assert.ok(h.card(guid(8888)), "the practice order is never paged out");
    h.browser.showMoreInGroup("new");
    h.card(guid(150)).querySelector("[data-order-detail]").focus();
    openId = guid(160);
    // 120 newer orders push both beyond the two rendered pages; they stay rendered.
    const newer = Array.from({ length: 120 }, (_, i) => Object.assign({}, body.orders[0], {
      id: guid(20000 + i), receivedAtUtc: new Date(Date.UTC(2026, 9, 14, 12, 1, 0) + i * 1000).toISOString() }));
    h.browser.renderSnapshot(Object.assign({}, body, { orders: newer.concat(body.orders) }));
    assert.ok(h.card(guid(150)), "the card holding focus stays");
    assert.ok(h.card(guid(160)), "the open details' order stays, so focus can return to its button");
    assert.ok(h.card(guid(8888)));
    assert.equal(new Set(renderedIds(h)).size, renderedIds(h).length);
    assert.equal(h.card(guid(140)), null, "an order that is neither focused nor open waits behind Show more");
  } finally { h.restore(); }
});

test("Board, List and Focus page the same groups and never duplicate or lose an order", async () => {
  const h = boardHarness(true, {
    getMessage: pagingMessages,
    liveDetailModal: { loadPanel: () => Promise.resolve(true), cancelPanel: () => {} }
  });
  try {
    const body = largeBody(5312, 438);
    h.browser.renderSnapshot(body);
    h.browser.showMoreInGroup("new");
    for (const view of ["list", "focus", "board", "focus", "list", "board"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      await flush();
      const selector = view === "focus" ? "[data-focus-select]" : ".wasla-live-screen-card";
      const ids = renderedIds(h, selector);
      assert.equal(ids.length, 200, view + ": the revealed pages are kept across views");
      assert.equal(new Set(ids).size, 200, view + ": no duplicate order");
      assert.deepEqual(ids, body.orders.slice(0, 200).map(o => o.id), view);
      assert.equal(h.host.querySelectorAll("[data-live-more]").length, 1, view + ": one control for the one paged group");
      assert.equal(h.host.querySelector('[data-board-column="new"] [data-board-count]').textContent, "5750", view);
    }
  } finally { h.restore(); }
});

function paintDetail(container, action) {
  while (container.firstChild) container.removeChild(container.firstChild);
  const wrap = document.createElement("div");
  wrap.className = "wasla-live-detail";
  const actions = document.createElement("div");
  actions.className = "wasla-live-detail__actions";
  const button = document.createElement("button");
  button.setAttribute("data-order-action", action);
  actions.appendChild(button);
  wrap.appendChild(actions);
  container.appendChild(wrap);
}

test("Focus keeps Board groups, selects the first order once, and ignores unchanged snapshots", async () => {
  let loads = 0;
  const h = boardHarness(true, {
    liveDetailModal: {
      loadPanel: function (container) {
        loads += 1;
        paintDetail(container, "approve");
        return Promise.resolve(true);
      },
      cancelPanel: function () {}
    }
  });
  try {
    const body = snapshot([guid(1), guid(2), guid(3)]);
    body.orders[0].status = "New";
    body.orders[0].displayNumber = "TY-10000000000000000001";
    body.orders[0].customerName = "Secret Customer";
    body.orders[0].items = [
      { productName: "Soup", quantity: 1, notes: "no onion" },
      { productName: "Rice", quantity: 2, notes: null },
      { productName: "Tea", quantity: 1, notes: null }
    ];
    body.orders[1].status = "New";
    body.orders[1].customerName = "Other Customer";
    body.orders[2].status = "Preparing";
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-groups").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-focus").length, 1);
    assert.equal(h.host.querySelectorAll("[data-board-column]").length, 5);
    const entries = h.host.querySelectorAll("[data-focus-select]");
    assert.equal(entries.length, 3);
    assert.equal(entries[0].parentElement.getAttribute("data-board-list"), "new");
    assert.equal(entries[1].parentElement.getAttribute("data-board-list"), "new");
    assert.equal(entries[2].parentElement.getAttribute("data-board-list"), "preparing");
    assert.equal(entries[0].getAttribute("aria-pressed"), "true");
    assert.equal(entries[0].querySelector("[data-status-badge]").textContent, "statusNew");
    assert.equal(entries[1].querySelector("[data-status-badge]").textContent, "statusNew");
    assert.equal(entries[0].querySelector("[data-order-code]").textContent, "TY-10000000000000000001");
    assert.equal(entries[0].querySelector("[data-product-summary]").textContent.indexOf("1× Soup"), 0);
    assert.equal(entries[0].querySelector("[data-product-summary]").textContent.indexOf("Tea"), -1);
    assert.equal(entries[0].querySelector("[data-product-summary]").textContent.indexOf("no onion"), -1);
    assert.equal(h.host.textContent.indexOf("Secret Customer"), -1);
    assert.equal(h.host.querySelectorAll("[data-focus-select] [data-order-action]").length, 0);
    assert.equal(h.browser.getSelectedOrderId(), guid(1));
    assert.equal(loads, 1);
    await flush();
    h.browser.renderSnapshot(body);
    assert.equal(loads, 1);
    const summary = entries[0].querySelector("[data-product-summary]");
    body.serverTimeUtc = "2026-09-23T08:01:00Z";
    const timed = h.browser.renderSnapshot(body);
    assert.equal(timed.changed, 0);
    assert.equal(timed.timeUpdates, 3);
    assert.equal(entries[0].querySelector("[data-product-summary]"), summary);
    assert.equal(loads, 1);

    const header = h.doc.createElement("button");
    h.doc.body.appendChild(header);
    header.focus();
    body.orders.unshift({
      id: guid(9),
      displayNumber: "NEW-1",
      platform: "Yemeksepeti",
      status: "New",
      receivedAtUtc: "2026-09-23T07:59:00Z",
      deliveredAtUtc: null,
      customerName: "Incoming",
      totalAmount: 5,
      items: [{ productName: "Water", quantity: 1, notes: null }]
    });
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.getSelectedOrderId(), guid(1));
    assert.equal(h.doc.activeElement, header);
    assert.equal(loads, 1);
  } finally { h.restore(); }
});

test("Focus keeps a status change selected, moves its group, and drops outdated actions", async () => {
  let calls = 0;
  let second;
  const h = boardHarness(true, {
    liveDetailModal: {
      loadPanel: function (container) {
        calls += 1;
        if (calls === 1) {
          paintDetail(container, "approve");
          return Promise.resolve(true);
        }
        return new Promise(function (resolve) { second = { container: container, resolve: resolve }; });
      },
      cancelPanel: function () {}
    }
  });
  try {
    const body = snapshot([guid(1), guid(2)]);
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    const selected = h.host.querySelectorAll("[data-focus-select]")[0];
    assert.equal(h.host.querySelector("[data-order-action]").getAttribute("data-order-action"), "approve");
    body.orders[0].status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.getSelectedOrderId(), guid(1));
    assert.equal(selected.parentElement.getAttribute("data-board-list"), "preparing");
    assert.equal(selected.getAttribute("aria-pressed"), "true");
    assert.equal(h.host.querySelector("[data-order-action]"), null);
    assert.equal(calls, 2);
    paintDetail(second.container, "mark-ready");
    second.resolve(true);
    await flush();
    assert.equal(h.host.querySelector("[data-order-action]").getAttribute("data-order-action"), "mark-ready");
  } finally { h.restore(); }
});

test("Focus detail failure can be retried without treating the failed snapshot as fresh", async () => {
  let calls = 0;
  const h = boardHarness(true, {
    liveDetailModal: {
      loadPanel: function (container) {
        calls += 1;
        while (container.firstChild) container.removeChild(container.firstChild);
        if (calls === 1) {
          const retry = document.createElement("button");
          retry.setAttribute("data-focus-detail-retry", "");
          retry.textContent = "detailRetry";
          container.appendChild(retry);
          return Promise.resolve(false);
        }
        paintDetail(container, "approve");
        return Promise.resolve(true);
      },
      cancelPanel: function () {}
    }
  });
  try {
    const body = snapshot([guid(1)]);
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.host.querySelector("[data-focus-detail-retry]").textContent, "detailRetry");
    h.browser.renderSnapshot(body);
    assert.equal(calls, 1);
    h.browser.retrySelectedDetail();
    await flush();
    assert.equal(calls, 2);
    assert.equal(h.host.querySelector("[data-order-action]").getAttribute("data-order-action"), "approve");
  } finally { h.restore(); }
});

test("removing the selected order cancels its detail request and ignores a late response", async () => {
  const pending = [];
  const h = boardHarness(true, {
    liveDetailModal: wiredDetailClient(pending)
  });
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].customerName = "Secret Customer";
    h.view("focus");
    h.browser.renderSnapshot(body);
    const detail = h.host.querySelector("[data-focus-detail]");
    assert.equal(pending.length, 1);
    body.orders = [body.orders[1]];
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.getSelectedOrderId(), null);
    assert.equal(pending[0].signal.aborted, true);
    assert.equal(detail.querySelector(".wasla-live-empty").getAttribute("data-live-empty"), "selectOrder");
    assert.equal(detail.textContent.indexOf("selectOrder") >= 0, true);
    assert.equal(h.host.querySelectorAll("[data-focus-select]").length, 1);
    assert.equal(h.host.textContent.indexOf("Secret Customer"), -1);
    const placeholder = detail.querySelector(".wasla-live-empty");
    pending[0].resolve({ ok: true, text: async () => "<button data-order-action='approve'>Late</button>" });
    await flush();
    assert.equal(detail.querySelector(".wasla-live-empty"), placeholder);
    assert.equal(detail.querySelector("[data-order-action]"), null);
    assert.equal(detail.innerHTML, undefined);
    assert.equal(h.browser.getSelectedOrderId(), null);
  } finally { h.restore(); }
});

test("leaving Focus cancels a pending detail request", async () => {
  const pending = [];
  const notes = [];
  let fetches = 0;
  const previousFetch = global.fetch;
  global.fetch = function () {
    fetches += 1;
    return Promise.reject(new Error("snapshot"));
  };
  const h = boardHarness(true, {
    audio: { showBrowserNotificationIfAllowed: function () { notes.push("notify"); } },
    liveDetailModal: wiredDetailClient(pending)
  });
  try {
    const body = snapshot([guid(1), guid(2)]);
    h.browser.renderSnapshot(body);
    h.view("list");
    h.browser.renderSnapshot(body);
    h.view("focus");
    h.browser.renderSnapshot(body);
    const detail = h.host.querySelector("[data-focus-detail]");
    assert.equal(pending.length, 1);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-groups").length, 0);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(pending[0].signal.aborted, true);
    assert.equal(h.host.querySelector(".wasla-live-focus"), null);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 1);
    pending[0].resolve({ ok: true, text: async () => "<p>LATE</p>" });
    await flush();
    assert.equal(detail.innerHTML, undefined);
    assert.equal(fetches, 0);
    assert.deepEqual(notes, []);
  } finally {
    global.fetch = previousFetch;
    h.restore();
  }
});

test("a late detail response cannot replace a newer Focus selection", async () => {
  const doc = fakeDocument();
  const container = doc.createElement("div");
  container.isConnected = true;
  const pending = [];
  const client = detailModal.createDetailClient({
    fetch: function (url, options) {
      return new Promise(function (resolve) {
        pending.push({ url: url, signal: options.signal, resolve: resolve });
      });
    },
    getMessage: function (key) { return key; },
    urlFor: function (id) { return "/panel/" + id; },
    document: doc
  });
  const first = client.load(container, guid(1), "focus");
  const second = client.load(container, guid(2), "focus");
  assert.equal(pending[0].signal.aborted, true);
  pending[0].resolve({ ok: true, text: async () => "<p>AAA</p>" });
  assert.equal(await first, false);
  assert.notEqual(container.innerHTML, "<p>AAA</p>");
  pending[1].resolve({ ok: true, text: async () => "<p>BBB</p>" });
  assert.equal(await second, true);
  assert.equal(container.innerHTML, "<p>BBB</p>");
});

test("the Orders side window reads its own view, keeps the order on screen when a read fails, and ignores a late answer", async () => {
  const doc = fakeDocument();
  const container = doc.createElement("div");
  container.isConnected = true;
  const pending = [];
  const events = [];
  const client = detailModal.createDetailClient({
    fetch: function (url, options) {
      return new Promise(function (resolve) { pending.push({ url: url, signal: options.signal, resolve: resolve }); });
    },
    getMessage: function (key) { return key; },
    urlFor: function (id, consumer) { return detailModal.detailUrl("/orders/{id}/detail-panel", id, consumer); },
    document: doc,
    onReplacing: function () { events.push("replacing " + container.innerHTML); },
    onLoaded: function () { events.push("loaded " + container.innerHTML); },
    failWindow: function (status) { events.push("failed " + status); }
  });

  const first = client.load(container, guid(1), "window");
  assert.equal(pending[0].url, "/orders/" + guid(1) + "/detail-panel?view=window");
  pending[0].resolve({ ok: true, text: async () => "<p>NEW</p>" });
  assert.equal(await first, true);

  const late = client.load(container, guid(1), "window");
  const newer = client.load(container, guid(1), "window");
  assert.equal(pending[1].signal.aborted, true);
  pending[2].resolve({ ok: true, text: async () => "<p>PREPARING</p>" });
  assert.equal(await newer, true);
  pending[1].resolve({ ok: true, text: async () => "<p>LATE</p>" });
  assert.equal(await late, false);
  assert.equal(container.innerHTML, "<p>PREPARING</p>");

  const failing = client.load(container, guid(1), "window");
  pending[3].resolve({ ok: false, status: 503, text: async () => "" });
  assert.equal(await failing, false);
  assert.equal(container.innerHTML, "<p>PREPARING</p>");
  assert.equal(events.filter(function (e) { return e.indexOf("failed") === 0; }).length, 1);
  assert.equal(events.indexOf("replacing <p>NEW</p>") < events.indexOf("loaded <p>PREPARING</p>"), true);

  // A followed redirect answers 200 with another page: never shown as the order.
  const redirected = client.load(container, guid(1), "window");
  pending[4].resolve({ ok: true, status: 200, redirected: true, text: async () => "<html>other page</html>" });
  assert.equal(await redirected, false);
  assert.equal(container.innerHTML, "<p>PREPARING</p>");
});

test("detail failure renders a retry control for the current Focus selection", async () => {
  const doc = fakeDocument();
  const container = doc.createElement("div");
  container.isConnected = true;
  let fail = true;
  const client = detailModal.createDetailClient({
    fetch: function () {
      return Promise.resolve(fail
        ? { ok: false, status: 503, text: async () => "" }
        : { ok: true, text: async () => "<p>ready</p>" });
    },
    getMessage: function (key) { return key; },
    urlFor: function (id) { return "/panel/" + id; },
    document: doc
  });
  assert.equal(await client.load(container, guid(1), "focus"), false);
  assert.equal(container.querySelector("[data-focus-detail-retry]").textContent, "detailRetry");
  fail = false;
  assert.equal(await client.load(container, guid(1), "focus"), true);
  assert.equal(container.innerHTML, "<p>ready</p>");
});

test("narrow Focus shows the queue until an order is chosen", () => {
  const page = {
    scrollY: 480,
    scrollTo: function (to) { page.scrollY = to.behavior === "instant" ? to.top : null; },
    matchMedia: function () { return { matches: true, addEventListener: function () {}, addListener: function () {} }; }
  };
  const h = boardHarness(true, {
    global: page,
    liveDetailModal: {
      loadPanel: function (container) {
        paintDetail(container, "approve");
        return Promise.resolve(true);
      },
      cancelPanel: function () {}
    }
  });
  try {
    const body = snapshot([guid(1)]);
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.getSelectedOrderId(), null);
    assert.equal(h.host.querySelector("[data-focus-detail] .wasla-live-empty").getAttribute("data-live-empty"), "selectOrder");
    assert.equal(h.host.querySelectorAll("[data-focus-select]").length, 1);
    assert.equal(h.host.querySelector(".wasla-live-focus").className.indexOf("wasla-live-focus--show-detail"), -1);
    h.browser.selectOrder(guid(1), true);
    assert.equal(h.host.querySelector(".wasla-live-focus").className.indexOf("wasla-live-focus--show-detail") >= 0, true);
    // The order opens at its top with focus on the way back; the queue comes back where the page was.
    const back = h.host.querySelector("[data-focus-back]");
    assert.equal(back.textContent, "backToQueue");
    assert.equal(h.doc.activeElement === back, true);
    assert.equal(page.scrollY, 0);
    const opener = h.host.querySelector("[data-focus-select]");
    h.browser.showQueue();
    assert.equal(h.host.querySelector(".wasla-live-focus").className.indexOf("wasla-live-focus--show-detail"), -1);
    assert.equal(h.doc.activeElement === opener, true);
    assert.equal(page.scrollY, 480);
  } finally { h.restore(); }
});

test("a Focus line names the platform's codes, a pre-order and a pickup only when they apply", () => {
  const h = boardHarness();
  try {
    const body = snapshot([guid(1), guid(2), guid(3), guid(4)]);
    body.orders[0].waslaOrderNumber = 151;
    preOrder(body.orders[1], "2026-09-23T16:30:00Z", "CustomerPickup").fulfillmentMode = "CustomerPickup";
    body.orders[2].fulfillmentMode = "CustomerPickup";
    body.orders[2].requestedTime = { atUtc: "2026-09-23T11:45:00Z", kind: "CustomerPickup" };
    body.orders[3].fulfillmentMode = "CustomerPickup";
    h.view("focus");
    h.browser.renderSnapshot(body);
    const line = id => focusEntry(h.host, id);
    const pickupTime = id => { const el = line(id).querySelector("[data-pickup-line-time]"); return el && el.textContent; };
    assert.equal(line(guid(1)).querySelector("[data-order-code]").textContent, "151");
    assert.equal(line(guid(1)).querySelector(".wasla-live-focus-entry__code").title, "151 · TY");
    assert.equal(line(guid(1)).querySelector("[data-preorder-badge]"), null);
    assert.equal(line(guid(1)).querySelector("[data-fulfillment-badge]"), null);
    // A pre-order that is collected names its time once, with the pre-order.
    assert.equal(shownBadge(line(guid(2))).time, "19:30");
    assert.equal(line(guid(2)).querySelector("[data-fulfillment-badge]") !== null, true);
    assert.equal(pickupTime(guid(2)), null);
    assert.equal(line(guid(3)).querySelector("[data-fulfillment-badge]") !== null, true);
    assert.equal(pickupTime(guid(3)), "14:45");
    assert.equal(line(guid(4)).querySelector("[data-fulfillment-badge]") !== null, true);
    assert.equal(pickupTime(guid(4)), null);
    // The status is in the group's heading; the line keeps the words for a screen reader only.
    assert.equal(line(guid(3)).querySelector("[data-status-badge]").className, "visually-hidden");

    // A later time and a cancelled pickup time reach the line that is already there.
    const kept = line(guid(3));
    body.orders[2].requestedTime.atUtc = "2026-09-23T12:10:00Z";
    h.browser.renderSnapshot(body);
    assert.equal(line(guid(3)) === kept, true);
    assert.equal(pickupTime(guid(3)), "15:10");
    body.orders[2].requestedTime = null;
    h.browser.renderSnapshot(body);
    assert.equal(pickupTime(guid(3)), null);
  } finally { h.restore(); }
});

test("Completed is closed in Focus until it is opened, and the Board remembers the same choice", () => {
  const h = boardHarness(true, { liveDetailModal: focusDetailModal() });
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[1].status = "Delivered";
    body.orders[1].deliveredAtUtc = "2026-09-23T07:40:00Z";
    h.view("focus");
    h.browser.renderSnapshot(body);
    const parts = () => ({
      toggle: h.host.querySelector('[data-board-summary-toggle="completed"]'),
      list: h.host.querySelector('[data-board-list="completed"]')
    });
    assert.equal(h.host.querySelectorAll("[data-board-summary-toggle]").length, 5);
    assert.equal(parts().toggle.getAttribute("aria-expanded"), "false");
    assert.equal(parts().toggle.getAttribute("aria-controls"), parts().list.id);
    assert.equal(parts().list.hidden, true);
    assert.equal(h.host.querySelector('[data-board-list="new"]').hidden, false);

    h.browser.toggleSummary("completed");
    assert.equal(parts().toggle.getAttribute("aria-expanded"), "true");
    assert.equal(parts().list.hidden, false);
    h.browser.renderSnapshot(body);
    assert.equal(parts().list.hidden, false);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(parts().list.hidden, false);
    h.browser.toggleSummary("completed");
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.equal(parts().list.hidden, true);
  } finally { h.restore(); }
});

test("every Focus group opens and closes, and only New forgets on a new page that it was closed", () => {
  let saved = null;
  const localStorage = { getItem: () => saved, setItem: (key, value) => { saved = value; } };
  const states = h => ["new", "preparing", "ready", "on-the-way", "completed"].map(key => {
    const open = h.host.querySelector(`[data-board-summary-toggle="${key}"]`).getAttribute("aria-expanded") === "true";
    assert.equal(h.host.querySelector(`[data-board-list="${key}"]`).hidden, !open, key);
    return open;
  });
  const page = run => {
    const h = boardHarness(true, { liveDetailModal: focusDetailModal(), global: { localStorage } });
    try {
      const body = snapshot([guid(1), guid(2)]);
      body.orders[1].status = "Preparing";
      h.view("focus");
      h.browser.renderSnapshot(body);
      run(h, body);
    } finally { h.restore(); }
  };
  page((h, body) => {
    assert.deepEqual(states(h), [true, true, true, true, false]);
    h.browser.toggleSummary("new");
    h.browser.toggleSummary("preparing");
    assert.deepEqual(states(h), [false, false, true, true, false]);
    // A closed group keeps its count and stays closed when the same orders are drawn again.
    h.browser.renderSnapshot(body);
    assert.deepEqual(states(h), [false, false, true, true, false]);
    assert.equal(h.host.querySelector('[data-board-column="preparing"] [data-board-count]').textContent, "1");
    // An empty closed group says nothing under its heading.
    h.browser.toggleSummary("ready");
    assert.equal(h.host.querySelector('[data-board-column="ready"] [data-board-empty]').hidden, true);
    h.browser.toggleSummary("ready");
    assert.equal(h.host.querySelector('[data-board-column="ready"] [data-board-empty]').hidden, false);
  });
  page(h => assert.deepEqual(states(h), [true, false, true, true, false]));
});

test("a warning that leads to an order opens its closed Focus group", () => {
  const h = boardHarness(true, { liveDetailModal: focusDetailModal(), global: { setTimeout: () => 0 } });
  try {
    h.view("focus");
    h.browser.renderSnapshot(snapshot([guid(1), guid(2)]));
    h.browser.toggleSummary("new");
    assert.equal(h.host.querySelector('[data-board-list="new"]').hidden, true);
    h.browser.goToOrder(guid(2));
    assert.equal(h.host.querySelector('[data-board-list="new"]').hidden, false);
    assert.equal(h.host.querySelector('[data-board-summary-toggle="new"]').getAttribute("aria-expanded"), "true");
  } finally { h.restore(); }
});

test("a selected order read again keeps its products where the operator scrolled them", async () => {
  const h = boardHarness(true, { liveDetailModal: focusDetailModal() });
  try {
    const body = snapshot([guid(1), guid(2)]);
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    const products = () => h.host.querySelector("[data-detail-scroll]");
    const first = products();
    first.scrollTop = 240;
    body.orders[0].status = "Preparing";
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(products() === first, false);
    assert.equal(products().scrollTop, 240);
    h.browser.selectOrder(guid(2), true);
    await flush();
    assert.equal(products().scrollTop || 0, 0);
  } finally { h.restore(); }
});

test("Focus asks for its own panel and the modal for its own", async () => {
  const doc = fakeDocument();
  const asked = [];
  const client = detailModal.createDetailClient({
    fetch: function (url) { asked.push(url); return Promise.resolve({ ok: true, text: async () => "<p>ready</p>" }); },
    getMessage: function (key) { return key; },
    urlFor: (id, consumer) => detailModal.detailUrl("/orders/{id}/detail-panel", id, consumer),
    document: doc
  });
  for (const consumer of ["focus", "modal"]) {
    const container = doc.createElement("div");
    container.isConnected = true;
    await client.load(container, guid(1), consumer);
  }
  assert.deepEqual(asked, ["/orders/" + guid(1) + "/detail-panel?view=focus", "/orders/" + guid(1) + "/detail-panel"]);
});

test("during order training an empty board speaks of the practice order, never of the restaurant's orders", () => {
  const h = boardHarness();
  try {
    ["board", "list", "focus"].forEach(function (view) {
      h.view(view);
      // Training with real orders waiting and no practice order on the board yet.
      const training = snapshot([]);
      training.training = { isolated: true, waitingRealOrders: 2, realOrderIds: [guid(1), guid(2)] };
      h.browser.renderSnapshot(training);
      const empty = h.host.querySelector(".wasla-live-empty");
      assert.equal(empty.getAttribute("data-live-empty"), "practice", view);
      assert.equal(empty.querySelector(".wasla-live-empty__title").textContent, "noPracticeOrder");
      assert.equal(empty.querySelector(".wasla-live-empty__text").textContent, "noPracticeOrderDescription");
      assert.equal(h.host.querySelectorAll(".wasla-live-empty").length, 1);

      // Once training ends, an empty Live Screen says what it always said.
      h.browser.renderSnapshot(snapshot([]));
      const after = h.host.querySelector(".wasla-live-empty");
      assert.equal(after.getAttribute("data-live-empty"), "none", view);
      assert.equal(after.querySelector(".wasla-live-empty__title").textContent, "noDisplayableOrders");
      assert.equal(h.host.querySelectorAll(".wasla-live-empty").length, 1);
    });
  } finally { h.restore(); }
});

test("an empty Focus snapshot uses one branded empty state and the next order restores Focus", () => {
  const h = boardHarness();
  try {
    h.view("focus");
    h.browser.renderSnapshot(snapshot([]));
    const empty = h.host.querySelector(".wasla-live-empty");
    assert.equal(empty.getAttribute("data-live-empty"), "none");
    assert.equal(empty.parentElement, h.host);
    assert.equal(empty.textContent.indexOf("noDisplayableOrders") >= 0, true);
    assert.equal(h.host.querySelectorAll(".wasla-live-empty").length, 1);
    assert.equal(h.host.querySelector(".wasla-live-focus"), null);
    assert.equal(h.host.querySelector("[data-board-column]"), null);
    h.browser.renderSnapshot(snapshot([]));
    assert.equal(h.host.querySelector(".wasla-live-empty"), empty);
    h.browser.renderSnapshot(snapshot([guid(1)]));
    assert.equal(h.host.querySelector(".wasla-live-empty"), null);
    assert.equal(h.host.querySelectorAll("[data-focus-select]").length, 1);
    assert.equal(h.browser.getSelectedOrderId(), guid(1));
  } finally { h.restore(); }
});

function groupIds(host, key) {
  const cards = host.querySelectorAll('[data-board-list="' + key + '"] .wasla-live-screen-card');
  const entries = cards.length ? cards : host.querySelectorAll('[data-board-list="' + key + '"] [data-focus-select]');
  return entries.map(function (el) { return el.getAttribute("data-order-id"); });
}

test("New orders keep received-time order across polls, views, and group changes", () => {
  const h = boardHarness(true, {
    liveDetailModal: {
      loadPanel: function () { return Promise.resolve(true); },
      cancelPanel: function () {}
    }
  });
  try {
    const body = snapshot([1, 2, 3, 4, 5, 6, 7].map(guid));
    const received = {
      [guid(1)]: "2026-09-23T07:50:00Z",
      [guid(2)]: "2026-09-23T07:40:00Z",
      [guid(3)]: "2026-09-23T07:30:00Z",
      [guid(4)]: "2026-09-23T07:30:00Z",
      [guid(5)]: "2026-09-23T07:10:00Z",
      [guid(6)]: "2026-09-23T07:25:00Z",
      [guid(7)]: "2026-09-23T07:05:00Z"
    };
    body.orders.forEach(function (order) { order.receivedAtUtc = received[order.id]; });
    body.orders[0].status = "New";
    body.orders[1].status = "New";
    body.orders[2].status = "New";
    body.orders[3].status = "New";
    body.orders[4].status = "New";
    body.orders[5].status = "Preparing";
    body.orders[6].status = "Preparing";
    // Input in another order (the server sorts by status) must not decide the order within a group.
    body.orders = [0, 1, 3, 4, 2, 5, 6].map(function (index) { return body.orders[index]; });
    h.browser.renderSnapshot(body);
    const newestFirst = [guid(1), guid(2), guid(3), guid(4), guid(5)];
    assert.deepEqual(groupIds(h.host, "new"), newestFirst, "New orders follow received time, then id");
    assert.deepEqual(groupIds(h.host, "preparing"), [guid(6), guid(7)]);

    const cardById = function (id) {
      return h.host.querySelectorAll(".wasla-live-screen-card").find(function (el) {
        return el.getAttribute("data-order-id") === id;
      });
    };
    const middle = cardById(guid(2));
    const second = body.orders.find(function (order) { return order.id === guid(2); });
    body.orders = body.orders.filter(function (order) { return order.id !== guid(2); }).concat([second]);
    const reordered = h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), newestFirst);
    assert.equal(reordered.moved, 0);
    assert.equal(cardById(guid(2)), middle);

    body.orders = [guid(5), guid(4), guid(3), guid(2), guid(1), guid(7), guid(6)].map(function (id) {
      return body.orders.find(function (order) { return order.id === id; });
    });
    h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), newestFirst, "a later status-sorted snapshot does not reshuffle the group");

    const preparing = body.orders.find(function (order) { return order.id === guid(4); });
    preparing.status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), [guid(1), guid(2), guid(3), guid(5)]);
    assert.deepEqual(groupIds(h.host, "preparing"), [guid(4), guid(6), guid(7)]);

    body.orders.push({
      id: guid(8),
      displayNumber: "NEW",
      platform: "TrendyolYemek",
      status: "New",
      receivedAtUtc: "2026-09-23T07:55:00Z",
      deliveredAtUtc: null,
      customerName: "Incoming",
      totalAmount: 5,
      items: [{ productName: "Water", quantity: 1, notes: null }]
    });
    body.orders = body.orders.filter(function (order) { return order.id !== guid(3); });
    h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), [guid(8), guid(1), guid(2), guid(5)]);
    assert.deepEqual(groupIds(h.host, "preparing"), [guid(4), guid(6), guid(7)]);

    const boardNew = groupIds(h.host, "new");
    const boardPreparing = groupIds(h.host, "preparing");
    h.view("list");
    h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), boardNew);
    assert.deepEqual(groupIds(h.host, "preparing"), boardPreparing);
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.deepEqual(groupIds(h.host, "new"), boardNew);
    assert.deepEqual(groupIds(h.host, "preparing"), boardPreparing);
    const queue = h.host.querySelector(".wasla-live-focus__queue");
    queue.scrollTop = 48;
    const entry = h.host.querySelectorAll("[data-focus-select]").find(function (el) {
      return el.getAttribute("data-order-id") === guid(8);
    });
    h.browser.selectOrder(guid(8), true);
    const focused = body.orders.find(function (order) { return order.id === guid(8); });
    body.orders = body.orders.filter(function (order) { return order !== focused; }).concat([focused]);
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.getSelectedOrderId(), guid(8));
    assert.deepEqual(groupIds(h.host, "new"), [guid(8), guid(1), guid(2), guid(5)]);
    assert.equal(entry.parentElement !== null, true);
    assert.equal(entry.getAttribute("data-order-status"), "New");
    assert.equal(entry.parentElement.getAttribute("data-board-list"), "new");
    assert.equal(queue.scrollTop, 48);
  } finally { h.restore(); }
});

function wiredDetailClient(pending) {
  let client;
  return {
    loadPanel: function (container, orderId, consumer) {
      client = client || detailModal.createDetailClient({
        fetch: function (url, options) {
          return new Promise(function (resolve) {
            pending.push({ url: url, signal: options.signal, resolve: resolve });
          });
        },
        getMessage: function (key) { return key; },
        urlFor: function (id) { return "/panel/" + id; },
        document: document
      });
      return client.load(container, orderId, consumer);
    },
    cancelPanel: function (consumer) {
      if (client) client.cancel(consumer);
    }
  };
}

function attentionClock(start) {
  let now = start;
  let seq = 1;
  const timers = [];
  return {
    now: function () { return now; },
    Date: { now: function () { return now; } },
    setTimeout: function (fn, ms) {
      const id = seq++;
      timers.push({ id: id, fn: fn, at: now + ms, cleared: false, ran: false });
      return id;
    },
    clearTimeout: function (id) {
      timers.forEach(function (timer) {
        if (timer.id === id) timer.cleared = true;
      });
    },
    pending: function () {
      return timers.filter(function (timer) { return !timer.cleared && !timer.ran; }).length;
    },
    advance: async function (ms) {
      const target = now + ms;
      while (true) {
        const due = timers
          .filter(function (timer) { return !timer.cleared && !timer.ran && timer.at <= target; })
          .sort(function (a, b) { return a.at - b.at; });
        if (!due.length) break;
        now = due[0].at;
        due[0].ran = true;
        due[0].fn();
        await flush();
      }
      now = target;
    }
  };
}

function attentionHarness(options) {
  const previous = globalThis.document;
  const doc = fakeDocument();
  globalThis.document = doc;
  const host = doc.createElement("div");
  host.id = "ordersLiveScreenHost";
  doc.body.appendChild(host);
  let view = "list";
  const clock = options.clock;
  const vm = require("node:vm");
  const fs = require("node:fs");
  const source = fs.readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/js/orders/orders-table.js"), "utf8");
  const O = {
    opts: {
      displayCulture: "tr-TR",
      timeZoneId: "Europe/Istanbul",
      canManageOrders: true,
      pageMode: "liveDisplay"
    },
    state: {
      notificationSettings: {
        newOrderHighlightDurationSeconds: options.highlightSeconds,
        newOrderHighlightColor: options.highlightColor || "yellow",
        newOrderHighlightBehavior: options.highlightBehavior || "fade"
      }
    },
    liveView: { getView: function () { return view; } },
    getMessage: function (key) { return key; },
    liveDetailModal: options.liveDetailModal
  };
  vm.runInNewContext(source, {
    window: { WaslaOrders: O },
    document: doc,
    setTimeout: clock.setTimeout,
    clearTimeout: clock.clearTimeout,
    Date: clock.Date
  });
  clock.matchMedia = options.matchMedia || function () { return { matches: false }; };
  const browser = store.attachBrowser(O, clock, store);
  function row(id) {
    return host.querySelectorAll(".wasla-live-screen-card").find(function (card) {
      return card.getAttribute("data-order-id") === id;
    });
  }
  return {
    doc: doc,
    host: host,
    browser: browser,
    table: O.table,
    clock: clock,
    row: row,
    view: function (value) { view = value; },
    restore: function () { globalThis.document = previous; }
  };
}

function notedSnapshot(ids, notes) {
  const body = snapshot(ids);
  body.orders.forEach(function (order, index) {
    order.customerNote = notes[index].customerNote;
    order.customerAddress = "Kadıköy";
    order.items[0].notes = notes[index].itemNote;
  });
  return body;
}

function hasClass(el, name) {
  return !!el && el.className.split(/\s+/).indexOf(name) >= 0;
}

test("Board uses the shared highlight lifecycle without a second timer", async function () {
  const clock = attentionClock(4000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 10,
    highlightColor: "orange",
    highlightBehavior: "pulse"
  });
  try {
    const id = guid(21);
    const body = notedSnapshot([id], [{ customerNote: "Kapıya bırakın.", itemNote: "No onions" }]);
    h.view("board");
    h.browser.renderSnapshot(body);
    const baseline = h.row(id);
    assert.equal(baseline.getAttribute("data-live-layout"), "board");
    assert.equal(hasClass(baseline, "order-row-new"), false);
    assert.equal(baseline.querySelector("[data-order-note-text]").textContent, "Kapıya bırakın.");
    assert.equal(hasClass(baseline.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    h.table.markOrdersAsRecentlyNew([id]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    assert.equal(hasClass(h.row(id), "order-row-new"), true);
    assert.equal(hasClass(h.row(id), "color-orange"), true);
    assert.equal(hasClass(h.row(id), "behavior-pulse"), true);
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    const pending = h.clock.pending();
    const node = h.row(id);
    h.browser.renderSnapshot(body);
    assert.equal(h.row(id), node);
    assert.equal(hasClass(node, "order-row-new"), true);
    assert.equal(h.clock.pending(), pending);
    assert.equal(h.host.querySelectorAll("[data-order-id='" + id + "'].wasla-live-screen-card").length, 1);

    body.orders[0].status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.equal(h.row(id), node, "a status move reuses the board card");
    assert.equal(h.row(id).getAttribute("data-order-status"), "Preparing");
    assert.equal(hasClass(node, "order-row-new"), true);
    assert.equal(hasClass(node, "behavior-pulse"), true);
    assert.equal(h.clock.pending(), pending);
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 1);

    h.view("list");
    h.browser.renderSnapshot(body);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(hasClass(h.row(id), "order-row-new"), true);
    assert.equal(hasClass(h.row(id), "color-orange"), true);
    assert.equal(h.clock.pending(), pending, "switching views must not restart the highlight timer");
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    await clock.advance(10029);
    assert.equal(hasClass(h.row(id), "order-row-new"), true);
    await clock.advance(1);
    assert.equal(hasClass(h.row(id), "order-row-new"), false);
    assert.equal(hasClass(h.row(id), "color-orange"), false);

    h.view("list");
    h.browser.renderSnapshot(body);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(hasClass(h.row(id), "order-row-new"), false);
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 1);

    // The Board draws the effect in the strong tone of the user's colour (wasla-live-screen.css), and nothing moves
    // under reduced motion.
    const css = require("node:fs").readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/css/wasla-live-screen.css"), "utf8").replace(/\r\n/g, "\n");
    const effect = '.wasla-live-screen-host--board .wasla-live-board .wasla-live-screen-card[data-live-layout="board"].order-row-new';
    const escape = text => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    assert.match(css, new RegExp(escape(effect + ".behavior-pulse") + "\\s*\\{[^}]*animation: lvNewOrderPulse[^}]*!important"));
    assert.match(css, new RegExp(escape(effect + "::before") + "\\s*\\{[^}]*background: var\\(--lv-new-strong\\)"));
    assert.match(css, new RegExp("@media \\(prefers-reduced-motion: reduce\\) \\{\\s*" + escape(".wasla-live-screen-page " + effect) + ",[\\s\\S]*?animation: none !important"));
  } finally { h.restore(); }
});

test("a custom highlight color reaches the reused Board card", async function () {
  const clock = attentionClock(5000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 20,
    highlightColor: "#c47a3a",
    highlightBehavior: "borderGlow"
  });
  try {
    const id = guid(22);
    h.view("board");
    h.browser.renderSnapshot(snapshot([id]));
    h.table.markOrdersAsRecentlyNew([id]);
    h.table.applyNewOrderVisualState();
    const card = h.row(id);
    assert.equal(hasClass(card, "color-custom"), true);
    assert.equal(hasClass(card, "behavior-border-glow"), true);
    assert.equal(card.style.getPropertyValue("--new-order-highlight-bg"), "rgba(196,122,58,0.45)");
    assert.equal(card.style.getPropertyValue("--new-order-highlight-border"), "#c47a3a");
    h.browser.renderSnapshot(snapshot([id]));
    assert.equal(h.row(id), card);
    assert.equal(card.style.getPropertyValue("--new-order-highlight-border"), "#c47a3a");
  } finally { h.restore(); }
});

test("Board order note stays separate and pulses only after the shared card highlight", async function () {
  const clock = attentionClock(6000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 10,
    highlightColor: "orange",
    highlightBehavior: "pulse"
  });
  try {
    const noted = guid(31);
    const itemOnly = guid(32);
    const both = guid(33);
    const neither = guid(34);
    const fresh = guid(35);
    const body = notedSnapshot([noted, itemOnly, both, neither], [
      { customerNote: "Kapıya bırakın.", itemNote: null },
      { customerNote: "   ", itemNote: "No onions" },
      { customerNote: "Zili çalmayın.", itemNote: "No onions" },
      { customerNote: null, itemNote: null }
    ]);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(h.row(noted).querySelector("[data-order-note-text]").textContent, "Kapıya bırakın.");
    assert.equal(h.row(noted).querySelector(".wasla-live-screen-card__note"), null);
    assert.equal(h.row(itemOnly).querySelector("[data-order-note]"), null);
    assert.equal(h.row(itemOnly).querySelector(".wasla-live-screen-card__note").textContent, "No onions");
    const bothCard = h.row(both);
    const orderBlock = bothCard.querySelector("[data-order-note]");
    const itemBlock = bothCard.querySelector(".wasla-live-screen-card__note");
    assert.equal(orderBlock.querySelector("[data-order-note-text]").textContent, "Zili çalmayın.");
    assert.equal(itemBlock.textContent, "No onions");
    assert.equal(orderBlock.contains(itemBlock), false);
    assert.equal(itemBlock.contains(orderBlock), false);
    assert.equal(h.row(neither).querySelector("[data-order-note]"), null);
    assert.equal(h.row(neither).querySelector(".wasla-live-screen-card__note"), null);
    assert.equal(hasClass(orderBlock, "wasla-order-note-attention"), false);
    await clock.advance(60000);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle");

    body.orders.push(Object.assign({}, body.orders[0], {
      id: fresh,
      customerNote: "Uzun sipariş notu satır satır sarmalı ve kartı bozmamalı.",
      items: [{ productName: "Lahmacun", quantity: 1, notes: "No onions" }]
    }));
    h.browser.renderSnapshot(body);
    assert.equal(hasClass(h.row(fresh), "order-row-new"), false);
    h.table.markOrdersAsRecentlyNew([fresh]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    const freshNote = h.row(fresh).querySelector("[data-order-note]");
    assert.equal(hasClass(h.row(fresh), "order-row-new"), true);
    assert.equal(hasClass(h.row(fresh), "color-orange"), true);
    assert.equal(hasClass(freshNote, "wasla-order-note-attention"), false);
    assert.equal(h.row(fresh).querySelector(".wasla-live-screen-card__note").textContent, "No onions");

    const pending = h.clock.pending();
    const node = h.row(fresh);
    h.browser.renderSnapshot(body);
    assert.equal(h.row(fresh), node);
    assert.equal(hasClass(node.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.clock.pending(), pending);

    await clock.advance(10029);
    assert.equal(hasClass(h.row(fresh), "order-row-new"), true);
    assert.equal(hasClass(h.row(fresh).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(1);
    assert.equal(hasClass(h.row(fresh), "order-row-new"), false);
    assert.equal(hasClass(h.row(fresh).querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(fresh).endsAt - clock.now(), 10000);

    const duringPulse = h.clock.pending();
    body.orders[body.orders.length - 1].status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.equal(h.row(fresh), node, "a column move reuses the pulsing card");
    assert.equal(h.row(fresh).getAttribute("data-order-status"), "Preparing");
    assert.equal(hasClass(node.querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    assert.equal(h.clock.pending(), duringPulse);
    h.browser.renderSnapshot(body);
    assert.equal(h.clock.pending(), duringPulse);

    await clock.advance(9999);
    assert.equal(hasClass(h.row(fresh).querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    await clock.advance(1);
    assert.equal(hasClass(h.row(fresh).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.row(fresh).querySelector("[data-order-note-text]").textContent.indexOf("Uzun sipariş notu") >= 0, true);
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");

    h.view("list");
    h.browser.renderSnapshot(body);
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(hasClass(h.row(fresh), "order-row-new"), false);
    assert.equal(hasClass(h.row(fresh).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card[data-order-id='" + fresh + "']").length, 1);

    const css = require("node:fs").readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/css/wasla-theme.css"), "utf8");
    assert.match(css, /\.wasla-live-board \.wasla-live-board-order-note\s*\{[^}]*background:\s*#fff7ef/);
    assert.match(css, /\.wasla-live-board \.wasla-live-board-order-note__text\s*\{[^}]*font-size:\s*\.6875rem/);
    assert.match(css, /\.wasla-live-board \.wasla-live-board-order-note__text\s*\{[^}]*-webkit-line-clamp:\s*2/);
    assert.match(css, /\.wasla-live-board \[data-order-note\]\.wasla-order-note-attention\s*\{[^}]*animation-name:\s*waslaOrderNoteAttention/);
    assert.equal(/\.wasla-live-board \.wasla-live-board-order-note\s*\{[^}]*(#0d6efd|#6ea8fe)/i.test(css), false);
  } finally { h.restore(); }
});

test("reduced motion keeps the Board order note static after the card highlight", async function () {
  const clock = attentionClock(7000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 2,
    matchMedia: function () { return { matches: true }; }
  });
  try {
    const id = guid(36);
    h.view("board");
    h.browser.renderSnapshot(notedSnapshot([id], [{ customerNote: "Temassız teslimat.", itemNote: null }]));
    h.table.markOrdersAsRecentlyNew([id]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    await clock.advance(2029);
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(1);
    const block = h.row(id).querySelector("[data-order-note]");
    assert.equal(hasClass(h.row(id), "order-row-new"), false);
    assert.equal(hasClass(block, "wasla-order-note-attention"), false);
    assert.equal(hasClass(block, "wasla-order-note-attention-static"), true);
    assert.equal(block.querySelector("[data-order-note-text]").textContent, "Temassız teslimat.");
    await clock.advance(10000);
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention-static"), false);
    assert.equal(h.row(id).querySelector("[data-order-note-text]").textContent, "Temassız teslimat.");
  } finally { h.restore(); }
});

test("saved highlight color, style, and duration reach a new list row only", async function () {
  const clock = attentionClock(3000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 12,
    highlightColor: "blue",
    highlightBehavior: "pulse"
  });
  try {
    const noted = guid(11);
    const plain = guid(12);
    const body = notedSnapshot([noted, plain], [
      { customerNote: "Kapıya bırakın.", itemNote: null },
      { customerNote: "  ", itemNote: "No onions" }
    ]);
    h.browser.renderSnapshot(body);
    assert.equal(hasClass(h.row(noted), "order-row-new"), false);
    assert.equal(hasClass(h.row(plain), "order-row-new"), false);

    h.table.markOrdersAsRecentlyNew([noted, plain]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    assert.equal(hasClass(h.row(noted), "order-row-new"), true);
    assert.equal(hasClass(h.row(noted), "color-blue"), true);
    assert.equal(hasClass(h.row(noted), "behavior-pulse"), true);
    assert.equal(hasClass(h.row(plain), "behavior-pulse"), true);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    const pending = h.clock.pending();
    const node = h.row(noted);
    h.browser.renderSnapshot(body);
    assert.equal(h.row(noted), node);
    assert.equal(hasClass(node, "order-row-new"), true);
    assert.equal(hasClass(node, "behavior-pulse"), true);
    assert.equal(h.clock.pending(), pending);

    await clock.advance(12029);
    assert.equal(hasClass(h.row(noted), "order-row-new"), true);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(1);
    assert.equal(hasClass(h.row(noted), "order-row-new"), false);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    assert.equal(h.row(plain).querySelector("[data-order-note]"), null);
    assert.equal(h.browser.orderNoteAttentionState(plain).phase, "skipped");
  } finally { h.restore(); }
});

test("order-note attention waits for the configured row highlight and then runs for 10 seconds", async function () {
  const clock = attentionClock(1000000);
  const h = attentionHarness({ clock: clock, highlightSeconds: 8 });
  try {
    const plain = guid(1);
    const noted = guid(2);
    const both = guid(3);
    const body = notedSnapshot([plain, noted, both], [
      { customerNote: "   ", itemNote: "No onions" },
      { customerNote: "Zili çalmayın, arayın.", itemNote: null },
      { customerNote: "Kapıya bırakabilirsiniz.", itemNote: "No onions" }
    ]);
    h.browser.renderSnapshot(body);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle");
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(60000);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle", "baseline rows do not start a note effect");

    h.table.markOrdersAsRecentlyNew([plain, noted, both]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    assert.equal(hasClass(h.row(noted), "order-row-new"), true);
    assert.equal(hasClass(h.row(plain), "order-row-new"), true);
    assert.equal(h.row(noted).querySelector("[data-order-note]") !== null, true);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    const rowNode = h.row(noted);
    const highlightClass = rowNode.className;
    const pendingHighlight = h.clock.pending();
    const duringHighlight = h.browser.renderSnapshot(body);
    assert.equal(duringHighlight.unchanged, 3);
    assert.equal(h.row(noted), rowNode);
    assert.equal(rowNode.className, highlightClass, "an unchanged poll must not restart the row highlight");
    assert.equal(hasClass(rowNode.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle");
    assert.equal(h.clock.pending(), pendingHighlight);

    rowNode.className = "wasla-live-screen-card wasla-live-list-row";
    h.browser.renderSnapshot(body);
    assert.equal(h.row(noted), rowNode, "reconciliation reuses the list row");
    assert.equal(hasClass(rowNode, "order-row-new"), true);
    assert.equal(hasClass(rowNode, "color-yellow"), true);
    assert.equal(hasClass(rowNode, "behavior-fade"), true);
    assert.equal(hasClass(rowNode.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle");
    assert.equal(h.clock.pending(), pendingHighlight, "restoring a stripped highlight must not add a timer");
    assert.equal(hasClass(h.row(both).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.row(plain).querySelector("[data-order-note]"), null);

    await clock.advance(8029);
    assert.equal(hasClass(h.row(noted), "order-row-new"), true);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);

    await clock.advance(1);
    assert.equal(hasClass(h.row(noted), "order-row-new"), false);
    assert.equal(hasClass(h.row(plain), "order-row-new"), false);
    assert.equal(h.browser.orderNoteAttentionState(plain).phase, "skipped");
    assert.equal(h.row(plain).querySelector("[data-order-note]"), null);
    const notedBlock = h.row(noted).querySelector("[data-order-note]");
    const bothBlock = h.row(both).querySelector("[data-order-note]");
    assert.equal(hasClass(notedBlock, "wasla-order-note-attention"), true);
    assert.equal(hasClass(bothBlock, "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(noted).endsAt - clock.now(), 10000);
    assert.equal(h.row(both).querySelector(".wasla-live-screen-card__items").contains(bothBlock), false);
    assert.equal(h.row(both).querySelector(".wasla-live-screen-card__item").contains(h.row(both).querySelector(".wasla-live-list-row__item-note")), true);
    assert.equal(hasClass(h.row(both).querySelector(".wasla-live-list-row__item-note"), "wasla-order-note-attention"), false);
    assert.equal(h.row(plain).querySelector(".wasla-live-list-row__item-note").textContent.indexOf("No onions") >= 0, true);

    const pendingDuring = h.clock.pending();
    const unchanged = h.browser.renderSnapshot(body);
    assert.equal(unchanged.changed, 0);
    assert.equal(h.row(noted).querySelector("[data-order-note]"), notedBlock);
    assert.equal(hasClass(notedBlock, "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(noted).endsAt - clock.now(), 10000);
    assert.equal(h.clock.pending(), pendingDuring);

    await clock.advance(9999);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    await clock.advance(1);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "done");
    assert.equal(notedBlock.querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");

    h.table.markOrdersAsRecentlyNew([noted]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    await clock.advance(8030);
    assert.equal(hasClass(h.row(noted).querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "done");
  } finally { h.restore(); }
});

test("view changes and removed orders do not restart or throw the order-note effect", async function () {
  const clock = attentionClock(5000000);
  const h = attentionHarness({ clock: clock, highlightSeconds: 4 });
  try {
    const id = guid(4);
    const body = notedSnapshot([id], [{ customerNote: "Sosları ayrı gönderin.", itemNote: "No onions" }]);
    h.browser.renderSnapshot(body);
    h.table.markOrdersAsRecentlyNew([id]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    await clock.advance(4030);
    const started = h.browser.orderNoteAttentionState(id).endsAt;
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention"), true);

    await clock.advance(2500);
    h.view("board");
    h.browser.renderSnapshot(body);
    const boardNote = h.host.querySelector("[data-order-note]");
    assert.equal(boardNote.querySelector("[data-order-note-text]").textContent, "Sosları ayrı gönderin.");
    assert.equal(hasClass(boardNote, "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(id).endsAt, started);
    assert.equal(h.host.querySelector(".wasla-live-screen-card__items").contains(boardNote), false);
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelector("[data-order-note]"), null);
    h.view("list");
    h.browser.renderSnapshot(body);
    const resumed = h.row(id).querySelector("[data-order-note]");
    assert.equal(hasClass(resumed, "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(id).endsAt, started);
    assert.equal(resumed.getAttribute("data-order-note-attention-delay").indexOf("-") === 0, true);
    assert.equal(h.row(id).querySelector(".wasla-live-list-row__item-note").textContent.indexOf("No onions") >= 0, true);

    body.orders = [];
    h.browser.renderSnapshot(body);
    await clock.advance(20000);
    assert.equal(h.host.querySelector("[data-order-note]"), null);
    assert.equal(h.browser.orderNoteAttentionState(id).phase, "done");
  } finally { h.restore(); }
});

test("reduced motion uses static order-note emphasis without the pulse class", async function () {
  const clock = attentionClock(8000000);
  const css = require("node:fs").readFileSync(require.resolve("../../../src/Wasla.Web/wwwroot/css/wasla-theme.css"), "utf8");
  const pulseAt = css.indexOf("@keyframes waslaOrderNoteAttention {");
  const pulseEnd = css.indexOf("@keyframes waslaOrderNoteAttentionDark");
  const pulse = css.slice(pulseAt, pulseEnd);
  assert.equal(pulseAt >= 0, true);
  assert.equal(/visibility\s*:\s*hidden/.test(pulse), false);
  assert.equal(/opacity\s*:/.test(pulse), false);
  assert.equal(/color-mix\(/.test(pulse), false);
  assert.equal(/#(?:0d6efd|6ea8fe|b6d4fe|cfe2ff|e8f2ff)/i.test(pulse), false);
  assert.match(css, /\.wasla-live-screen-host--list \.wasla-live-screen-card\.order-row-new\.color-yellow\s*\{[^}]*background-color:\s*#fff3cd/);
  assert.match(css, /\.wasla-live-screen-host--list \.wasla-live-screen-card\.order-row-new\.behavior-fade\s*\{[^}]*animation:\s*orderRowFadeBg/);
  assert.match(css, /@media \(prefers-reduced-motion:\s*reduce\)[\s\S]*\.wasla-live-screen-page \*[\s\S]*animation:\s*none !important/);
  assert.match(css, /@media \(prefers-reduced-motion:\s*reduce\)[\s\S]*\.wasla-live-screen-host--list \.wasla-live-screen-card\.order-row-new\.behavior-fade[\s\S]*animation:\s*none !important/);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 2,
    matchMedia: function () { return { matches: true }; }
  });
  try {
    const id = guid(5);
    const body = notedSnapshot([id], [{ customerNote: "Temassız teslimat rica ediyorum.", itemNote: null }]);
    h.browser.renderSnapshot(body);
    h.table.markOrdersAsRecentlyNew([id]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    await clock.advance(2030);
    const block = h.row(id).querySelector("[data-order-note]");
    assert.equal(hasClass(block, "wasla-order-note-attention"), false);
    assert.equal(hasClass(block, "wasla-order-note-attention-static"), true);
    assert.equal(block.querySelector("[data-order-note-text]").textContent, "Temassız teslimat rica ediyorum.");
    await clock.advance(10000);
    assert.equal(hasClass(h.row(id).querySelector("[data-order-note]"), "wasla-order-note-attention-static"), false);
  } finally { h.restore(); }
});

/** The parts of _OrderFocusPanel the store works with: the soft area (empty here), the scrolling products, the actions. */
function paintFocusDetail(container, orderId) {
  while (container.firstChild) container.removeChild(container.firstChild);
  const wrap = document.createElement("div");
  wrap.className = "wasla-live-detail wasla-focus-order";
  wrap.setAttribute("data-order-id", orderId);
  const actions = document.createElement("div");
  actions.className = "wasla-live-detail__actions wasla-focus-order__actions";
  const button = document.createElement("button");
  button.setAttribute("data-order-action", "approve");
  actions.appendChild(button);
  const info = document.createElement("div");
  info.className = "wasla-focus-order__info";
  info.setAttribute("data-focus-info", "");
  info.hidden = true;
  const products = document.createElement("section");
  products.className = "wasla-focus-order__products";
  products.setAttribute("data-detail-scroll", "");
  const itemNote = document.createElement("p");
  itemNote.className = "wasla-focus-item__note";
  itemNote.textContent = "No onions";
  products.appendChild(itemNote);
  wrap.appendChild(actions);
  wrap.appendChild(info);
  wrap.appendChild(products);
  container.appendChild(wrap);
}

function focusDetailModal() {
  return {
    loadPanel: function (container, id) {
      paintFocusDetail(container, id);
      return Promise.resolve(true);
    },
    cancelPanel: function () {}
  };
}

function focusEntry(host, id) {
  const entries = host.querySelectorAll("[data-focus-select]");
  for (let i = 0; i < entries.length; i++) {
    if (entries[i].getAttribute("data-order-id") === id) return entries[i];
  }
  return null;
}

test("Focus renders the order note apart from the item note and omits an empty note", async function () {
  const clock = attentionClock(1000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 4,
    liveDetailModal: focusDetailModal()
  });
  try {
    const noted = guid(1);
    const plain = guid(2);
    const body = notedSnapshot([noted, plain], [
      { customerNote: "Zili çalmayın, arayın.", itemNote: "No onions" },
      { customerNote: "   ", itemNote: "No onions" }
    ]);
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    const panel = h.host.querySelector(".wasla-live-detail");
    const orderNote = panel.querySelector("[data-order-note]");
    const itemNote = panel.querySelector(".wasla-focus-item__note");
    assert.equal(panel.getAttribute("data-order-id"), noted);
    assert.equal(orderNote.querySelector("[data-order-note-text]").textContent, "Zili çalmayın, arayın.");
    assert.equal(orderNote.querySelector(".wasla-live-focus-order-note__label").textContent, "orderNote");
    assert.equal(itemNote.textContent, "No onions");
    assert.equal(orderNote.contains(itemNote), false);
    assert.equal(itemNote.contains(orderNote), false);
    const info = panel.querySelector("[data-focus-info]");
    assert.equal(orderNote.parentElement === info, true);
    assert.equal(info.hidden, false);
    assert.equal(panel.querySelector("[data-detail-scroll]").contains(orderNote), false);
    assert.equal(panel.querySelectorAll("[data-order-note]").length, 1);
    assert.equal(panel.querySelector(".wasla-live-detail__actions").contains(orderNote), false);
    assert.equal(hasClass(panel, "order-row-new"), false);
    assert.equal(hasClass(orderNote, "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(noted).phase, "idle");

    h.browser.selectOrder(plain, true);
    await flush();
    const next = h.host.querySelector(".wasla-live-detail");
    assert.equal(next.getAttribute("data-order-id"), plain);
    assert.equal(next.querySelector("[data-order-note]"), null);
    assert.equal(next.querySelector("[data-focus-info]").hidden, true);
    assert.equal(next.querySelector(".wasla-focus-item__note") !== null, true);
    assert.equal(hasClass(next, "order-row-new"), false);
    assert.equal(h.browser.orderNoteAttentionState(plain).phase, "idle");

    // The platform sends a note later, then takes it back: the soft area comes and goes with it.
    body.orders[1].customerNote = "Kapıda bekleyin.";
    h.browser.renderSnapshot(body);
    await flush();
    const area = h.host.querySelector("[data-focus-info]");
    assert.equal(area.hidden, false);
    assert.equal(area.querySelector("[data-order-note-text]").textContent, "Kapıda bekleyin.");
    body.orders[1].customerNote = "";
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.host.querySelector("[data-focus-info]").hidden, true);
    assert.equal(h.host.querySelector("[data-order-note]"), null);
  } finally { h.restore(); }
});

test("Focus highlight finishes before the order-note pulse and selection does not restart it", async function () {
  const clock = attentionClock(2000000);
  const css = liveScreenCss();
  const focusPulse = css.match(/\.wasla-live-focus \[data-order-note\]\.wasla-order-note-attention\s*\{[^}]*\}/);
  assert.equal(focusPulse !== null, true);
  assert.equal(/!important/.test(focusPulse[0]), false);
  assert.match(focusPulse[0], /animation-name:\s*waslaOrderNoteAttention/);
  assert.match(css, /\.wasla-live-focus-order-note__text\s*\{[^}]*white-space:\s*pre-line/);
  assert.equal(/\.wasla-live-focus-order-note__text\s*\{[^}]*-webkit-line-clamp/.test(css), false);
  assert.match(css, /\.wasla-live-screen-host--focus \.wasla-live-focus-entry\.order-row-new\.color-orange\s*\{[^}]*background-color:\s*#ffe4d1/);
  assert.equal(css.includes(".wasla-live-detail.order-row-new"), false);
  assert.match(css, /@media \(prefers-reduced-motion:\s*reduce\)[\s\S]*\.wasla-live-screen-host--focus \.wasla-live-focus-entry\.order-row-new\.behavior-pulse[\s\S]*animation:\s*none !important/);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 4,
    highlightColor: "orange",
    highlightBehavior: "pulse",
    liveDetailModal: focusDetailModal()
  });
  try {
    const existing = guid(1);
    const fresh = guid(2);
    const baseline = notedSnapshot([existing], [{ customerNote: "Kapıya bırakın.", itemNote: null }]);
    h.view("focus");
    h.browser.renderSnapshot(baseline);
    await flush();
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(existing).phase, "idle");

    const body = notedSnapshot([existing, fresh], [
      { customerNote: "Kapıya bırakın.", itemNote: null },
      { customerNote: "Güvenliğe teslim.", itemNote: "Extra spicy" }
    ]);
    h.browser.renderSnapshot(body);
    h.table.markOrdersAsRecentlyNew([fresh]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    await flush();
    const queued = focusEntry(h.host, fresh);
    assert.equal(hasClass(queued, "order-row-new"), true);
    assert.equal(hasClass(queued, "color-orange"), true);
    assert.equal(hasClass(queued, "behavior-pulse"), true);
    assert.equal(queued.querySelector("[data-order-note]"), null);
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "idle");

    h.browser.selectOrder(fresh, true);
    await flush();
    const panel = h.host.querySelector(".wasla-live-detail");
    const note = panel.querySelector("[data-order-note]");
    assert.equal(panel.getAttribute("data-order-id"), fresh);
    assert.equal(hasClass(panel, "order-row-new"), false);
    assert.equal(hasClass(panel, "color-orange"), false);
    assert.equal(hasClass(panel, "behavior-pulse"), false);
    assert.equal(hasClass(focusEntry(h.host, fresh), "order-row-new"), true);
    assert.equal(hasClass(focusEntry(h.host, fresh), "color-orange"), true);
    h.browser.selectOrder(existing, true);
    await flush();
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(focusEntry(h.host, fresh), "order-row-new"), true);
    h.browser.selectOrder(fresh, true);
    await flush();
    assert.equal(note.querySelector("[data-order-note-text]").textContent, "Güvenliğe teslim.");
    assert.equal(panel.querySelector(".wasla-focus-item__note").contains(note), false);
    assert.equal(hasClass(note, "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "idle");

    await clock.advance(4029);
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(focusEntry(h.host, fresh), "order-row-new"), true);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(1);
    const started = h.browser.orderNoteAttentionState(fresh).endsAt;
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(focusEntry(h.host, fresh), "order-row-new"), false);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    assert.equal(started - clock.now(), 10000);

    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.browser.orderNoteAttentionState(fresh).endsAt, started);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), true);

    body.orders[1].status = "Preparing";
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "running");
    assert.equal(h.browser.orderNoteAttentionState(fresh).endsAt, started);
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail [data-order-note]"), "wasla-order-note-attention"), true);

    h.browser.selectOrder(existing, true);
    await flush();
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail [data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(existing).phase, "idle");
    assert.equal(h.browser.orderNoteAttentionState(fresh).endsAt, started);

    h.browser.selectOrder(fresh, true);
    await flush();
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    assert.equal(h.browser.orderNoteAttentionState(fresh).endsAt, started);

    await clock.advance(9999);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), true);
    await clock.advance(1);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");
    assert.equal(h.host.querySelector("[data-order-note-text]").textContent, "Güvenliğe teslim.");

    h.browser.renderSnapshot(body);
    await flush();
    h.browser.selectOrder(existing, true);
    await flush();
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail [data-order-note]"), "wasla-order-note-attention"), false);

    h.view("board");
    h.browser.renderSnapshot(body);
    h.view("list");
    h.browser.renderSnapshot(body);
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");
    assert.equal(h.browser.orderNoteAttentionState(existing).phase, "idle");
    assert.equal(h.host.querySelector(".wasla-live-detail [data-order-note].wasla-order-note-attention"), null);

    const gone = guid(3);
    const departing = notedSnapshot([existing, gone], [
      { customerNote: "Kapıya bırakın.", itemNote: null },
      { customerNote: "Sipariş notu silinecek.", itemNote: null }
    ]);
    h.browser.renderSnapshot(departing);
    h.table.markOrdersAsRecentlyNew([gone]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    h.browser.selectOrder(gone, true);
    await flush();
    await clock.advance(4030);
    assert.equal(h.browser.orderNoteAttentionState(gone).phase, "running");
    assert.equal(clock.pending(), 1);
    departing.orders = departing.orders.filter(function (order) { return order.id !== gone; });
    h.browser.renderSnapshot(departing);
    assert.equal(h.browser.orderNoteAttentionState(gone).phase, "done");
    assert.equal(clock.pending(), 0);
    assert.equal(h.host.querySelector('[data-order-id="' + gone + '"]'), null);
    await clock.advance(20000);
    assert.equal(h.browser.orderNoteAttentionState(gone).phase, "done");
  } finally { h.restore(); }
});

test("Focus reduced motion shows the order note without the pulse class", async function () {
  const clock = attentionClock(3000000);
  const h = attentionHarness({
    clock: clock,
    highlightSeconds: 2,
    liveDetailModal: focusDetailModal(),
    matchMedia: function (query) {
      return {
        matches: String(query).indexOf("prefers-reduced-motion") >= 0,
        addEventListener: function () {},
        addListener: function () {}
      };
    }
  });
  try {
    const existing = guid(8);
    const fresh = guid(9);
    const baseline = notedSnapshot([existing], [{ customerNote: "Kapıya bırakın.", itemNote: null }]);
    h.view("focus");
    h.browser.renderSnapshot(baseline);
    await flush();
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention-static"), false);

    const body = notedSnapshot([existing, fresh], [
      { customerNote: "Kapıya bırakın.", itemNote: null },
      { customerNote: "Temassız teslimat rica ediyorum.", itemNote: null }
    ]);
    h.browser.renderSnapshot(body);
    h.table.markOrdersAsRecentlyNew([fresh]);
    h.table.applyNewOrderVisualState();
    h.table.scheduleNewOrderHighlightCleanup();
    h.browser.selectOrder(fresh, true);
    await flush();
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(focusEntry(h.host, fresh), "order-row-new"), true);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention"), false);
    await clock.advance(2030);
    const block = h.host.querySelector("[data-order-note]");
    assert.equal(hasClass(h.host.querySelector(".wasla-live-detail"), "order-row-new"), false);
    assert.equal(hasClass(block, "wasla-order-note-attention"), false);
    assert.equal(hasClass(block, "wasla-order-note-attention-static"), true);
    assert.equal(block.querySelector("[data-order-note-text]").textContent, "Temassız teslimat rica ediyorum.");
    await clock.advance(10000);
    assert.equal(hasClass(h.host.querySelector("[data-order-note]"), "wasla-order-note-attention-static"), false);
    assert.equal(h.host.querySelector("[data-order-note-text]").textContent, "Temassız teslimat rica ediyorum.");
    assert.equal(h.browser.orderNoteAttentionState(fresh).phase, "done");
  } finally { h.restore(); }
});

test("Board, List, and Focus totals use the same TRY formatter", async function () {
  const h = boardHarness(true, {
    liveDetailModal: {
      loadPanel: function (container, id) {
        while (container.firstChild) container.removeChild(container.firstChild);
        const wrap = document.createElement("div");
        wrap.className = "wasla-live-detail";
        wrap.setAttribute("data-order-id", id);
        const grand = document.createElement("div");
        grand.className = "wasla-live-detail__grand";
        const amount = document.createElement("dd");
        amount.textContent = "0,00";
        grand.appendChild(amount);
        wrap.appendChild(grand);
        container.appendChild(wrap);
        return Promise.resolve(true);
      },
      cancelPanel: function () {}
    }
  });
  try {
    const amounts = [100, 1230.10, 98765.43];
    const ids = [guid(1), guid(2), guid(3)];
    const body = snapshot(ids);
    body.orders.forEach(function (order, index) { order.totalAmount = amounts[index]; });
    function cardTotal(id) {
      return h.host.querySelector('.wasla-live-screen-card[data-order-id="' + id + '"]')
        .querySelector("[data-total]").textContent;
    }
    h.view("list");
    h.browser.renderSnapshot(body);
    ids.forEach(function (id, index) {
      const text = cardTotal(id);
      assert.equal(text, store.formatAmount(amounts[index], "tr-TR"));
      assert.equal(text.indexOf("₺") >= 0, true);
      assert.equal(text.indexOf("TRY"), -1);
    });
    h.view("board");
    h.browser.renderSnapshot(body);
    ids.forEach(function (id, index) {
      const text = cardTotal(id);
      assert.equal(text.indexOf(store.formatAmount(amounts[index], "tr-TR")) >= 0, true);
      assert.equal(text.indexOf("₺") >= 0, true);
      assert.equal(text.indexOf("TRY"), -1);
      assert.equal(text.indexOf("$"), -1);
    });
    h.view("focus");
    h.browser.renderSnapshot(body);
    await flush();
    assert.equal(h.host.querySelector(".wasla-live-detail__grand dd").textContent, store.formatAmount(100, "tr-TR"));
    assert.equal(h.host.querySelector(".wasla-live-detail__grand dd").textContent.indexOf("₺") >= 0, true);
    assert.equal(h.host.querySelector(".wasla-live-detail__grand dd").textContent.indexOf("TRY"), -1);
    h.browser.selectOrder(guid(2), true);
    await flush();
    assert.equal(h.host.querySelector(".wasla-live-detail__grand dd").textContent, store.formatAmount(1230.10, "tr-TR"));
    h.browser.selectOrder(guid(3), true);
    await flush();
    assert.equal(h.host.querySelector(".wasla-live-detail__grand dd").textContent, store.formatAmount(98765.43, "tr-TR"));
  } finally { h.restore(); }
});

test("order detail money uses the shared TRY formatter without touching notes", async () => {
  const doc = fakeDocument();
  const container = doc.createElement("div");
  container.isConnected = true;
  function addMoney(amount, surcharge, className) {
    const el = doc.createElement(surcharge ? "span" : "dd");
    el.setAttribute("data-money", amount);
    if (surcharge) el.setAttribute("data-money-wrap", "surcharge");
    if (className) el.className = className;
    el.textContent = "plain";
    container.appendChild(el);
    return el;
  }
  const item = addMoney("286.70", false, "wasla-live-detail__amount");
  const cheese = addMoney("14.90", true);
  const sauce = addMoney("9.90", true);
  const delivery = addMoney("24.90", false);
  const service = addMoney("5.00", false);
  const total = addMoney("1504.00", false);
  const blank = doc.createElement("span");
  blank.setAttribute("data-money", "");
  blank.textContent = "plain";
  const orderNote = doc.createElement("p");
  orderNote.className = "wasla-live-detail-order-note__text";
  orderNote.textContent = "Siparişi kapının önüne bırakın. ".repeat(20);
  const itemNote = doc.createElement("p");
  itemNote.className = "wasla-live-detail__note";
  itemNote.textContent = "No onions";
  container.appendChild(blank);
  container.appendChild(orderNote);
  container.appendChild(itemNote);

  ["tr-TR", "en-US", "ar-SA", "ru-RU"].forEach(function (culture) {
    store.applyDetailCurrency(container, culture);
    [item, delivery, service, total].forEach(function (node) {
      const formatted = store.formatAmount(node.getAttribute("data-money"), culture);
      assert.equal(node.textContent, formatted);
      assert.equal(formatted.indexOf("$"), -1);
      assert.equal(formatted.indexOf("SAR"), -1);
      assert.equal(formatted.indexOf("₽"), -1);
      assert.equal(formatted.indexOf("RUB"), -1);
      assert.equal(formatted.indexOf("₺") >= 0, true);
      assert.equal(formatted.indexOf("TRY"), -1);
      assert.equal((formatted.match(/₺/g) || []).length, 1);
    });
    [cheese, sauce].forEach(function (node) {
      const formatted = store.formatAmount(node.getAttribute("data-money"), culture);
      assert.equal(node.textContent, "(+" + formatted + ")");
      assert.equal(node.textContent.indexOf(formatted), 2);
    });
  });
  store.applyDetailCurrency(container, "tr-TR");
  assert.equal(item.textContent, store.formatAmount("286.70", "tr-TR"));
  assert.equal((item.textContent.match(/₺/g) || []).length, 1);
  assert.equal((cheese.textContent.match(/₺/g) || []).length, 1);
  assert.equal(total.textContent, store.formatAmount("1504.00", "tr-TR"));
  assert.equal(blank.textContent, "plain");
  assert.equal(orderNote.textContent.length > 200, true);
  assert.equal(itemNote.textContent, "No onions");
  assert.equal(container.querySelectorAll(".wasla-live-detail__note").length, 1);
  assert.equal(container.querySelector(".wasla-live-detail-order-note__text"), orderNote);

  const loaded = [];
  const client = detailModal.createDetailClient({
    fetch: function () { return Promise.resolve({ ok: true, text: async () => "<p>panel</p>" }); },
    getMessage: function (key) { return key; },
    urlFor: function (id) { return "/panel/" + id; },
    document: doc,
    onLoaded: function (_node, consumer) { loaded.push(consumer); }
  });
  assert.equal(await client.load(doc.createElement("div"), guid(1), "modal"), true);
  assert.equal(await client.load(doc.createElement("div"), guid(2), "focus"), true);
  assert.deepEqual(loaded, ["modal", "focus"]);
});

// Order training (WAS-117) -----------------------------------------------------------------------------------

function notifyingHarness() {
  const time = clock();
  const http = deferredFetch();
  const accepted = [];
  const notified = [];
  const coordinator = store.createRefreshCoordinator({
    intervalMs: 10000,
    timeoutMs: 15000,
    maxBackoffMs: 30000,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    createAbortController: function () { return { abort: http.abort }; },
    fetchSnapshot: http.fetch,
    onStatus: function () {},
    onAccepted: function (body, meta) { accepted.push(meta); },
    onNotify: function (body, meta) { notified.push(meta.newIds.slice()); }
  });
  return { time: time, http: http, accepted: accepted, notified: notified, coordinator: coordinator };
}

const PRACTICE = guid(900);

/**
 * A snapshot with the practice order and the given real orders. Isolated: as the server sends it to the Owner in
 * order training, with the real orders off the board and only their ids and waiting (active) count kept; waiting
 * defaults to every real order (they are all New here).
 */
function trainingSnapshot(realIds, isolated, waiting) {
  const body = snapshot([PRACTICE].concat(isolated ? [] : realIds));
  body.orders[0].isDemo = true;
  body.training = isolated
    ? { isolated: true, waitingRealOrders: waiting == null ? realIds.length : waiting, realOrderIds: realIds.slice() }
    : null;
  return body;
}

async function poll(h, body) {
  h.http.pending.resolve({ kind: "ok", snapshot: body });
  await flush();
  await flush();
}

async function startWith(h, body) {
  h.coordinator.start();
  await flush();
  await poll(h, body);
}

async function next(h, body) {
  await h.time.advance(10000);
  await poll(h, body);
}

test("during order training a real order is announced exactly once, while the board stays practice-only", async function () {
  const h = notifyingHarness();
  await startWith(h, trainingSnapshot([guid(1)], true));
  await next(h, trainingSnapshot([guid(1), guid(2)], true));
  // Repeated polls, as after a live invalidation, duplicates or a reconnect read: nothing more.
  await next(h, trainingSnapshot([guid(1), guid(2)], true));
  await next(h, trainingSnapshot([guid(1), guid(2)], true));
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3)], true));

  assert.deepEqual(h.notified, [[guid(2)], [guid(3)]]);
  assert.deepEqual(h.accepted.map(function (meta) { return meta.isBaseline; }), [true, false, false, false, false]);
  assert.ok(h.accepted.every(function (meta) { return meta.isolated === true; }), "the meta says the board is isolated");
});

test("orders that were there before training are not new when training starts; one that arrives then is", async function () {
  const h = notifyingHarness();
  await startWith(h, snapshot([guid(1), guid(2)]));
  // The Owner starts training (or resumes it) in another tab: the same page is isolated now.
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3)], true));

  assert.equal(h.accepted[1].isBaseline, false, "entering training is no baseline");
  assert.deepEqual(h.notified, [[guid(3)]], "the backlog is not replayed and the arrival is not lost");
});

test("finishing or skipping training in another tab neither replays the backlog nor loses an order that arrived meanwhile", async function () {
  const h = notifyingHarness();
  await startWith(h, trainingSnapshot([guid(1), guid(2)], true));
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3)], true));
  // The first normal snapshot holds the whole backlog plus an order that arrived since the last training read.
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3), guid(4)], false));
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3), guid(4)], false));
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3), guid(4), guid(5)], false));

  assert.deepEqual(h.notified, [[guid(3)], [guid(4)], [guid(5)]]);
  assert.deepEqual(h.accepted.map(function (meta) { return meta.isBaseline; }), [true, false, false, false, false]);
});

test("pausing and resuming training (out of isolation and back) announces only orders that are genuinely new", async function () {
  const h = notifyingHarness();
  await startWith(h, trainingSnapshot([guid(1)], true));
  await next(h, trainingSnapshot([guid(1)], false));
  await next(h, trainingSnapshot([guid(1), guid(2)], true));
  await next(h, trainingSnapshot([guid(1), guid(2)], false));
  await next(h, trainingSnapshot([guid(1), guid(2)], true));

  assert.deepEqual(h.notified, [[guid(2)]]);
});

test("a reload or a new tab during training starts from a silent baseline that already knows the hidden orders", async function () {
  const reloaded = notifyingHarness();
  await startWith(reloaded, trainingSnapshot([guid(1), guid(2)], true));
  await next(reloaded, trainingSnapshot([guid(1), guid(2)], false));
  await next(reloaded, trainingSnapshot([guid(1), guid(2), guid(3)], false));

  assert.equal(reloaded.accepted[0].isBaseline, true);
  assert.deepEqual(reloaded.notified, [[guid(3)]], "after training only the new order is announced");
});

test("several tabs: each training tab and a colleague's screen announce the same new real order once each", async function () {
  const firstTab = notifyingHarness();
  const secondTab = notifyingHarness();
  const colleague = notifyingHarness();
  await startWith(firstTab, trainingSnapshot([guid(1)], true));
  await startWith(secondTab, trainingSnapshot([guid(1)], true));
  await startWith(colleague, snapshot([guid(1)]));

  // The same real order arrives for all three; the first tab then finishes training, the second follows.
  await next(firstTab, trainingSnapshot([guid(1), guid(2)], true));
  await next(secondTab, trainingSnapshot([guid(1), guid(2)], true));
  await next(colleague, snapshot([guid(1), guid(2)]));
  await next(firstTab, trainingSnapshot([guid(1), guid(2)], false));
  await next(secondTab, trainingSnapshot([guid(1), guid(2)], false));

  assert.deepEqual(firstTab.notified, [[guid(2)]]);
  assert.deepEqual(secondTab.notified, [[guid(2)]]);
  assert.deepEqual(colleague.notified, [[guid(2)]], "the colleague keeps the normal new-order behaviour");
});

test("the practice order itself is never announced", async function () {
  const h = notifyingHarness();
  await startWith(h, snapshot([]));
  await next(h, trainingSnapshot([], false));
  await next(h, trainingSnapshot([], true));

  assert.deepEqual(h.notified, []);
});

test("the header counts the real orders waiting outside the practice board, never the practice order", function () {
  // Three real orders hidden by training, one of them already delivered: two are waiting.
  assert.equal(store.activeRealOrderCount(trainingSnapshot([guid(1), guid(2), guid(3)], true, 2)), 2);
  assert.equal(store.activeRealOrderCount(trainingSnapshot([], true)), 0, "the practice order is not a waiting real order");

  const normal = trainingSnapshot([guid(1), guid(2), guid(3)], false);
  normal.orders[3].status = "Delivered";
  assert.equal(store.activeRealOrderCount(normal), 2, "the same count once training ends");
  assert.equal(store.activeRealOrderCount(snapshot([guid(1)])), 1);
});

test("new-order detection follows the hidden real orders by id only during isolated training", function () {
  const isolated = trainingSnapshot([guid(1), guid(2)], true);
  assert.deepEqual(store.trackedOrders(isolated).map(function (order) { return order.id; }), [PRACTICE, guid(1), guid(2)]);
  const normal = trainingSnapshot([guid(1)], false);
  assert.equal(store.trackedOrders(normal), normal.orders);
  // Only an isolated section counts as isolation.
  const notIsolated = trainingSnapshot([], false);
  notIsolated.training = { isolated: false, waitingRealOrders: 1, realOrderIds: [guid(5)] };
  assert.deepEqual(store.trackedOrders(notIsolated).map(function (order) { return order.id; }), [PRACTICE]);
});

test("a training section must carry a whole waiting count no larger than its list of order ids", function () {
  assert.equal(store.validateSnapshot(trainingSnapshot([guid(1), guid(2)], true)).ok, true);
  assert.equal(store.validateSnapshot(trainingSnapshot([], true)).ok, true);
  assert.equal(store.validateSnapshot(trainingSnapshot([], false)).ok, true);
  const invalid = [
    function (t) { t.waitingRealOrders = -1; },
    function (t) { t.waitingRealOrders = "2"; },
    function (t) { t.waitingRealOrders = 3; },
    function (t) { delete t.realOrderIds; },
    function (t) { t.realOrderIds = [guid(1), "TY-123"]; },
    function (t) { delete t.waitingRealOrders; t.realOrdersReceived = 2; }
  ];
  invalid.forEach(function (change) {
    const body = trainingSnapshot([guid(1), guid(2)], true);
    change(body.training);
    assert.equal(store.validateSnapshot(body).reason, "training");
  });

  assert.equal(store.isIsolatedSnapshot(trainingSnapshot([], true)), true);
  assert.equal(store.isIsolatedSnapshot(trainingSnapshot([], false)), false);
  assert.equal(store.isIsolatedSnapshot({ training: { isolated: "true" } }), false);
  assert.equal(store.isIsolatedSnapshot(snapshot([])), false);
});

// Leaving through an order-training form (WAS-117) ----------------------------------------------------------

function memoryStorage() {
  const items = new Map();
  return {
    getItem: function (key) { return items.has(key) ? items.get(key) : null; },
    setItem: function (key, value) { items.set(key, String(value)); },
    removeItem: function (key) { items.delete(key); },
    size: function () { return items.size; }
  };
}

function handedOverHarness(initialKnownIds) {
  const time = clock();
  const http = deferredFetch();
  const accepted = [];
  const notified = [];
  const coordinator = store.createRefreshCoordinator({
    intervalMs: 10000,
    timeoutMs: 15000,
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    createAbortController: function () { return { abort: http.abort }; },
    fetchSnapshot: http.fetch,
    onStatus: function () {},
    onAccepted: function (body, meta) { accepted.push(meta); },
    onNotify: function (body, meta) { notified.push(meta.newIds.slice()); },
    initialKnownIds: initialKnownIds
  });
  return { time: time, http: http, accepted: accepted, notified: notified, coordinator: coordinator };
}

test("without a handoff the first snapshot after the form post is a silent baseline, so an order in the gap is lost", async function () {
  // The defect the handoff closes: the trainee's page knew guid(1) and guid(2); guid(3) arrived during the navigation.
  const next = handedOverHarness(null);
  await startWith(next, trainingSnapshot([guid(1), guid(2), guid(3)], false));

  assert.equal(next.accepted[0].isBaseline, true);
  assert.deepEqual(next.notified, []);
});

test("ending or completing training hands the known orders over: only the order that arrived meanwhile is announced", async function () {
  const leaving = notifyingHarness();
  await startWith(leaving, trainingSnapshot([guid(1)], true));
  await next(leaving, trainingSnapshot([guid(1), guid(2)], true));
  const storage = memoryStorage();
  assert.equal(store.writeKnownOrderHandoff(storage, leaving.coordinator.knownIds(), 1000), true);

  // The redirected page: the whole backlog plus guid(3), which arrived after the last training read.
  const arriving = handedOverHarness(store.readKnownOrderHandoff(storage, 3000));
  await startWith(arriving, trainingSnapshot([guid(1), guid(2), guid(3)], false));
  await next(arriving, trainingSnapshot([guid(1), guid(2), guid(3)], false));

  assert.deepEqual(leaving.notified, [[guid(2)]]);
  assert.equal(arriving.accepted[0].isBaseline, false);
  assert.deepEqual(arriving.notified, [[guid(3)]], "announced once, and the backlog is not replayed");
  assert.equal(storage.size(), 0, "the handoff is used once");
});

test("starting the practice order hands over as well: a real order that arrived during that reload is announced", async function () {
  const storage = memoryStorage();
  store.writeKnownOrderHandoff(storage, [guid(1)], 0);
  const arriving = handedOverHarness(store.readKnownOrderHandoff(storage, 500));
  await startWith(arriving, trainingSnapshot([guid(1), guid(2)], true));

  assert.deepEqual(arriving.notified, [[guid(2)]]);
});

test("a handoff is read once, only within a minute, and only as a list of order ids", function () {
  const storage = memoryStorage();
  assert.equal(store.readKnownOrderHandoff(storage, 0), null, "nothing handed over: a normal silent first snapshot");

  store.writeKnownOrderHandoff(storage, [guid(1)], 0);
  assert.deepEqual(store.readKnownOrderHandoff(storage, store.KNOWN_ORDER_HANDOFF_MAX_AGE_MS), [guid(1)]);
  assert.equal(store.readKnownOrderHandoff(storage, store.KNOWN_ORDER_HANDOFF_MAX_AGE_MS), null, "a reload after it is silent again");

  store.writeKnownOrderHandoff(storage, [guid(1)], 0);
  assert.equal(store.readKnownOrderHandoff(storage, store.KNOWN_ORDER_HANDOFF_MAX_AGE_MS + 1), null, "too old");
  assert.equal(storage.size(), 0, "a stale handoff is removed too");
  store.writeKnownOrderHandoff(storage, [guid(1)], 5000);
  assert.equal(store.readKnownOrderHandoff(storage, 4000), null, "from the future");

  storage.setItem("Wasla.liveScreen.knownOrderHandoff", JSON.stringify({ savedAt: 0, ids: [guid(1), "TY-1"] }));
  assert.equal(store.readKnownOrderHandoff(storage, 0), null);
  storage.setItem("Wasla.liveScreen.knownOrderHandoff", "not json");
  assert.equal(store.readKnownOrderHandoff(storage, 0), null);

  assert.equal(store.writeKnownOrderHandoff(storage, [], 0), false, "a page before its baseline hands nothing over");
  const blocked = { setItem: function () { throw new Error("blocked"); }, getItem: function () { throw new Error("blocked"); } };
  assert.equal(store.writeKnownOrderHandoff(blocked, [guid(1)], 0), false);
  assert.equal(store.readKnownOrderHandoff(blocked, 0), null, "unavailable storage keeps the silent first snapshot");
  assert.equal(store.readKnownOrderHandoff(null, 0), null);
});

test("after handing its ids over the leaving page reads and announces nothing, so an order in the gap is announced once, by the next page", async function () {
  const leaving = notifyingHarness();
  await startWith(leaving, trainingSnapshot([guid(1)], true));
  // A read is under way (a live invalidation, the page's own first read) when the Owner submits End.
  leaving.coordinator.requestRefresh();
  await flush();
  const inFlight = leaving.http.pending;
  const reads = leaving.http.calls;
  const storage = memoryStorage();
  assert.equal(store.writeKnownOrderHandoff(storage, leaving.coordinator.knownIds(), 1000), true);
  leaving.coordinator.handOver();

  // Until the next page replaces it, the server ends training and guid(2) arrives. Nothing the leaving page is asked
  // for (the read under way, a live invalidation, its own first read, its poll) shows or announces it there.
  inFlight.resolve({ kind: "ok", snapshot: trainingSnapshot([guid(1), guid(2)], false) });
  await flush();
  assert.equal((await leaving.coordinator.requestRefresh()).reason, "handed-over");
  assert.equal((await leaving.coordinator.start()).reason, "handed-over");
  await leaving.time.advance(60000);
  await flush();
  assert.equal(leaving.http.calls, reads, "no read after handing over");
  assert.equal(leaving.accepted.length, 1);
  assert.deepEqual(leaving.notified, [], "the leaving page announces nothing");

  const arriving = handedOverHarness(store.readKnownOrderHandoff(storage, 3000));
  await startWith(arriving, trainingSnapshot([guid(1), guid(2)], false));
  await next(arriving, trainingSnapshot([guid(1), guid(2)], false));
  assert.deepEqual(arriving.notified, [[guid(2)]], "announced once, by the next page, and the backlog is not replayed");
});

test("a page that handed over and is restored from the back/forward cache reads at once and follows orders again", async function () {
  const h = notifyingHarness();
  await startWith(h, trainingSnapshot([guid(1)], true));
  h.coordinator.handOver();
  const reads = h.http.calls;

  h.coordinator.resume();
  await flush();
  assert.equal(h.http.calls, reads + 1, "it reads at once");
  await poll(h, trainingSnapshot([guid(1), guid(2)], true));
  await next(h, trainingSnapshot([guid(1), guid(2), guid(3)], true));
  assert.deepEqual(h.notified, [[guid(2)], [guid(3)]], "what is new to it is announced once, and its poll runs again");

  // A page that did not hand over is not restarted by a restore.
  const calls = h.http.calls;
  assert.equal((await h.coordinator.resume()).reason, "not-handed-over");
  assert.equal(h.http.calls, calls);
});

test("a page knows no ids before its first snapshot, so it cannot hand over an empty baseline", async function () {
  const h = notifyingHarness();
  assert.deepEqual(h.coordinator.knownIds(), []);
  await startWith(h, trainingSnapshot([guid(1)], true));
  assert.deepEqual(h.coordinator.knownIds().sort(), [PRACTICE, guid(1)].sort());
});

// Automation status in the snapshot ------------------------------------------------------------------------

/** The snapshot as a Manager or Owner receives it: the orders plus the automation section. */
function withAutomation(body, autoApprove, autoReceipt) {
  body.automation = { autoApprove: autoApprove, autoReceipt: autoReceipt };
  return body;
}

test("Setup → Live changes only the automation section: same orders, no sound, notification, highlight or new ids", async function () {
  const h = notifyingHarness();
  h.coordinator.start();
  await flush();
  await poll(h, withAutomation(snapshot([guid(1), guid(2)]), "PendingSetup", "PendingSetup"));
  await h.time.advance(10000);
  await poll(h, withAutomation(snapshot([guid(1), guid(2)]), "Active", "Active"));
  await h.time.advance(10000);
  await poll(h, withAutomation(snapshot([guid(1), guid(2)]), "Active", "Active"));

  assert.equal(h.accepted.length, 3);
  assert.deepEqual(h.accepted.map(function (meta) { return meta.isBaseline; }), [true, false, false], "the baseline is not reset");
  assert.ok(h.accepted.every(function (meta) { return meta.newIds.length === 0; }));
  assert.deepEqual(h.notified, []);

  await h.time.advance(10000);
  await poll(h, withAutomation(snapshot([guid(1), guid(2), guid(3)]), "Active", "Active"));
  assert.deepEqual(h.notified, [[guid(3)]], "a genuinely new order still notifies normally");
});

test("Setup → Live together with the end of isolated training: existing orders are not new, a new one is", async function () {
  const h = notifyingHarness();
  h.coordinator.start();
  await flush();
  await poll(h, withAutomation(trainingSnapshot([guid(1), guid(2)], true), "PendingSetup", "Off"));

  // The Owner completes in another tab: the same poll ends isolation and makes automatic approval active.
  await h.time.advance(10000);
  await poll(h, withAutomation(trainingSnapshot([guid(1), guid(2)], false), "Active", "Off"));
  await h.time.advance(10000);
  await poll(h, withAutomation(trainingSnapshot([guid(1), guid(2), guid(3)], false), "Active", "Off"));

  assert.equal(h.accepted[1].isBaseline, false);
  assert.deepEqual(h.accepted[1].newIds, []);
  assert.deepEqual(h.notified, [[guid(3)]], "the revealed orders and the status change are not announced; a new order is");
});

test("a transient status-read failure keeps polling the orders and announces nothing", async function () {
  const h = notifyingHarness();
  h.coordinator.start();
  await flush();
  await poll(h, withAutomation(snapshot([guid(1)]), "PendingSetup", "Off"));
  // The server could not read the status: the snapshot arrives without the section, orders as usual.
  await h.time.advance(10000);
  await poll(h, snapshot([guid(1)]));
  await h.time.advance(10000);
  await poll(h, withAutomation(snapshot([guid(1)]), "Active", "Off"));

  assert.equal(h.accepted.length, 3, "every poll was accepted");
  assert.deepEqual(h.accepted.map(function (meta) { return meta.isBaseline; }), [true, false, false]);
  assert.deepEqual(h.notified, []);

  await h.time.advance(10000);
  await poll(h, snapshot([guid(1), guid(2)]));
  assert.deepEqual(h.notified, [[guid(2)]], "polling and new-order detection continue normally");
});

test("the automation section never decides whether a snapshot is valid", function () {
  assert.equal(store.validateSnapshot(withAutomation(snapshot([guid(1)]), "PendingSetup", "Active")).ok, true);
  assert.equal(store.validateSnapshot(withAutomation(snapshot([guid(1)]), "Unknown", 7)).ok, true);
  const without = snapshot([guid(1)]);
  assert.equal(store.validateSnapshot(without).ok, true);
});

// Board card (3+2, B2, 2026-12-16) ----------------------------------------------------------------------------------

function boardCss() {
  const fs = require("fs");
  const path = require("path");
  // Normalized so the contract does not depend on the checkout's line endings (CRLF on Windows with autocrlf).
  return fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/css/wasla-theme.css"), "utf8").replace(/\r\n/g, "\n");
}

function liveScreenCss() {
  const fs = require("fs");
  const path = require("path");
  return fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/css/wasla-live-screen.css"), "utf8").replace(/\r\n/g, "\n");
}

/** site.css: the New-order tones and arrival keyframes the Board and the notification settings preview share. */
function siteCss() {
  const fs = require("fs");
  const path = require("path");
  return fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/css/site.css"), "utf8").replace(/\r\n/g, "\n");
}

/** The Board section of wasla-live-screen.css: from its heading to the List section's. */
function liveBoardSection() {
  const css = liveScreenCss();
  const start = css.indexOf("   Board (3+2, B2, 2026-12-16)");
  const end = css.indexOf("   List (Figma 3085:6146", start);
  assert.ok(start > 0 && end > start, "the Board section exists");
  return css.slice(start, end);
}

/** Every rule as { media, selector, body }, one level of @media deep (enough for these stylesheets). */
function cssRules(css) {
  const rules = [];
  const text = css.replace(/\/\*[\s\S]*?\*\//g, "");
  let i = 0;
  let media = "";
  let depth = 0;
  while (i < text.length) {
    const open = text.indexOf("{", i);
    const close = text.indexOf("}", i);
    if (close < 0) break;
    if (open >= 0 && open < close) {
      const head = text.slice(i, open).trim();
      if (head.startsWith("@")) {
        media = head;
        depth += 1;
        i = open + 1;
        continue;
      }
      const end = text.indexOf("}", open);
      rules.push({ media: depth ? media : "", selector: head, body: text.slice(open + 1, end) });
      i = end + 1;
    } else {
      if (depth) { depth -= 1; if (!depth) media = ""; }
      i = close + 1;
    }
  }
  return rules;
}

const SIZE_PROPERTY = /(^|[;\s])(block-size|height|min-block-size|max-block-size|max-height)\s*:(?!\s*auto\s*;)/;

test("Board cards grow with their content: no fixed height, no clipping preview and no size measuring", () => {
  const rules = cssRules(boardCss()).concat(cssRules(liveScreenCss()));
  const isBoardCard = selector => selector.split(",").some(part => /wasla-live-board/.test(part)
    && /\.wasla-live-screen-card(\[data-live-layout="board"\])?(\[data-order-status="\w+"\])?$/.test(part.trim()));
  assert.deepEqual(rules.filter(r => isBoardCard(r.selector) && SIZE_PROPERTY.test(r.body)).map(r => r.selector), []);
  assert.equal(/--wasla-live-board-card-block-size/.test(boardCss()), false);
  const preview = rules.filter(r => /wasla-live-board-items__viewport/.test(r.selector) && /max-height|mask-image/.test(r.body));
  assert.deepEqual(preview.map(r => r.selector), [], "the product preview clips nothing");
  const fs = require("fs");
  const path = require("path");
  const script = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-live-store.js"), "utf8");
  for (const gone of ["ResizeObserver", "IntersectionObserver", "has-item-overflow", "data-board-clipped"])
    assert.equal(script.includes(gone), false, gone + " is not used any more: the card shows a count, not a measurement");
  assert.equal(/wasla-board-details-nudge/.test(boardCss()), false, "Details no longer pulses for hidden products");
});

test("a removed ingredient has a line of its own with a minus on a Board card", () => {
  const mark = " (çıkarıldı)";
  const item = options => ({ productName: "Burger", quantity: 1, options });
  assert.deepEqual(store.itemOptionLines(item(["Cheddar", "Mantar", "Soğan (çıkarıldı)", "Turşu (çıkarıldı)", "Kola", "Patates"]), mark),
    ["Cheddar · Mantar", "- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "Kola · Patates"]);
  assert.deepEqual(store.itemOptionLines(item(["Soğan (çıkarıldı)"]), mark), ["- Soğan (çıkarıldı)"]);
  assert.deepEqual(store.itemOptionLines(item(["Cheddar", " ", "Kola"]), mark), ["Cheddar · Kola"]);
  assert.deepEqual(store.itemOptionLines(item([]), mark), []);
  assert.deepEqual(store.itemOptionLines(item(["Cheddar", "Soğan (çıkarıldı)"]), undefined), ["Cheddar · Soğan (çıkarıldı)"], "nothing is lost without the mark");

  const h = boardHarness(true, { opts: { removedOptionMark: mark } });
  try {
    const body = snapshot([guid(1)]);
    body.orders[0].items = [item(["Cheddar", "Soğan (çıkarıldı)"])];
    h.browser.renderSnapshot(body);
    assert.deepEqual(h.card(guid(1)).querySelectorAll(".wasla-live-screen-card__options").map(el => el.textContent), ["Cheddar", "- Soğan (çıkarıldı)"]);
  } finally { h.restore(); }
});

test("a Board card lists up to eight products with their options and notes; a longer order shows seven and +N", () => {
  const h = boardHarness(true, { getMessage: key => ({ boardItemsHidden: "+{0} more", itemNote: "Note" })[key] || key });
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders[0].items = ["A", "B", "C", "D", "E", "F", "G", "H"].map((name, i) => ({ productName: name, quantity: i + 1, notes: null }));
    body.orders[0].items[0].options = ["Acısız", "  ", "Soğan ayrı"];
    body.orders[0].items[0].notes = "Az pişmiş";
    body.orders[1].items = ["A", "B", "C", "D", "E", "F", "G", "H", "I"].map(name => ({ productName: name, quantity: 1, notes: null }));
    h.browser.renderSnapshot(body);

    const eight = h.card(guid(1));
    const rows = eight.querySelectorAll(".wasla-live-screen-card__item");
    assert.equal(rows.length, 8);
    assert.equal(eight.querySelector("[data-items-more]").hidden, true);
    const first = rows[0];
    assert.equal(first.querySelector(".wasla-live-screen-card__qty").classList.contains("is-multiple"), false);
    assert.equal(rows[1].querySelector(".wasla-live-screen-card__qty").classList.contains("is-multiple"), true, "2 or more is marked");
    const line = first.querySelector(".wasla-live-screen-card__line");
    assert.deepEqual(line.children.map(el => el.className), [
      "wasla-live-screen-card__product", "wasla-live-screen-card__options", "visually-hidden", "wasla-live-screen-card__note"]);
    assert.equal(line.querySelector(".wasla-live-screen-card__options").textContent, "Acısız · Soğan ayrı");
    assert.equal(line.querySelector(".visually-hidden").textContent, "Note: ");
    assert.equal(line.querySelector(".wasla-live-screen-card__note").textContent, "Az pişmiş");

    const nine = h.card(guid(2));
    assert.deepEqual(nine.querySelectorAll(".wasla-live-screen-card__product").map(el => el.textContent), ["A", "B", "C", "D", "E", "F", "G"]);
    assert.equal(nine.querySelector("[data-items-more]").hidden, false);
    assert.equal(nine.querySelector("[data-items-more]").textContent, "+2 more");

    // A changed option refreshes the products; a shorter order loses the count.
    body.orders[0].items[0].options = ["Acılı"];
    body.orders[1].items = body.orders[1].items.slice(0, 3);
    h.browser.renderSnapshot(body);
    assert.equal(h.card(guid(1)).querySelector(".wasla-live-screen-card__options").textContent, "Acılı");
    assert.equal(h.card(guid(2)).querySelector("[data-items-more]").hidden, true);
    assert.equal(h.card(guid(2)).querySelector("[data-items-more]").textContent, "");
  } finally { h.restore(); }
  assert.equal(store.boardItemsShown(8), 8);
  assert.equal(store.boardItemsShown(9), 7);
  assert.notEqual(store.orderContentSignature({ items: [{ productName: "A", quantity: 1, options: ["X"] }] }),
    store.orderContentSignature({ items: [{ productName: "A", quantity: 1, options: ["Y"] }] }), "options are part of the card's content");
  assert.equal(store.validateSnapshot(Object.assign(snapshot([guid(1)]), {})).ok, true);
  const bad = snapshot([guid(1)]);
  bad.orders[0].items[0].options = [1];
  assert.equal(store.validateSnapshot(bad).reason, "options");
});

test("the bottom row reads the total, Details, then the action; Approve comes before Reject and Mark ready is compact", () => {
  const h = boardHarness();
  try {
    const body = snapshot([guid(1), guid(2), guid(3)]);
    body.orders[1].status = "Preparing";
    body.orders[2].status = "ReadyForPickup";
    h.browser.renderSnapshot(body);
    for (const id of [guid(1), guid(2), guid(3)]) {
      const footer = h.card(id).querySelector(".wasla-live-card__footer");
      assert.deepEqual(footer.children.map(el => el.className.split(" ")[0]), ["wasla-live-card__secondary", "wasla-live-card__buttons"]);
      const buttons = footer.querySelector(".wasla-live-card__buttons");
      assert.equal(buttons.children[0].getAttribute("data-order-detail"), id, "Details comes first");
      assert.equal(buttons.children[1].hasAttribute("data-order-actions"), true);
    }
    assert.deepEqual(h.card(guid(1)).querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action")), ["approve", "reject"]);
    assert.deepEqual(h.card(guid(2)).querySelectorAll("[data-order-action]").map(b => b.getAttribute("data-order-action")), ["mark-ready"]);
    assert.equal(h.card(guid(3)).querySelector("[data-order-actions]").hidden, true, "Ready has no restaurant action");
  } finally { h.restore(); }

  const rules = cssRules(liveBoardSection());
  const rule = suffix => rules.find(r => r.selector === ".wasla-live-screen-page .wasla-live-board " + suffix);
  assert.match(rule('.wasla-orders-actions :is([data-order-action="mark-ready"], [data-order-action="hand-to-courier"])').body, /flex: 0 0 auto;/);
  const buttons = rules.find(r => r.selector.includes(".wasla-orders-actions .btn,") && r.selector.includes(".wasla-live-screen-card__details"));
  assert.match(buttons.body, /min-height: 2\.75rem;/, "every button keeps a 44 px target");
  assert.match(rule(".wasla-live-screen-card__details").body, /font-size: \.875rem;/, "Details is 14 px text");
  assert.match(rule('.wasla-orders-actions [data-order-action="approve"]').body, /flex: 1 1 auto;/);
  assert.match(rule("[data-total]").body, /white-space: nowrap;/, "the total stays on one line");
  assert.match(rule(".wasla-live-card__buttons").body, /flex-wrap: wrap;/, "the buttons move down together when there is no room");
  assert.match(rule(".wasla-live-board-items + .wasla-live-card__footer").body, /border-block-start: 1px solid/,
    "without an order note a 1 px line ends the product list");
});

test("On the way and Completed are summaries: a heading button with the live count, and one line per order that opens its details", () => {
  const saved = {};
  const storage = { getItem: key => (key in saved ? saved[key] : null), setItem: (key, value) => { saved[key] = String(value); } };
  const h = boardHarness(true, { global: { localStorage: storage } });
  try {
    const body = snapshot([guid(1), guid(2), guid(3), guid(4), guid(5)]);
    body.orders[0].status = "New";
    body.orders[1].status = "OnTheWay";
    body.orders[2].status = "OnTheWay";
    body.orders[3].status = "Delivered";
    body.orders[4].status = "OnTheWay";
    body.orders[4].isDemo = true;
    h.browser.renderSnapshot(body);
    const board = h.host.querySelector(".wasla-live-board");
    assert.deepEqual(board.children.map(el => el.getAttribute("data-board-column") || el.className),
      ["new", "preparing", "ready", "wasla-live-board__summaries"]);
    const summaries = board.querySelector(".wasla-live-board__summaries");
    assert.deepEqual(summaries.children.map(el => el.getAttribute("data-board-column")), ["on-the-way", "completed"]);

    const onTheWay = summaries.children[0];
    const toggle = onTheWay.querySelector("[data-board-summary-toggle]");
    assert.equal(toggle.tagName, "BUTTON");
    assert.equal(toggle.getAttribute("aria-expanded"), "true", "On the way is open by default");
    assert.equal(toggle.getAttribute("aria-controls"), onTheWay.querySelector("[data-board-list]").id);
    assert.equal(onTheWay.querySelector("[data-board-count]").textContent, "2", "the practice order is not counted");
    const rows = onTheWay.querySelectorAll(".wasla-live-summary-row");
    assert.equal(rows.length, 2);
    for (const row of rows) {
      assert.equal(row.getAttribute("data-live-layout"), "board-summary");
      const open = row.querySelector("button[data-order-detail]");
      assert.equal(open.getAttribute("data-order-detail"), row.getAttribute("data-order-id"));
      assert.notEqual(open.querySelector("[data-elapsed]").textContent, "");
      assert.equal(row.querySelectorAll("[data-order-action]").length, 0, "no restaurant action on the way");
    }
    const practice = onTheWay.querySelector('[data-order-id="' + guid(5) + '"]');
    assert.equal(practice.getAttribute("data-wasla-demo-card"), "true", "the practice order keeps its card for its countdown");
    assert.equal(practice.getAttribute("data-live-layout"), "board");

    const completed = summaries.children[1];
    assert.equal(completed.querySelector("[data-board-summary-toggle]").getAttribute("aria-expanded"), "false", "Completed starts closed");
    assert.equal(completed.querySelector("[data-board-count]").textContent, "1");
    assert.equal(completed.querySelector("[data-board-list]").hidden, true);

    // Opening Completed shows its line and is remembered; a new page reads it back.
    h.browser.toggleSummary("completed");
    assert.equal(completed.querySelector("[data-board-summary-toggle]").getAttribute("aria-expanded"), "true");
    assert.equal(completed.querySelector("[data-board-list]").hidden, false);
    assert.equal(completed.querySelectorAll(".wasla-live-summary-row").length, 1);
    assert.deepEqual(JSON.parse(saved["Wasla.liveScreen.boardSummaries"]), { preparing: true, ready: true, "on-the-way": true, completed: true });
    h.browser.toggleSummary("on-the-way");
    assert.equal(onTheWay.querySelector("[data-board-list]").hidden, true);
    assert.equal(onTheWay.querySelector("[data-board-count]").textContent, "2", "a closed summary keeps its count");

    // A line whose order changed is replaced and keeps keyboard focus; a move to New gives it a card again.
    h.browser.toggleSummary("on-the-way");
    const line = h.host.querySelector('.wasla-live-summary-row[data-order-id="' + guid(2) + '"] button');
    line.focus();
    body.orders[1].totalAmount = 99;
    h.browser.renderSnapshot(body);
    const replaced = h.host.querySelector('.wasla-live-summary-row[data-order-id="' + guid(2) + '"] button');
    assert.notEqual(replaced, line);
    assert.equal(h.doc.activeElement, replaced);
    body.orders[1].status = "ReadyForPickup";
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelector('[data-order-id="' + guid(2) + '"]').getAttribute("data-live-layout"), "board");
  } finally { h.restore(); }

  const reopened = boardHarness(true, { global: { localStorage: { getItem: () => JSON.stringify({ completed: true, "on-the-way": false }), setItem: () => {} } } });
  try {
    reopened.browser.renderSnapshot(snapshot([guid(1)]));
    assert.equal(reopened.host.querySelector('[data-board-summary-toggle="completed"]').getAttribute("aria-expanded"), "true");
    assert.equal(reopened.host.querySelector('[data-board-summary-toggle="on-the-way"]').getAttribute("aria-expanded"), "false");
  } finally { reopened.restore(); }
});

// WAS-367: a New order its platform cancels when nobody accepts it. The deadline itself is live-screen-accept-deadline.test.js.
const acceptDeadline = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-accept-deadline.js");
const acceptToastScript = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-accept-toast.js");
const deadlineMessages = key => ({
  acceptDeadlineLeft: "{0} min or cancelled",
  acceptDeadlineLeftShort: "{0} min left",
  acceptDeadlineOver: "Time is up, it may be cancelled",
  acceptDeadlineOverShort: "Time is up",
  acceptDeadlineAnnouncement: "Order {0}: {1}",
  acceptDeadlineMoreOrders: "{0} more",
  elapsedMinutes: "{0} min",
  groupShowing: "Showing {0} of {1}"
})[key] || key;

function withDeadline(order, serverTimeUtc, minutesLeft) {
  const due = Date.parse(serverTimeUtc) + minutesLeft * 60000;
  const at = minutes => new Date(due - minutes * 60000).toISOString();
  return Object.assign(order, { platform: "Yemeksepeti", acceptDeadline: { dueAtUtc: at(0), warnAtUtc: at(4), ringAtUtc: at(2) } });
}

function deadlineHarness(extras) {
  let now = 1000;
  const h = boardHarness(true, Object.assign({
    getMessage: deadlineMessages, acceptDeadline, acceptToast: acceptToastScript,
    global: { performance: { now: () => now }, setTimeout: () => 0, clearTimeout: () => {} }
  }, extras));
  h.advance = minutes => { now += minutes * 60000; };
  h.entry = id => h.host.querySelector('.wasla-live-focus-entry[data-order-id="' + id + '"]');
  return h;
}

test("the time left is drawn on Board, List and Focus, in a line that is there before the warning", () => {
  const h = deadlineHarness();
  try {
    const body = snapshot([guid(1), guid(2)]);
    withDeadline(body.orders[0], body.serverTimeUtc, 5);
    body.orders[0].customerNote = "Ring the bell";
    body.orders[0].waslaOrderNumber = 151;
    h.browser.renderSnapshot(body);
    const card = h.card(guid(1));
    const line = card.querySelector("[data-accept-deadline]");
    assert.equal(card.getAttribute("data-accept-phase"), "waiting");
    assert.ok(line, "the line takes its room from the start");
    const order = card.querySelector(".orders-card-body").children.map(c => c.className);
    assert.deepEqual(order.slice(-3), ["wasla-live-board-order-note", "wasla-accept-deadline", "wasla-live-card__footer"]);
    assert.equal(h.card(guid(2)).querySelector("[data-accept-deadline]"), null, "a platform without a limit has none");
    assert.equal(h.card(guid(2)).getAttribute("data-accept-phase"), null);
    assert.ok(card.querySelector("[data-wait-icon]").className.includes("bi-clock"));

    h.advance(1.5);
    h.browser.renderSnapshot(body);
    assert.equal(h.card(guid(1)), card, "the card is not built again");
    assert.equal(card.querySelector("[data-accept-deadline]"), line);
    assert.equal(card.getAttribute("data-accept-phase"), "warning");
    assert.equal(line.querySelector("[data-accept-left]").textContent, "4 min or cancelled");
    assert.ok(card.querySelector("[data-wait-icon]").className.includes("bi-exclamation-circle-fill"));

    // A note that comes later still goes above the line.
    delete body.orders[0].customerNote;
    h.browser.renderSnapshot(body);
    body.orders[0].customerNote = "Again";
    h.browser.renderSnapshot(body);
    assert.deepEqual(card.querySelector(".orders-card-body").children.map(c => c.className).slice(-3), order.slice(-3));

    h.view("list");
    h.advance(1);
    h.browser.renderSnapshot(body);
    const row = h.card(guid(1));
    assert.equal(row.querySelector(".wasla-live-list-row__identity").children.at(-1).querySelector("[data-accept-left]").textContent, "3 min or cancelled");

    h.view("focus");
    h.advance(1);
    h.browser.renderSnapshot(body);
    const entry = h.entry(guid(1));
    assert.equal(entry.getAttribute("data-accept-phase"), "urgent");
    assert.equal(entry.querySelector("[data-elapsed]").textContent, "2 min left");
    assert.equal(entry.querySelector("[data-elapsed]").title, "2 min or cancelled");
    assert.equal(entry.querySelector("[data-accept-deadline]").textContent, "2 min or cancelled", "read aloud with the line");
    h.advance(3);
    h.browser.renderSnapshot(body);
    assert.equal(entry.getAttribute("data-accept-phase"), "over");
    assert.equal(entry.querySelector("[data-elapsed]").textContent, "Time is up");

    // Approved: the order keeps nothing of it.
    body.orders[0].status = "Preparing";
    body.orders[0].acceptDeadline = null;
    const answered = Object.assign({}, body);
    h.browser.renderSnapshot(answered);
    assert.equal(h.entry(guid(1)).getAttribute("data-accept-phase"), null);
    assert.equal(h.entry(guid(1)).querySelector("[data-accept-deadline]"), null);
    assert.equal(h.entry(guid(1)).querySelector("[data-elapsed]").textContent, "60 min", "it says how long the order waits again");
    h.view("board");
    h.browser.renderSnapshot(answered);
    assert.equal(h.card(guid(1)).querySelector("[data-accept-deadline]"), null);
  } finally { h.restore(); }
});

test("the page draws the warning at its moment, but not into an action that is being sent", () => {
  let page = null;
  const h = deadlineHarness({ acceptDeadline: { createController: options => { page = options; return acceptDeadline.createController(options); } } });
  try {
    const body = snapshot([guid(1)]);
    withDeadline(body.orders[0], body.serverTimeUtc, 5);
    h.browser.renderSnapshot(body);
    const phase = () => h.card(guid(1)).getAttribute("data-accept-phase");
    h.advance(1.5);
    page.changed();
    assert.equal(phase(), "warning", "without a new snapshot");
    h.browser.beginMutation();
    h.advance(2);
    page.changed();
    assert.equal(phase(), "warning", "the refresh after the action draws it, and gives the keyboard focus back");
  } finally { h.restore(); }
});

/** The toast as LiveDisplay.cshtml has it. */
function acceptToast(doc) {
  const toast = doc.createElement("div");
  toast.id = "ordersLiveAcceptToast";
  toast.hidden = true;
  for (const part of ["icon", "code", "platform", "more", "more-words", "left"]) {
    const span = doc.createElement("span");
    span.setAttribute("data-accept-toast-" + part, "");
    toast.appendChild(span);
  }
  for (const part of ["go", "close"]) {
    const button = doc.createElement("button");
    button.setAttribute("data-accept-toast-" + part, "");
    toast.appendChild(button);
  }
  doc.body.appendChild(toast);
  toast.text = part => toast.querySelector("[data-accept-toast-" + part + "]").textContent;
  toast.button = part => toast.querySelector("[data-accept-toast-" + part + "]");
  return toast;
}

test("one toast names the warned order with the least time, says how many more there are, and goes on to the next", () => {
  const h = deadlineHarness();
  try {
    const toast = acceptToast(h.doc);
    const body = snapshot([guid(1), guid(2), guid(3)]);
    withDeadline(body.orders[0], body.serverTimeUtc, 5);
    withDeadline(body.orders[1], body.serverTimeUtc, 4.5);
    body.orders[0].waslaOrderNumber = 152;
    body.orders[1].waslaOrderNumber = 151;
    h.browser.renderSnapshot(body);
    assert.equal(toast.hidden, true, "nothing before a warning");

    h.advance(1.2);
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      assert.deepEqual([toast.hidden, toast.text("code"), toast.text("platform"), toast.text("left"), toast.text("more"), toast.text("more-words"), toast.getAttribute("data-accept-phase"), toast.getAttribute("data-accept-toast-order")],
        [false, "151", "platformYemeksepeti", "4 min or cancelled", "+1", ", 1 more", "warning", guid(2)], view);
    }
    h.advance(1.5);
    h.browser.renderSnapshot(body);
    assert.deepEqual([toast.text("code"), toast.text("left"), toast.getAttribute("data-accept-phase")], ["151", "2 min or cancelled", "urgent"]);

    // The first is answered: the toast goes to the other one.
    body.orders[1].status = "Preparing";
    body.orders[1].acceptDeadline = null;
    h.browser.renderSnapshot(Object.assign({}, body));
    assert.deepEqual([toast.text("code"), toast.text("left"), toast.text("more"), toast.text("more-words"), toast.getAttribute("data-accept-phase")], ["152", "3 min or cancelled", "", "", "warning"]);

    // Its time is over: the toast is gone and hands on the keyboard focus it had.
    toast.button("go").focus();
    h.advance(3);
    h.browser.renderSnapshot(body);
    assert.equal(toast.hidden, true);
    assert.equal(h.doc.activeElement, h.host);
  } finally { h.restore(); }
});

test("a closed toast comes back at the second bell or for another order, and not before", () => {
  const h = deadlineHarness();
  try {
    const toast = acceptToast(h.doc);
    const body = snapshot([guid(1), guid(2)]);
    withDeadline(body.orders[0], body.serverTimeUtc, 3.9);
    withDeadline(body.orders[1], body.serverTimeUtc, 5);
    h.browser.renderSnapshot(body);
    assert.equal(toast.hidden, false);
    h.browser.closeAcceptToast();
    assert.equal(toast.hidden, true);
    h.advance(.5);
    h.browser.renderSnapshot(Object.assign({}, body, { serverTimeUtc: "2026-09-23T08:00:30Z" }));
    assert.equal(toast.hidden, true, "a new read does not open it again");
    h.advance(.6);
    h.browser.renderSnapshot(renderedAgain(body, "2026-09-23T08:01:06Z"));
    assert.deepEqual([toast.hidden, toast.text("more")], [false, "+1"], "the second order's warning opens it");
    h.browser.closeAcceptToast();
    assert.equal(toast.hidden, true);
    h.advance(1);
    h.browser.renderSnapshot(renderedAgain(body, "2026-09-23T08:02:06Z"));
    assert.deepEqual([toast.hidden, toast.getAttribute("data-accept-phase")], [false, "urgent"], "and so does two minutes left");
    h.browser.closeAcceptToast();
    h.advance(.5);
    h.browser.renderSnapshot(renderedAgain(body, "2026-09-23T08:02:36Z"));
    assert.equal(toast.hidden, true, "closed there it stays closed for that order");
  } finally { h.restore(); }
});

function renderedAgain(body, serverTimeUtc) {
  return Object.assign({}, body, { serverTimeUtc });
}

test("the toast leads to the order without pressing anything, also beyond the group's page", () => {
  const scrolls = [];
  const h = deadlineHarness();
  try {
    const toast = acceptToast(h.doc);
    toast.getBoundingClientRect = () => ({ top: 74, bottom: 130, height: 56, left: 1000, right: 1424 });
    const body = largeBody(150, 0);
    withDeadline(body.orders[149], body.serverTimeUtc, 3);
    h.browser.renderSnapshot(body);
    const card = h.card(guid(150));
    const at = (top, height, left = 0, right = 300) => { card.getBoundingClientRect = () => ({ top, bottom: top + height, height, left, right }); };
    card.scrollIntoView = options => { scrolls.push(options); };
    h.doc.documentElement.clientHeight = 900;
    h.doc.documentElement.clientWidth = 1440;
    assert.equal(toast.getAttribute("data-accept-toast-order"), guid(150));
    at(5000, 300);
    h.browser.goToOrder(guid(150));
    assert.equal(h.doc.activeElement, card, "the card itself, not Approve");
    assert.deepEqual(scrolls, [{ block: "center", inline: "nearest", behavior: "smooth" }]);
    assert.ok(card.classList.contains("is-pointed-out"));

    // On the screen already: it is only pointed out. Under the toast it is not on the screen.
    at(100, 300);
    h.browser.goToOrder(guid(150));
    assert.equal(scrolls.length, 1);
    at(100, 300, 0, 1400);
    h.browser.goToOrder(guid(150));
    assert.equal(scrolls.length, 2);
    // Higher than the screen: its end is shown, where Approve is.
    at(200, 1300);
    h.browser.goToOrder(guid(150));
    assert.equal(scrolls[2].block, "end");
    h.browser.goToOrder(guid(9999));
    assert.equal(h.doc.activeElement, card, "an order that is gone changes nothing");
  } finally { h.restore(); }
});

test("an order about to be lost is not left behind Show more, but an old one is", () => {
  const h = deadlineHarness();
  try {
    const body = largeBody(150, 0);
    withDeadline(body.orders[148], body.serverTimeUtc, 3);
    withDeadline(body.orders[149], body.serverTimeUtc, -1);
    h.browser.renderSnapshot(body);
    assert.ok(h.card(guid(149)));
    assert.equal(h.card(guid(150)), null, "its time is over, and an outage can leave thousands of those");
    assert.equal(h.host.querySelector("[data-live-more-status]").textContent, "Showing 101 of 150");
  } finally { h.restore(); }
});

test("a snapshot whose deadline is not three times is refused", () => {
  const body = snapshot([guid(1)]);
  withDeadline(body.orders[0], body.serverTimeUtc, 5);
  assert.equal(store.validateSnapshot(body).ok, true);
  for (const bad of ["soon", { dueAtUtc: body.serverTimeUtc }, { dueAtUtc: "x", warnAtUtc: "x", ringAtUtc: "x" }]) {
    body.orders[0].acceptDeadline = bad;
    assert.equal(store.validateSnapshot(body).reason, "acceptDeadline");
  }
});

for (const sound of [true, false]) {
  test("the bell is the user's own new-order sound" + (sound ? "" : ", and none when that is off"), async () => {
    const time = clock();
    const http = deferredFetch();
    const previousDocument = globalThis.document;
    const previousFetch = globalThis.fetch;
    const doc = fakeDocument();
    const host = doc.createElement("div");
    host.id = "ordersLiveScreenHost";
    const region = doc.createElement("div");
    region.id = "ordersLiveAcceptDeadline";
    doc.body.appendChild(host);
    doc.body.appendChild(region);
    globalThis.document = doc;
    globalThis.fetch = http.fetch;
    let now = 0;
    const played = [];
    let notifications = 0;
    const respond = body => http.pending.resolve({
      ok: true, status: 200, redirected: false, headers: { get: () => "application/json" }, text: async () => JSON.stringify(body)
    });
    const advance = async ms => { now += ms; await time.advance(ms); };
    try {
      const browser = store.attachBrowser({
        opts: { displayCulture: "tr-TR", timeZoneId: "Europe/Istanbul", pollingIntervalMs: 600000 },
        state: { notificationSettings: { newOrderSoundEnabled: sound, newOrderSoundName: "bell3", newOrderSoundRepeatCount: 2, newOrderSoundVolumePercent: 40, showBrowserNotification: true } },
        getMessage: deadlineMessages, acceptDeadline,
        audio: { playSoundNow: async settings => { played.push(settings); }, showBrowserNotificationIfAllowed: () => { notifications += 1; } }
      }, { setTimeout: time.setTimeout, clearTimeout: time.clearTimeout, performance: { now: () => now } }, store);
      const body = snapshot([guid(1)]);
      withDeadline(body.orders[0], body.serverTimeUtc, 3);
      const started = browser.start();
      await flush();
      respond(body);
      await started;
      await flush();
      assert.equal(region.textContent, "Order TY: 3 min or cancelled", "the warning is said when the page finds it");

      await advance(60001);
      assert.equal(http.calls, 2, "the page reads again at the bell's moment");
      assert.deepEqual(played, [], "nothing rings before the answer");
      respond(Object.assign({}, body, { serverTimeUtc: "2026-09-23T08:01:00Z" }));
      await flush();
      await flush();
      assert.equal(played.length, sound ? 1 : 0);
      if (sound) {
        assert.deepEqual([played[0].newOrderSoundName, played[0].newOrderSoundRepeatCount, played[0].newOrderSoundVolumePercent], ["bell3", 2, 40]);
      }
      assert.equal(notifications, 0, "the browser notification says that a new order came, which is not so");

      // A new order in the same read as a bell: one sound.
      const both = snapshot([guid(1), guid(2), guid(3)], { serverTimeUtc: "2026-09-23T08:01:30Z" });
      withDeadline(both.orders[0], "2026-09-23T08:00:00Z", 3);
      withDeadline(both.orders[1], both.serverTimeUtc, 1);
      withDeadline(both.orders[2], both.serverTimeUtc, 2.05);
      await advance(29000);
      const arrival = browser.requestRefresh();
      await flush();
      respond(both);
      await arrival;
      await flush();
      await advance(20000);
      assert.equal(played.length, sound ? 2 : 0);
    } finally {
      globalThis.document = previousDocument;
      globalThis.fetch = previousFetch;
    }
  });
}

test("the page gives the script its words and loads it before the store", () => {
  const fs = require("fs");
  const path = require("path");
  const read = file => fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web", file), "utf8");
  const view = read("Areas/Tenant/Views/Orders/LiveDisplay.cshtml");
  for (const key of ["Left", "LeftShort", "Over", "OverShort", "Announcement", "MoreOrders"])
    assert.ok(view.includes('["acceptDeadline' + key + '"] = L["Orders.LiveScreen.AcceptDeadline.' + key + '"].Value'), key);
  assert.ok(view.indexOf("js/orders/orders-accept-deadline.js") > 0 && view.indexOf("js/orders/orders-accept-deadline.js") < view.indexOf("js/orders/orders-live-store.js"));
  assert.ok(view.indexOf("js/orders/orders-accept-toast.js") > 0 && view.indexOf("js/orders/orders-accept-toast.js") < view.indexOf("js/orders/orders-live-store.js"));
  assert.match(view, /id="ordersLiveAcceptDeadline" class="visually-hidden" role="status"/);
});

test("new-order tones: the default amber is the stylesheet's, and any other colour keeps the card's text legible", () => {
  assert.equal(store.newOrderTones("yellow"), null);
  assert.equal(store.newOrderTones(""), null);
  assert.equal(store.newOrderTones("purple"), null);
  const hex = value => [1, 3, 5].map(i => parseInt(value.slice(i, i + 2), 16));
  for (const colour of ["orange", "blue", "green", "red", "#000000", "#ffffff", "#3b6fd8", "#c47a3a", "#FFD700"]) {
    const tones = store.newOrderTones(colour);
    assert.ok(tones, colour);
    for (const tone of [tones.light.pale, tones.light.strong])
      assert.ok(store.contrastRatio(hex(tone), [84, 84, 81]) >= 4.5, colour + " light " + tone);
    for (const tone of [tones.dark.pale, tones.dark.strong])
      assert.ok(store.contrastRatio(hex(tone), [177, 168, 156]) >= 4.5, colour + " dark " + tone);
    assert.ok(store.contrastRatio(hex(tones.light.ring), [255, 255, 255]) >= 3, colour + " light ring");
    assert.ok(store.contrastRatio(hex(tones.dark.ring), [35, 32, 28]) >= 3, colour + " dark ring");
  }

  const h = boardHarness();
  try {
    h.browser.applyNewOrderTones({ newOrderHighlightColor: "#3b6fd8" });
    assert.equal(h.host.getAttribute("data-new-tone"), "custom");
    const tones = store.newOrderTones("#3b6fd8");
    assert.equal(h.host.style.getPropertyValue("--lv-new-light-pale"), tones.light.pale);
    assert.equal(h.host.style.getPropertyValue("--lv-new-dark-strong"), tones.dark.strong);
    h.browser.applyNewOrderTones({ newOrderHighlightColor: "yellow" });
    assert.equal(h.host.getAttribute("data-new-tone"), null, "the default leaves the stylesheet's amber");
    assert.equal(h.host.style.getPropertyValue("--lv-new-light-pale"), "");
  } finally { h.restore(); }

  // The tint belongs to the New status (first load included); the effect classes add the strong tone; nothing moves
  // under reduced motion. The light amber is the New status ground, which stands out on the sand (WAS-392); the dark one comes from the night palette's New
  // colour. The tones are in site.css, which the notification settings preview shares.
  const site = siteCss();
  assert.match(site, /\.wasla-live-screen-page,\s*\.order-highlight-preview-states \{\s*--lv-new-pale: var\(--wasla-order-new-bg\);/);
  assert.match(site, /\[data-bs-theme="dark"\] :is\(\.wasla-live-screen-page, \.order-highlight-preview-states\) \{[^}]*--lv-new-pale: color-mix\(in srgb, var\(--wasla-status-new\) 14%, var\(--wasla-surface\)\);/);
  assert.match(site, /\n\[data-new-tone\] \{\s*--lv-new-pale: var\(--lv-new-light-pale\);/);
  assert.match(site, /\[data-bs-theme="dark"\] \[data-new-tone\] \{\s*--lv-new-pale: var\(--lv-new-dark-pale\);/);
  const css = liveScreenCss();
  assert.match(css, /\.wasla-live-screen-card\[data-live-layout="board"\]\[data-order-status="New"\]::before,/);
  assert.equal(/--lv-new-pale:|@keyframes lvNewOrder/.test(css), false, "one definition of the tones and effects: site.css");
  const fs = require("fs");
  const path = require("path");
  const settings = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-notification-settings.js"), "utf8");
  assert.match(settings, /wasla:notification-settings-applied/, "loaded and saved settings reach the Board");
});

test("the notification settings preview shows the Board's New card: the same tones, effects and colour choices", () => {
  const fs = require("fs");
  const path = require("path");
  const web = rel => fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web", rel), "utf8").replace(/\r\n/g, "\n");
  const tonesModule = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-new-order-tones.js");

  // One implementation: the Board's tones are the shared module's.
  for (const colour of ["yellow", "orange", "#3b6fd8"])
    assert.deepEqual(store.newOrderTones(colour), tonesModule.newOrderTones(colour), colour);

  // The setter the Board and the preview use: a colour of its own on the element, the default amber left to the CSS.
  const props = new Map();
  const attrs = new Map();
  const el = {
    style: { setProperty: (n, v) => props.set(n, v), removeProperty: n => props.delete(n) },
    setAttribute: (n, v) => attrs.set(n, v),
    removeAttribute: n => attrs.delete(n)
  };
  assert.equal(tonesModule.applyTo(el, "#3b6fd8"), true);
  assert.equal(attrs.get("data-new-tone"), "custom");
  assert.equal(props.get("--lv-new-light-strong"), tonesModule.newOrderTones("#3b6fd8").light.strong);
  assert.equal(props.get("--lv-new-dark-ring"), tonesModule.newOrderTones("#3b6fd8").dark.ring);
  assert.equal(tonesModule.applyTo(el, "yellow"), false);
  assert.equal(attrs.has("data-new-tone"), false);
  assert.equal(props.size, 0);

  // The preview: two cards in the shared tones (arriving, with the effect's keyframes; waiting, with the soft tint).
  const site = siteCss();
  const rule = selector => {
    const at = site.indexOf("\n" + selector + " {");
    assert.ok(at >= 0, selector);
    return site.slice(at, site.indexOf("}", at));
  };
  assert.match(rule(".order-highlight-preview"), /background-color: var\(--lv-new-pale\);/);
  assert.match(rule(".order-highlight-preview"), /border: 1px solid var\(--lv-new-edge\);/);
  assert.match(rule(".order-highlight-preview--arrival"), /background-color: var\(--lv-new-strong\);/);
  assert.match(rule(".order-highlight-preview--arrival"), /outline: 2px solid var\(--lv-new-ring\);/);
  for (const [behaviour, keyframes] of [["fade", "lvNewOrderFade"], ["blink", "lvNewOrderBlink"], ["pulse", "lvNewOrderPulse"], ["borderGlow", "lvNewOrderGlow"]])
    assert.match(site, new RegExp("\\.order-highlight-preview--arrival\\.highlight-behavior-" + behaviour + " \\{ animation: " + keyframes + " "));
  assert.match(site, /@media \(prefers-reduced-motion: reduce\) \{\s*\.order-highlight-preview--arrival \{ animation: none !important; \}/);
  for (const name of ["lvNewOrderFade", "lvNewOrderBlink", "lvNewOrderPulse", "lvNewOrderGlow"])
    assert.match(liveScreenCss(), new RegExp("animation: " + name + " "), "the Board plays " + name);
  assert.equal(/highlight-color-|--new-order-highlight-bg/.test(site.slice(site.indexOf("Notification settings: the highlight preview"))), false,
    "the former row tints are gone from the preview");

  // Each colour chip's dot shows its arrival tone on a light card: the B2 amber for the default ("yellow").
  const swatch = name => (new RegExp('\\.wasla-color-swatch\\[data-highlight-color="' + name + '"\\] \\.wasla-notification-settings__dot \\{ background: (#[0-9a-f]{6}); \\}').exec(site) || [])[1];
  assert.equal(swatch("yellow"), "#fbe7b8");
  assert.match(site, /--lv-new-strong: #fbe7b8;/);
  for (const name of ["orange", "blue", "green", "red"])
    assert.equal(swatch(name), tonesModule.newOrderTones(name).light.strong, name);

  // The markup and script: both cards, the shared setter on their container, the module loaded first on both pages.
  const modal = web("Areas/Tenant/Views/NotificationSettings/_NotificationSettingsModal.cshtml");
  assert.match(modal, /class="order-highlight-preview-states"[\s\S]*Notification\.HighlightPreviewArrival[\s\S]*id="newOrderHighlightPreview" class="order-highlight-preview order-highlight-preview--arrival"[\s\S]*Notification\.HighlightPreviewWaiting[\s\S]*id="newOrderHighlightPreviewWaiting" class="order-highlight-preview"/);
  const settings = web("wwwroot/js/orders/orders-notification-settings.js");
  assert.match(settings, /closest\("\.order-highlight-preview-states"\)/);
  assert.match(settings, /WaslaNewOrderTones/);
  assert.equal(/hexToRgba|highlight-color-/.test(settings), false);
  for (const page of ["Areas/Tenant/Views/Orders/LiveDisplay.cshtml", "Areas/Tenant/Views/OrderSettings/Index.cshtml"]) {
    const html = web(page);
    const script = name => html.indexOf('<script src="~/js/orders/' + name + '"');
    const tonesAt = script("orders-new-order-tones.js");
    assert.ok(tonesAt > 0 && tonesAt < script("orders-notification-settings.js"), page);
    assert.ok(script("orders-live-store.js") < 0 || tonesAt < script("orders-live-store.js"), page);
  }
});

test("a new order is announced once: the first snapshot is the silent baseline, and repeated reads of the same orders announce nothing", async () => {
  const fetches = deferredFetch();
  const notified = [];
  const c = store.createRefreshCoordinator({
    intervalMs: 10000,
    setTimeout: () => 1,
    clearTimeout: () => {},
    createAbortController: () => ({ signal: {}, abort: () => {} }),
    fetchSnapshot: fetches.fetch,
    onStatus: () => {},
    onAccepted: async () => {},
    onNotify: async (snap, meta) => { notified.push({ baseline: meta.isBaseline, ids: (meta.newIds || []).slice() }); }
  });
  const read = async body => {
    const done = c.requestRefresh();
    await flush();
    fetches.pending.resolve({ kind: "ok", snapshot: body, payloadBytes: 1, parseMs: 0 });
    await done;
    await flush();
  };
  c.start();
  await flush();
  fetches.pending.resolve({ kind: "ok", snapshot: snapshot([guid(1), guid(2)]), payloadBytes: 1, parseMs: 0 });
  await flush();
  await flush();
  await read(snapshot([guid(1), guid(2)]));
  await read(snapshot([guid(1), guid(2), guid(3)]));
  await read(snapshot([guid(1), guid(2), guid(3)]));
  const announced = notified.filter(n => !n.baseline).reduce((all, n) => all.concat(n.ids), []);
  assert.deepEqual(announced, [guid(3)]);
  assert.equal(notified.filter(n => n.baseline).every(n => n.ids.length === 0), true, "the first snapshot is the silent baseline");
});

test("the practice-order countdown still sits under the card's head", () => {
  const fs = require("fs");
  const path = require("path");
  const script = fs.readFileSync(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/orders/orders-demo-countdown.js"), "utf8");
  assert.match(script, /var badge = card\.querySelector\("\[data-status-badge\]"\);/);
  const h = boardHarness();
  try {
    const body = snapshot([guid(1)]);
    body.orders[0].isDemo = true;
    body.orders[0].status = "ReadyForPickup";
    h.browser.renderSnapshot(body);
    const card = h.host.querySelector("[data-wasla-demo-card]");
    assert.equal(card.querySelector("[data-status-badge]").parentElement.className, "wasla-live-card__head");
  } finally { h.restore(); }
});

test("List, Focus and the detail modal keep their own layout; only the Board has the summaries and the card's rules", () => {
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => Promise.resolve(true) } });
  try {
    const body = snapshot([guid(1), guid(2), guid(3)]);
    body.orders[1].status = "OnTheWay";
    body.orders[2].status = "Delivered";
    h.view("list");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-summary-row").length, 0);
    assert.equal(h.host.querySelectorAll("[data-board-summary-toggle]").length, 0);
    assert.ok(h.host.querySelectorAll(".wasla-live-screen-card").every(row => row.getAttribute("data-live-layout") === "list"));
    assert.equal(h.host.querySelectorAll(".wasla-live-screen-card").length, 3, "List keeps a row for every order");
    h.view("focus");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll(".wasla-live-board").length, 0);
    assert.equal(h.host.querySelectorAll(".wasla-live-summary-row").length, 0);
  } finally { h.restore(); }
  for (const rule of cssRules(liveBoardSection()))
    for (const other of ["wasla-live-groups", "wasla-live-list-row", "wasla-live-focus", "wasla-live-detail", ".modal"])
      assert.equal(rule.selector.includes(other), false, other + " in " + rule.selector);
});

test("the Board's rules are logical (RTL-safe) and keep their colours in tokens for both themes", () => {
  const section = liveBoardSection().replace(/\/\*[\s\S]*?\*\//g, "");
  for (const physical of ["margin-left", "margin-right", "padding-left", "padding-right", "border-left", "border-right", "text-align: left", "text-align: right"])
    assert.equal(section.includes(physical), false, physical);
  assert.equal(/[\s{;](left|right|top|bottom)\s*:/.test(section), false, "inset and logical properties only");
  // A fallback inside var() is allowed; a colour of its own is not.
  const literal = cssRules(section).filter(r => /#[0-9a-f]{3,8}\b/i.test(r.body.replace(/var\([^()]*\)/g, "")));
  assert.deepEqual(literal.map(r => r.selector), [], "colours come from the --lv-* tokens");
});

const LIST_TEXTS = { boardItemsHidden: "+{0} more", hiddenItemsRemoved: "{0} with a removed ingredient" };

test("a List row shows up to eight products with their options and notes; a longer order shows seven and what the rest hides", () => {
  const h = boardHarness(true, { opts: { removedOptionMark: " (çıkarıldı)" }, getMessage: key => LIST_TEXTS[key] || key });
  try {
    h.view("list");
    const names = "ABCDEFGHI".split("");
    const item = (name, options, notes) => ({ productName: name, quantity: 1, options: options || [], notes: notes || null });
    const body = snapshot([guid(1), guid(2), guid(3)]);
    body.orders[0].items = names.slice(0, 8).map(name => item(name));
    body.orders[0].items[0] = Object.assign(item("A", ["Cheddar", "Mantar", "Soğan (çıkarıldı)", "Kola"], " Acısız "), { quantity: 2 });
    body.orders[1].items = names.map(name => item(name, name === "H" || name === "I" ? ["Tuz (çıkarıldı)", "Limon"] : ["Tuz (çıkarıldı)"]));
    body.orders[2].items = names.slice(0, 3).map(name => item(name));
    h.browser.renderSnapshot(body);

    const eight = h.card(guid(1));
    const products = row => row.querySelectorAll(".wasla-live-screen-card__product").map(node => node.textContent).join("");
    assert.equal(products(eight), "ABCDEFGH");
    assert.equal(eight.querySelector("[data-items-more]"), null);
    assert.deepEqual(eight.querySelectorAll(".wasla-live-screen-card__options").map(node => [node.textContent, node.className.indexOf("is-removed") > 0]),
      [["+ Cheddar + Mantar", false], ["- Soğan (çıkarıldı)", true], ["+ Kola", false]]);
    assert.equal(eight.querySelector(".wasla-live-list-row__item-note").textContent, "Acısız");
    assert.deepEqual(eight.querySelectorAll(".is-multiple").map(node => node.textContent), ["2×"]);

    const nine = h.card(guid(2));
    assert.equal(products(nine), "ABCDEFG");
    assert.equal(nine.querySelector("[data-items-more]").textContent, "+2 more 2 with a removed ingredient");
    const details = row => row.querySelector("[data-order-detail]").className;
    assert.equal(details(nine).indexOf("is-marked") > 0, true, "the button that shows the rest is marked");
    assert.equal(details(eight).indexOf("is-marked") < 0, true);
    // Two columns from four products on, which the order note then follows below.
    const long = row => row.querySelector(".wasla-live-list-row__content").className.indexOf("--long") > 0;
    assert.deepEqual([long(eight), long(nine), long(h.card(guid(3)))], [true, true, false]);

    // Without a removed ingredient among the hidden ones only the count is left; an order that fits again has no mark.
    body.orders[1].items = names.map(name => item(name, name === "A" ? ["Tuz (çıkarıldı)"] : []));
    h.browser.renderSnapshot(body);
    assert.equal(h.card(guid(2)).querySelector("[data-items-more]").textContent, "+2 more");
    body.orders[1].items = body.orders[1].items.slice(0, 2);
    h.browser.renderSnapshot(body);
    assert.equal(products(h.card(guid(2))), "AB");
    assert.equal(h.card(guid(2)).querySelector("[data-items-more]"), null);
    assert.equal(details(h.card(guid(2))).indexOf("is-marked") < 0, true);
  } finally { h.restore(); }
});

test("the marked details button pulses once per order: not on a refresh, after a move or in a new row", () => {
  const h = boardHarness(true, { getMessage: key => LIST_TEXTS[key] || key });
  try {
    h.view("list");
    const body = snapshot([guid(1)]);
    body.orders[0].status = "New";
    body.orders[0].items = "ABCDEFGHI".split("").map(name => ({ productName: name, quantity: 1, notes: null }));
    h.browser.renderSnapshot(body);
    const details = () => h.card(guid(1)).querySelector("[data-order-detail]");
    const pulsing = () => details().className.indexOf("is-pulsing") > 0;
    assert.equal(pulsing(), true);
    h.browser.renderSnapshot(body);
    assert.equal(pulsing(), true, "a refresh leaves a running pulse alone");
    // Moving a row to another group would start the animation again.
    body.orders[0].status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.equal(pulsing(), false);
    h.view("board");
    h.browser.renderSnapshot(body);
    h.view("list");
    h.browser.renderSnapshot(body);
    assert.equal(details().className.indexOf("is-marked") > 0, true, "the mark stays");
    assert.equal(pulsing(), false);
  } finally { h.restore(); }
});

test("WAS-125: the order time is the provider's placed time, and an order without one falls back to the import time", () => {
  assert.equal(store.orderTimeUtc({ placedAtUtc: "2026-09-23T07:00:00Z", receivedAtUtc: "2026-09-23T07:50:00Z" }), "2026-09-23T07:00:00Z");
  assert.equal(store.orderTimeUtc({ placedAtUtc: null, receivedAtUtc: "2026-09-23T07:50:00Z" }), "2026-09-23T07:50:00Z");
  assert.equal(store.orderTimeUtc({ receivedAtUtc: "2026-09-23T07:50:00Z" }), "2026-09-23T07:50:00Z");
  assert.equal(store.hasPlacedTime({ placedAtUtc: null, receivedAtUtc: "2026-09-23T07:50:00Z" }), false);

  const valid = snapshot([guid(1)]);
  valid.orders[0].placedAtUtc = "2026-09-23T06:55:00Z";
  assert.equal(store.validateSnapshot(valid).ok, true);
  valid.orders[0].placedAtUtc = null;
  assert.equal(store.validateSnapshot(valid).ok, true);
  valid.orders[0].placedAtUtc = "yesterday evening";
  assert.equal(store.validateSnapshot(valid).reason, "placed");

  const order = snapshot([guid(1)]).orders[0];
  const without = store.orderContentSignature(order);
  order.placedAtUtc = "2026-09-23T06:55:00Z";
  assert.notEqual(store.orderContentSignature(order), without);
});

test("WAS-125: cards time and sort by the order time; an import-time fallback keeps the 'received in Wasla' label", () => {
  const messages = {
    elapsedMinutes: "{0} dk",
    elapsedHoursMinutes: "{0} sa {1} dk",
    ordersFullscreenOrderTime: "Sipariş zamanı",
    ordersFullscreenReceived: "Wasla'ya alındı"
  };
  const h = boardHarness(true, { getMessage: key => messages[key] || key });
  try {
    const recovered = guid(1);
    const legacy = guid(2);
    const live = guid(3);
    const body = snapshot([recovered, legacy, live]);
    // Placed at 07:00 and imported by a recovery poll at 07:50; stored without a provider time at 07:30; placed at 07:40.
    Object.assign(body.orders[0], { placedAtUtc: "2026-09-23T07:00:00Z", receivedAtUtc: "2026-09-23T07:50:00Z" });
    Object.assign(body.orders[1], { placedAtUtc: null, receivedAtUtc: "2026-09-23T07:30:00Z" });
    Object.assign(body.orders[2], { placedAtUtc: "2026-09-23T07:40:00Z", receivedAtUtc: "2026-09-23T07:40:30Z" });

    h.browser.renderSnapshot(body);
    const boardIds = Array.from(h.host.querySelectorAll(".wasla-live-screen-card")).map(card => card.getAttribute("data-order-id"));
    assert.deepEqual(boardIds, [live, legacy, recovered]);
    // Waiting since it was placed at 07:00, not since the 07:50 import.
    assert.equal(h.card(recovered).querySelector("[data-elapsed]").textContent, "1 sa 0 dk");
    assert.equal(h.card(legacy).querySelector("[data-elapsed]").textContent, "30 dk");

    h.view("list");
    h.browser.renderSnapshot(body);
    assert.equal(h.card(recovered).querySelector("[data-order-time-label]").textContent, "Sipariş zamanı");
    assert.equal(h.card(legacy).querySelector("[data-order-time-label]").textContent, "Wasla'ya alındı");

    // The provider's time arrives later: the label follows it.
    const next = JSON.parse(JSON.stringify(body));
    next.serverTimeUtc = "2026-09-23T08:01:00Z";
    next.orders[1].placedAtUtc = "2026-09-23T07:20:00Z";
    h.browser.renderSnapshot(next);
    assert.equal(h.card(legacy).querySelector("[data-order-time-label]").textContent, "Sipariş zamanı");
    assert.equal(h.card(legacy).querySelector("[data-elapsed]").textContent, "41 dk");
  } finally { h.restore(); }
});

test("received times from an earlier day use the Gregorian calendar in every culture, chosen explicitly for Arabic (WAS-130)", () => {
  const original = Intl.DateTimeFormat;
  const requested = [];
  // Recent ICU data already defaults ar-SA to Gregorian, older data to Umm al-Qura: the page must not depend on either.
  Intl.DateTimeFormat = function (locales, options) {
    requested.push({ locales: locales, options: options });
    return new original(locales, options);
  };
  const receivedAtUtc = "2026-09-21T21:00:00Z"; // 00:00 on 22 September in Turkey; the snapshot's server day is the 23rd.
  try {
    for (const culture of ["tr-TR", "en-US", "ar-SA", "ru-RU"]) {
      const h = boardHarness(true, { culture: culture });
      try {
        h.view("list");
        h.browser.renderSnapshot(snapshot([guid(1)], { orders: snapshot([guid(1)]).orders.map(o => Object.assign(o, { receivedAtUtc: receivedAtUtc })) }));
        const text = h.card(guid(1)).querySelector("[data-received]").textContent.trim();
        const gregorian = new original(culture, { timeZone: "Europe/Istanbul", calendar: "gregory", dateStyle: "short", timeStyle: "short" });
        assert.equal(text, gregorian.format(new Date(receivedAtUtc)), culture);
        const hijri = new original(culture, { timeZone: "Europe/Istanbul", calendar: "islamic-umalqura", dateStyle: "short", timeStyle: "short" });
        assert.notEqual(text, hijri.format(new Date(receivedAtUtc)), culture);
      } finally {
        h.restore();
      }
    }
  } finally {
    Intl.DateTimeFormat = original;
  }

  const shown = requested.filter(r => r.options && r.options.timeStyle);
  assert.ok(shown.length >= 4, "every culture formats the received time");
  for (const r of shown)
    assert.equal(r.options.calendar, "gregory", String(r.locales));
});

// WAS-129: the first snapshot failed and the screen stayed on "Loading…"; a List row said "New" twice; the Focus
// queue said "+1 items"; the practice order was counted in "Showing x of y" but not in the column count.
async function settle() {
  for (let i = 0; i < 5; i++) await flush();
}

function jsonResponse(status, body) {
  return {
    ok: status >= 200 && status < 300, status: status, redirected: false,
    headers: { get: function () { return "application/json"; } },
    text: async function () { return JSON.stringify(body); }
  };
}

function firstLoadHarness(responses) {
  const time = clock();
  const doc = fakeDocument();
  const previousDocument = globalThis.document;
  const previousFetch = globalThis.fetch;
  globalThis.document = doc;
  const host = doc.createElement("div");
  host.id = "ordersLiveScreenHost";
  doc.body.appendChild(host);
  const loading = doc.createElement("p");
  loading.setAttribute("data-live-loading", "");
  host.appendChild(loading);
  const connection = doc.createElement("span");
  connection.id = "ordersLiveDisplayConnection";
  connection.hidden = true;
  doc.body.appendChild(connection);
  let calls = 0;
  globalThis.fetch = async function () {
    calls += 1;
    return responses.length > 1 ? responses.shift() : responses[0];
  };
  const browser = store.attachBrowser({
    opts: { displayCulture: "en-US", timeZoneId: "Europe/Istanbul", canManageOrders: true },
    liveView: { getView: function () { return "board"; } },
    getMessage: function (key) { return key; }
  }, {
    setTimeout: time.setTimeout,
    clearTimeout: time.clearTimeout,
    location: { pathname: "/orders/live-display", search: "?from=menu" }
  }, store);
  return {
    doc: doc, host: host, connection: connection, browser: browser, time: time,
    calls: function () { return calls; },
    respondWith: function (response) { responses.length = 0; responses.push(response); },
    state: function () { return host.querySelectorAll("[data-live-load-error]"); },
    restore: function () { globalThis.document = previousDocument; globalThis.fetch = previousFetch; }
  };
}

test("a failed first snapshot replaces Loading with Try again, keeps retrying, and the next snapshot restores the screen", async function () {
  const h = firstLoadHarness([jsonResponse(500, { status: 500 })]);
  try {
    await h.browser.start();
    await settle();
    const state = h.state();
    assert.equal(state.length, 1, "one recovery state");
    assert.equal(state[0].getAttribute("data-live-load-error"), "error");
    assert.equal(state[0].getAttribute("role"), "alert");
    assert.equal(h.host.querySelector("[data-live-loading]"), null, "Loading is replaced");
    assert.equal(state[0].querySelector(".wasla-live-empty__title").textContent, "liveScreenLoadFailed");
    assert.equal(state[0].querySelector(".wasla-live-empty__text").textContent, "liveScreenLoadFailedDescription");
    const retry = state[0].querySelector("[data-live-retry]");
    assert.equal(retry.tagName, "BUTTON");
    assert.equal(retry.textContent, "detailRetry");
    assert.equal(h.connection.hidden, true, "no 'showing the last update' before anything was shown");

    // The coordinator's backoff retries by itself; a repeated failure keeps the same state (nothing is announced again).
    await h.time.advance(2000);
    assert.equal(h.calls(), 2);
    assert.equal(h.state().length, 1);
    assert.equal(h.state()[0], state[0]);

    // Try again (a read at once) with focus on the button: the screen replaces the state and focus stays in the region.
    retry.focus();
    h.respondWith(jsonResponse(200, snapshot([guid(1)])));
    const result = await h.browser.requestRefresh();
    assert.equal(result.applied, true);
    assert.equal(h.state().length, 0);
    assert.ok(h.host.querySelector(".wasla-live-board"), "the Board is rendered");
    assert.equal(h.doc.activeElement, h.host, "focus left the removed Try again button for the orders region");
    assert.equal(h.connection.hidden, true);
  } finally { h.restore(); }
});

test("a signed-out first snapshot offers a reload link and stops reading", async function () {
  const h = firstLoadHarness([jsonResponse(401, {})]);
  try {
    await h.browser.start();
    await settle();
    const state = h.state();
    assert.equal(state.length, 1);
    assert.equal(state[0].getAttribute("data-live-load-error"), "session");
    assert.equal(state[0].querySelector(".wasla-live-empty__text").textContent, "liveScreenSessionExpired");
    assert.equal(state[0].querySelector("[data-live-retry]"), null);
    const link = state[0].querySelector("[data-live-reload]");
    assert.equal(link.tagName, "A");
    assert.equal(link.href, "/orders/live-display?from=menu");
    assert.equal(link.textContent, "liveScreenReloadPage");
    await h.time.advance(60000);
    assert.equal(h.calls(), 1, "a signed-out page stops reading");
  } finally { h.restore(); }
});

test("a failure after a shown snapshot keeps the screen and uses the header line, as before", async function () {
  const h = firstLoadHarness([jsonResponse(200, snapshot([guid(1)])), jsonResponse(500, { status: 500 })]);
  try {
    await h.browser.start();
    await settle();
    const result = await h.browser.requestRefresh();
    assert.equal(result.applied, false);
    assert.equal(h.state().length, 0, "no first-load state once orders were shown");
    assert.ok(h.host.querySelector(".wasla-live-screen-card"), "the last accepted screen stays");
    assert.equal(h.connection.hidden, false);
    assert.equal(h.connection.textContent, "liveScreenStale");
  } finally { h.restore(); }
});

test("a List row shows its arrival badge only when its status badge does not already say New", () => {
  const h = boardHarness();
  try {
    h.view("list");
    const body = snapshot([guid(1), guid(2)]);
    body.orders[1].status = "Preparing";
    h.browser.renderSnapshot(body);
    const badge = id => h.host.querySelector('[data-order-id="' + id + '"] [data-new-badge]');
    assert.equal(badge(guid(1)).hidden, true, "a New order says New once, in its status badge");
    assert.equal(badge(guid(2)).hidden, false, "a Preparing order can still be marked as newly arrived");
    body.orders[0].status = "Preparing";
    h.browser.renderSnapshot(body);
    assert.equal(badge(guid(1)).hidden, false, "the row follows its status");
    h.view("board");
    h.browser.renderSnapshot(body);
    assert.equal(h.host.querySelectorAll("[data-new-badge]").filter(b => b.hidden).length, 0, "the Board keeps its arrival badge");
  } finally { h.restore(); }
});

for (const [culture, one] of [["en-US", "1"], ["ar-SA", "١"]]) {
  test("the Focus queue counts the products it does not name with the previews' '+N more' (" + culture + ")", () => {
    const templates = { boardItemsHidden: "+{0} more" };
    const h = boardHarness(true, { culture: culture, getMessage: key => templates[key] || key });
    try {
      h.view("focus");
      const body = snapshot([guid(1)]);
      body.orders[0].items = [
        { productName: "Adana", quantity: 2, notes: null },
        { productName: "Ayran", quantity: 2, notes: null },
        { productName: "Künefe", quantity: 1, notes: null }
      ];
      h.browser.renderSnapshot(body);
      assert.equal(h.host.querySelector("[data-product-summary]").textContent, "2× Adana, 2× Ayran, +" + one + " more");
    } finally { h.restore(); }
  });
}

test("the practice order is rendered but counted neither in the column nor in 'Showing x of y', in every view", () => {
  const templates = { groupShowing: "Showing {0} of {1}", groupShowMore: "Show {0} more" };
  const h = boardHarness(true, { opts: { liveGroupPageSize: 1 }, getMessage: key => templates[key] || key });
  try {
    const body = snapshot([guid(1), guid(2), guid(3)]);
    body.orders[0].isDemo = true;
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      const column = h.host.querySelector('[data-board-column="new"]');
      assert.equal(column.querySelector("[data-board-count]").textContent, "2", view + ": two real orders");
      const rendered = column.querySelector("[data-board-list]").children.map(c => c.getAttribute("data-order-id"));
      assert.ok(rendered.indexOf(guid(1)) >= 0, view + ": the practice order is always rendered");
      assert.equal(rendered.length, 2, view + ": the practice order and one page of real orders");
      assert.equal(column.querySelector("[data-live-more-status]").textContent, "Showing 1 of 2", view);
      assert.equal(column.querySelector("[data-live-show-more]").textContent, "Show 1 more", view);
    }
  } finally { h.restore(); }
});

// ---- WAS-358: the restaurant's own order number, with the platform's codes below it ----

function numbered(ids) {
  const body = snapshot(ids);
  body.orders.forEach(function (order, i) {
    order.displayNumber = "1000003250" + (i + 1);
    order.waslaOrderNumber = 999990 + i;
    order.shortOrderCode = "1E" + (i + 1);
  });
  return body;
}

test("the own number is the main code and the platform's codes stand with it; without one the platform's number stands alone", () => {
  const codes = store.orderCodes;
  assert.deepEqual(codes({ waslaOrderNumber: 47, displayNumber: "10000032505", shortOrderCode: "1E1" }),
    { main: "47", platform: "10000032505 · 1E1", line: "47 · 10000032505 · 1E1" });
  assert.deepEqual(codes({ waslaOrderNumber: 47, displayNumber: "4D5AC", shortOrderCode: null }),
    { main: "47", platform: "4D5AC", line: "47 · 4D5AC" });
  assert.deepEqual(codes({ waslaOrderNumber: null, displayNumber: "10000032505", shortOrderCode: "1E1" }),
    { main: "10000032505", platform: "", line: "10000032505" });
});

test("a snapshot with a malformed own number is refused, and one without the number is accepted", () => {
  const body = snapshot([guid(1)]);
  assert.equal(store.validateSnapshot(body).ok, true);
  body.orders[0].waslaOrderNumber = 47;
  assert.equal(store.validateSnapshot(body).ok, true);
  for (const wrong of ["47", 4.5, -1, {}]) {
    body.orders[0].waslaOrderNumber = wrong;
    assert.equal(store.validateSnapshot(body).ok, false, String(wrong));
  }
});

test("Board, List and Focus show the own number with the platform's codes below it, and the buttons carry both", () => {
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => Promise.resolve(true) } });
  try {
    const body = numbered([guid(1), guid(2)]);
    // Stored before the numbers: it looks as it always did.
    delete body.orders[1].waslaOrderNumber;
    for (const view of ["board", "list"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      const code = h.card(guid(1)).querySelector(".wasla-live-screen-card__code");
      const link = code.querySelector("a");
      assert.equal(link.textContent, "999990", view);
      assert.equal(link.getAttribute("aria-label"), "999990 · 10000032501 · 1E1", view);
      // The List row has them on the line under the number, beside the order time.
      const codes = view === "list" ? h.card(guid(1)).querySelector(".wasla-live-list-row__meta") : code;
      assert.equal(codes.querySelector("[data-platform-codes] bdi").textContent, "10000032501 · 1E1", view);
      assert.equal(codes.querySelector("[data-platform-codes] bdi").getAttribute("dir"), "ltr", view);
      const approve = h.card(guid(1)).querySelector('[data-order-action="approve"]');
      assert.equal(approve.getAttribute("data-order-code"), "999990", view);
      assert.equal(approve.getAttribute("data-order-platform-codes"), "10000032501 · 1E1", view);

      const older = h.card(guid(2));
      assert.equal(older.querySelector(".wasla-live-screen-card__code").textContent, "10000032502", view);
      assert.equal(older.querySelector(".wasla-live-screen-card__code a").getAttribute("aria-label"), null, view);
      assert.equal(older.querySelector('[data-order-action="approve"]').getAttribute("data-order-code"), "10000032502", view);
      assert.equal(older.querySelector('[data-order-action="approve"]').getAttribute("data-order-platform-codes"), null, view);
    }

    h.view("focus");
    h.browser.renderSnapshot(body);
    const entry = focusEntry(h.host, guid(1));
    assert.equal(entry.querySelector("[data-order-code]").textContent, "999990");
    assert.equal(entry.querySelector("[data-platform-codes] bdi").textContent, "10000032501 · 1E1");
    assert.equal(focusEntry(h.host, guid(2)).querySelector("[data-order-code]").textContent, "10000032502");
    assert.equal(focusEntry(h.host, guid(2)).querySelector("[data-platform-codes]"), null);
  } finally { h.restore(); }
});

test("a code that changes after the first poll reaches the card, its dialogs and the Focus entry", () => {
  const h = boardHarness(true, { liveDetailModal: { loadPanel: () => Promise.resolve(true) } });
  try {
    const body = numbered([guid(1)]);
    delete body.orders[0].shortOrderCode;
    for (const view of ["board", "list"]) {
      h.view(view);
      body.orders[0].shortOrderCode = null;
      h.browser.renderSnapshot(body);
      const card = h.card(guid(1));
      body.orders[0].shortOrderCode = "1E1";
      assert.equal(h.browser.renderSnapshot(body).changed, 1, view);
      assert.equal(h.card(guid(1)), card, view + ": the same card");
      assert.equal(card.querySelectorAll("[data-platform-codes]").length, 1, view);
      assert.equal(card.querySelector("[data-platform-codes] bdi").textContent, "10000032501 · 1E1", view);
      assert.equal(card.querySelector('[data-order-action="approve"]').getAttribute("data-order-platform-codes"), "10000032501 · 1E1", view);
    }
    h.view("focus");
    body.orders[0].shortOrderCode = null;
    h.browser.renderSnapshot(body);
    body.orders[0].shortOrderCode = "1E1";
    h.browser.renderSnapshot(body);
    assert.equal(focusEntry(h.host, guid(1)).querySelector("[data-platform-codes] bdi").textContent, "10000032501 · 1E1");
  } finally { h.restore(); }
});

test("a Board summary line shows the own number and the platform's codes", () => {
  const h = boardHarness();
  try {
    const body = numbered([guid(1), guid(2)]);
    body.orders[0].status = "Delivered";
    body.orders[1].status = "Delivered";
    delete body.orders[1].waslaOrderNumber;
    h.browser.renderSnapshot(body);
    h.browser.toggleSummary("completed");
    const code = id => h.host.querySelector('.wasla-live-summary-row[data-order-id="' + id + '"]').querySelector(".wasla-live-summary-row__code");
    assert.equal(code(guid(1)).querySelector(".wasla-live-summary-row__main").textContent, "999990");
    assert.equal(code(guid(1)).querySelector("[data-platform-codes] bdi").textContent, "10000032501 · 1E1");
    assert.equal(code(guid(1)).title, "999990 · 10000032501 · 1E1");
    assert.equal(code(guid(2)).textContent, "10000032502");
  } finally { h.restore(); }
});

// ---- Pre-orders: the marker with the requested time ----

const PRE_ORDER_WORDS = {
  preOrder: "Ön sipariş",
  requestedDelivery: "Beklenen teslimat",
  requestedCourierPickup: "Kuryenin alacağı saat",
  requestedCustomerPickup: "Müşterinin alacağı saat"
};

function preOrder(order, atUtc, kind) {
  order.isPreOrder = true;
  order.requestedTime = atUtc ? { atUtc: atUtc, kind: kind || "Delivery" } : null;
  return order;
}

function preOrderHarness() {
  return boardHarness(true, {
    liveDetailModal: { loadPanel: () => Promise.resolve(true) },
    getMessage: key => PRE_ORDER_WORDS[key] || key
  });
}

function shownBadge(root) {
  const badge = root.querySelector("[data-preorder-badge]");
  if (!badge) return null;
  const time = badge.querySelector("[data-preorder-time]");
  return { word: badge.querySelector(".wasla-preorder-badge__text").textContent, time: time ? time.textContent : "", title: badge.title };
}

test("a pre-order carries its marker and time in every view, with the date when the time is not today", () => {
  const h = preOrderHarness();
  try {
    // 11:00 in Istanbul on 23 September.
    const body = snapshot([guid(1), guid(2), guid(3), guid(4), guid(5)]);
    preOrder(body.orders[0], "2026-09-23T16:30:00Z");
    preOrder(body.orders[1], "2026-09-24T09:30:00Z", "CourierPickup");
    preOrder(body.orders[2], null);
    // A normal order's requested time is not a marker, and neither is a kind this script does not know.
    body.orders[3].isPreOrder = false;
    body.orders[3].requestedTime = { atUtc: "2026-09-23T09:00:00Z", kind: "Delivery" };
    preOrder(body.orders[4], "2026-09-23T16:30:00Z", "Drone");
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      h.browser.renderSnapshot(body);
      const entry = id => view === "focus" ? focusEntry(h.host, id) : h.card(id);
      assert.deepEqual(shownBadge(entry(guid(1))), { word: "Ön sipariş", time: "19:30", title: "Beklenen teslimat: 19:30" }, view);
      const tomorrow = shownBadge(entry(guid(2)));
      assert.match(tomorrow.time, /24\.09\.2026.*12:30/, view);
      assert.equal(tomorrow.title, "Kuryenin alacağı saat: " + tomorrow.time, view);
      assert.deepEqual(shownBadge(entry(guid(3))), { word: "Ön sipariş", time: "", title: "" }, view);
      assert.equal(shownBadge(entry(guid(4))), null, view);
      assert.deepEqual(shownBadge(entry(guid(5))), { word: "Ön sipariş", time: "19:30", title: "19:30" }, view);
    }
  } finally { h.restore(); }
});

test("the marker follows the order and the day on the same card", () => {
  const h = preOrderHarness();
  try {
    for (const view of ["board", "list", "focus"]) {
      h.view(view);
      const body = snapshot([guid(1)]);
      const order = body.orders[0];
      h.browser.renderSnapshot(body);
      const entry = () => view === "focus" ? focusEntry(h.host, guid(1)) : h.card(guid(1));
      const first = entry();
      assert.equal(shownBadge(first), null, view);

      preOrder(order, "2026-09-24T09:30:00Z");
      h.browser.renderSnapshot(body);
      assert.match(shownBadge(entry()).time, /24\.09\.2026/, view);

      // The next day the same time needs no date.
      body.serverTimeUtc = "2026-09-24T08:00:00Z";
      h.browser.renderSnapshot(body);
      assert.equal(shownBadge(entry()).time, "12:30", view);
      assert.equal(entry().querySelectorAll("[data-preorder-badge]").length, 1, view);

      order.requestedTime = { atUtc: "2026-09-24T10:00:00Z", kind: "Delivery" };
      h.browser.renderSnapshot(body);
      assert.equal(shownBadge(entry()).time, "13:00", view);

      order.isPreOrder = false;
      h.browser.renderSnapshot(body);
      assert.equal(shownBadge(entry()), null, view);
      assert.equal(entry(), first, view + ": the same entry throughout");
    }
  } finally { h.restore(); }
});

test("a Board summary line marks a pre-order with the icon and keeps the words for screen readers", () => {
  const h = preOrderHarness();
  try {
    const body = snapshot([guid(1), guid(2)]);
    body.orders.forEach(function (order) { order.status = "OnTheWay"; });
    preOrder(body.orders[0], "2026-09-23T16:30:00Z", "CustomerPickup");
    h.browser.renderSnapshot(body);
    const badges = h.host.querySelectorAll("[data-preorder-badge]");
    assert.equal(badges.length, 1);
    assert.ok(badges[0].classList.contains("wasla-preorder-badge--compact"));
    assert.equal(badges[0].title, "Ön sipariş · Müşterinin alacağı saat: 19:30");
    assert.ok(badges[0].querySelector(".wasla-preorder-badge__text").classList.contains("visually-hidden"));
    assert.ok(badges[0].querySelector("[data-preorder-time]").classList.contains("visually-hidden"));
  } finally { h.restore(); }
});

test("the new order fields are part of the card's content, and malformed ones are refused", () => {
  const order = snapshot([guid(1)]).orders[0];
  const before = store.orderContentSignature(order);
  for (const change of [
    { isPreOrder: true },
    { requestedTime: { atUtc: "2026-09-23T16:30:00Z", kind: "Delivery" } },
    { customerDoorCode: "1907#" }
  ]) {
    assert.notEqual(store.orderContentSignature(Object.assign({}, order, change)), before, JSON.stringify(change));
  }
  assert.equal(store.preOrderSignature(Object.assign({ isDemo: true }, preOrder(Object.assign({}, order), null))), "", "a practice order is never marked");

  const valid = snapshot([guid(1)]);
  Object.assign(preOrder(valid.orders[0], "2026-09-23T16:30:00Z"), { customerDoorCode: "1907#" });
  assert.equal(store.validateSnapshot(valid).ok, true);
  Object.assign(valid.orders[0], { isPreOrder: null, requestedTime: null, customerDoorCode: null });
  assert.equal(store.validateSnapshot(valid).ok, true);
  for (const [field, value, reason] of [
    ["isPreOrder", "true", "isPreOrder"],
    ["requestedTime", "19:30", "requestedTime"],
    ["requestedTime", { atUtc: "soon", kind: "Delivery" }, "requestedTime"],
    ["requestedTime", { atUtc: "2026-09-23T16:30:00Z" }, "requestedTime"],
    ["customerDoorCode", 1907, "doorCode"]
  ]) {
    const body = snapshot([guid(1)]);
    body.orders[0][field] = value;
    assert.equal(store.validateSnapshot(body).reason, reason, field);
  }
});
