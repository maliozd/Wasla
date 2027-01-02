// How the Live Screen reads (WAS-372): one answer at a time, none that is older than what the restaurant just did, and no
// silence: after every trouble the next read comes, and the bar says what the screen knows. The whole page runs
// (live-screen-page.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const { openLiveScreen, order, orderId, assertElement } = require("./live-screen-page.js");

/** When the page read, in seconds since a moment. */
const readTimes = (page, from) => page.reads.slice(from).map(read => Math.round(read.at / 100) / 10);
const line = page => { const el = page.$("#ordersLiveDisplayConnection"); return el.hidden ? null : [el.textContent, el.classList.contains("text-danger")]; };

test("the page reads every ten seconds, every thirty while it is told about changes, and never twice for one turn", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  await page.later(25000);
  assert.deepEqual(readTimes(page, 0), [0, 10, 20]);
  page.live.connected(true); // reads at once: a change may have been missed
  await page.later(65000);
  assert.deepEqual(readTimes(page, 3), [25, 55, 85]);
  // Shorter again in the middle of a wait: the next read comes ten seconds later, and the old turn does not come as well.
  page.live.connected(false);
  await page.later(35000);
  assert.deepEqual(readTimes(page, 6), [100, 110, 120]);
});

test("a shorter interval that comes while a read is out does not start a second one", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  page.live.connected(true);
  await page.settle();
  const before = page.reads.length;
  page.hold("reads");
  await page.later(30000);
  assert.equal(page.reads.length - before, 1);
  page.live.connected(false);
  await page.later(12000);
  assert.equal(page.reads.length - before, 1, "still the one that is out");
  await page.reads.at(-1).answer();
  assert.equal(page.reads.length - before, 1);
  await page.later(10000);
  assert.equal(page.reads.length - before, 2);
});

test("an interval that is no time is not taken", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  const store = page.win.WaslaOrders.liveStore;
  for (const none of [0, -5, NaN, undefined]) store.setPollingIntervalMs(none);
  assert.equal(store.pollingIntervalMs(), 10000);
  await page.later(25000);
  assert.deepEqual(readTimes(page, 0), [0, 10, 20]);
});

test("a change that is told while a read is out brings exactly one more read, and one that is on the screen none", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1, { changeVersion: 7 })] });
  await page.later(2000);
  const tell = async (id, version) => { page.live.send("OrderChanged", { orderId: id, version }); await page.later(1200); };
  let before = page.reads.length;
  await tell(orderId(1), 7);
  await tell(orderId(1).toUpperCase(), 6);
  assert.equal(page.reads.length - before, 0, "already shown");
  await tell(orderId(1), 8);
  assert.equal(page.reads.length - before, 1);
  await tell(orderId(2), 1);
  assert.equal(page.reads.length - before, 2, "an order the page does not know");
  page.server.orders = [order(1, "New", 1)];
  await tell(orderId(3), 1);
  await tell(orderId(1), 1);
  assert.equal(page.reads.length - before, 4, "without a version on the screen it is read");

  page.hold("reads");
  before = page.reads.length;
  await tell(orderId(4), 1);
  await tell(orderId(5), 1);
  await tell(orderId(6), 1);
  assert.equal(page.reads.length - before, 1);
  page.hold("reads", false);
  await page.reads.at(-1).answer();
  assert.equal(page.reads.length - before, 2);
});

test("an answer that was on its way when an action began never comes on the screen, also when it cannot be called back", async () => {
  for (const slow of ["before the action ends", "after the action ended", "never"]) {
    const page = await openLiveScreen({ orders: [order(1, "New", 5), order(2, "New", 4)] });
    page.ignoreAborts = true;
    page.hold("reads");
    page.hold("actions");
    await page.later(10000);
    const old = page.reads.at(-1), stale = page.reply(200, page.snapshot());
    // One more is wanted after it: a change was told meanwhile.
    page.live.send("OrderChanged", { orderId: orderId(1), version: 9 });
    await page.later(1500);
    await page.press(page.action(1, "approve"));
    await page.later(200); // the press has ended
    assert.equal(page.posts.length, 1);
    if (slow === "before the action ends") await old.answer(stale);
    page.server.orders = [order(1, "Preparing", 5), order(2, "New", 4)];
    page.hold("reads", false);
    const before = page.reads.length;
    await page.posts[0].answer();
    await page.settle();
    assert.equal(page.reads.length - before, 1, slow + ": it reads at once");
    assert.deepEqual(page.groups(), { new: [2], preparing: [1] }, slow);
    if (slow === "after the action ended") await old.answer(stale);
    assert.deepEqual(page.groups(), { new: [2], preparing: [1] }, slow);
    assert.equal(page.reads.length - before, 1, slow + ": and only once");
    await page.later(20000);
    assert.equal(page.reads.length - before, 3, slow + ": the turns go on");
  }
});

test("with two actions out the screen waits for both, and an action that ends twice ends once", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 5), order(2, "New", 4)] });
  const store = page.win.WaslaOrders.liveStore;
  const before = page.reads.length;
  const first = store.beginMutation(), second = store.beginMutation();
  first();
  first();
  await page.later(20000);
  assert.equal(page.reads.length - before, 0);
  assert.equal((await store.requestRefresh()).applied, false);
  second();
  await page.settle();
  assert.equal(page.reads.length - before, 1);
});

test("a failed read keeps the orders, says so, and is tried again later and later; after a good one it starts over", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  page.hold("reads");
  const failing = async list => {
    for (const wait of list) {
      await page.reads.at(-1).fail();
      assert.deepEqual(line(page), ["liveScreenStale", false]);
      assert.equal(page.$("#ordersLiveDisplaySyncStatus").getAttribute("data-sync-state") === "live", false, "the bar does not say that all is well");
      const before = page.reads.length;
      await page.later(wait - 1);
      assert.equal(page.reads.length, before, "not before " + wait);
      await page.later(1);
      assert.equal(page.reads.length, before + 1, "after " + wait);
    }
  };
  page.server.sync = { state: "Live", platforms: [] };
  await page.poll();
  await page.reads.at(-1).answer();
  assert.equal(page.$("#ordersLiveDisplaySyncStatus").getAttribute("data-sync-state"), "live");
  await page.poll();
  await failing([2000, 4000, 8000, 16000, 30000, 30000]);
  assert.deepEqual(page.groups(), { new: [1] });
  await page.reads.at(-1).answer();
  assert.equal(line(page), null);
  assert.equal(page.$("#ordersLiveDisplayConnection").textContent, "");
  assert.equal(page.$("#ordersLiveDisplaySyncStatus").getAttribute("data-sync-state"), "live");
  await page.poll();
  await failing([2000, 4000]);
});

test("a read without an answer is given up after fifteen seconds", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  page.hold("reads");
  await page.later(10000);
  await page.later(14900);
  assert.equal(line(page), null);
  await page.later(200);
  assert.deepEqual([line(page), page.reads.at(-1).aborted], [["liveScreenStale", false], true]);
});

test("what is not an answer of Wasla's orders is a failed read", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
  page.hold("reads");
  const good = () => JSON.parse(JSON.stringify(page.snapshot()));
  const answers = {
    "an error with orders in it": page.reply(500, good()),
    "orders as plain text": page.reply(200, good(), "text/plain"),
    "a page": page.reply(200, "<!doctype html><p>", "text/html"),
    "a page that calls itself data": page.reply(200, "<html></html>"),
    "broken data": page.reply(200, "{\"orders\":["),
    "a list": page.reply(200, []),
    "nothing": page.reply(200, "null")
  };
  const broken = (said, change) => { const body = good(); change(body, body.orders[0]); answers[said] = page.reply(200, body); };
  broken("a number that is no text", (body, o) => { o.displayNumber = 5; });
  broken("an address that is no text", (body, o) => { o.customerAddress = {}; });
  broken("removed products that are no list", (body, o) => { o.removedItems = "x"; });
  broken("an unknown status", (body, o) => { o.status = "Lost"; });
  broken("the same order twice", body => { body.orders.push(body.orders[0]); });
  broken("no time", body => { delete body.serverTimeUtc; });
  broken("a product without a number", (body, o) => { o.items[0].quantity = "1"; });
  broken("a count that is no number", body => { body.todayOrderCount = -1; });
  await page.poll();
  for (const [said, answer] of Object.entries(answers)) {
    await page.reads.at(-1).answer(answer);
    assert.deepEqual([said, line(page), page.groups()], [said, ["liveScreenStale", false], { new: [1] }]);
    await page.later(30000);
    await page.reads.at(-1).answer();
    assert.equal(line(page), null, "after " + said);
    await page.poll();
  }
});

test("signed out, the screen says so in red and asks nothing any more", async () => {
  for (const answer of [page => page.reply(401, ""), page => page.reply(403, ""), page => Object.assign(page.reply(200, "<html>", "text/html"), { redirected: true, url: "https://demo.app.wasla.test/auth/login" })]) {
    const page = await openLiveScreen({ orders: [order(1, "New", 1)] });
    page.hold("reads");
    await page.poll();
    await page.reads.at(-1).answer(answer(page));
    assert.deepEqual([line(page), page.groups()], [["liveScreenSessionExpired", true], { new: [1] }]);
    const before = page.reads.length;
    page.live.send("OrderChanged", { orderId: orderId(1), version: 5 });
    await page.later(60000);
    page.live.connected(true);
    page.live.connected(false);
    await page.win.WaslaOrders.liveStore.requestRefresh();
    await page.win.WaslaOrders.liveStore.start();
    await page.later(60000);
    assert.equal(page.reads.length, before);
  }
});

test("a first read that fails offers Try again: one read for any number of presses, and the focus goes on to the orders", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1)], wait: false });
  assert.equal(page.$("[data-live-loading]").textContent, "commonLoading");
  await page.reads[0].fail();
  const retry = () => page.$("[data-live-retry]");
  assert.deepEqual([!page.$("[data-live-loading]"), retry().hasAttribute("aria-busy"), line(page)], [true, false, null]);
  await page.press(retry());
  assert.equal(retry().getAttribute("aria-busy"), "true");
  await page.press(retry());
  assert.equal(page.reads.length, 2);
  await page.reads[1].fail();
  assert.equal(retry().hasAttribute("aria-busy"), false, "it can be pressed again");
  retry().focus();
  await page.press(retry());
  await page.reads[2].answer();
  await page.later(200); // the press has ended
  assert.deepEqual([!retry(), page.groups()], [true, { new: [1] }]);
  assertElement(page.focused(), page.host);
});

test("the bar counts today's, the active and the cancelled orders, quietly when there is none, and says when it read", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 1), order(2, "OnTheWay", 5), order(3, "Delivered", 9)] });
  const count = id => { const el = page.$("#ordersLiveDisplay" + id + "Count"); return [el.textContent, el.parentElement.classList.contains("is-zero")]; };
  page.server.today = 1250;
  await page.poll();
  assert.deepEqual([count("Active"), count("Today"), count("Cancelled")], [["2", false], ["1.250", false], ["0", true]]);
  const first = page.$("#ordersLiveDisplayLastUpdated").textContent;
  page.server.today = 0;
  page.server.cancelled = 3;
  await page.next([]);
  assert.deepEqual([count("Active"), count("Today"), count("Cancelled")], [["0", true], ["0", true], ["3", false]]);
  assert.match(first, /\d/);
  assert.notEqual(page.$("#ordersLiveDisplayLastUpdated").textContent, first);
});

// ---------------------------------------------------------------- what is new

test("a new order is announced once: a sound, its colour for the chosen time, and then its note", async () => {
  for (const view of ["board", "focus"]) {
    const page = await openLiveScreen({ view, orders: [order(1, "Preparing", 1, { customerNote: "Old" })] });
    assert.deepEqual(page.sounds, []);
    await page.next([order(1, "Preparing", 1, { customerNote: "Old" }), order(2, "New", 0, { customerNote: "Ring the bell" })]);
    assert.equal(page.sounds.length, 1);
    if (view === "focus") await page.press(page.order(2));
    const note = () => (view === "focus" ? page.panel() : page.order(2)).querySelector("[data-order-note]");
    const colours = n => page.order(n).classList.contains("order-row-new");
    const noteSays = () => [note().classList.contains("wasla-order-note-attention"), note().style.getPropertyValue("--wasla-order-note-attention-delay")];
    assert.deepEqual([colours(1), colours(2), noteSays()], [false, true, [false, ""]]);
    await page.later(29000);
    assert.equal(colours(2), true);
    await page.later(1100);
    assert.equal(colours(2), false);
    assert.equal(noteSays()[0], true);
    // The order is drawn anew in the middle: its note goes on from there and does not start again.
    await page.later(4000);
    await page.view(view === "focus" ? "list" : "focus");
    await page.view(view);
    assert.deepEqual([noteSays()[0], /^-[45]\d{3}ms$/.test(noteSays()[1])], [true, true], view + " " + noteSays()[1]);
    await page.later(6500);
    assert.deepEqual(noteSays(), [false, ""]);
    assert.equal(page.sounds.length, 1);
    assert.deepEqual(page.problems, []);
  }
});

test("with less movement wanted, the note stands out without moving", async () => {
  const page = await openLiveScreen({ orders: [], reducedMotion: true });
  await page.next([order(2, "New", 0, { customerNote: "Ring the bell" })]);
  await page.later(30500);
  const note = page.order(2).querySelector("[data-order-note]");
  assert.deepEqual([note.classList.contains("wasla-order-note-attention-static"), note.classList.contains("wasla-order-note-attention"), note.style.getPropertyValue("--wasla-order-note-attention-delay")], [true, false, ""]);
});

test("a note that goes while it stands out, or comes only later, is not pointed at", async () => {
  const page = await openLiveScreen({ orders: [] });
  await page.next([order(2, "New", 0, { customerNote: "Ring the bell" }), order(3, "New", 0)]);
  await page.later(31000);
  const points = n => { const note = page.order(n).querySelector("[data-order-note]"); return !!note && note.classList.contains("wasla-order-note-attention"); };
  assert.equal(points(2), true);
  await page.next([order(2, "New", 0), order(3, "New", 0, { customerNote: "Later" })]);
  await page.next([order(2, "New", 0, { customerNote: "Again" }), order(3, "New", 0, { customerNote: "Later" })]);
  assert.deepEqual([points(2), points(3)], [false, false]);
});

test("a new order in a closed group of Focus opens it, and the group stays open on the next page", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "Preparing", 5)] });
  const list = (p, key) => p.$(`[data-board-list="${key}"]`).hidden;
  await page.press(page.$("[data-board-summary-toggle=\"preparing\"]"));
  assert.equal(list(page, "preparing"), true);
  await page.next(page.server.orders.concat([order(3, "Preparing", 0)]));
  assert.equal(list(page, "preparing"), false);
  const after = await openLiveScreen({ view: "focus", orders: page.server.orders, localStorage: page.win.localStorage });
  assert.equal(list(after, "preparing"), false);
});

test("a colour the user saves reaches the orders at once, as if the page had been opened with it", async () => {
  const opened = async color => (await openLiveScreen({ orders: [order(1, "New", 1)], settings: { newOrderHighlightColor: color } })).host.style.cssText;
  const page = await openLiveScreen({ orders: [order(1, "New", 1)], settings: { newOrderHighlightColor: "yellow" } });
  assert.notEqual(await opened("blue"), await opened("yellow"));
  for (const color of ["blue", "#aa3377", "yellow"]) {
    page.send(page.doc, "wasla:notification-settings-applied", { detail: { settings: { newOrderHighlightColor: color } } });
    assert.equal(page.host.style.cssText, await opened(color), color);
  }
});

test("the warning is read aloud once and not left behind for who reads on later", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 5, { acceptDeadline: { warnAtUtc: "2026-09-23T08:00:05Z", ringAtUtc: "2026-09-23T08:02:00Z", dueAtUtc: "2026-09-23T08:04:05Z" } })] });
  const said = page.$("#ordersLiveAcceptDeadline");
  assert.equal(said.textContent, "");
  await page.later(5000);
  assert.equal(said.textContent, "1: 4 dk left");
  await page.later(9900);
  assert.equal(said.textContent, "1: 4 dk left");
  await page.later(200);
  assert.equal(said.textContent, "");
  assert.equal(page.sounds.length, 1, "the bell");
});
