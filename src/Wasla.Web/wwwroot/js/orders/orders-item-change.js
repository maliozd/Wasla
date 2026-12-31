// How the Live Screen's cards show that products were taken out of an order (WAS-375): a line across the Board card, a chip
// in the List row, the products that are gone struck through at their old place, and a word under the ones that changed.
// The server decides all of it (OrderItemChange and removedItems in the snapshot); orders-live-store.js calls this when it
// draws a card. The detail screens get the same from the server (_OrderItemChange.cshtml); an open order dialog of the Live
// Screen is read again when the snapshot says something else. Load before orders-live-store.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.WaslaOrders) {
    root.WaslaOrders.itemChange = api;
    if (root.document) root.document.addEventListener("wasla:live-rendered", api.followDialog(root.document, root.WaslaOrders));
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const ICONS = { Waiting: "bi-hourglass-split", Checking: "bi-hourglass-split", NotDone: "bi-x-octagon-fill", NotTold: "bi-exclamation-octagon-fill", Accepted: "bi-hourglass-split", Refused: "bi-x-octagon-fill", Unknown: "bi-question-circle-fill", Changed: "bi-exclamation-triangle-fill", ChangedWithoutAmounts: "bi-exclamation-triangle-fill" };
  const TONES = { Waiting: "wait", Checking: "wait", NotDone: "no", NotTold: "no", Accepted: "wait", Refused: "no", Unknown: "warn", Changed: "warn", ChangedWithoutAmounts: "warn" };

  /** Kinds whose words on a card do not name the platform. */
  const PLAIN = ["Changed", "ChangedWithoutAmounts", "Checking", "NotDone"];

  function fill(template, value) {
    return String(template || "").replace("{0}", String(value));
  }

  /** What a card draws again for: part of its content signature. */
  function signature(order) {
    return order.itemChange || order.removedItems ? JSON.stringify([order.itemChange || null, order.removedItems || null]) : "";
  }

  /** The words under a product whose units are asked for, or null when nothing is open for it. */
  function askedMark(change, item, line, getMessage) {
    if (!change || !Array.isArray(change.asked) || TONES[change.kind] === undefined || TONES[change.kind] === "no") return null;
    const asked = change.asked.filter(function (a) { return a.line === line && a.productName === item.productName; })[0];
    if (!asked) return null;
    const part = asked.quantity < asked.of;
    return {
      tone: change.kind === "Unknown" ? "unknown" : "wait",
      text: part ? fill(getMessage("itemChangeUnits" + change.kind), asked.quantity) : getMessage("itemChangeItem" + change.kind)
    };
  }

  /** The order's products as a card lists them: what is left, and each product that is gone at its old place. */
  function lines(order, getMessage) {
    const items = order.items || [];
    const removed = order.removedItems || [];
    if (!removed.length && !order.itemChange) return items;
    const result = [];
    for (let i = 0; i <= items.length; i++) {
      const last = i === items.length;
      removed.forEach(function (gone) {
        if (!gone.isWholeLine || !(gone.line === i || last && gone.line > i)) return;
        result.push({ productName: gone.productName, quantity: gone.quantity, isOut: true, marks: [{ tone: "out", text: getMessage("itemChangeItemOut") }] });
      });
      if (last) break;
      const marks = removed
        .filter(function (gone) { return !gone.isWholeLine && gone.line === i; })
        .map(function (gone) { return { tone: "out", text: fill(getMessage("itemChangeUnitsOut"), gone.quantity) }; });
      const asked = askedMark(order.itemChange, items[i], i, getMessage);
      if (asked) marks.push(asked);
      result.push(marks.length ? Object.assign({}, items[i], { marks: marks }) : items[i]);
    }
    return result;
  }

  /** Marks one drawn product: struck through when it is gone, and its words after its name and options. */
  function markItem(li, line, item) {
    if (item.isOut) li.classList.add("is-out");
    (item.marks || []).forEach(function (mark) {
      const text = li.ownerDocument.createElement("span");
      text.className = "wasla-item-mark wasla-item-mark--" + mark.tone;
      text.setAttribute("data-item-mark", mark.tone);
      text.textContent = mark.text;
      line.appendChild(text);
    });
  }

  function titleOf(order, getMessage) {
    const kind = order.itemChange.kind;
    return getMessage("itemChange" + kind + (PLAIN.indexOf(kind) >= 0 ? "" : order.platform));
  }

  /** The notice of a rendered Board card or List row, kept in step with the snapshot; no element without one. */
  function syncCard(card, order, time, getMessage) {
    const list = card.getAttribute("data-live-layout") === "list";
    const change = order.itemChange;
    let host = card.querySelector("[data-item-change]");
    if (!change || TONES[change.kind] === undefined) {
      if (host) host.remove();
      return;
    }
    if (!host) {
      const place = card.querySelector(list ? ".wasla-live-list-row__marks" : ".orders-card-body");
      if (!place) return;
      const doc = card.ownerDocument;
      host = doc.createElement(list ? "span" : "p");
      host.appendChild(doc.createElement("i")).setAttribute("aria-hidden", "true");
      host.appendChild(doc.createElement("span"));
      host.appendChild(doc.createElement("bdi"));
      place.insertBefore(host, list ? null : place.querySelector(".wasla-live-board-items"));
    }
    host.className = "wasla-item-strip wasla-item-strip--" + TONES[change.kind] + (list ? " wasla-item-strip--chip" : "");
    host.setAttribute("data-item-change", change.kind);
    host.children[0].className = "bi " + ICONS[change.kind];
    host.children[1].textContent = titleOf(order, getMessage);
    host.children[2].textContent = change.kind === "Changed" || change.kind === "ChangedWithoutAmounts" ? time : "";
  }

  /**
   * After each snapshot: the open dialog says what the snapshot says about the order's products, or its order is read again,
   * once for each state.
   */
  function followDialog(document, O) {
    let asked = "";
    return function (ev) {
      const orderId = O.liveDetailModal ? O.liveDetailModal.getOpenOrderId() : null;
      const sheet = orderId ? document.querySelector("#ordersLiveDetailModalBody [data-od-sheet]") : null;
      const orders = ev.detail && ev.detail.orders;
      const order = sheet && Array.isArray(orders) ? orders.filter(function (o) { return String(o.id) === String(orderId); })[0] : null;
      if (!order) return;
      const change = order.itemChange;
      const wanted = change ? change.kind + " " + Date.parse(change.atUtc) : "";
      const notice = sheet.querySelector("[data-item-change]");
      const shown = notice ? notice.getAttribute("data-item-change") + " " + notice.getAttribute("data-item-change-at") : "";
      if (wanted === shown || asked === orderId + wanted) return;
      asked = orderId + wanted;
      O.liveDetailModal.refresh();
    };
  }

  return { followDialog: followDialog, signature: signature, lines: lines, markItem: markItem, syncCard: syncCard };
});
