// The Live Screen's List view, "Tabela" on the screen (owner, 2026-12-31): like an airport's departures board, one order is
// one line, and the waiting time is the column the eye runs down. This file holds what is this view's own: the order of
// the lines, how heavy a waiting time looks, and the few words on a line. orders-live-store.js gives it the orders of the
// one snapshot and calls sync() for every line it shows; everything else about an order is in the dialog a click opens.
// Load before orders-live-store.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaLiveList = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const MINUTE_MS = 60000;

  // From how many minutes on a waiting time looks heavier: ink, bold, and on a dark ground.
  const WAIT_MINUTES = { ink: 10, bold: 20, dark: 30 };
  // A pre-order starts to wait this long before its requested time: until then it stands last, and at the requested time
  // it has waited 30 minutes and is on the dark ground.
  const PRE_ORDER_MINUTES = 30;
  // The products a line names; "+N" stands for the others.
  const PRODUCTS = 2;

  /** An accepted pre-order shows its requested time. A New one waits to be accepted, like every New order. */
  function showsRequestedTime(order) {
    return order.isPreOrder === true && !!order.requestedTime && order.status !== "New";
  }

  /** "Gel Al" names when the customer comes, when the platform stated it and the time column does not show it already. */
  function namesPickupTime(order) {
    return order.fulfillmentMode === "CustomerPickup" && order.status !== "OnTheWay"
      && !!order.requestedTime && order.requestedTime.kind === "CustomerPickup" && !showsRequestedTime(order);
  }

  /**
   * Since when the order waits, in ms. It never changes while the order keeps its status, so a refresh moves no line. A New
   * pre-order counts from its arrival, as its deadline does: it may have been placed long before.
   */
  function waitsSince(order) {
    if (showsRequestedTime(order)) return Date.parse(order.requestedTime.atUtc) - PRE_ORDER_MINUTES * MINUTE_MS;
    return Date.parse(order.isPreOrder === true ? order.receivedAtUtc : order.placedAtUtc || order.receivedAtUtc);
  }

  function minutesWaited(order, serverTimeUtc) {
    const minutes = Math.floor((Date.parse(serverTimeUtc) - waitsSince(order)) / MINUTE_MS);
    return minutes > 0 ? minutes : 0;
  }

  /**
   * "ink", "bold", "dark" or "" (light). New orders have a look of their own, and on the way the wait is the courier's.
   */
  function waitWeight(order, serverTimeUtc) {
    if (order.status !== "Preparing" && order.status !== "ReadyForPickup") return "";
    const minutes = minutesWaited(order, serverTimeUtc);
    if (minutes >= WAIT_MINUTES.dark) return "dark";
    if (minutes >= WAIT_MINUTES.bold) return "bold";
    return minutes >= WAIT_MINUTES.ink ? "ink" : "";
  }

  /** Orders of one section: about to be cancelled first, the least time left on top; then the longest wait. */
  function compare(a, b, isExpiring) {
    const lostA = isExpiring(a);
    const lostB = isExpiring(b);
    if (lostA !== lostB) return lostA ? -1 : 1;
    const by = lostA ? Date.parse(a.acceptDeadline.dueAtUtc) - Date.parse(b.acceptDeadline.dueAtUtc) : waitsSince(a) - waitsSince(b);
    if (by) return by;
    return String(a.id) < String(b.id) ? -1 : 1;
  }

  const ITEM_CHANGES = {
    NotTold: { rank: 0, tone: "bad", words: function (order) { return "itemChangeNotTold" + order.platform; } },
    Refused: { rank: 0, tone: "bad", words: "itemChangeNotDone" },
    NotDone: { rank: 0, tone: "bad", words: "itemChangeNotDone" },
    Unknown: { rank: 0, tone: "warn", words: "itemChangeItemUnknown" },
    Waiting: { rank: 3, tone: "", words: "itemChangeItemWaiting" },
    Checking: { rank: 3, tone: "", words: "itemChangeItemChecking" },
    Accepted: { rank: 3, tone: "", words: "itemChangeItemAccepted" },
    Changed: { rank: 3, tone: "warn", words: "itemChangeChanged" },
    ChangedWithoutAmounts: { rank: 3, tone: "warn", words: "itemChangeChanged" }
  };
  const RECEIPTS = {
    Failed: { rank: 1, tone: "bad", words: "receiptProblemFailed" },
    Stuck: { rank: 1, tone: "warn", words: "receiptProblemStuck" },
    Waiting: { rank: 5, tone: "", words: "receiptProblemWaiting" }
  };
  // An estimate ("Kurye ~8 dk") is not here: it would change on every line every minute. The dialog shows it.
  const COURIERS = {
    Waiting: { rank: 2, tone: "warn", words: "courierWaitingShort" },
    AtRestaurant: { rank: 2, tone: "", words: "courierAtRestaurant" },
    NotAssigned: { rank: 4, tone: "warn", words: "courierNotAssigned" },
    Nearby: { rank: 4, tone: "", words: "courierNearby" }
  };

  function own(table, key) {
    return typeof key === "string" && Object.prototype.hasOwnProperty.call(table, key) ? table[key] : null;
  }

  function hasNote(order) {
    const note = function (value) { return value != null && String(value).trim() !== ""; };
    return note(order.customerNote) || (order.items || []).some(function (item) { return note(item.notes); });
  }

  /** The ingredients the customer left out, without the words that mark them. */
  function removedIngredients(order, removedMark) {
    const names = [];
    if (!removedMark) return names;
    (order.items || []).forEach(function (item) {
      (item.options || []).forEach(function (option) {
        if (typeof option === "string" && option.trim().endsWith(removedMark)) names.push(option.trim().slice(0, -removedMark.length).trim());
      });
    });
    return names;
  }

  /**
   * The words on the line: kitchen, what the kitchen must not miss (a left-out ingredient, a note), always; and of
   * everything else the first, the most urgent one. rest is what is left for the dialog. words: message(key), removedMark,
   * count(n), requestedTime(order), which a New pre-order names because its time column says how long it waits, and
   * requestedTimeMeaning(order), which says in an accepted one's tooltip whose time its time column shows.
   */
  function marksOf(order, words) {
    const others = [];
    const add = function (kind, entry) {
      if (!entry) return;
      const key = typeof entry.words === "function" ? entry.words(order) : entry.words;
      others.push({ kind: kind, rank: entry.rank, tone: entry.tone, text: words.message(key) });
    };
    add("item-change", own(ITEM_CHANGES, order.itemChange && order.itemChange.kind));
    add("receipt", own(RECEIPTS, order.receiptProblem));
    add("courier", own(COURIERS, order.courierArrival && order.courierArrival.state));
    if (order.fulfillmentMode === "CustomerPickup") {
      const time = namesPickupTime(order) ? words.requestedTime(order) : "";
      others.push({ kind: "pickup", rank: 6, tone: "", text: [words.message("fulfillmentPickup"), time].filter(Boolean).join(" ") });
    }
    if (order.isPreOrder === true) {
      // "Gel Al" before it has named the same time.
      const time = order.status === "New" && !namesPickupTime(order) ? words.requestedTime(order) : "";
      const text = [words.message("preOrder"), time].filter(Boolean).join(" ");
      const meaning = showsRequestedTime(order) ? words.requestedTimeMeaning(order) : "";
      others.push({ kind: "pre-order", rank: 7, tone: "", text: text, title: [text, meaning].filter(Boolean).join(" \u00b7 ") });
    }
    others.sort(function (a, b) { return a.rank - b.rank; });

    const kitchen = [];
    // On the way there is nothing left to prepare.
    if (order.status !== "OnTheWay") {
      const removed = removedIngredients(order, words.removedMark);
      if (removed.length) {
        kitchen.push({ kind: "removed", tone: "removed", text: "\u2212 " + removed[0] + (removed.length > 1 ? " +" + words.count(removed.length - 1) : "") });
      }
      if (hasNote(order)) kitchen.push({ kind: "note", tone: "", text: words.message("itemNote") });
    }
    return { first: others[0] || null, rest: others.slice(1), kitchen: kitchen };
  }

  /** The sections' layout and the lines. kit: what the store knows how to draw or say (orders-live-store.js, listKit). */
  function createView(kit) {
    const doc = kit.document;

    function element(tag, className, parent) {
      const el = doc.createElement(tag);
      el.className = className;
      if (parent) parent.appendChild(el);
      return el;
    }

    function clear(el) {
      while (el.firstChild) el.removeChild(el.firstChild);
    }

    /** One section for each status, hidden while it has no order. */
    function createLayout(sections) {
      const root = element("div", "wasla-live-lines");
      sections.forEach(function (section) {
        const group = element("section", "wasla-live-lines__group", root);
        group.setAttribute("data-board-column", section.key);
        const heading = element("h2", "wasla-live-lines__name", group);
        heading.id = "live-list-" + section.key;
        element("span", "wasla-live-lines__status", heading).textContent = kit.message(section.label);
        element("span", "wasla-live-lines__count", heading).setAttribute("data-board-count", "");
        const list = element("ol", "wasla-live-lines__orders", group);
        list.id = heading.id + "-orders";
        list.setAttribute("data-board-list", section.key);
        list.setAttribute("aria-labelledby", heading.id);
        group.setAttribute("aria-labelledby", heading.id);
      });
      return root;
    }

    function create(order) {
      const line = element("li", "wasla-live-line");
      line.setAttribute("data-order-id", String(order.id));
      line.setAttribute("data-live-layout", "list");
      const cell = function (name) {
        const el = element("span", "wasla-live-line__" + name, line);
        // The order's button says the whole line as one sentence.
        el.setAttribute("aria-hidden", "true");
        return el;
      };
      element("span", "wasla-live-line__wait", cell("time")).setAttribute("data-elapsed", "");
      const open = element("button", "wasla-live-line__open", line);
      open.type = "button";
      open.setAttribute("data-order-detail", String(order.id));
      element("bdi", "wasla-live-line__number", open).setAttribute("data-order-code", "");
      cell("platform").appendChild(kit.platformBadge(order));
      const what = cell("what");
      element("span", "wasla-live-line__products", what);
      element("span", "wasla-live-line__more", what);
      cell("marks");
      element("span", "wasla-live-line__step", line);
      return line;
    }

    const drawn = new WeakMap(); // element -> what it shows, so that nothing is written again without a change

    function isDrawn(el, value) {
      const key = JSON.stringify(value);
      if (drawn.get(el) === key) return true;
      drawn.set(el, key);
      return false;
    }

    /** Text with its numbers set apart: { text } and { number }; a pre-order for another day also has its { day }. */
    function parts(template, values) {
      return String(template || "").split(/(\{\d\})/).map(function (part) {
        const place = /^\{(\d)\}$/.exec(part);
        return place ? { number: String(values[Number(place[1])]) } : { text: part };
      }).filter(function (part) { return part.number !== undefined || part.text !== ""; });
    }

    /** A requested time in words: its day when that is not today, and the hour. */
    function requestedTimeText(order, serverTimeUtc) {
      const at = order.requestedTime ? kit.requestedTime(order, serverTimeUtc) : null;
      return at ? [at.day, at.time].filter(Boolean).join(" ") : "";
    }

    /** Whose time it is, in the words of Focus: "Müşteriye teslim 21:00". */
    function requestedTimeMeaning(order, serverTimeUtc) {
      return [kit.requestedTimeLabel(order), requestedTimeText(order, serverTimeUtc)].filter(Boolean).join(" ");
    }

    function timeOf(order, serverTimeUtc) {
      const deadline = kit.deadline(order);
      const phase = deadline && deadline.phase !== "waiting" ? deadline.phase : "";
      if (phase === "over") return { phase: phase, parts: [{ text: kit.message("acceptDeadlineOverShort") }], spoken: kit.message("acceptDeadlineOver") };
      if (phase) {
        return {
          phase: phase,
          parts: parts(kit.message("acceptDeadlineLeftShort"), [deadline.minutes]),
          spoken: kit.fill(kit.message("acceptDeadlineLeft"), [String(deadline.minutes)])
        };
      }
      if (showsRequestedTime(order)) {
        const at = kit.requestedTime(order, serverTimeUtc);
        const shown = [at.day ? { day: at.day } : null, { number: at.time }].filter(Boolean);
        const meaning = requestedTimeMeaning(order, serverTimeUtc);
        return { phase: "", parts: shown, spoken: meaning, title: meaning };
      }
      const minutes = minutesWaited(order, serverTimeUtc);
      const waited = minutes < 60
        ? parts(kit.message("elapsedMinutes"), [minutes])
        : parts(kit.message("elapsedHoursMinutes"), [Math.floor(minutes / 60), minutes % 60]);
      return { phase: "", parts: waited, spoken: waited.map(function (part) { return part.number !== undefined ? part.number : part.text; }).join("") };
    }

    function syncTime(line, order, serverTimeUtc) {
      const time = timeOf(order, serverTimeUtc);
      const weight = time.phase ? "" : waitWeight(order, serverTimeUtc);
      if (line.getAttribute("data-weight") !== weight) line.setAttribute("data-weight", weight);
      if (!time.phase) line.removeAttribute("data-accept-phase");
      else if (line.getAttribute("data-accept-phase") !== time.phase) line.setAttribute("data-accept-phase", time.phase);
      const host = line.querySelector(".wasla-live-line__wait");
      if (host.title !== (time.title || "")) host.title = time.title || "";
      if (!isDrawn(host, time.parts)) {
        clear(host);
        time.parts.forEach(function (part) {
          if (part.day) {
            element("span", "wasla-live-line__day", host).textContent = part.day;
            host.appendChild(doc.createTextNode(" "));
          } else if (part.number === undefined) host.appendChild(doc.createTextNode(part.text));
          else element("b", "", host).textContent = part.number;
        });
      }
      return time.spoken;
    }

    function syncProducts(line, order) {
      // On the way there is nothing left to prepare.
      const items = order.status === "OnTheWay" ? [] : order.items || [];
      const named = items.slice(0, PRODUCTS).map(function (item) { return { count: Number(item.quantity), name: item.productName || "" }; });
      const more = items.length > PRODUCTS ? kit.fill(kit.message("boardItemsHidden"), [kit.count(items.length - PRODUCTS)]) : "";
      const text = function (product) { return product.count + "\u00d7 " + product.name; };
      const host = line.querySelector(".wasla-live-line__products");
      const rest = line.querySelector(".wasla-live-line__more");
      if (!isDrawn(host, named)) {
        clear(host);
        named.forEach(function (product, index) {
          if (index) host.appendChild(doc.createTextNode(", "));
          element("span", "wasla-live-line__qty" + (product.count > 1 ? " is-multiple" : ""), host).textContent = product.count + "\u00d7";
          host.appendChild(doc.createTextNode(" "));
          element("bdi", "", host).textContent = product.name;
        });
      }
      if (rest.textContent !== more) rest.textContent = more;
      const all = items.map(function (item) { return item.quantity + "\u00d7 " + (item.productName || ""); }).join(", ");
      if (line.querySelector(".wasla-live-line__what").title !== all) line.querySelector(".wasla-live-line__what").title = all;
      return named.map(text).concat(more || []);
    }

    function syncMarks(line, order, serverTimeUtc) {
      const marks = marksOf(order, {
        message: kit.message,
        removedMark: kit.removedMark(),
        count: kit.count,
        requestedTime: function (one) { return requestedTimeText(one, serverTimeUtc); },
        requestedTimeMeaning: function (one) { return requestedTimeMeaning(one, serverTimeUtc); }
      });
      const host = line.querySelector(".wasla-live-line__marks");
      const all = (marks.first ? [marks.first] : []).concat(marks.rest, marks.kitchen).map(function (mark) { return mark.text; });
      if (!isDrawn(host, marks)) {
        clear(host);
        const draw = function (mark) {
          const el = element("span", "wasla-live-mark" + (mark.tone ? " wasla-live-mark--" + mark.tone : ""), host);
          el.setAttribute("data-mark", mark.kind);
          el.textContent = mark.text;
          el.title = mark.title || mark.text;
        };
        if (marks.first) draw(marks.first);
        if (marks.rest.length) {
          const title = marks.rest.map(function (mark) { return mark.title || mark.text; }).join(", ");
          draw({ kind: "more", tone: "more", text: "+" + kit.count(marks.rest.length), title: title });
        }
        marks.kitchen.forEach(draw);
      }
      return all;
    }

    /** The one next step, or nothing: rejecting, printing and the rest are in the dialog. */
    function syncStep(line, order) {
      const host = line.querySelector(".wasla-live-line__step");
      const unconfirmed = kit.isUnconfirmed(order);
      const spec = unconfirmed ? null : kit.nextStep(order);
      const button = host.querySelector("[data-order-action]");
      if (isDrawn(host, unconfirmed ? "unconfirmed" : spec && [spec.action, spec.variant || ""])) {
        // The confirmation dialog reads the order's codes and total from its button.
        if (button) kit.nameOrder(button, order);
        return;
      }
      clear(host);
      if (spec) {
        const step = kit.stepButton(spec, order);
        // A long name of the step takes two lines, in smaller letters.
        step.className = "wasla-live-line__button" + (spec.label.length > 15 ? " is-long" : "");
        host.appendChild(step);
      } else if (unconfirmed) element("span", "wasla-live-line__unconfirmed", host).textContent = kit.message("ordersAutoApproveUnconfirmedTitle");
    }

    /** Brings a line up to date in place, so that it keeps the keyboard focus and a new order's effect. */
    function sync(line, order, serverTimeUtc) {
      const codes = kit.codes(order);
      if (line.getAttribute("data-order-status") !== order.status) line.setAttribute("data-order-status", order.status);
      const time = syncTime(line, order, serverTimeUtc);
      const products = syncProducts(line, order);
      const marks = syncMarks(line, order, serverTimeUtc);
      syncStep(line, order);
      const number = line.querySelector(".wasla-live-line__number");
      if (number.textContent !== codes.main) number.textContent = codes.main;
      // An order without a number of the restaurant's own shows the platform's, which is much longer.
      number.classList.toggle("is-platform", !codes.platform);
      const unconfirmed = kit.isUnconfirmed(order) ? kit.message("ordersAutoApproveUnconfirmedTitle") : "";
      const sentence = [codes.main, kit.platformName(order), time].concat(products, marks, unconfirmed, kit.message("viewDetails")).filter(Boolean).join(", ");
      const open = line.querySelector(".wasla-live-line__open");
      if (open.getAttribute("aria-label") !== sentence) open.setAttribute("aria-label", sentence);
      if (open.title !== codes.line) open.title = codes.line;
    }

    return { createLayout: createLayout, create: create, sync: sync };
  }

  return {
    WAIT_MINUTES: WAIT_MINUTES,
    PRE_ORDER_MINUTES: PRE_ORDER_MINUTES,
    waitsSince: waitsSince,
    waitWeight: waitWeight,
    compare: compare,
    marksOf: marksOf,
    createView: createView
  };
});
