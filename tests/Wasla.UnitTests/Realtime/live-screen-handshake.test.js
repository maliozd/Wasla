// WAS-24: the page's live connection, the Live Screen invalidation and the snapshot coordinator together. The hub's
// ready message (sent after the groups are joined) is what makes the page "connected"; until then the Live Screen keeps
// its normal polling rate and reads nothing extra. Order training keeps real orders off the board, and real-order
// events, duplicates, reconnects and restores refresh the snapshot and announce each new real order once (WAS-117).
const test = require("node:test");
const assert = require("node:assert/strict");
const realtime = require("../../../src/Wasla.Web/wwwroot/js/realtime/wasla-realtime.js");
const invalidation = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-realtime.js");
const store = require("../../../src/Wasla.Web/wwwroot/js/orders/orders-live-store.js");

function flush() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

function clock() {
  let now = 0;
  let seq = 1;
  const timers = new Map();
  return {
    now: function () { return now; },
    timers: timers,
    setTimeout: function (fn, ms) { const id = seq++; timers.set(id, { fn: fn, at: now + ms }); return id; },
    clearTimeout: function (id) { timers.delete(id); },
    advance: function (ms) {
      const until = now + ms;
      for (;;) {
        const due = [...timers.entries()].filter(function (e) { return e[1].at <= until; }).sort(function (a, b) { return a[1].at - b[1].at; })[0];
        if (!due) break;
        timers.delete(due[0]);
        now = due[1].at;
        due[1].fn();
      }
      now = until;
    }
  };
}

// A SignalR stand-in whose hub sends the ready message only when the test says so.
function fakeSignalR() {
  const api = {
    registrations: [],
    builds: 0,
    HubConnectionState: { Disconnected: "Disconnected", Connected: "Connected" },
    LogLevel: { None: 6 },
    HubConnectionBuilder: function () {
      const self = this;
      self.withUrl = function () { return self; };
      self.withAutomaticReconnect = function () { return self; };
      self.configureLogging = function () { return self; };
      self.build = function () {
        api.builds += 1;
        const handlers = { on: {}, reconnecting: [], reconnected: [], close: [] };
        api.connection = {
          state: "Disconnected",
          handlers: handlers,
          on: function (name, fn) { api.registrations.push(name); handlers.on[name] = fn; },
          onreconnecting: function (fn) { handlers.reconnecting.push(fn); },
          onreconnected: function (fn) { handlers.reconnected.push(fn); },
          onclose: function (fn) { handlers.close.push(fn); },
          start: function () {
            api.registrations.push("start");
            api.connection.state = "Connected";
            return Promise.resolve();
          },
          stop: function () {
            api.connection.state = "Disconnected";
            handlers.close.forEach(function (fn) { fn(); });
            return Promise.resolve();
          }
        };
        return api.connection;
      };
    },
    ready: function () { api.connection.handlers.on.tenantEventsReady(); },
    send: function (message) { api.connection.handlers.on.tenantChange(message); },
    drop: function () { api.connection.state = "Reconnecting"; api.connection.handlers.reconnecting.forEach(function (fn) { fn(); }); },
    reconnected: function () { api.connection.state = "Connected"; api.connection.handlers.reconnected.forEach(function (fn) { fn(); }); }
  };
  return api;
}

function page(options) {
  const c = clock();
  const signalR = fakeSignalR();
  const calls = { reads: 0, intervals: [] };
  const client = realtime.createRealtimeClient({ signalR: signalR, hubUrl: "/hubs/tenant-events", setTimeout: c.setTimeout, clearTimeout: c.clearTimeout });
  const live = invalidation.createLiveInvalidation({
    requestRefresh: (options && options.requestRefresh) || function () { calls.reads += 1; return Promise.resolve(); },
    setPollingIntervalMs: function (ms) { calls.intervals.push(ms); },
    shownVersion: (options && options.shownVersion) || function () { return -1; },
    // The rates a page renders when Web's internal listener is on (WAS-103).
    disconnectedPollingMs: 10000,
    connectedPollingMs: 30000,
    setTimeout: c.setTimeout,
    clearTimeout: c.clearTimeout,
    now: c.now
  });
  client.on("OrderChanged", live.onNotification);
  client.onState(live.onConnectionState);
  live.onConnectionState({ state: client.state() });
  return { c: c, signalR: signalR, calls: calls, client: client, live: live };
}

test("the ready handler is registered before start, and nothing is 'connected' or read before ready", async function () {
  const p = page();
  p.client.start();
  await flush();

  assert.ok(p.signalR.registrations.indexOf("tenantEventsReady") < p.signalR.registrations.indexOf("start"));
  assert.equal(p.client.state(), "connecting");
  assert.equal(p.calls.reads, 0);
  assert.deepEqual(p.calls.intervals, [10000]); // still the normal polling rate

  p.signalR.ready();
  assert.equal(p.client.state(), "connected");
  assert.equal(p.calls.reads, 1); // the full read happens only once the groups are joined
  assert.deepEqual(p.calls.intervals, [10000, 30000]);
});

test("every reconnect waits for a new ready before reading or lowering the polling rate", async function () {
  const p = page();
  p.client.start();
  await flush();
  p.signalR.ready();

  p.signalR.drop();
  assert.deepEqual(p.calls.intervals, [10000, 30000, 10000]);
  p.signalR.reconnected(); // transport back, groups not joined yet
  assert.equal(p.client.state(), "disconnected");
  assert.equal(p.calls.reads, 1);
  assert.deepEqual(p.calls.intervals, [10000, 30000, 10000]);

  p.signalR.ready();
  assert.equal(p.client.state(), "connected");
  assert.equal(p.calls.reads, 2);
  assert.deepEqual(p.calls.intervals, [10000, 30000, 10000, 30000]);
});

test("a missing ready leaves no timers or extra handlers behind, however often the page stops and starts", async function () {
  const p = page();
  for (let i = 0; i < 3; i++) {
    p.client.start();
    await flush();
    p.client.stop();
    await flush();
  }

  assert.equal(p.signalR.builds, 1);
  assert.equal(p.signalR.registrations.filter(function (r) { return r === "tenantEventsReady"; }).length, 1);
  assert.equal(p.signalR.registrations.filter(function (r) { return r === "tenantChange"; }).length, 1);
  assert.equal(p.c.timers.size, 0);
  assert.equal(p.calls.reads, 0);
  assert.equal(p.client.state(), "disconnected");
});

test("a ready that arrives after stop does not mark the page connected", async function () {
  const p = page();
  p.client.start();
  await flush();
  p.client.stop();
  await flush();

  p.signalR.ready();
  assert.notEqual(p.client.state(), "connected");
  assert.equal(p.calls.reads, 0);
});
