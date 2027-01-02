// What a press, the keyboard focus and an open dialog do on the Live Screen while the orders go on changing (WAS-372): an
// action always reaches the order it stands on, a late answer brings nothing old back, and a refresh takes nobody's place
// away. The whole page runs (live-screen-page.js).
const test = require("node:test");
const assert = require("node:assert/strict");
const { openLiveScreen, order, orderId, numberOf, assertElement } = require("./live-screen-page.js");

/** Orders in every state that has a button, with what the button sends. */
const STEPS = [
  [1, "New", "approve", {}], [2, "New", "reject", { platform: "Yemeksepeti", shortOrderCode: "K7" }], [3, "Preparing", "mark-ready", {}],
  [4, "ReadyForPickup", "mark-delivered", { fulfillmentMode: "CustomerPickup", restaurantCompletesPickup: true }],
  [5, "ReadyForPickup", "hand-to-courier", { fulfillmentMode: "RestaurantCourier", restaurantReportsCourierSteps: true }],
  [6, "OnTheWay", "mark-delivered", { restaurantCompletesDelivery: true }]
];
const allSteps = () => STEPS.map(([n, status, , more]) => order(n, status, n * 3, more));
const sent = page => page.posts.map(post => [numberOf(post.id), post.action]);

for (const view of ["board", "list"]) {
  test("every button of the " + view + " names and sends its own order, also after a refresh moved and changed them", async () => {
    const page = await openLiveScreen({ view, orders: allSteps() });
    const pressAll = async () => {
      await page.later(1000);
      for (const [n, , action] of STEPS) {
        // The Board opens On the way with the details, and the List has one step a line.
        const button = page.action(n, action);
        if (!button) { assert.ok(view === "board" ? n === 6 : n === 2, "no button for " + n); continue; }
        page.questions.length = page.posts.length = 0;
        page.answer = true;
        await page.press(button);
        const known = page.server.orders.find(o => o.id === orderId(n));
        assert.deepEqual(sent(page), [[n, action]]);
        assert.equal(page.questions[0].identity.primary, String(known.waslaOrderNumber));
        assert.equal(page.questions[0].identity.codes, [known.displayNumber, known.shortOrderCode].filter(Boolean).join(" · "));
        assert.equal(page.questions[0].identity.detail.includes(String(known.totalAmount)), true, page.questions[0].identity.detail);
        // Somewhere else, so the next press is not the same spot again.
        await page.later(15000);
      }
    };
    await pressAll();
    // Numbers, codes and totals change, others arrive above and one leaves.
    await page.next([order(20, "New", 0), order(21, "Preparing", 1)].concat(allSteps().slice(0).map((o, i) => Object.assign(o, { waslaOrderNumber: 50 + i, displayNumber: "NEW-" + i, totalAmount: 700 + i }))));
    await pressAll();
    assert.deepEqual(page.problems, []);
  });

  test("a press on its way when orders move in the " + view + " starts nothing on the order that now stands there", async () => {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 5), order(2, "New", 4)] });
    await page.later(1000);
    const top = view === "board" ? 2 : 1;
    const place = page.placeOf(page.action(top, "approve"));
    // The order on top leaves, and the other one takes its place.
    page.server.orders = page.server.orders.filter(o => o.id !== orderId(top));
    page.live.send("OrderChanged", { orderId: orderId(top), version: 99 });
    await page.later(200);
    assert.deepEqual(page.groups(), { new: [3 - top] });
    await page.pressAt(place);
    assert.deepEqual([page.questions.length, sent(page)], [0, []], "aimed at the order that left");
    await page.later(2000);
    await page.pressAt(place);
    assert.deepEqual(sent(page), [[3 - top, "approve"]], "a new press counts");
  });

  test("the " + view + " stays as it is while an order is being pressed, and moves when the press has ended", async () => {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 5)] });
    await page.later(1000);
    const button = page.action(1, "approve"), place = page.placeOf(button);
    page.down(button);
    page.server.orders = [order(2, "New", 9), order(1, "New", 5), order(3, "New", 0)];
    page.live.send("OrderChanged", { orderId: orderId(2), version: 1 });
    await page.later(1500);
    assert.deepEqual(page.groups(), { new: [1] }, "nothing moves under the finger");
    page.up(button, place);
    page.click(button, place);
    await page.later(0);
    assert.deepEqual(sent(page), [[1, "approve"]]);
    await page.later(500);
    assert.deepEqual(page.groups().new.slice().sort(), [1, 2, 3]);
  });
}

test("the question names the order as the last read has it, without a code it no longer has", async () => {
  for (const view of ["board", "list"]) {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 5, { waslaOrderNumber: 41, shortOrderCode: "K7" })] });
    page.answer = false;
    const asked = async () => { await page.later(15000); await page.press(page.action(1, "approve")); const { primary, codes } = page.questions.pop().identity; return [primary, codes || ""]; };
    assert.deepEqual(await asked(), ["41", "TY-1 · K7"]);
    await page.next([order(1, "New", 5, { waslaOrderNumber: null })]);
    assert.deepEqual(await asked(), ["TY-1", ""], view);
    assert.equal(page.posts.length, 0, "the answer was no");
  }
});

test("a deadline that comes closer does not redraw under a finger, nor while an action is being sent", async () => {
  const soon = more => order(1, "New", 5, Object.assign({ acceptDeadline: { warnAtUtc: "2026-09-23T08:00:04Z", ringAtUtc: "2026-09-23T08:02:00Z", dueAtUtc: "2026-09-23T08:04:00Z" } }, more));
  const page = await openLiveScreen({ orders: [soon(), order(2, "New", 3)] });
  await page.later(1000);
  const phase = () => page.order(1).getAttribute("data-accept-phase");
  assert.equal(phase(), "waiting");
  page.down(page.action(1, "approve"));
  await page.later(4000);
  assert.equal(phase(), "waiting", "the finger is still down");
  page.up(page.action(1, "approve"));
  await page.later(200);
  assert.equal(phase(), "warning");
});

test("the screen stays still while an action is being sent; then it reads once and the keyboard stands on the same order's next step", async () => {
  for (const view of ["board", "list"]) {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 5), order(2, "New", 4)] });
    await page.later(1000);
    page.hold("actions");
    const button = page.action(1, "approve");
    button.focus();
    page.click(button, { detail: 0 });
    await page.settle();
    assert.equal(page.posts.length, 1);
    page.server.orders = [order(1, "Preparing", 5), order(2, "New", 4)];
    page.live.send("OrderChanged", { orderId: orderId(1), version: 5 });
    const before = page.reads.length;
    await page.later(25000);
    assert.deepEqual([page.groups().new.length, page.reads.length - before], [2, 0], "nothing is read or drawn meanwhile");
    await page.posts[0].answer();
    await page.settle();
    assert.equal(page.reads.length - before, 1);
    assert.deepEqual(page.groups(), { new: [2], preparing: [1] });
    assertElement(page.focused(), page.action(1, "mark-ready"), view);
  }
});

test("a refresh leaves the keyboard focus on its order, wherever the order goes, and never takes it from elsewhere", async () => {
  for (const view of ["board", "list", "focus"]) {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 5), order(2, "Preparing", 4), order(3, "OnTheWay", 4)] });
    const control = n => view === "focus" ? page.order(n) : page.order(n).querySelector("[data-order-detail]");
    const onOrder = () => { const el = page.focused().closest("[data-order-id]"); return el && numberOf(el.getAttribute("data-order-id")); };
    for (const [n, status] of [[1, "Preparing"], [3, "OnTheWay"]]) {
      control(n).focus();
      assert.equal(onOrder(), n);
      // It changes (the summary line of an order on the way is drawn anew) and moves to another group.
      await page.next(page.server.orders.map(o => o.id === orderId(n) ? Object.assign({}, o, { status, customerNote: "Changed", waslaOrderNumber: 77, items: [{ productName: "Tea", quantity: 3, notes: null }] }) : o).concat([order(30 + n, "New", 0), order(40 + n, "Preparing", 0)]));
      assert.equal(onOrder(), n, view + ", order " + n);
    }
    // It leaves: the focus stays in the orders and does not fall to the page.
    control(1).focus();
    await page.next(page.server.orders.filter(o => o.id !== orderId(1)));
    if (view === "focus") assert.equal(page.focused().hasAttribute("data-focus-select"), true);
    else assertElement(page.focused(), page.host);
    // With every order gone as well.
    page.host.querySelector(view === "focus" ? "[data-focus-select]" : "[data-order-detail]").focus();
    await page.next([]);
    assertElement(page.focused(), page.host, view);
    // Somebody in the bar stays there.
    page.$("#ordersLiveDisplayStopSound").hidden = false;
    page.$("#ordersLiveDisplayStopSound").focus();
    await page.next([order(50, "New", 0), order(51, "Preparing", 0)]);
    await page.next([order(50, "Preparing", 0)]);
    assertElement(page.focused(), page.$("#ordersLiveDisplayStopSound"), view);
  }
});

test("an open dialog stays as it is while its order changes and moves; closed, the focus is back on that order", async () => {
  for (const view of ["board", "list"]) {
    const page = await openLiveScreen({ view, orders: [order(1, "New", 9), order(2, "New", 1)], opts: { liveGroupPageSize: 2 } });
    await page.later(1000);
    await page.press(page.order(1).querySelector("[data-order-detail]"));
    const dialog = page.$("#ordersLiveDetailModal"), sheet = page.$("[data-od-sheet]");
    assert.deepEqual([dialog.hidden, sheet.getAttribute("data-order-id")], [false, orderId(1)]);
    page.$("[data-od-sheet] [data-order-action]").focus();
    // So many newer orders that this one is beyond the group's page: it stays, or the dialog could not lead back.
    await page.next([11, 12, 13, 14].map(n => order(n, "Preparing", 0)).concat([order(1, "Preparing", 9, { customerNote: "Changed" })]));
    assert.equal(dialog.hidden, false);
    assertElement(page.focused(), page.$("[data-od-sheet] [data-order-action]"), "the focus stays in the dialog");
    assert.ok(page.order(1), view + ": the order of the open dialog stays drawn");
    page.dialog(dialog, false);
    assertElement(page.focused(), page.order(1).querySelector("[data-order-detail]"), view);
  }
});

test("the open dialog's courier line follows the snapshot", async () => {
  const arrival = (from, to) => ({ state: "Estimated", earliestAtUtc: `2026-09-23T08:${from}:00Z`, latestAtUtc: `2026-09-23T08:${to}:00Z` });
  const page = await openLiveScreen({ orders: [order(1, "Preparing", 9, { courierArrival: arrival(20, 25) }), order(2, "Preparing", 9, { courierArrival: { state: "Waiting" } })] });
  page.server.sheet = id => `<div data-od-sheet data-order-id="${id}"><p data-courier-host hidden></p></div>`;
  await page.press(page.order(1).querySelector("[data-order-detail]"));
  const line = () => page.$("[data-od-sheet] [data-courier-host]");
  await page.poll();
  assert.equal(line().hidden, false);
  assert.equal(line().querySelector("[data-courier-text]").textContent, page.order(1).querySelector("[data-courier-text]").textContent);
  await page.next([order(1, "Preparing", 9, { courierArrival: { state: "AtRestaurant" } }), page.server.orders[1]]);
  assert.equal(line().querySelector("[data-courier-text]").textContent, "courierAtRestaurant");
  assert.equal(page.order(1).querySelector("[data-courier-text]").textContent, "courierAtRestaurant");
  await page.next([order(1, "Preparing", 9), page.server.orders[1]]);
  assertElement(page.order(1).querySelector("[data-courier-host]"), null);
  assert.ok(page.order(2).querySelector("[data-courier-host]"));
});

// ---------------------------------------------------------------- the open order of Focus

const buttons = page => page.panel().querySelectorAll("[data-order-action]").map(b => numberOf(b.getAttribute("data-order-id")));
const shownInPanel = page => { const detail = page.panel().querySelector(".wasla-live-detail"); return detail && numberOf(detail.getAttribute("data-order-id")); };
const focusReads = page => page.detailReads.filter(read => read.focus).map(read => numberOf(read.id));

test("in Focus no button of the order before stands there while the next one is being read, and a late answer changes nothing", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "New", 5), order(3, "New", 9)] });
  assert.deepEqual([page.opened(), buttons(page)], [1, [1]]);
  page.hold("details");
  page.ignoreAborts = true;
  await page.press(page.order(2));
  assert.deepEqual([page.opened(), buttons(page), page.panel().getAttribute("aria-busy")], [2, [], "true"]);
  assert.ok(page.panel().querySelector("[role=status]"), "it says that it is loading");
  await page.press(page.order(3));
  const [second, third] = page.detailReads.slice(-2);
  await third.answer();
  assert.deepEqual([page.opened(), shownInPanel(page), buttons(page), page.panel().getAttribute("aria-busy")], [3, 3, [3], "false"]);
  await second.answer();
  assert.deepEqual([page.opened(), shownInPanel(page), buttons(page)], [3, 3, [3]]);
  // Only the two lines that changed look chosen or not.
  assert.deepEqual(page.all("[data-focus-select]").map(el => [el.getAttribute("aria-pressed"), el.classList.contains("is-selected")]), [["false", false], ["false", false], ["true", true]]);
});

test("in Focus the buttons go at once when the open order changes its step, and come back with its fresh details", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "New", 5)] });
  const products = page.panel().querySelector("[data-detail-scroll]");
  products.scrollTop = 90;
  page.hold("details");
  await page.next([order(1, "Preparing", 1), order(2, "New", 5)]);
  assert.deepEqual([page.opened(), shownInPanel(page), buttons(page)], [1, 1, []], "its products stay, its old step does not");
  assert.equal(page.panel().getAttribute("aria-busy"), "true");
  products.scrollTop = 120;
  page.send(products, "scroll", { bubbles: false });
  await page.detailReads.at(-1).answer();
  assert.deepEqual([buttons(page), page.panel().querySelector("[data-detail-scroll]").scrollTop, page.panel().getAttribute("aria-busy")], [[1], 120, "false"]);
  // Nothing changed: it is not read again.
  await page.poll();
  assert.deepEqual(focusReads(page), [1, 1]);
});

test("the open order of Focus says its time, its deadline, its total and its note as the last read has them, before its details are there", async () => {
  const due = { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:02:00Z", dueAtUtc: "2026-09-23T08:05:00Z" };
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1, { acceptDeadline: due, totalAmount: 90, customerNote: "Ring" }), order(2, "New", 5)] });
  const says = () => { const el = selector => page.panel().querySelector(selector); return [el("[data-elapsed]").textContent, el("[data-accept-left]") && el("[data-accept-left]").textContent, el(".wasla-live-detail__grand dd").textContent, el("[data-order-note-text]") && el("[data-order-note-text]").textContent, el("[data-focus-info]").hidden]; };
  assert.deepEqual(says(), ["1 dk", "5 dk left", "₺90,00", "Ring", false]);
  page.hold("details");
  await page.next([order(1, "New", 1, { acceptDeadline: due, totalAmount: 80, customerNote: "Do not ring" }), order(2, "New", 5)]);
  assert.deepEqual(says(), ["1 dk", "5 dk left", "₺80,00", "Do not ring", false]);
  await page.later(60000);
  assert.deepEqual(says(), ["2 dk", "4 dk left", "₺80,00", "Do not ring", false]);
  await page.next([order(1, "New", 1, { totalAmount: 80 }), order(2, "New", 5)]);
  assert.deepEqual(says(), ["2 dk", null, "₺80,00", null, true]);
});

test("in Focus the note of the order before never stands in the panel of the next one", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1, { customerNote: "Ring" }), order(2, "New", 5)] });
  page.hold("details");
  await page.press(page.order(2));
  await page.poll();
  assert.equal(page.panel().textContent.includes("Ring"), false);
  await page.detailReads.at(-1).answer();
  assert.deepEqual([shownInPanel(page), page.panel().textContent.includes("Ring")], [2, false]);
});

test("in Focus an answer that comes after the view was left does not keep the order from being read again", async () => {
  for (const late of ["answer", "failure"]) {
    const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "New", 5)] });
    page.hold("details");
    page.ignoreAborts = true;
    await page.press(page.order(2));
    await page.view("board");
    if (late === "answer") await page.detailReads.at(-1).answer(); else await page.detailReads.at(-1).fail();
    page.hold("details", false);
    await page.view("focus");
    assert.deepEqual([page.opened(), shownInPanel(page), buttons(page)], [2, 2, [2]], late);
    // Left and opened again with its details there: the new panel needs them as well.
    await page.view("list");
    await page.view("focus");
    assert.deepEqual([page.opened(), shownInPanel(page)], [2, 2]);
  }
});

test("in Focus details that could not be read offer Try again, are not asked for with every poll, and are read when the order changes", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "New", 5)] });
  const failNext = async () => { page.hold("details"); return async () => { await page.detailReads.at(-1).answer(page.reply(500, "")); page.hold("details", false); }; };
  let fail = await failNext();
  await page.press(page.order(2));
  await fail();
  assert.deepEqual([shownInPanel(page), buttons(page), page.panel().getAttribute("aria-busy")], [null, [], "false"]);
  await page.poll();
  await page.poll();
  assert.deepEqual(focusReads(page), [1, 2], "no repeated reading");
  await page.press(page.panel().querySelector("[data-focus-detail-retry]"));
  assert.deepEqual([focusReads(page), shownInPanel(page), buttons(page)], [[1, 2, 2], 2, [2]]);

  // It fails again, and then the order itself changes.
  fail = await failNext();
  await page.next([order(1, "New", 1), order(2, "New", 5, { customerNote: "Ring" })]);
  await fail();
  assert.equal(shownInPanel(page), null);
  await page.next([order(1, "New", 1), order(2, "New", 5, { customerNote: "Do not ring" })]);
  assert.equal(shownInPanel(page), 2);

  // Failed, left and opened again: a new try.
  fail = await failNext();
  await page.press(page.order(1));
  await fail();
  await page.view("board");
  await page.view("focus");
  assert.equal(shownInPanel(page), 1);

  // The connection breaks while it is read: the same.
  page.hold("details");
  await page.press(page.order(2));
  await page.detailReads.at(-1).fail();
  page.hold("details", false);
  await page.press(page.panel().querySelector("[data-focus-detail-retry]"));
  assert.equal(shownInPanel(page), 2);
});

test("an action on the open order of Focus reads its details again; one on another order, or in another view, does not", async () => {
  const page = await openLiveScreen({ view: "focus", orders: [order(1, "New", 1), order(2, "New", 5)] });
  await page.later(1000);
  // The server took it, and the snapshot is not there yet: the panel shows the order's next step as soon as it can.
  page.server.detail = id => `<div class="wasla-live-detail" data-order-id="${id}"><div class="wasla-live-detail__actions"><button type="button" data-order-action="mark-ready" data-order-id="${id}"></button></div></div>`;
  await page.press(page.panel().querySelector("[data-order-action]"));
  assert.deepEqual(sent(page), [[1, "approve"]]);
  assert.deepEqual(focusReads(page), [1, 1]);
  assert.equal(page.panel().querySelector("[data-order-action]").getAttribute("data-order-action"), "mark-ready");
  page.send(page.doc, "wasla:order-action-completed", { detail: { orderId: orderId(2), action: "approve" } });
  await page.settle();
  assert.deepEqual(focusReads(page), [1, 1]);
  await page.view("board");
  page.send(page.doc, "wasla:order-action-completed", { detail: { orderId: orderId(1), action: "approve" } });
  await page.settle();
  assert.deepEqual(focusReads(page), [1, 1]);
  // No order is open.
  const empty = await openLiveScreen({ view: "focus", orders: [order(1, "Delivered", 1)] });
  empty.send(empty.doc, "wasla:order-action-completed", { detail: { orderId: orderId(1), action: "approve" } });
  await empty.settle();
  assert.deepEqual([focusReads(empty), empty.problems], [[], []]);
});

test("on a phone an order covers the queue from its top, and Back brings the queue back where it was", async () => {
  const page = await openLiveScreen({ view: "focus", phone: true, orders: [1, 2, 3, 4].map(n => order(n, "New", n)) });
  const covered = () => page.$(".wasla-live-focus").classList.contains("wasla-live-focus--show-detail");
  assert.deepEqual([page.opened(), covered()], [null, false]);
  const queue = page.$(".wasla-live-focus__queue"), back = page.$("[data-focus-back]");
  page.win.scrollY = 300;
  queue.scrollTop = 40;
  page.panel().scrollTop = 55;
  await page.press(page.order(3));
  assert.deepEqual([page.opened(), covered(), page.win.scrollY, page.panel().scrollTop, page.focused() === back], [3, true, 0, 0, true]);
  // Polls change nothing about that, and neither does the order when it changes.
  queue.scrollTop = 0;
  await page.next([1, 2, 3, 4].map(n => order(n, n === 3 ? "Preparing" : "New", n)));
  assert.deepEqual([page.opened(), covered(), page.focused() === back], [3, true, true]);
  await page.press(back);
  assert.deepEqual([covered(), page.win.scrollY, queue.scrollTop, page.focused() === page.order(3)], [false, 300, 40, true]);
  // Back again, without an order over the queue, moves nothing.
  page.win.scrollY = 120;
  await page.press(back);
  assert.equal(page.win.scrollY, 120);
});

test("a tablet that is turned keeps the order, and the keyboard focus never stays in a part that is not shown", async () => {
  const page = await openLiveScreen({ view: "focus", phone: true, orders: [order(1, "New", 1), order(2, "New", 5)] });
  const covered = () => page.$(".wasla-live-focus").classList.contains("wasla-live-focus--show-detail");
  await page.press(page.order(2));
  assertElement(page.focused(), page.$("[data-focus-back]"));
  page.phone(false); // wide: queue and order stand side by side, and there is no Back
  assert.deepEqual([covered(), page.opened(), page.focused() === page.order(2)], [false, 2, true]);
  page.phone(true);
  assert.deepEqual([covered(), page.opened()], [true, 2], "the order is in front again");
  await page.press(page.$("[data-focus-back]"));
  page.phone(false);
  // Wide again with the focus on the order's button; narrow, the queue is in front and the panel is not shown.
  page.panel().querySelector("[data-order-action]").focus();
  page.phone(true);
  assert.deepEqual([covered(), page.focused() === page.order(2)], [false, true]);
  // In another view the width says nothing about Focus.
  await page.view("board");
  page.phone(false);
  page.phone(true);
  assert.deepEqual(page.problems, []);
});

test("without an open order a wider screen opens the next one", async () => {
  const page = await openLiveScreen({ view: "focus", phone: true, orders: [order(1, "New", 1), order(2, "New", 5)] });
  assert.equal(page.opened(), null);
  page.phone(false);
  assert.equal(page.opened(), 1);
});

test("going to an order from the warning shows it, without pressing anything, and rings it for a moment", async () => {
  const warned = (n, due) => order(n, "New", 5, { acceptDeadline: { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:03:00Z", dueAtUtc: due } });
  for (const view of ["board", "focus"]) {
    const page = await openLiveScreen({ view, orders: [warned(1, "2026-09-23T08:06:00Z"), warned(2, "2026-09-23T08:05:00Z"), order(3, "New", 0)] });
    const go = page.$("[data-accept-toast-go]"), toast = page.$("#ordersLiveAcceptToast");
    assert.deepEqual([toast.hidden, page.$("[data-accept-toast-code]").textContent], [false, "2"], "the one with the least time");
    await page.later(1000);
    await page.press(go);
    const ringed = () => page.all(".is-pointed-out").map(el => el.getAttribute("data-order-id"));
    assert.deepEqual(ringed(), [orderId(2)]);
    assertElement(page.focused(), page.order(2), view);
    assert.equal(view === "focus" ? page.opened() : 2, 2);
    assert.deepEqual(sent(page), []);
    // It is answered elsewhere; the toast leads to the other one, and only that one is ringed, for its whole time.
    await page.later(2000);
    page.server.orders = [page.server.orders[0], page.server.orders[2]];
    page.live.send("OrderChanged", { orderId: orderId(2), version: 9 });
    await page.later(300);
    assert.equal(page.$("[data-accept-toast-code]").textContent, "1");
    await page.press(go);
    assert.deepEqual(ringed(), [orderId(1)]);
    await page.later(2300);
    assert.deepEqual(ringed(), [orderId(1)]);
    await page.later(200);
    assert.deepEqual(ringed(), []);
  }
});

test("only one order is ringed at a time", async () => {
  const warned = (n, due, status) => order(n, status || "New", 5, { acceptDeadline: status ? null : { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:03:00Z", dueAtUtc: due } });
  const page = await openLiveScreen({ orders: [warned(1, "2026-09-23T08:06:00Z"), warned(2, "2026-09-23T08:05:00Z")] });
  await page.press(page.$("[data-accept-toast-go]"));
  await page.later(900);
  page.server.orders = [page.server.orders[0], warned(2, null, "Preparing")];
  page.live.send("OrderChanged", { orderId: orderId(2), version: 9 });
  await page.later(400);
  await page.press(page.$("[data-accept-toast-go]"));
  assert.deepEqual(page.all(".is-pointed-out").map(el => el.getAttribute("data-order-id")), [orderId(1)]);
});

test("a second look at the same order rings it for the whole time again", async () => {
  const page = await openLiveScreen({ orders: [order(1, "New", 5, { acceptDeadline: { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:03:00Z", dueAtUtc: "2026-09-23T08:06:00Z" } }), order(2, "New", 1)] });
  const ringed = () => page.all(".is-pointed-out").length;
  await page.press(page.$("[data-accept-toast-go]"));
  await page.later(2000);
  await page.press(page.$("[data-accept-toast-go]"));
  await page.later(1000);
  assert.equal(ringed(), 1);
  await page.later(1500);
  assert.equal(ringed(), 0);
});

test("the order the warning leads to is brought into sight when it is not wholly on the screen", async () => {
  const many = Array.from({ length: 12 }, (_, i) => order(i + 10, "New", 0));
  const page = await openLiveScreen({ orders: many.concat([order(1, "New", 50, { acceptDeadline: { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:03:00Z", dueAtUtc: "2026-09-23T08:06:00Z" } })]) });
  await page.press(page.$("[data-accept-toast-go]"));
  const [scrolled] = page.doc.scrolledTo;
  assertElement(scrolled.element, page.order(1));
  assert.equal(scrolled.options.block, "center");
  assert.match(page.order(1).style.scrollMarginBlockStart, /^\d+px$/, "what the bar covers is left free");
  assertElement(page.focused(), page.order(1));
});

test("in the List the warning's toast comes when its order is scrolled out of sight and goes when it is back", async () => {
  const page = await openLiveScreen({ view: "list", orders: [order(1, "New", 50, { acceptDeadline: { warnAtUtc: "2026-09-23T07:59:00Z", ringAtUtc: "2026-09-23T08:03:00Z", dueAtUtc: "2026-09-23T08:06:00Z" } }), order(2, "New", 1)] });
  const toast = page.$("#ordersLiveAcceptToast");
  const scroll = async top => { page.win.scrollY = top; page.send(page.win, "scroll", { bubbles: false }); page.send(page.win, "scroll", { bubbles: false }); await page.later(20); };
  assert.equal(toast.hidden, true);
  await scroll(500);
  assert.equal(toast.hidden, false);
  await scroll(0);
  assert.equal(toast.hidden, true);
  await scroll(500);
  assert.equal(toast.hidden, false, "it follows every time");
});
