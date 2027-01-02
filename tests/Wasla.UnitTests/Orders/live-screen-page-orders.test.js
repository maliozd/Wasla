// What stands on the Live Screen after the server answered (WAS-372): no order is lost, none stays that left, and an order
// that changed reads like one that was there from the start. The whole page runs (live-screen-page.js), so these tests hold
// for the screen and not for the file its code is in.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { openLiveScreen, order, numberOf, outline, assertElement, VIEW } = require("./live-screen-page.js");

const VIEWS = ["board", "list", "focus"];
const MINUTE = 60000;
const at = minutes => new Date(Date.parse("2026-09-23T08:00:00Z") + minutes * MINUTE).toISOString();
const GROUP_OF = { New: "new", Preparing: "preparing", ReadyForPickup: "ready", OnTheWay: "on-the-way", Delivered: "completed", Cancelled: "completed", Failed: "completed" };

/** Every order of the server stands once, in the group of its status; the List leaves out the ones that are done. */
function assertSameOrders(page, view, said) {
  const expected = {};
  page.server.orders.forEach(o => {
    const group = GROUP_OF[o.status];
    if (view === "list" && group === "completed") return;
    (expected[group] = expected[group] || []).push(numberOf(o.id));
  });
  const sorted = groups => Object.fromEntries(Object.keys(groups).sort().map(key => [key, groups[key].slice().sort((a, b) => a - b)]));
  assert.deepEqual(sorted(page.groups()), sorted(expected), said);
}

// The small markers of an order stand in the order they came in.
const MARKERS = "[data-fulfillment-host], [data-preorder-host], [data-platform-host], .orders-card-platform";

/** Says the first place where the orders' part of two pages is not the same. */
function assertDrawnAlike(page, fresh, said) {
  const mine = outline(page.host, MARKERS), other = outline(fresh.host, MARKERS);
  const i = mine.findIndex((line, n) => line !== other[n]);
  if (i < 0 && mine.length === other.length) return;
  const from = i < 0 ? mine.length : i;
  assert.fail(said + ", line " + from + "\n  on the page:\n" + mine.slice(Math.max(0, from - 6), from + 3).join("\n") + "\n  opened now:\n" + other.slice(Math.max(0, from - 6), from + 3).join("\n"));
}

/** The same choice every time, so a failure can be run again. */
function random(seed) {
  let state = seed;
  const next = () => (state = (state * 1103515245 + 12345) % 2147483648) / 2147483648;
  return { chance: part => next() < part, of: list => list[Math.floor(next() * list.length)], number: to => Math.floor(next() * to) };
}

const STATUSES = Object.keys(GROUP_OF);
const NOTES = [null, "Ring the bell", "No cutlery"];

/** One thing that can happen to an order between two reads. */
const CHANGES = [
  (o, r) => { o.status = r.of(STATUSES); },
  (o, r) => { o.status = r.of(STATUSES); },
  (o, r) => { o.customerNote = r.of(NOTES); },
  (o, r) => { o.items = [{ productName: "Soup", quantity: 1 + r.number(3), notes: r.of(NOTES), options: r.of([[], ["Large", "Onion (çıkarıldı)"]]) }].concat(r.chance(0.5) ? [{ productName: "Tea", quantity: 2, notes: null }] : []); },
  (o, r) => { o.totalAmount = 5 + r.number(900); },
  (o, r) => { o.totalIsUnknown = r.chance(0.5); },
  (o, r) => { o.waslaOrderNumber = r.chance(0.7) ? 1000 + r.number(50) : null; },
  (o, r) => { o.shortOrderCode = r.of([null, "K7", "B2"]); },
  (o, r) => { o.receiptProblem = r.of([null, "Waiting", "Stuck", "Failed"]); },
  (o, r) => { o.autoApproveUnconfirmed = r.chance(0.5); },
  (o, r) => { o.fulfillmentMode = r.of([null, "CustomerPickup", "RestaurantCourier"]); o.restaurantCompletesPickup = r.chance(0.5); o.restaurantReportsCourierSteps = r.chance(0.5); },
  (o, r) => { o.isPreOrder = r.chance(0.6); o.requestedTime = { atUtc: at(60 + r.number(2000)), kind: r.of(["CustomerPickup", "Delivery", "CourierPickup"]) }; },
  (o, r) => { o.itemChange = r.of([null, { kind: r.of(["Waiting", "Changed", "Refused"]), atUtc: at(-2), asked: [] }]); o.removedItems = r.of([null, [{ line: 0, productName: "Cola", quantity: 1, isWholeLine: true }]]); },
  (o, r) => { o.courierArrival = r.of([null, { state: "Estimated", earliestAtUtc: at(90), latestAtUtc: at(95) }, { state: "Waiting" }, { state: "AtRestaurant" }]); }
];

for (const view of VIEWS) {
  test("whatever happens between two reads, the " + view + " reads like a page opened on the last one", async () => {
    for (let seed = 1; seed <= 25; seed++) {
      const r = random(seed * 7919);
      let number = 6;
      const start = [1, 2, 3, 4, 5, 6].map(n => order(n, r.of(STATUSES), 5 * n));
      const page = await openLiveScreen({ view, orders: start, settings: { newOrderSoundEnabled: false } });
      for (let step = 0; step < 8; step++) {
        const orders = JSON.parse(JSON.stringify(page.server.orders)).filter(() => !r.chance(0.12));
        orders.forEach(o => { while (r.chance(0.35)) r.of(CHANGES)(o, r); });
        while (r.chance(0.4)) { number += 1; orders.push(order(number, r.of(STATUSES), -r.number(2), r.chance(0.5) ? { customerNote: "New one" } : {})); }
        if (r.chance(0.3)) orders.reverse();
        // Somebody looks at another view in between, or opens a closed group.
        if (r.chance(0.3)) { await page.view(r.of(VIEWS)); await page.view(view); }
        await page.next(orders);
        assertSameOrders(page, view, "seed " + seed + ", read " + (step + 1));
      }
      // The colour of a new order and its note's have ended.
      await page.later(60000);
      const fresh = await openLiveScreen({ view, orders: page.server.orders, at: (8 * 10 + 60) * 1000, localStorage: page.win.localStorage, settings: { newOrderSoundEnabled: false } });
      if (view === "focus" && page.opened() !== fresh.opened()) {
        if (page.opened()) await fresh.press(fresh.order(page.opened())); else continue;
      }
      page.doc.activeElement.blur();
      assertDrawnAlike(page, fresh, "seed " + seed);
      assert.deepEqual(page.problems, []);
    }
  });
}

for (const view of VIEWS) {
  test("the " + view + " goes from nothing to orders and back, and names a missing platform only when the server says so", async () => {
    const page = await openLiveScreen({ view });
    const empty = () => { const el = page.host.querySelector("[data-live-empty]"); return el && [el.getAttribute("data-live-empty"), page.host.children.length]; };
    assert.deepEqual(empty(), ["none", 1]);
    await page.next([order(1, "New", 1)]);
    assert.deepEqual([page.groups(), page.host.children.length], [{ new: [1] }, 1], "the orders stand alone in their place");
    page.server.sync = { state: "NotConnected" };
    await page.next([]);
    assert.deepEqual([page.groups(), empty()], [{}, ["noPlatform", 1]]);
    page.server.sync = { state: "Live" };
    await page.poll();
    assert.deepEqual(empty(), ["none", 1]);
    await page.next([order(2, "Preparing", 1)]);
    assert.deepEqual([page.groups(), page.host.children.length], [{ preparing: [2] }, 1]);
    // Every other view puts its own in the same place.
    for (const other of VIEWS) {
      await page.view(other);
      assert.deepEqual([page.groups(), page.host.children.length], [{ preparing: [2] }, 1], other);
    }
  });

  test("a long group of the " + view + " shows a page and says so; more comes on request, with the keyboard on the first new one", async () => {
    const page = await openLiveScreen({ view, orders: [1, 2, 3, 4, 5, 6, 7].map(n => order(n, "New", n)), opts: { liveGroupPageSize: 3 } });
    const more = () => page.$("[data-live-show-more]"), says = () => { const el = page.$("[data-live-more-status]"); return el && el.textContent; };
    const shown = () => page.groups().new.slice().sort();
    assert.deepEqual([shown(), says(), more().textContent, page.$("[data-board-count]").textContent], [[1, 2, 3], "3 / 7", "+3", "7"]);
    await page.press(more());
    assert.deepEqual([shown(), says(), more().textContent], [[1, 2, 3, 4, 5, 6], "6 / 7", "+1"]);
    assertElement(page.focused(), more(), "there is still more");
    await page.press(more());
    assert.deepEqual([shown(), says()], [[1, 2, 3, 4, 5, 6, 7], null]);
    assert.ok(page.order(7).contains(page.focused()), "the first that came");
    // The next page of orders still fits, and a shorter list needs no control.
    await page.next([1, 2].map(n => order(n, "New", n)));
    assert.deepEqual([shown(), says()], [[1, 2], null]);
  });
}

test("orders of the same moment keep their places, whatever order the server sends them in", async () => {
  for (const view of VIEWS) {
    const page = await openLiveScreen({ view, orders: [3, 1, 2].map(n => order(n, "New", 5)) });
    const places = page.groups();
    page.doc.movedOrders = 0;
    await page.next([2, 3, 1].map(n => order(n, "New", 5)));
    await page.next([1, 2, 3].map(n => order(n, "New", 5)));
    assert.deepEqual([page.groups(), page.doc.movedOrders], [places, 0], view);
  }
});

test("Focus opens the newest order of the first group that waits, and never a finished one", async () => {
  const opens = async orders => (await openLiveScreen({ view: "focus", orders })).opened();
  const done = order(9, "Delivered", 0), way = order(5, "OnTheWay", 3), ready = order(4, "ReadyForPickup", 9), preparing = order(3, "Preparing", 20);
  assert.equal(await opens([done, way, ready, preparing, order(1, "New", 50), order(2, "New", 40)]), 2);
  assert.equal(await opens([done, way, ready, preparing]), 3);
  assert.equal(await opens([done, way, ready]), 4);
  assert.equal(await opens([done, way]), 5);
  assert.equal(await opens([done]), null);
});

test("hours on the screen leave no timers and no listeners behind", async () => {
  const page = await openLiveScreen({
    orders: [
      order(1, "New", 1, { customerNote: "Ring", acceptDeadline: { warnAtUtc: at(300), ringAtUtc: at(302), dueAtUtc: at(304) } }),
      order(2, "Preparing", 5, { courierArrival: { state: "Estimated", earliestAtUtc: at(240), latestAtUtc: at(250) } })
    ]
  });
  const around = async () => { for (const view of ["list", "focus", "board"]) { await page.view(view); await page.poll(); } await page.later(5000); };
  await around();
  const before = [page.timers(), page.listeners()];
  for (let i = 0; i < 10; i++) {
    await around();
    await page.next(page.server.orders.slice(0, 2).concat([order(10 + i, "New", -i)]));
  }
  await page.next(page.server.orders.slice(0, 2));
  await page.later(120000);
  await around();
  assert.ok(page.timers() <= before[0], "timers: " + before[0] + ", later " + page.timers());
  assert.ok(page.listeners() <= before[1], "listeners: " + before[1] + ", later " + page.listeners());
});

test("an order that goes on moves few others", async () => {
  // Every card that is put somewhere else is laid out again, and that is what a slow computer feels. These are today's
  // numbers: the Board and Focus also move the orders that stood under the one that left. Fewer is welcome, more is not.
  const today = { board: [12, 24], list: [1, 3], focus: [12, 24] };
  const twelve = (status, from) => Array.from({ length: 12 }, (_, i) => order(from + i, status, i + 1));
  const steps = [{ 1: "Preparing" }, { 1: "Preparing", 6: "Preparing", 21: "ReadyForPickup" }];
  for (const view of VIEWS) {
    for (const [i, changed] of steps.entries()) {
      const page = await openLiveScreen({ view, orders: [...twelve("New", 1), ...twelve("Preparing", 21), ...twelve("ReadyForPickup", 41)] });
      const cards = new Map(page.server.orders.map(o => [o.id, page.order(numberOf(o.id))]));
      page.doc.movedOrders = 0;
      await page.next(page.server.orders.map(o => changed[numberOf(o.id)] ? Object.assign({}, o, { status: changed[numberOf(o.id)] }) : o));
      assert.ok(page.doc.movedOrders <= today[view][i], view + " moved " + page.doc.movedOrders + " for " + JSON.stringify(changed));
      assertSameOrders(page, view);
      // None of them is drawn anew: what a finger or the keyboard was on is still the same button.
      for (const [id, card] of cards) assertElement(page.order(numberOf(id)), card, view);
      page.doc.movedOrders = 0;
      await page.next([order(99, "New", 0)].concat(page.server.orders));
      assert.equal(page.doc.movedOrders, 0, view + ": a new order moves none");
    }
  }
});

test("a read without news draws nothing, and a minute that passes only the times", async () => {
  // What else is written is what stood there already. These are today's numbers for the four orders, as an upper bound.
  const today = { board: 6, list: 7, focus: 10 };
  for (const view of VIEWS) {
    const page = await openLiveScreen({
      view, orders: [
        order(1, "New", 5, { customerNote: "Ring", shortOrderCode: "K7", acceptDeadline: { warnAtUtc: at(-1), ringAtUtc: at(2), dueAtUtc: at(4) } }),
        order(2, "Preparing", 5, { fulfillmentMode: "CustomerPickup", receiptProblem: "Failed", courierArrival: { state: "Waiting" } }),
        order(3, "OnTheWay", 50, { platform: "Yemeksepeti", isPreOrder: true, requestedTime: { atUtc: at(90), kind: "Delivery" } }),
        order(4, "Delivered", 60, { deliveredAtUtc: at(-3) })
      ]
    });
    await page.poll();
    await page.later(9000);
    const drawn = list => list.filter(({ what }) => what === "text" || what === "parts");
    const idle = await page.written(() => page.later(2000));
    assert.equal(page.reads.length, 3);
    assert.deepEqual(drawn(idle).map(({ el, what }) => what + " of " + el.className), [], view);
    assert.ok(idle.length <= today[view], view + " wrote " + idle.length + " times");
    const times = /elapsed|wait|when|accept-deadline|__open|visually-hidden/, before = [1, 2, 3, 4].map(n => page.order(n));
    const minute = drawn(await page.written(() => page.later(60000)));
    assert.ok(minute.length > 0);
    for (const { el } of minute) assert.ok(el.closest("[class]") && times.test(el.closest("[class]").className) || el.closest("[data-focus-when]") || el.closest(".wasla-live-line__wait") || el.hasAttribute("data-elapsed"), view + " wrote " + el.tagName + " " + el.className);
    for (const [i, n] of [1, 2, 3, 4].entries()) assertElement(page.order(n), before[i], view);
  }
});

test("one script that did not load takes only its own part away: the orders still come and go", async () => {
  // Without these there is no screen. A file that takes over a part of them belongs here as well, and then the page has
  // one more file it cannot do without. wasla-locale.js comes with the numbers of the Arabic pages.
  const needed = { all: ["orders-core.js", "orders-live-store.js", "orders-live-display-page.js", "wasla-locale.js"], list: ["orders-live-list.js"] };
  const orders = () => [order(1, "New", 5, { customerNote: "Ring" }), order(2, "Preparing", 6), order(3, "OnTheWay", 9)];
  const scripts = (await openLiveScreen({})).scripts;
  for (const without of scripts) {
    for (const view of VIEWS) {
      if (needed.all.concat(needed[view] || []).includes(path.basename(without))) continue;
      const page = await openLiveScreen({ view, without, orders: orders() });
      assertSameOrders(page, view, view + " without " + without);
      await page.next([order(4, "New", 0), ...orders().slice(1)]);
      assertSameOrders(page, view, view + " without " + without);
    }
  }
});

// ---------------------------------------------------------------- the written picture

// What the page draws for one of everything, in words: each element with its attributes and its text. It is the picture
// to hold beside the page while its code moves to other files (WAS-372): then not one line of it may change. When the
// screen itself is meant to change, write it again and look at the difference:
//   WASLA_WRITE_DRAWN=1 node --test tests/Wasla.UnitTests/Orders/live-screen-page-orders.test.js
const PICTURE = path.join(__dirname, "live-screen-page.drawn.txt");

/** One of everything a card, a line or the panel can show. */
function oneOfEverything() {
  const dish = (n, more) => Object.assign({ productName: "Dish " + n, quantity: n, notes: null }, more);
  return [
    order(1, "New", 75, { shortOrderCode: "K7", customerNote: "Ring the bell", items: Array.from({ length: 10 }, (_, i) => dish(i + 1, i === 0 ? { options: ["Large", "Onion (çıkarıldı)", "Cheese"], notes: "Well done" } : {})) }),
    order(2, "New", 5, { platform: "Yemeksepeti", acceptDeadline: { warnAtUtc: at(-1), ringAtUtc: at(2), dueAtUtc: at(4) } }),
    order(3, "New", 4, { autoApproveUnconfirmed: true }),
    order(4, "New", 3, { waslaOrderNumber: null, acceptDeadline: { warnAtUtc: at(5), ringAtUtc: at(7), dueAtUtc: at(9) } }),
    order(5, "Preparing", 20, { isPreOrder: true, requestedTime: { atUtc: at(60 * 26), kind: "Delivery" }, fulfillmentMode: "RestaurantCourier" }),
    order(6, "Preparing", 21, { isPreOrder: true, requestedTime: { atUtc: at(90), kind: "CustomerPickup" }, fulfillmentMode: "CustomerPickup" }),
    order(7, "Preparing", 22, { courierArrival: { state: "Estimated", earliestAtUtc: at(8), latestAtUtc: at(13) }, receiptProblem: "Failed" }),
    order(8, "Preparing", 23, { itemChange: { kind: "Waiting", atUtc: at(-1), asked: [{ line: 0, productName: "Dish 2", quantity: 1, of: 2 }] }, removedItems: [{ line: 1, productName: "Cola", quantity: 1, isWholeLine: true }], totalIsUnknown: true, items: [dish(2), dish(3)] }),
    order(9, "ReadyForPickup", 30, { fulfillmentMode: "CustomerPickup", restaurantCompletesPickup: true, requestedTime: { atUtc: at(12), kind: "CustomerPickup" }, receiptProblem: "Waiting" }),
    order(10, "ReadyForPickup", 31, { fulfillmentMode: "RestaurantCourier", restaurantReportsCourierSteps: true, courierArrival: { state: "Waiting" } }),
    order(11, "OnTheWay", 40, { platform: "OwnChannel", restaurantCompletesDelivery: true, deliveryIsKnownOnlyToWasla: true, receiptProblem: "Stuck", requestedTime: { atUtc: at(10), kind: "Delivery" } }),
    order(12, "OnTheWay", 41, { platform: "Another" }),
    order(13, "Delivered", 90, { deliveredAtUtc: at(-5) }),
    order(14, "Cancelled", 91)
  ];
}

/** Without the key by which the page knows an unchanged order: nobody sees it. */
const picture = el => outline(el).map(line => line.replace(/ data-live-signature="(?:[^"\\]|\\.)*"/, ""));

async function written() {
  const parts = [], part = (name, page) => { parts.push("== " + name, ...picture(page.host)); assert.deepEqual(page.problems, []); };
  const all = oneOfEverything();
  for (const view of VIEWS) part(view, await openLiveScreen({ view, orders: all }));
  part("board, may only look", await openLiveScreen({ orders: all.filter(o => o.status === "New"), canManageOrders: false }));
  const focus = await openLiveScreen({ view: "focus", orders: all });
  for (const n of [1, 2, 5, 6, 7, 9, 10, 11]) { await focus.press(focus.order(n)); parts.push("== focus, order " + n + " open", ...picture(focus.panel())); }
  const closed = await openLiveScreen({ orders: all });
  await closed.press(closed.$("[data-board-summary-toggle=\"completed\"]"));
  await closed.press(closed.$("[data-board-summary-toggle=\"on-the-way\"]"));
  parts.push("== board, Completed open and On the way closed", ...picture(closed.$(".wasla-live-board__summaries")));
  part("board, one page of a long group", await openLiveScreen({ orders: all, opts: { liveGroupPageSize: 1 } }));
  part("no orders", await openLiveScreen({}));
  part("no platform", await openLiveScreen({ opts: { connectPlatformUrl: "/connect" }, before: page => { page.server.sync = { state: "NotConnected" }; } }));
  for (const status of [500, 401]) {
    const page = await openLiveScreen({ orders: all, wait: false });
    await page.reads[0].answer(page.reply(status, ""));
    part("first read answered " + status, page);
  }
  return parts;
}

test("the page draws every kind of order, every view and every empty state as written down", async () => {
  const now = await written();
  if (process.env.WASLA_WRITE_DRAWN) fs.writeFileSync(PICTURE, now.join("\n") + "\n");
  const before = fs.readFileSync(PICTURE, "utf8").replace(/\r\n/g, "\n").trimEnd().split("\n");
  const i = now.findIndex((line, n) => line !== before[n]);
  const from = i < 0 ? now.length : i, near = Math.max(0, from - 5);
  const part = now.slice(0, from + 1).filter(line => line.startsWith("== ")).pop();
  assert.ok(i < 0 && now.length === before.length, part + ", line " + (from + 1) + "\n  written down:\n" + before.slice(near, from + 3).join("\n") + "\n  drawn now:\n" + now.slice(near, from + 3).join("\n"));
});

test("what the made-up page holds around the orders is in LiveDisplay.cshtml too", async () => {
  const view = fs.readFileSync(VIEW, "utf8") + fs.readFileSync(path.join(path.dirname(VIEW), "_LivePrintStatus.cshtml"), "utf8");
  const page = await openLiveScreen({});
  const ids = page.all("[id]").map(el => el.id).filter(id => id !== "");
  assert.ok(ids.length > 15);
  for (const id of ids) assert.ok(view.includes("id=\"" + id + "\""), id);
  // Every script of the page ran: a file that is added to the page is part of these tests by itself.
  assert.ok(page.scripts.length > 20 && page.scripts.every(file => view.includes("~/" + file)));
  assert.deepEqual(page.problems, []);
});
