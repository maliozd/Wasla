// Live Screen authoritative snapshot: one order store and one refresh coordinator.
// Orders management HTML refresh stays in orders-table.js.
(function (root, factory) {
  "use strict";

  const api = factory((root && root.WaslaNewOrderTones)
    || (typeof require === "function" ? require("./orders-new-order-tones.js") : null));
  api.attachBrowser = attachBrowser;
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  }

  if (!root || !root.WaslaOrders) return;

  const O = root.WaslaOrders;
  O.applyDetailCurrency = api.applyDetailCurrency;
  const browser = attachBrowser(O, root, api);
  O.liveStore = browser;
})(typeof window !== "undefined" ? window : globalThis, function (tones) {
  "use strict";

  const ACTIVE_STATUSES = {
    New: true,
    Preparing: true,
    ReadyForPickup: true,
    OnTheWay: true
  };

  const DEMO_IMAGES = [
    "/images/demo-food/chicken-rice-01.svg",
    "/images/demo-food/chicken-rice-02.svg",
    "/images/demo-food/chicken-rice-03.svg",
    "/images/demo-food/chicken-rice-04.svg",
    "/images/demo-food/chicken-rice-05.svg"
  ];

  function stableHash(value) {
    let hash = 17;
    for (let i = 0; i < value.length; i++) {
      hash = (Math.imul(hash, 31) + value.charCodeAt(i)) | 0;
    }
    return hash;
  }

  function demoImageUrl(order) {
    const first = order.items && order.items.length ? order.items[0].productName : "";
    const seed = (first && String(first).trim())
      || (order.displayNumber && String(order.displayNumber).trim())
      || String(order.id || "order").replace(/-/g, "");
    const hash = stableHash(seed);
    const index = (hash < 0 ? -hash : hash) % DEMO_IMAGES.length;
    return DEMO_IMAGES[index];
  }

  /** The item's option names in the provider's order, without blanks; an item without options has none. */
  function itemOptions(item) {
    if (!item || !Array.isArray(item.options)) return [];
    const names = [];
    for (let i = 0; i < item.options.length; i++) {
      const name = typeof item.options[i] === "string" ? item.options[i].trim() : "";
      if (name) names.push(name);
    }
    return names;
  }

  /**
   * The codes people read (WAS-358): the restaurant's own number with the platform's codes below it, or, for an order
   * without an own number, the platform's order number alone. The own number is never shown without the platform's.
   */
  function orderCodes(order) {
    const orderNumber = String((order && order.displayNumber) || "");
    const own = order ? order.waslaOrderNumber : null;
    if (own == null) return { main: orderNumber, platform: "", line: orderNumber };
    const platform = [orderNumber, order.shortOrderCode].filter(Boolean).join(" · ");
    return { main: String(own), platform: platform, line: [String(own), platform].filter(Boolean).join(" · ") };
  }

  /** A pre-order's marker as text: "" for an order that is not one, otherwise its requested time and what happens then. */
  function preOrderSignature(order) {
    if (!order || order.isDemo || order.isPreOrder !== true) return "";
    const requested = order.requestedTime;
    return "pre-order" + (requested ? "|" + requested.atUtc + "|" + requested.kind : "");
  }

  /**
   * The lines an item's options are shown on, in the provider's order: a removed ingredient (its name ends with
   * removedMark) has a line of its own, so it is never read as an addition; the others share a line.
   */
  function itemOptionGroups(item, removedMark) {
    const groups = [];
    let shared = null;
    itemOptions(item).forEach(function (name) {
      if (removedMark && name.endsWith(removedMark)) {
        groups.push({ removed: true, names: [name] });
        shared = null;
      } else if (shared) {
        shared.names.push(name);
      } else {
        shared = { removed: false, names: [name] };
        groups.push(shared);
      }
    });
    return groups;
  }

  /** The same lines as the text of a Board card: a removed ingredient with a minus. */
  function itemOptionLines(item, removedMark) {
    return itemOptionGroups(item, removedMark).map(function (group) {
      return group.removed ? "- " + group.names[0] : group.names.join(" \u00b7 ");
    });
  }

  /** How many of an order's products the Board card and the List row leave out, and how many of those have a removed ingredient. */
  function hiddenItems(items, removedMark) {
    const hidden = items.slice(boardItemsShown(items.length));
    return {
      count: hidden.length,
      removed: hidden.filter(function (item) {
        return itemOptionGroups(item, removedMark).some(function (group) { return group.removed; });
      }).length
    };
  }

  // The steps after Ready the server lets the restaurant report for this order (OrderDeliveryPolicy: WAS-320, WAS-319).
  // A card draws its action again when they change.
  function reportedSteps(order) {
    return ["restaurantCompletesPickup", "restaurantReportsCourierSteps", "restaurantCompletesDelivery", "deliveryIsKnownOnlyToWasla"]
      .filter(function (step) { return order[step] === true; }).join(" ");
  }

  function orderContentSignature(order) {
    const items = order.items || [];
    const itemPart = items.map(function (item) {
      return [item.productName || "", item.quantity, item.notes || "", itemOptions(item).join("\u001c")].join("\u001f");
    }).join("\u001e");
    return [
      order.status || "",
      orderCodes(order).line,
      order.platform || "",
      order.customerName || "",
      order.customerAddress || "",
      order.customerAddressDirections || "",
      order.customerNote || "",
      order.totalAmount,
      order.receivedAtUtc || "",
      order.placedAtUtc || "",
      order.deliveredAtUtc || "",
      order.autoApproveUnconfirmed === true ? "unconfirmed" : "",
      order.fulfillmentMode || "",
      reportedSteps(order),
      preOrderSignature(order),
      order.requestedTime ? order.requestedTime.atUtc : "",
      order.customerDoorCode || "",
      order.itemChange || order.removedItems ? JSON.stringify([order.itemChange, order.removedItems]) : "",
      itemPart
    ].join("\u001d");
  }

  const liveMoneyFormats = new Map();

  function liveMoneyFormat(culture) {
    const locale = culture || "tr-TR";
    let format = liveMoneyFormats.get(locale);
    if (!format) {
      format = new Intl.NumberFormat(locale, {
        style: "currency",
        currency: "TRY",
        currencyDisplay: "narrowSymbol",
        minimumFractionDigits: 2,
        maximumFractionDigits: 2
      });
      liveMoneyFormats.set(locale, format);
    }
    return format;
  }

  function formatAmount(amount, culture) {
    const value = typeof amount === "number" ? amount : Number(amount);
    if (!isFinite(value)) return "";
    return liveMoneyFormat(culture).format(value);
  }

  const liveCountFormats = new Map();

  /** A count in the culture's digits and grouping: 1.250 in Turkish, 1,250 in English, ١٬٢٥٠ in Arabic. */
  function formatCount(value, culture) {
    const locale = culture || "tr-TR";
    try {
      let format = liveCountFormats.get(locale);
      if (!format) {
        format = new Intl.NumberFormat(locale);
        liveCountFormats.set(locale, format);
      }
      return format.format(value);
    } catch (e) {
      return String(value);
    }
  }

  function applyDetailCurrency(root, culture) {
    if (!root || typeof root.querySelectorAll !== "function") return;
    const nodes = root.querySelectorAll("[data-money]");
    for (let i = 0; i < nodes.length; i++) {
      const node = nodes[i];
      const raw = node.getAttribute("data-money");
      if (raw == null || String(raw).trim() === "") continue;
      const formatted = formatAmount(raw, culture);
      if (!formatted) continue;
      node.textContent = node.getAttribute("data-money-wrap") === "surcharge"
        ? "(+" + formatted + ")"
        : formatted;
    }
  }

  function elapsedMinutes(serverTimeUtc, receivedAtUtc) {
    const ms = Date.parse(serverTimeUtc) - Date.parse(receivedAtUtc);
    if (!isFinite(ms)) return 0;
    return Math.max(0, Math.floor(ms / 60000));
  }

  function collectNewIds(known, orders, baselineReady) {
    if (!baselineReady) return [];
    const fresh = [];
    for (let i = 0; i < orders.length; i++) {
      const id = String(orders[i].id);
      if (orders[i].isDemo || known.has(id)) continue;
      fresh.push(id);
    }
    return fresh;
  }

  function rememberOrderIds(known, orders) {
    for (let i = 0; i < orders.length; i++) known.add(String(orders[i].id));
  }

  /**
   * True for an isolated trainee's snapshot: this user is in order training, so the server left real orders out of
   * the board and sent only how many are waiting and their ids.
   */
  function isIsolatedSnapshot(snapshot) {
    return !!(snapshot && snapshot.training && snapshot.training.isolated === true);
  }

  /**
   * The orders new-order detection follows: the snapshot's orders and, during isolated training, the real orders kept
   * off the board (ids only). One known-id set covers both, so training neither hides a new real order nor makes its
   * end replay the backlog.
   */
  function trackedOrders(snapshot) {
    const orders = snapshot.orders || [];
    if (!isIsolatedSnapshot(snapshot) || !Array.isArray(snapshot.training.realOrderIds)) return orders;
    const tracked = orders.slice();
    const ids = snapshot.training.realOrderIds;
    for (let i = 0; i < ids.length; i++) tracked.push({ id: ids[i] });
    return tracked;
  }

  /**
   * How many real orders are active: the header's count. During isolated training the server counts the ones kept
   * off the board by the same rule; practice orders never count.
   */
  function activeRealOrderCount(snapshot) {
    if (isIsolatedSnapshot(snapshot)) return snapshot.training.waitingRealOrders;
    let active = 0;
    const orders = snapshot.orders || [];
    for (let i = 0; i < orders.length; i++) {
      if (orders[i].isDemo) continue;
      if (ACTIVE_STATUSES[orders[i].status]) active += 1;
    }
    return active;
  }

  const SUPPORTED_STATUSES = {
    New: true,
    Preparing: true,
    ReadyForPickup: true,
    OnTheWay: true,
    Delivered: true,
    Cancelled: true,
    Failed: true
  };

  function isGuid(value) {
    return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(String(value || ""));
  }

  function isTimestamp(value) {
    return typeof value === "string" && value.length > 0 && isFinite(Date.parse(value));
  }

  // WAS-125: the operational order time. placedAtUtc is the provider's creation time; an order without one shows,
  // counts and sorts by when Wasla received it, under that label, never as the order time.
  function orderTimeUtc(order) {
    return isTimestamp(order.placedAtUtc) ? order.placedAtUtc : order.receivedAtUtc;
  }

  function hasPlacedTime(order) {
    return isTimestamp(order.placedAtUtc);
  }

  function isWholeNumber(value) {
    return typeof value === "number" && isFinite(value) && Math.floor(value) === value && value >= 0;
  }

  function validateSnapshot(snapshot) {
    if (!snapshot || typeof snapshot !== "object" || Array.isArray(snapshot)) return { ok: false, reason: "shape" };
    if (!isTimestamp(snapshot.serverTimeUtc)) return { ok: false, reason: "serverTime" };
    if (!Array.isArray(snapshot.orders)) return { ok: false, reason: "orders" };
    if (!isWholeNumber(snapshot.todayOrderCount)) return { ok: false, reason: "today" };
    if (!isWholeNumber(snapshot.cancelledOrderCount)) return { ok: false, reason: "cancelled" };
    if (snapshot.training != null) {
      const training = snapshot.training;
      if (typeof training !== "object" || Array.isArray(training)) return { ok: false, reason: "training" };
      if (!isWholeNumber(training.waitingRealOrders)) return { ok: false, reason: "training" };
      if (!Array.isArray(training.realOrderIds)) return { ok: false, reason: "training" };
      if (training.waitingRealOrders > training.realOrderIds.length) return { ok: false, reason: "training" };
      for (let i = 0; i < training.realOrderIds.length; i++) {
        if (!isGuid(training.realOrderIds[i])) return { ok: false, reason: "training" };
      }
    }
    const seen = new Set();
    for (let i = 0; i < snapshot.orders.length; i++) {
      const order = snapshot.orders[i];
      if (!order || typeof order !== "object" || Array.isArray(order)) return { ok: false, reason: "order" };
      const id = String(order.id || "").toLowerCase();
      if (!isGuid(id) || seen.has(id)) return { ok: false, reason: "id" };
      seen.add(id);
      if (typeof order.displayNumber !== "string") return { ok: false, reason: "displayNumber" };
      if (order.waslaOrderNumber != null && !isWholeNumber(order.waslaOrderNumber)) return { ok: false, reason: "waslaOrderNumber" };
      if (order.shortOrderCode != null && typeof order.shortOrderCode !== "string") return { ok: false, reason: "shortOrderCode" };
      if (typeof order.platform !== "string" || !order.platform) return { ok: false, reason: "platform" };
      if (!SUPPORTED_STATUSES[order.status]) return { ok: false, reason: "status" };
      if (!isTimestamp(order.receivedAtUtc)) return { ok: false, reason: "received" };
      if (order.placedAtUtc != null && !isTimestamp(order.placedAtUtc)) return { ok: false, reason: "placed" };
      if (order.deliveredAtUtc != null && !isTimestamp(order.deliveredAtUtc)) return { ok: false, reason: "delivered" };
      if (typeof order.customerName !== "string") return { ok: false, reason: "customer" };
      if (order.customerAddress != null && typeof order.customerAddress !== "string") return { ok: false, reason: "address" };
      if (order.customerAddressDirections != null && typeof order.customerAddressDirections !== "string") return { ok: false, reason: "addressDirections" };
      if (order.customerNote != null && typeof order.customerNote !== "string") return { ok: false, reason: "orderNote" };
      if (typeof order.totalAmount !== "number" || !isFinite(order.totalAmount)) return { ok: false, reason: "amount" };
      if (order.changeVersion != null && !isWholeNumber(order.changeVersion)) return { ok: false, reason: "changeVersion" };
      if (order.autoApproveUnconfirmed != null && typeof order.autoApproveUnconfirmed !== "boolean") return { ok: false, reason: "autoApproveUnconfirmed" };
      if (order.fulfillmentMode != null && typeof order.fulfillmentMode !== "string") return { ok: false, reason: "fulfillmentMode" };
      if (order.restaurantCompletesPickup != null && typeof order.restaurantCompletesPickup !== "boolean") return { ok: false, reason: "restaurantCompletesPickup" };
      if (order.restaurantReportsCourierSteps != null && typeof order.restaurantReportsCourierSteps !== "boolean") return { ok: false, reason: "restaurantReportsCourierSteps" };
      if (order.restaurantCompletesDelivery != null && typeof order.restaurantCompletesDelivery !== "boolean") return { ok: false, reason: "restaurantCompletesDelivery" };
      if (order.deliveryIsKnownOnlyToWasla != null && typeof order.deliveryIsKnownOnlyToWasla !== "boolean") return { ok: false, reason: "deliveryIsKnownOnlyToWasla" };
      if (order.receiptProblem != null && typeof order.receiptProblem !== "string") return { ok: false, reason: "receiptProblem" };
      if (order.isPreOrder != null && typeof order.isPreOrder !== "boolean") return { ok: false, reason: "isPreOrder" };
      if (order.requestedTime != null && (!isTimestamp(order.requestedTime.atUtc) || typeof order.requestedTime.kind !== "string")) return { ok: false, reason: "requestedTime" };
      if (order.customerDoorCode != null && typeof order.customerDoorCode !== "string") return { ok: false, reason: "doorCode" };
      if (order.acceptDeadline != null && !(isTimestamp(order.acceptDeadline.dueAtUtc) && isTimestamp(order.acceptDeadline.warnAtUtc) && isTimestamp(order.acceptDeadline.ringAtUtc))) return { ok: false, reason: "acceptDeadline" };
      if (order.courierArrival != null) {
        const arrival = order.courierArrival;
        const estimated = arrival.state === "Estimated";
        if (typeof arrival.state !== "string" || estimated && !(isTimestamp(arrival.earliestAtUtc) && isTimestamp(arrival.latestAtUtc))) return { ok: false, reason: "courierArrival" };
      }
      if (order.itemChange != null && (typeof order.itemChange.kind !== "string" || !isTimestamp(order.itemChange.atUtc) || !Array.isArray(order.itemChange.asked))) return { ok: false, reason: "itemChange" };
      if (order.removedItems != null && !Array.isArray(order.removedItems)) return { ok: false, reason: "removedItems" };
      if (!Array.isArray(order.items)) return { ok: false, reason: "items" };
      for (let n = 0; n < order.items.length; n++) {
        const item = order.items[n];
        if (!item || typeof item !== "object" || Array.isArray(item)) return { ok: false, reason: "item" };
        if (typeof item.productName !== "string") return { ok: false, reason: "product" };
        if (typeof item.quantity !== "number" || !isFinite(item.quantity)) return { ok: false, reason: "quantity" };
        if (item.notes != null && typeof item.notes !== "string") return { ok: false, reason: "notes" };
        if (item.options != null) {
          if (!Array.isArray(item.options)) return { ok: false, reason: "options" };
          for (let k = 0; k < item.options.length; k++) {
            if (typeof item.options[k] !== "string") return { ok: false, reason: "options" };
          }
        }
      }
    }
    return { ok: true };
  }

  function looksLikeHtml(text) {
    const sample = String(text || "").slice(0, 400).toLowerCase();
    return sample.indexOf("<!doctype") >= 0 || sample.indexOf("<html") >= 0;
  }

  /** How late the snapshot timeout may fire before it counts as delayed by the page rather than by the network. */
  const LATE_TIMER_MS = 1000;

  function nextBackoffMs(attempt, maxBackoffMs) {
    const cap = maxBackoffMs || 30000;
    const shift = Math.min(attempt, 4);
    return Math.min(cap, 2000 * Math.pow(2, shift));
  }

  function createRefreshCoordinator(options) {
    let intervalMs = options.intervalMs || 10000;
    const timeoutMs = options.timeoutMs || 15000;
    const maxBackoffMs = options.maxBackoffMs || 30000;
    const now = options.now || function () { return Date.now(); };
    const known = new Set();
    let generation = 0;
    let current = null;
    let timer = null;
    let retryAttempt = 0;
    let stopped = false;
    let baselineReady = false;
    let lastSnapshot = null;
    let pendingMutations = 0;
    // Set once this page has handed its known ids to the next Live Screen page and is leaving (see handOver).
    let leaving = false;

    // Orders the previous Live Screen page in this tab already knew when it left through an order-training form (see
    // readKnownOrderHandoff). They stand in for the first snapshot's baseline, so an order that arrived during that
    // navigation is announced once and the known backlog is not.
    const handedOver = Array.isArray(options.initialKnownIds) ? options.initialKnownIds : [];
    if (handedOver.length) {
      for (let i = 0; i < handedOver.length; i++) known.add(String(handedOver[i]));
      baselineReady = true;
    }

    function clearTimer() {
      if (timer) options.clearTimeout(timer);
      timer = null;
    }

    function schedule(delay) {
      if (stopped || leaving) return;
      clearTimer();
      timer = options.setTimeout(function () {
        timer = null;
        start("interval");
      }, delay);
    }

    function invalidateInFlight() {
      generation += 1;
      clearTimer();
      if (current) {
        current.invalid = true;
        if (typeof current.abort === "function") current.abort();
      }
    }

    function beginMutation() {
      pendingMutations += 1;
      invalidateInFlight();
      let ended = false;
      return function endMutation() {
        if (ended) return;
        ended = true;
        pendingMutations = Math.max(0, pendingMutations - 1);
        invalidateInFlight();
        if (pendingMutations === 0) requestRefresh();
      };
    }

    function requestRefresh() {
      if (stopped) return Promise.resolve({ applied: false, reason: "stopped" });
      if (leaving) return Promise.resolve({ applied: false, reason: "handed-over" });
      if (pendingMutations > 0) return Promise.resolve({ applied: false, reason: "pending-mutation" });
      if (current && !current.invalid) {
        current.followUp = true;
        return current.promise;
      }
      return start("refresh");
    }

    function start(reason) {
      if (stopped) return Promise.resolve({ applied: false, reason: "stopped" });
      if (leaving) return Promise.resolve({ applied: false, reason: "handed-over" });
      if (pendingMutations > 0) return Promise.resolve({ applied: false, reason: "pending-mutation" });
      if (current && !current.invalid) {
        current.followUp = true;
        return current.promise;
      }

      clearTimer();
      const controller = options.createAbortController();
      const ticket = {
        gen: generation,
        invalid: false,
        followUp: false,
        outcome: "pending",
        abort: function () { controller.abort(); },
        promise: null
      };
      current = ticket;

      let timedOut = false;
      let timeoutId = null;
      let extended = false;
      let due = now() + timeoutMs;
      const armTimeout = function (ms) {
        timeoutId = options.setTimeout(function () {
          // A timer that fires well after it was due waited behind a long task on this page (for example rendering a
          // large snapshot), not for the network, and the response may be waiting as well. Give the request its time
          // back once instead of discarding it (WAS-5).
          if (!extended && now() - due > LATE_TIMER_MS) {
            extended = true;
            due = now() + timeoutMs;
            armTimeout(timeoutMs);
            return;
          }
          timedOut = true;
          controller.abort();
        }, ms);
      };
      armTimeout(timeoutMs);

      ticket.promise = Promise.resolve()
        .then(function () { return options.fetchSnapshot(controller.signal); })
        .then(function (result) {
          if (ticket.gen !== generation || ticket.invalid || pendingMutations > 0) {
            ticket.outcome = "stale";
            return { applied: false, reason: "stale" };
          }
          if (!result || result.kind === "session") {
            stopped = true;
            clearTimer();
            ticket.outcome = "session";
            options.onStatus("session");
            return { applied: false, reason: "session" };
          }
          if (result.kind !== "ok" || !validateSnapshot(result.snapshot).ok) {
            ticket.outcome = "error";
            options.onStatus("stale");
            return { applied: false, reason: "error", kept: lastSnapshot };
          }

          // The first snapshot is the baseline: orders already there are not announced. Isolated order training keeps
          // following the real orders by id, so a real order that arrives during training is new once, and entering or
          // leaving training (in this tab or another) is no baseline: the backlog it reveals is already known.
          const isolated = isIsolatedSnapshot(result.snapshot);
          const isBaseline = !baselineReady;
          const tracked = trackedOrders(result.snapshot);
          const newIds = collectNewIds(known, tracked, !isBaseline);
          const meta = {
            newIds: newIds,
            isBaseline: isBaseline,
            isolated: isolated,
            reason: reason,
            payloadBytes: result.payloadBytes || 0,
            parseMs: result.parseMs || 0
          };
          return Promise.resolve(options.onAccepted(result.snapshot, meta)).then(function (accepted) {
            if (ticket.gen !== generation || ticket.invalid || pendingMutations > 0) {
              ticket.outcome = "stale";
              return { applied: false, reason: "stale" };
            }
            if (accepted && accepted.accepted === false) {
              ticket.outcome = "error";
              options.onStatus("stale");
              return { applied: false, reason: "render", kept: lastSnapshot };
            }
            rememberOrderIds(known, tracked);
            baselineReady = true;
            lastSnapshot = result.snapshot;
            retryAttempt = 0;
            ticket.outcome = "ok";
            options.onStatus("ok");
            // Rendering has succeeded and the IDs are committed. Notifications must
            // neither delay polling nor roll back acceptance if audio fails.
            if (!isBaseline && newIds.length && typeof options.onNotify === "function") {
              Promise.resolve().then(function () {
                return options.onNotify(result.snapshot, meta);
              }).catch(function () { /* Notification failure does not invalidate the snapshot. */ });
            }
            return { applied: true, newIds: newIds, isBaseline: isBaseline };
          });
        })
        .catch(function () {
          if (ticket.gen !== generation || ticket.invalid || pendingMutations > 0) {
            ticket.outcome = "stale";
            return { applied: false, reason: "stale" };
          }
          ticket.outcome = "error";
          options.onStatus("stale");
          return { applied: false, reason: timedOut ? "timeout" : "error", kept: lastSnapshot };
        })
        .finally(function () {
          options.clearTimeout(timeoutId);
          if (current === ticket) current = null;
          if (stopped || ticket.gen !== generation || pendingMutations > 0) return;
          if (ticket.followUp) {
            start("follow-up");
            return;
          }
          if (ticket.outcome === "ok") schedule(intervalMs);
          else if (ticket.outcome === "error") schedule(nextBackoffMs(retryAttempt++, maxBackoffMs));
        });

      return ticket.promise;
    }

    /**
     * Changes the polling interval (the live connection lowers it while connected). A shorter interval reschedules a
     * pending poll at once; a longer one applies from the next poll. Error backoff is unchanged.
     */
    function setIntervalMs(ms) {
      if (!(ms > 0) || ms === intervalMs) return;
      const shorter = ms < intervalMs;
      intervalMs = ms;
      if (timer && shorter) schedule(intervalMs);
    }

    /**
     * This page has handed its known ids to the next Live Screen page of this tab and is leaving. Until it is replaced
     * it reads and announces nothing, and a read under way is dropped: an order it has not announced by now is not in
     * the handoff, so the next page announces it, once (WAS-117).
     */
    function handOver() {
      leaving = true;
      invalidateInFlight();
    }

    /** The page stays after all (restored from the back/forward cache): it reads at once and follows orders again. */
    function resume() {
      if (!leaving) return Promise.resolve({ applied: false, reason: "not-handed-over" });
      leaving = false;
      return start("resume");
    }

    return {
      beginMutation: beginMutation,
      requestRefresh: requestRefresh,
      setIntervalMs: setIntervalMs,
      intervalMs: function () { return intervalMs; },
      start: function () { return start("start"); },
      lastSnapshot: function () { return lastSnapshot; },
      /** An action is being sent; its own refresh follows. */
      isMutating: function () { return pendingMutations > 0; },
      isBaselineReady: function () { return baselineReady; },
      /** The ids new-order detection already knows; empty before the baseline. */
      knownIds: function () { return baselineReady ? Array.from(known) : []; },
      handOver: handOver,
      resume: resume
    };
  }

  /**
   * Order training's forms on the Live Screen (start practice, complete, end) post and come straight back to the Live
   * Screen, whose first snapshot would otherwise be a silent baseline: a real order that arrived during that
   * navigation would never be announced (WAS-117). The leaving page hands its known ids to the next page of the same
   * tab for a short time, and from then on announces nothing itself (handOver), so an order it has not announced is
   * the next page's to announce. Only this tab, only once, and only right after such a form: a reload, a new tab or a
   * later visit keeps the silent first snapshot.
   */
  const KNOWN_ORDER_HANDOFF_KEY = "Wasla.liveScreen.knownOrderHandoff";
  const KNOWN_ORDER_HANDOFF_MAX_AGE_MS = 60000;

  function writeKnownOrderHandoff(storage, ids, nowMs) {
    if (!storage || !Array.isArray(ids) || !ids.length) return false;
    try {
      storage.setItem(KNOWN_ORDER_HANDOFF_KEY, JSON.stringify({ savedAt: nowMs, ids: ids }));
      return true;
    } catch (e) {
      return false;
    }
  }

  /** Reads and removes the handoff; null when there is none, it is older than a minute, or it is not a list of ids. */
  function readKnownOrderHandoff(storage, nowMs) {
    if (!storage) return null;
    let raw = null;
    try {
      raw = storage.getItem(KNOWN_ORDER_HANDOFF_KEY);
      storage.removeItem(KNOWN_ORDER_HANDOFF_KEY);
    } catch (e) {
      return null;
    }
    if (!raw) return null;
    let handoff;
    try {
      handoff = JSON.parse(raw);
    } catch (e) {
      return null;
    }
    if (!handoff || typeof handoff.savedAt !== "number" || !Array.isArray(handoff.ids) || !handoff.ids.length) return null;
    const age = nowMs - handoff.savedAt;
    if (!(age >= 0 && age <= KNOWN_ORDER_HANDOFF_MAX_AGE_MS)) return null;
    for (let i = 0; i < handoff.ids.length; i++) if (!isGuid(handoff.ids[i])) return null;
    return handoff.ids;
  }

  function isLoginRedirect(response) {
    if (!response || !response.redirected) return false;
    const url = String(response.url || "").toLowerCase();
    return url.indexOf("/auth/login") >= 0 || url.indexOf("/account/login") >= 0;
  }

  function classifyResponse(response, text, parse) {
    const type = String((response && response.headers && response.headers.get && response.headers.get("content-type")) || "").toLowerCase();
    const status = response ? response.status : 0;
    if (status === 401 || status === 403 || isLoginRedirect(response)) return { kind: "session", status: status };
    if (!response || !response.ok) return { kind: "error", status: status };
    if (type.indexOf("text/html") >= 0 || type.indexOf("application/xhtml") >= 0 || looksLikeHtml(text)) {
      return { kind: "error", status: status };
    }
    if (type.indexOf("json") < 0) return { kind: "error", status: status };
    try {
      const snapshot = parse(text);
      if (!validateSnapshot(snapshot).ok) return { kind: "error", status: status };
      return { kind: "ok", snapshot: snapshot };
    } catch (e) {
      return { kind: "error", status: status };
    }
  }

  /**
   * A Board card and a List row list up to this many products, each with its options and note; a longer order lists one
   * fewer and "+N" for the rest. The card grows with its content (no fixed height), so the cap is a count, not a measurement;
   * the details show every product.
   */
  const BOARD_ITEM_LIMIT = 8;

  function boardItemsShown(count) {
    return count > BOARD_ITEM_LIMIT ? BOARD_ITEM_LIMIT - 1 : count;
  }

  // New-order tones (the soft tint, the arrival effect's strong tone and ring) come from orders-new-order-tones.js, which
  // the notification settings preview uses too, so the preview shows what the Board paints.
  const newOrderTones = tones ? tones.newOrderTones : function () { return null; };
  const contrastRatio = tones ? tones.contrastRatio : null;
  const applyNewOrderTone = tones ? tones.applyTo : function () { return false; };

  return {
    ACTIVE_STATUSES: ACTIVE_STATUSES,
    BOARD_ITEM_LIMIT: BOARD_ITEM_LIMIT,
    boardItemsShown: boardItemsShown,
    newOrderTones: newOrderTones,
    contrastRatio: contrastRatio,
    applyNewOrderTone: applyNewOrderTone,
    itemOptions: itemOptions,
    itemOptionGroups: itemOptionGroups,
    itemOptionLines: itemOptionLines,
    hiddenItems: hiddenItems,
    demoImageUrl: demoImageUrl,
    orderCodes: orderCodes,
    orderContentSignature: orderContentSignature,
    reportedSteps: reportedSteps,
    preOrderSignature: preOrderSignature,
    formatAmount: formatAmount,
    formatCount: formatCount,
    applyDetailCurrency: applyDetailCurrency,
    elapsedMinutes: elapsedMinutes,
    orderTimeUtc: orderTimeUtc,
    hasPlacedTime: hasPlacedTime,
    collectNewIds: collectNewIds,
    isIsolatedSnapshot: isIsolatedSnapshot,
    trackedOrders: trackedOrders,
    activeRealOrderCount: activeRealOrderCount,
    writeKnownOrderHandoff: writeKnownOrderHandoff,
    readKnownOrderHandoff: readKnownOrderHandoff,
    KNOWN_ORDER_HANDOFF_MAX_AGE_MS: KNOWN_ORDER_HANDOFF_MAX_AGE_MS,
    validateSnapshot: validateSnapshot,
    looksLikeHtml: looksLikeHtml,
    nextBackoffMs: nextBackoffMs,
    createRefreshCoordinator: createRefreshCoordinator,
    classifyResponse: classifyResponse
  };
});

function attachBrowser(O, global, api) {
  const hostId = "ordersLiveScreenHost";
  const orderTimeUtc = api.orderTimeUtc;
  let coordinator = null;
  let timeFormat = null;
  let dateTimeFormat = null;
  let dayFormat = null;
  let actionFocus = null;
  let selectedOrderId = null;
  let selectionDismissed = false;
  let focusActive = false;
  let focusHadOrders = false;
  let narrowDetail = false;
  let focusOpener = null;
  let queueScrollTop = 0;
  let pageScrollTop = 0;
  let loadedOrderId = null;
  let loadedSignature = null;
  let failedOrderId = null;
  let failedSignature = null;
  let loadingOrderId = null;
  let loadingSignature = null;
  let detailStale = false;
  let detailGeneration = 0;
  let renderedSnapshot = null;
  let narrowMedia = null;
  const cardTimes = new WeakMap();
  const cardItems = new WeakMap();
  const deadlines = O.acceptDeadline ? O.acceptDeadline.createController({
    // The page's own running time: unlike the time of day it never jumps when the computer's clock is set.
    now: function () { return global.performance && global.performance.now ? global.performance.now() : Date.now(); },
    setTimeout: function (fn, ms) { return global.setTimeout(fn, ms); },
    clearTimeout: function (id) { global.clearTimeout(id); },
    refresh: function () { return ensureCoordinator().requestRefresh(); },
    ring: playOrderSound,
    // Not while an action is being sent: the refresh after it draws the orders, and gives the keyboard focus back.
    changed: function () { if (renderedSnapshot && !(coordinator && coordinator.isMutating())) renderSnapshot(renderedSnapshot); },
    announce: announceDeadlines,
    storage: sessionStore()
  }) : null;
  const toast = deadlines && O.acceptToast ? O.acceptToast.create({
    document: document,
    window: global,
    expiring: expiringOrders,
    moreWords: function (count) { return fillTemplate(message("acceptDeadlineMoreOrders"), [String(count)]); },
    goTo: goToOrder,
    focusOrders: function () {
      const host = document.getElementById(hostId);
      if (host) host.focus({ preventScroll: true });
    }
  }) : null;
  const lastTimings = {
    payloadBytes: 0,
    parseMs: 0,
    renderMs: 0,
    orderCount: 0,
    changedCards: 0,
    addedCards: 0,
    removedCards: 0,
    unchangedCards: 0,
    movedCards: 0
  };

  function orderTimeLabel(order) {
    return message(api.hasPlacedTime(order) ? "ordersFullscreenOrderTime" : "ordersFullscreenReceived");
  }

  function message(key) {
    return O.getMessage(key);
  }

  function culture() {
    return O.opts.displayCulture || (document.documentElement && document.documentElement.lang) || "tr-TR";
  }

  function timeZone() {
    return O.opts.timeZoneId || "Europe/Istanbul";
  }

  function formatMoney(amount) {
    return api.formatAmount(amount, culture());
  }

  O.formatLiveAmount = formatMoney;

  function formatListMoney(amount) {
    return formatMoney(amount);
  }

  function ensureDateFormatters() {
    if (timeFormat) return;
    const zone = timeZone();
    // Gregorian in every language: ar-SA would otherwise default to the Umm al-Qura calendar.
    timeFormat = new Intl.DateTimeFormat(culture(), { timeZone: zone, calendar: "gregory", timeStyle: "short" });
    dateTimeFormat = new Intl.DateTimeFormat(culture(), { timeZone: zone, calendar: "gregory", dateStyle: "short", timeStyle: "short" });
    dayFormat = new Intl.DateTimeFormat("en-CA", {
      timeZone: zone,
      year: "numeric",
      month: "2-digit",
      day: "2-digit"
    });
  }

  function formatReceived(receivedAtUtc, serverTimeUtc) {
    const received = new Date(receivedAtUtc);
    const server = new Date(serverTimeUtc);
    if (isNaN(received.getTime())) return "";
    ensureDateFormatters();
    const receivedDay = dayFormat.format(received);
    const serverDay = isNaN(server.getTime()) ? "" : dayFormat.format(server);
    return receivedDay === serverDay ? timeFormat.format(received) : dateTimeFormat.format(received);
  }

  function markReceivedDay(row, receivedAtUtc, serverTimeUtc) {
    if (!row) return;
    const received = new Date(receivedAtUtc);
    const server = new Date(serverTimeUtc);
    if (isNaN(received.getTime()) || isNaN(server.getTime())) {
      row.setAttribute("data-same-day", "false");
      return;
    }
    ensureDateFormatters();
    row.setAttribute("data-same-day", dayFormat.format(received) === dayFormat.format(server) ? "true" : "false");
  }

  function formatElapsed(serverTimeUtc, receivedAtUtc) {
    const minutes = api.elapsedMinutes(serverTimeUtc, receivedAtUtc);
    if (minutes >= 60) {
      const template = message("elapsedHoursMinutes");
      const hours = Math.floor(minutes / 60);
      const rest = minutes % 60;
      if (template.indexOf("{0}") >= 0) return template.replace("{0}", String(hours)).replace("{1}", String(rest));
    }
    const template = message("elapsedMinutes");
    return template.indexOf("{0}") >= 0 ? template.replace("{0}", String(minutes)) : String(minutes);
  }

  function setText(el, value) {
    if (el) el.textContent = value == null ? "" : String(value);
  }

  function connectionEl() {
    return document.getElementById("ordersLiveDisplayConnection");
  }

  function onStatus(kind) {
    // The header's sync status must not keep saying "Live" while the screen cannot refresh.
    document.dispatchEvent(new CustomEvent("wasla:live-poll-status", { detail: { kind: kind } }));
    // Before the first accepted snapshot there is no earlier screen to keep, so "Loading…" gives way to a recovery
    // state in the orders region instead of the header's "showing the last update" (WAS-129).
    const host = document.getElementById(hostId);
    if (kind !== "ok" && host && !(coordinator && coordinator.lastSnapshot())) {
      showLoadError(host, kind === "session" ? "session" : "error");
      return;
    }
    const el = connectionEl();
    if (!el) return;
    if (kind === "ok") {
      el.hidden = true;
      el.textContent = "";
      return;
    }
    el.hidden = false;
    el.classList.toggle("text-danger", kind === "session");
    setText(el, message(kind === "session" ? "liveScreenSessionExpired" : "liveScreenStale"));
  }

  function setSummary(snapshot) {
    setSummaryCount("ordersLiveDisplayActiveCount", api.activeRealOrderCount(snapshot));
    setSummaryCount("ordersLiveDisplayTodayCount", snapshot.todayOrderCount);
    setSummaryCount("ordersLiveDisplayCancelledCount", snapshot.cancelledOrderCount);
    // During order training the board holds only the practice order, so the count is labelled as the real orders
    // waiting outside it rather than as the board's active orders.
    const label = document.getElementById("ordersLiveDisplayActiveLabel");
    const text = message(api.isIsolatedSnapshot(snapshot) ? "liveScreenWaitingRealOrders" : "liveScreenActiveOrders");
    if (label && text && label.textContent !== text) label.textContent = text;
  }

  /** Writes a summary count in the page culture's format; a 0 gives its metric the quiet is-zero colours. */
  function setSummaryCount(id, count) {
    const el = document.getElementById(id);
    if (!el) return;
    el.textContent = formatCount(count);
    const metric = typeof el.closest === "function" ? el.closest(".wasla-live-summary__metric") : null;
    if (metric) metric.classList.toggle("is-zero", count === 0);
  }

  function touchUpdated() {
    const el = document.getElementById("ordersLiveDisplayLastUpdated");
    if (!el) return;
    try {
      el.textContent = new Date().toLocaleTimeString(culture());
    } catch (e) {
      el.textContent = new Date().toLocaleTimeString();
    }
  }

  function platformSpec(platform) {
    if (platform === "Yemeksepeti") {
      return { css: "platform-badge--yemeksepeti platform-badge--wordmark", icon: "/images/platforms/yemeksepeti.svg", label: message("platformYemeksepeti") };
    }
    if (platform === "TrendyolYemek") {
      return { css: "platform-badge--trendyol platform-badge--wordmark", icon: "/images/platforms/uber-eats-trendyol-go-06c167.svg", label: message("platformTrendyolYemek") };
    }
    return { css: "", icon: "", label: platform || "" };
  }

  function statusClass(status) {
    if (status === "New") return "wasla-dash-status wasla-dash-status--new";
    if (status === "Preparing") return "wasla-dash-status wasla-dash-status--progress";
    if (status === "ReadyForPickup") return "wasla-dash-status wasla-dash-status--ready";
    if (status === "OnTheWay") return "wasla-dash-status wasla-dash-status--on-the-way";
    if (status === "Delivered") return "wasla-dash-status wasla-dash-status--delivered";
    if (status === "Cancelled") return "wasla-dash-status wasla-dash-status--cancelled";
    if (status === "Failed") return "wasla-dash-status wasla-dash-status--failed";
    return "wasla-dash-status";
  }

  function statusLabel(status) {
    return message("status" + status) || status;
  }

  function actionButtons(order) {
    const status = order.status;
    const isDemo = !!order.isDemo;
    if (!O.opts.canManageOrders) return [];
    if (status === "New") {
      const approve = { action: "approve", className: "btn btn-success btn-lg", label: message("ordersApprove") };
      // A practice order is only approved: rejecting it would end the training, and the server refuses it.
      if (isDemo) return [approve];
      return [
        approve,
        { action: "reject", className: "btn btn-outline-danger btn-lg", label: message("ordersReject") }
      ];
    }
    // Approve starts preparation (WAS-185), so a preparing order is marked ready directly.
    if (status === "Preparing") return [{ action: "mark-ready", className: "btn btn-primary btn-lg", label: message("ordersMarkReady") }];
    // After Ready the server says what the restaurant reports (OrderDeliveryPolicy): the handover of a customer pickup
    // (WAS-320), its own courier's departure, and a delivery that courier made or the platform never reports (WAS-319).
    // Everything else comes from the platform's courier through provider sync, and a practice order moves on by itself.
    if (isDemo) return [];
    if (status === "ReadyForPickup" && order.restaurantCompletesPickup === true) {
      return [{ action: "mark-delivered", className: "btn btn-primary btn-lg", label: message("ordersMarkPickedUp") }];
    }
    if (status === "ReadyForPickup" && order.restaurantReportsCourierSteps === true) {
      return [{ action: "hand-to-courier", className: "btn btn-primary btn-lg", label: message("ordersHandToCourier") }];
    }
    if (status === "OnTheWay" && order.restaurantCompletesDelivery === true) {
      // The variant picks the question's words (orders-actions.js), as in _OrderLifecycleActions.cshtml.
      const variant = order.deliveryIsKnownOnlyToWasla === true ? "delivery-in-wasla" : "delivery";
      return [{ action: "mark-delivered", variant: variant, className: "btn btn-primary btn-lg", label: message("ordersMarkDelivered") }];
    }
    return [];
  }

  // WAS-178: the automatic accept's result is unknown. Wasla sends no accept or reject for the order (the server
  // refuses both), so the card tells the operator to check the order on the provider's panel instead.
  function isAutoApproveUnconfirmed(order) {
    return order.status === "New" && order.autoApproveUnconfirmed === true && !order.isDemo;
  }

  function fillAutoApproveNotice(container) {
    const note = document.createElement("div");
    note.className = "wasla-orders-actions-note";
    note.setAttribute("role", "status");
    const title = document.createElement("strong");
    title.className = "wasla-orders-actions-note__title";
    title.textContent = message("ordersAutoApproveUnconfirmedTitle");
    const text = document.createElement("span");
    text.className = "wasla-orders-actions-note__text";
    text.textContent = message("ordersAutoApproveUnconfirmed");
    note.appendChild(title);
    note.appendChild(text);
    container.appendChild(note);
  }

  function fillActions(container, order) {
    while (container.firstChild) container.removeChild(container.firstChild);
    const unconfirmed = isAutoApproveUnconfirmed(order);
    container.setAttribute("data-auto-approve-unconfirmed", unconfirmed ? "true" : "false");
    container.setAttribute("data-reported-steps", api.reportedSteps(order));
    if (unconfirmed) {
      container.hidden = false;
      container.removeAttribute("data-tour");
      fillAutoApproveNotice(container);
      return;
    }
    const buttons = actionButtons(order);
    if (!buttons.length) {
      container.hidden = true;
      container.removeAttribute("data-tour");
      return;
    }
    container.hidden = false;
    if (order.isDemo) {
      container.setAttribute("data-tour", "demo-order-actions");
    } else {
      container.removeAttribute("data-tour");
    }
    buttons.forEach(function (spec) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = spec.className;
      button.setAttribute("data-order-action", spec.action);
      if (spec.variant) button.setAttribute("data-order-variant", spec.variant);
      button.setAttribute("data-order-id", String(order.id));
      setDialogOrder(button, order);
      if (order.isDemo) button.setAttribute("data-wasla-demo", "true");
      // Reject opens the reason dialog of the order's platform when it has one (orders-actions.js).
      if (spec.action === "reject") button.setAttribute("data-order-platform", String(order.platform || ""));
      button.textContent = spec.label;
      container.appendChild(button);
    });
  }

  function markDemo(article, order) {
    if (!order || !order.isDemo) return;
    article.setAttribute("data-wasla-demo", "true");
    article.setAttribute("data-wasla-demo-card", "true");
    article.setAttribute("data-tour", "demo-order-card");
  }

  /** The Board card's waiting time: a clock, or a warning sign while the order is about to be lost, and the elapsed time. */
  function createWait(order, serverTimeUtc) {
    const wait = document.createElement("span");
    wait.className = "wasla-live-card__wait";
    wait.setAttribute("data-wait", "");
    const icon = document.createElement("span");
    icon.className = "wasla-live-card__wait-icon bi bi-clock";
    icon.setAttribute("aria-hidden", "true");
    icon.setAttribute("data-wait-icon", "");
    const elapsed = document.createElement("span");
    elapsed.className = "wasla-live-screen-card__elapsed";
    elapsed.setAttribute("data-elapsed", "");
    elapsed.setAttribute("data-tour", "live-timer");
    elapsed.textContent = formatElapsed(serverTimeUtc, orderTimeUtc(order));
    wait.appendChild(icon);
    wait.appendChild(elapsed);
    return wait;
  }

  // WAS-367: the time left to accept a New order before its platform cancels it (orders-accept-deadline.js). The deadline
  // comes with the snapshot; here it is drawn: data-accept-phase on the card, row, Focus line or panel, and a line of
  // words in it.
  function deadlineOf(order) {
    return deadlines ? deadlines.viewOf(order.id) : null;
  }

  function isExpiring(view) {
    return !!view && (view.phase === "warning" || view.phase === "urgent");
  }

  function timeLeftText(view, short) {
    return fillTemplate(message(short ? "acceptDeadlineLeftShort" : "acceptDeadlineLeft"), [String(view.minutes)]);
  }

  function setAcceptPhase(root, view) {
    if (!view) root.removeAttribute("data-accept-phase");
    else if (root.getAttribute("data-accept-phase") !== view.phase) root.setAttribute("data-accept-phase", view.phase);
  }

  /**
   * The line that says how long is left: in host, at its end or before the part named by next. An order with a deadline
   * has it from the start, unseen until the warning (wasla-live-screen.css), and it holds both of its texts in one place,
   * so nothing moves when it shows.
   */
  function syncDeadlineLine(root, host, order, next) {
    if (!root || !host) return;
    const view = deadlineOf(order);
    setAcceptPhase(root, view);
    let line = host.querySelector("[data-accept-deadline]");
    if (!view) {
      if (line) line.remove();
      return;
    }
    if (!line) {
      line = document.createElement("p");
      line.className = "wasla-accept-deadline";
      line.setAttribute("data-accept-deadline", "");
      const icon = document.createElement("span");
      icon.className = "wasla-accept-deadline__icon bi bi-exclamation-circle-fill";
      icon.setAttribute("aria-hidden", "true");
      const texts = document.createElement("span");
      texts.className = "wasla-accept-deadline__texts";
      const left = document.createElement("span");
      left.className = "wasla-accept-deadline__left";
      left.setAttribute("data-accept-left", "");
      const over = document.createElement("span");
      over.className = "wasla-accept-deadline__over";
      over.textContent = message("acceptDeadlineOver");
      texts.appendChild(left);
      texts.appendChild(over);
      line.appendChild(icon);
      line.appendChild(texts);
      host.insertBefore(line, next ? host.querySelector(next) : null);
    }
    const left = line.querySelector("[data-accept-left]");
    const text = timeLeftText(view, false);
    if (left.textContent !== text) left.textContent = text;
  }

  function syncCardDeadline(card, order) {
    const layout = card.getAttribute("data-live-layout");
    if (layout === "board") {
      syncDeadlineLine(card, card.querySelector(".orders-card-body"), order, ".wasla-live-card__footer");
      const icon = card.querySelector("[data-wait-icon]");
      const iconClass = "wasla-live-card__wait-icon bi " + (isExpiring(deadlineOf(order)) ? "bi-exclamation-circle-fill" : "bi-clock");
      if (icon && icon.className !== iconClass) icon.className = iconClass;
    } else if (layout === "list") {
      syncDeadlineLine(card, card.querySelector(".wasla-live-list-row__identity"), order);
    }
  }

  // WAS-357: when the platform's courier is expected, from the snapshot's courierArrival. orders-courier-arrival.js counts
  // on between two snapshots; it is no part of the order's signature, so a new estimate rebuilds no card and reads no panel.
  function courierTimes(arrival) {
    if (!arrival || !arrival.earliestAtUtc || !arrival.latestAtUtc) return "";
    ensureDateFormatters();
    const from = timeFormat.format(new Date(arrival.earliestAtUtc));
    const to = timeFormat.format(new Date(arrival.latestAtUtc));
    return from === to ? from : from + "-" + to;
  }

  function showCourier(host, order, serverTimeUtc, short) {
    if (O.courierArrival) O.courierArrival.show(host, order.courierArrival, serverTimeUtc, courierTimes(order.courierArrival), short);
  }

  /** WAS-375: the products a card lists, with the ones that were taken out of the order (orders-item-change.js). */
  function cardLines(order) {
    return O.itemChange ? O.itemChange.lines(order, message) : order.items || [];
  }

  function syncCardItemChange(card, order) {
    if (!O.itemChange) return;
    ensureDateFormatters();
    O.itemChange.syncCard(card, order, order.itemChange ? timeFormat.format(new Date(order.itemChange.atUtc)) : "", message);
  }

  /** On the Board a line across the card under its number, in the List a chip among the row's markers; no element without one. */
  function syncCardCourier(card, order, serverTimeUtc) {
    const list = card.getAttribute("data-live-layout") === "list";
    let host = card.querySelector("[data-courier-host]");
    if (!order.courierArrival || order.isDemo) {
      if (host) {
        if (O.courierArrival) O.courierArrival.hide(host);
        host.remove();
      }
      return;
    }
    if (!host) {
      const place = card.querySelector(list ? ".wasla-live-list-row__marks" : ".orders-card-body");
      if (!place) return;
      host = document.createElement(list ? "span" : "p");
      host.className = "wasla-courier-arrival" + (list ? " wasla-courier-arrival--chip" : "");
      host.setAttribute("data-courier-host", "");
      place.insertBefore(host, list ? null : place.querySelector(".wasla-live-board-items"));
    }
    showCourier(host, order, serverTimeUtc, list);
  }

  /** The line the server rendered in the Focus panel or in the open dialog, kept in step with the snapshot. */
  function syncOpenCourier(root, order, serverTimeUtc) {
    const host = root ? root.querySelector("[data-courier-host]") : null;
    if (host) showCourier(host, order, serverTimeUtc, false);
  }

  function syncDialogCourier() {
    const sheet = document.querySelector("#ordersLiveDetailModalBody [data-od-sheet]");
    const order = sheet && renderedSnapshot ? findOrder(sheet.getAttribute("data-order-id")) : null;
    if (order) syncOpenCourier(sheet, order, renderedSnapshot.serverTimeUtc);
  }

  /** A Focus line's time: how long the order waits or, once that is what counts, how long is left to accept it. */
  function entryTime(order, serverTimeUtc) {
    const view = deadlineOf(order);
    if (isExpiring(view)) return timeLeftText(view, true);
    return view && view.phase === "over" ? message("acceptDeadlineOverShort") : formatElapsed(serverTimeUtc, orderTimeUtc(order));
  }

  /** The Focus line has no room for the whole sentence: it is read aloud and in the tooltip, and the panel shows it. */
  function syncEntryDeadline(entry, order) {
    const view = deadlineOf(order);
    setAcceptPhase(entry, view);
    const text = isExpiring(view) ? timeLeftText(view, false) : (view && view.phase === "over" ? message("acceptDeadlineOver") : "");
    const elapsed = entry.querySelector("[data-elapsed]");
    if (elapsed && elapsed.title !== text) elapsed.title = text;
    let spoken = entry.querySelector("[data-accept-deadline]");
    if (!text) {
      if (spoken) spoken.remove();
      return;
    }
    if (!spoken) {
      spoken = document.createElement("span");
      spoken.className = "visually-hidden";
      spoken.setAttribute("data-accept-deadline", "");
      entry.appendChild(spoken);
    }
    if (spoken.textContent !== text) spoken.textContent = text;
  }

  /** The orders about to be lost for the toast (orders-accept-toast.js), the one with the least time first. */
  function expiringOrders() {
    return deadlines.expiringIds().map(findOrder).filter(Boolean).map(function (order) {
      const view = deadlineOf(order);
      return { id: String(order.id), phase: view.phase, code: api.orderCodes(order).main, platform: platformSpec(order.platform).label, left: timeLeftText(view, false) };
    });
  }

  const POINTED_OUT_MS = 2400;
  let pointedOut = null;

  /** A calm ring around the order for a moment, so the eye finds it; nothing blinks and nothing moves. */
  function pointOut(element) {
    if (pointedOut) {
      global.clearTimeout(pointedOut.timer);
      pointedOut.element.classList.remove("is-pointed-out");
    }
    element.classList.add("is-pointed-out");
    pointedOut = {
      element: element,
      timer: global.setTimeout(function () {
        element.classList.remove("is-pointed-out");
        pointedOut = null;
      }, POINTED_OUT_MS)
    };
  }

  /**
   * Leads to an order without pressing anything: Focus selects it; Board and List scroll its card into view when it is
   * not wholly on the screen and give the card itself the keyboard focus, so a key held down on the toast's button does not
   * approve the order. Tab goes on inside the card.
   */
  function goToOrder(id) {
    const host = document.getElementById(hostId);
    if (!host || !findOrder(id)) return;
    openGroupsOf([id]);
    const find = function () {
      const cards = host.querySelectorAll(".wasla-live-screen-card, .wasla-live-focus-entry");
      for (let i = 0; i < cards.length; i++) if (cards[i].getAttribute("data-order-id") === String(id)) return cards[i];
      return null;
    };
    // An order in its warning is always drawn, also beyond its group's page (pinnedOrderIds).
    const target = find();
    if (!target) return;
    const inFocusView = target.hasAttribute("data-focus-select");
    if (inFocusView) {
      selectOrder(id, true);
      if (narrowDetail) {
        // A phone shows the order alone.
        const panel = host.querySelector(".wasla-live-focus__panel");
        if (panel) pointOut(panel);
        return;
      }
    } else {
      target.setAttribute("tabindex", "-1");
    }
    target.focus({ preventScroll: true });
    scrollToOrder(target);
    pointOut(target);
  }

  function scrollToOrder(target) {
    if (typeof target.scrollIntoView !== "function") return;
    const box = target.getBoundingClientRect();
    // What the bar and, over the card, the toast cover is not on the screen.
    const top = toast ? toast.clearTop(box) : 0;
    const wide = document.documentElement.clientWidth;
    const high = document.documentElement.clientHeight;
    if (box.top >= top && box.bottom <= high && box.left >= 0 && box.right <= wide) return;
    if (target.style) target.style.scrollMarginBlockStart = Math.round(top) + "px";
    target.scrollIntoView({
      // An order higher than the screen shows its end, where Approve is.
      block: box.height > high - top ? "end" : "center",
      inline: "nearest",
      behavior: prefersReducedMotion() ? "auto" : "smooth"
    });
  }

  /** Said once per order, when its warning starts; the minutes that count down on the screen are not read aloud. */
  function announceDeadlines(ids) {
    const region = document.getElementById("ordersLiveAcceptDeadline");
    if (!region) return;
    const said = ids.map(function (id) {
      const order = findOrder(id);
      const view = order ? deadlineOf(order) : null;
      return view ? fillTemplate(message("acceptDeadlineAnnouncement"), [api.orderCodes(order).main, timeLeftText(view, false)]) : "";
    }).filter(Boolean).join(". ");
    region.textContent = said;
    // Not left behind for someone who reads on through the page: the minutes in it would be old.
    global.setTimeout(function () { if (region.textContent === said) region.textContent = ""; }, 10000);
  }

  // Board columns whose orders sit in a collapsible summary on the side (3+2): one line per order that opens its details.
  const SUMMARY_COLUMNS = { "on-the-way": true, completed: true };
  // Every group that opens and closes, and how it starts: the Board's two summaries and all five groups of the Focus
  // queue (owner, 2026-12-28), which share the state of the two. Only Completed starts closed.
  const SUMMARY_DEFAULTS = { "new": true, preparing: true, ready: true, "on-the-way": true, completed: false };
  const SUMMARY_STORAGE_KEY = "Wasla.liveScreen.boardSummaries";
  let summaryOpen = null;

  function summaryStorageKey() {
    return (O.opts && O.opts.boardSummaryStorageKey) || SUMMARY_STORAGE_KEY;
  }

  function readSummaryOpen() {
    if (summaryOpen) return summaryOpen;
    summaryOpen = Object.assign({}, SUMMARY_DEFAULTS);
    try {
      const raw = global.localStorage ? global.localStorage.getItem(summaryStorageKey()) : null;
      const saved = raw ? JSON.parse(raw) : null;
      if (saved && typeof saved === "object") {
        Object.keys(SUMMARY_DEFAULTS).forEach(function (key) {
          if (typeof saved[key] === "boolean") summaryOpen[key] = saved[key];
        });
      }
    } catch (e) {
      // Storage unavailable or unreadable: the defaults apply for this page view.
    }
    return summaryOpen;
  }

  function writeSummaryOpen() {
    try {
      // New is not remembered: a page always starts with the orders that wait to be accepted in sight.
      const remembered = Object.assign({}, summaryOpen);
      delete remembered["new"];
      if (global.localStorage) global.localStorage.setItem(summaryStorageKey(), JSON.stringify(remembered));
    } catch (e) {
      // Not remembered; the page keeps its state for this view.
    }
  }

  /** Shows or hides a summary's orders: its count stays in the heading either way. */
  function applySummaryState(column, key) {
    const toggle = column ? column.querySelector("[data-board-summary-toggle]") : null;
    if (!toggle) return;
    // A practice order's line in the Focus queue is part of a tour that points at it.
    const open = !!readSummaryOpen()[key] || !!column.querySelector('.wasla-live-focus-entry[data-wasla-demo="true"]');
    if (toggle.getAttribute("aria-expanded") !== String(open)) toggle.setAttribute("aria-expanded", String(open));
    column.classList.toggle("is-collapsed", !open);
    const list = column.querySelector("[data-board-list]");
    if (list && list.hidden !== !open) list.hidden = !open;
    if (!open) {
      const empty = column.querySelector("[data-board-empty]");
      if (empty) empty.hidden = true;
    }
    for (let i = 0; i < column.children.length; i++) {
      if (column.children[i].hasAttribute("data-live-more")) column.children[i].hidden = !open;
    }
  }

  /** Opens the Focus groups that hold these orders: one that just arrived, or that a warning leads to, is never hidden. */
  function openGroupsOf(ids) {
    const host = document.getElementById(hostId);
    if (!host || !host.querySelector(".wasla-live-focus")) return;
    const state = readSummaryOpen();
    const closed = ids.map(findOrder).filter(Boolean).map(function (order) { return columnKey(order.status); }).filter(function (key) { return !state[key]; });
    if (!closed.length) return;
    closed.forEach(function (key) { state[key] = true; });
    writeSummaryOpen();
    if (renderedSnapshot) renderSnapshot(renderedSnapshot);
  }

  function toggleSummary(key) {
    if (SUMMARY_DEFAULTS[key] === undefined) return;
    const state = readSummaryOpen();
    state[key] = !state[key];
    writeSummaryOpen();
    const host = document.getElementById(hostId);
    const column = host ? host.querySelector('[data-board-column="' + key + '"]') : null;
    if (!column) return;
    // An opened summary shows the orders of the snapshot on screen; no request is made.
    if (state[key] && renderedSnapshot) renderSnapshot(renderedSnapshot);
    else applySummaryState(column, key);
  }

  /** What the confirmation dialogs read from an action button: the order's codes and total. */
  function setDialogOrder(button, order) {
    const codes = api.orderCodes(order);
    button.setAttribute("data-order-code", codes.main);
    if (codes.platform) button.setAttribute("data-order-platform-codes", codes.platform);
    else button.removeAttribute("data-order-platform-codes");
    button.setAttribute("data-order-total", formatMoney(order.totalAmount));
  }

  /** The order's own page, in a new tab: the Live Screen stays open and keeps its sound (as in _LiveScreenOrders.cshtml). */
  function linkToOrderPage(link, order) {
    link.href = "/orders/details/" + encodeURIComponent(String(order.id));
    link.target = "_blank";
    link.rel = "noopener noreferrer";
  }

  /**
   * Writes an order's codes into its code element: the main code in the main element, whole in its tooltip and link
   * name, and the platform's codes below it (same markup as _OrderPlatformCodes.cshtml), or in codesHost when they stand
   * elsewhere (the List row's line under the number).
   */
  function syncCodes(host, main, order, codesHost) {
    if (!host || !main) return;
    const codes = api.orderCodes(order);
    setText(main, codes.main);
    if (main.tagName === "A") {
      if (codes.platform) main.setAttribute("aria-label", codes.line);
      else main.removeAttribute("aria-label");
    }
    const place = codesHost || host;
    let below = place.querySelector("[data-platform-codes]");
    if (!codes.platform) {
      if (below) below.remove();
      return;
    }
    if (!below) {
      below = document.createElement("span");
      below.className = "wasla-order-codes";
      below.setAttribute("data-platform-codes", "");
      const label = document.createElement("span");
      label.className = "visually-hidden";
      label.textContent = message("platformCodes") + ": ";
      const value = document.createElement("bdi");
      value.setAttribute("dir", "ltr");
      below.appendChild(label);
      below.appendChild(value);
      place.appendChild(below);
    }
    below.title = codes.platform;
    setText(below.querySelector("bdi"), codes.platform);
  }

  /** One line of a Board summary: platform, code and elapsed time; the whole line opens the order's details. */
  function createSummaryRow(order, serverTimeUtc) {
    const row = document.createElement("article");
    row.className = "wasla-live-summary-row";
    row.setAttribute("role", "listitem");
    row.setAttribute("data-order-id", String(order.id));
    row.setAttribute("data-order-status", order.status || "");
    row.setAttribute("data-received-at", order.receivedAtUtc || "");
    row.setAttribute("data-live-layout", "board-summary");
    const open = document.createElement("button");
    open.type = "button";
    open.className = "wasla-live-summary-row__open";
    open.setAttribute("data-order-detail", String(order.id));
    const platform = document.createElement("span");
    platform.className = "orders-card-platform";
    platform.appendChild(createPlatformBadge(order.platform, order));
    syncFulfillmentBadge(platform, order, true);
    platform.setAttribute("data-preorder-host", "compact");
    syncPreOrderBadge(platform, order, serverTimeUtc);
    const code = document.createElement("span");
    code.className = "wasla-live-summary-row__code";
    code.title = api.orderCodes(order).line;
    const mainCode = document.createElement("span");
    mainCode.className = "wasla-live-summary-row__main";
    code.appendChild(mainCode);
    syncCodes(code, mainCode, order);
    const elapsed = document.createElement("span");
    elapsed.className = "wasla-live-screen-card__elapsed wasla-live-summary-row__elapsed";
    elapsed.setAttribute("data-elapsed", "");
    elapsed.textContent = formatElapsed(serverTimeUtc, orderTimeUtc(order));
    const hint = document.createElement("span");
    hint.className = "visually-hidden";
    hint.textContent = message("viewDetails");
    const chevron = document.createElement("span");
    chevron.className = "wasla-live-summary-row__chevron bi bi-chevron-right";
    chevron.setAttribute("aria-hidden", "true");
    open.appendChild(platform);
    open.appendChild(code);
    open.appendChild(elapsed);
    open.appendChild(hint);
    open.appendChild(chevron);
    row.appendChild(open);
    row.setAttribute("data-live-signature", api.orderContentSignature(order));
    cardTimes.set(row, timeKey(order, serverTimeUtc));
    return row;
  }

  function createCard(order, serverTimeUtc) {
    const article = document.createElement("article");
    const muted = order.status === "Delivered" || order.status === "Cancelled" || order.status === "Failed";
    article.className = "orders-card orders-card--kitchen wasla-orders-card wasla-orders-card--kitchen wasla-live-screen-card"
      + (muted ? " orders-card--muted" : "");
    article.setAttribute("role", "listitem");
    article.setAttribute("data-order-id", String(order.id));
    article.setAttribute("data-order-status", order.status || "");
    article.setAttribute("data-received-at", order.receivedAtUtc || "");
    article.setAttribute("data-live-layout", "board");
    markDemo(article, order);

    const imageWrap = document.createElement("div");
    imageWrap.className = "orders-card-image orders-card-image--kitchen";
    const image = document.createElement("img");
    image.src = api.demoImageUrl(order);
    image.alt = (order.items && order.items[0] && order.items[0].productName) || "";
    image.loading = "lazy";
    imageWrap.appendChild(image);

    const body = document.createElement("div");
    body.className = "orders-card-body";

    // Reading order of the approved Board card (Figma 2687:10436): how long the order has waited and its code, then the
    // products with their options and notes, the order note, and at the bottom the total, Details and the next action.
    const head = document.createElement("div");
    head.className = "wasla-live-card__head";
    const platformHost = document.createElement("div");
    platformHost.className = "orders-card-platform";
    platformHost.appendChild(createPlatformBadge(order.platform, order));
    // The head has no room for a word beside the platform on a narrow column: the marker has its own line under it.
    const fulfillmentHost = document.createElement("div");
    fulfillmentHost.className = "wasla-live-card__fulfillment";
    fulfillmentHost.setAttribute("data-fulfillment-host", "");
    fulfillmentHost.setAttribute("data-preorder-host", "");
    syncFulfillmentBadge(fulfillmentHost, order);
    syncPreOrderBadge(fulfillmentHost, order, serverTimeUtc);
    const status = document.createElement("span");
    status.className = statusClass(order.status);
    status.setAttribute("data-status-badge", "");
    status.textContent = statusLabel(order.status);
    status.title = status.textContent;
    const fresh = document.createElement("span");
    fresh.className = "badge text-bg-primary d-none wasla-orders-new-badge";
    fresh.setAttribute("data-new-badge", "");
    fresh.textContent = message("statusNewBadge");

    const code = document.createElement("div");
    code.className = "orders-card-code wasla-live-screen-card__code";
    const link = document.createElement(order.isDemo ? "span" : "a");
    if (!order.isDemo) linkToOrderPage(link, order);
    code.appendChild(link);
    syncCodes(code, link, order);
    // A very long code is cut to one line on the Board card; the tooltip and the details keep it whole.
    link.title = api.orderCodes(order).line;

    head.appendChild(createWait(order, serverTimeUtc));
    head.appendChild(code);
    head.appendChild(status);
    head.appendChild(fresh);
    head.appendChild(platformHost);

    const identity = document.createElement("div");
    identity.className = "wasla-live-card__identity";
    identity.appendChild(head);
    identity.appendChild(fulfillmentHost);

    const itemsShell = document.createElement("div");
    itemsShell.className = "wasla-live-board-items";
    const itemsViewport = document.createElement("div");
    itemsViewport.className = "wasla-live-board-items__viewport";
    const items = document.createElement("ul");
    items.className = "wasla-live-screen-card__items list-unstyled";
    const itemsMore = document.createElement("p");
    itemsMore.className = "wasla-live-board-items__more";
    itemsMore.setAttribute("data-items-more", "");
    itemsViewport.appendChild(items);
    itemsShell.appendChild(itemsViewport);
    itemsShell.appendChild(itemsMore);
    fillItems(items, cardLines(order));

    const footer = document.createElement("div");
    footer.className = "wasla-live-card__footer";
    const totalRow = metaRow(message("ordersFullscreenTotal"), formatMoney(order.totalAmount), "data-total");
    const secondary = document.createElement("div");
    secondary.className = "wasla-live-card__secondary";
    secondary.appendChild(totalRow);

    // Details and the lifecycle action move to the next line together when the total and a long translation leave no
    // room beside them. In the DOM they follow the order they are read in: Details, then the action.
    const buttons = document.createElement("div");
    buttons.className = "wasla-live-card__buttons";
    const details = document.createElement("button");
    details.type = "button";
    details.className = "btn btn-outline-secondary wasla-live-screen-card__details";
    details.setAttribute("data-order-detail", String(order.id));
    details.textContent = message("viewDetails");
    if (order.isDemo) details.hidden = true;
    const actionGroup = document.createElement("div");
    actionGroup.className = "orders-card-actions wasla-orders-card__actions wasla-orders-actions";
    actionGroup.setAttribute("role", "group");
    actionGroup.setAttribute("aria-label", message("ordersActions"));
    actionGroup.setAttribute("data-order-actions", "");
    fillActions(actionGroup, order);
    buttons.appendChild(details);
    buttons.appendChild(actionGroup);
    footer.appendChild(secondary);
    footer.appendChild(buttons);

    body.appendChild(identity);
    body.appendChild(itemsShell);
    body.appendChild(footer);
    article.appendChild(imageWrap);
    article.appendChild(body);
    syncBoardOrderNote(article, order);
    article.setAttribute("data-live-signature", api.orderContentSignature(order));
    cardItems.set(article, JSON.stringify(cardLines(order)));
    cardTimes.set(article, timeKey(order, serverTimeUtc));
    return article;
  }

  function createListRow(order, serverTimeUtc) {
    const article = document.createElement("article");
    const muted = order.status === "Delivered" || order.status === "Cancelled" || order.status === "Failed";
    article.className = "wasla-live-screen-card wasla-live-list-row" + (muted ? " orders-card--muted" : "");
    article.setAttribute("role", "listitem");
    article.setAttribute("data-order-id", String(order.id));
    article.setAttribute("data-order-status", order.status || "");
    article.setAttribute("data-received-at", order.receivedAtUtc || "");
    article.setAttribute("data-live-layout", "list");
    markDemo(article, order);

    // Who (Figma 3085:6146): the number, the platform and how long the order has waited; under them the order time with
    // the platform's codes, and the markers. The group's heading names the status, so the row does not repeat it.
    const identity = document.createElement("div");
    identity.className = "wasla-live-list-row__identity";
    const headline = document.createElement("div");
    headline.className = "wasla-live-list-row__headline";
    const code = document.createElement("div");
    code.className = "orders-card-code wasla-live-screen-card__code";
    const link = document.createElement(order.isDemo ? "span" : "a");
    if (!order.isDemo) linkToOrderPage(link, order);
    code.appendChild(link);
    const platformHost = document.createElement("div");
    platformHost.className = "orders-card-platform";
    platformHost.appendChild(createPlatformBadge(order.platform, order));
    const elapsed = document.createElement("span");
    elapsed.className = "wasla-live-screen-card__elapsed wasla-live-list-row__elapsed";
    elapsed.setAttribute("data-elapsed", "");
    elapsed.setAttribute("data-tour", "live-timer");
    elapsed.textContent = formatElapsed(serverTimeUtc, orderTimeUtc(order));
    headline.appendChild(code);
    headline.appendChild(platformHost);
    headline.appendChild(elapsed);
    const meta = document.createElement("div");
    meta.className = "wasla-live-list-row__meta";
    meta.setAttribute("data-codes-host", "");
    const received = document.createElement("span");
    received.className = "wasla-live-list-row__received";
    received.setAttribute("data-received-row", "");
    const receivedLabel = document.createElement("span");
    receivedLabel.setAttribute("data-order-time-label", "");
    const receivedValue = document.createElement("span");
    receivedValue.setAttribute("data-received", "");
    receivedValue.textContent = formatReceived(orderTimeUtc(order), serverTimeUtc);
    received.appendChild(receivedLabel);
    received.appendChild(document.createTextNode(" "));
    received.appendChild(receivedValue);
    markReceivedDay(received, orderTimeUtc(order), serverTimeUtc);
    meta.appendChild(received);
    syncListTimeLabel(meta, order);
    syncCodes(code, link, order, meta);
    const marks = document.createElement("div");
    marks.className = "wasla-live-list-row__marks";
    marks.setAttribute("data-fulfillment-host", "");
    marks.setAttribute("data-preorder-host", "");
    const fresh = document.createElement("span");
    fresh.className = "badge text-bg-primary d-none wasla-orders-new-badge";
    fresh.setAttribute("data-new-badge", "");
    fresh.textContent = message("statusNewBadge");
    // The group's heading already says "New"; the arrival badge would repeat it (WAS-129).
    fresh.hidden = order.status === "New";
    marks.appendChild(fresh);
    syncFulfillmentBadge(marks, order);
    syncPreOrderBadge(marks, order, serverTimeUtc);
    identity.appendChild(headline);
    identity.appendChild(meta);
    identity.appendChild(marks);

    // What: the products, and the order note beside a short list or under a longer one.
    const content = document.createElement("div");
    content.className = "wasla-live-list-row__content";
    const items = document.createElement("ul");
    items.className = "wasla-live-screen-card__items wasla-live-list-row__items list-unstyled";
    content.appendChild(items);
    fillItems(items, cardLines(order));
    syncListOrderNote(content, order);

    // For whom: the total, the name and the whole address.
    const customer = document.createElement("div");
    customer.className = "wasla-live-list-row__customer";
    const total = document.createElement("p");
    total.className = "wasla-live-list-row__total";
    const totalLabel = document.createElement("span");
    totalLabel.className = "visually-hidden";
    totalLabel.textContent = message("listTotal") + ": ";
    const totalValue = document.createElement("span");
    totalValue.setAttribute("data-total", "");
    totalValue.textContent = formatListMoney(order.totalAmount);
    total.appendChild(totalLabel);
    total.appendChild(totalValue);
    const customerName = document.createElement("p");
    customerName.className = "wasla-live-list-row__customer-name";
    customerName.setAttribute("data-customer-name", "");
    const customerAddress = document.createElement("p");
    customerAddress.className = "wasla-live-list-row__customer-address";
    customerAddress.setAttribute("data-customer-address", "");
    customer.appendChild(total);
    customer.appendChild(customerName);
    customer.appendChild(customerAddress);
    syncListCustomer(customer, order);

    const actions = document.createElement("div");
    actions.className = "orders-card-actions wasla-orders-card__actions wasla-live-list-row__actions";
    const actionGroup = document.createElement("div");
    actionGroup.className = "wasla-orders-actions";
    actionGroup.setAttribute("role", "group");
    actionGroup.setAttribute("aria-label", message("ordersActions"));
    actionGroup.setAttribute("data-order-actions", "");
    fillActions(actionGroup, order);
    const details = document.createElement("button");
    details.type = "button";
    details.className = "btn btn-outline-secondary wasla-live-screen-card__details";
    details.setAttribute("data-order-detail", String(order.id));
    details.textContent = message("viewDetails");
    if (order.isDemo) details.hidden = true;
    actions.appendChild(actionGroup);
    actions.appendChild(details);

    article.appendChild(identity);
    article.appendChild(content);
    article.appendChild(customer);
    article.appendChild(actions);
    syncListDetails(article, order);
    article.setAttribute("data-live-signature", api.orderContentSignature(order));
    cardItems.set(article, JSON.stringify(cardLines(order)));
    cardTimes.set(article, timeKey(order, serverTimeUtc));
    return article;
  }

  function createPlatformBadge(platform, order) {
    if (order && order.isDemo) {
      const badge = document.createElement("span");
      badge.className = "platform-badge wasla-demo-badge";
      const label = message("demoBadge");
      badge.setAttribute("aria-label", label);
      badge.textContent = label;
      return badge;
    }
    const spec = platformSpec(platform);
    const badge = document.createElement("span");
    badge.className = "platform-badge " + spec.css;
    badge.setAttribute("role", "img");
    badge.setAttribute("aria-label", spec.label);
    badge.title = spec.label;
    if (spec.icon) {
      const image = document.createElement("img");
      image.className = "platform-badge__icon";
      image.src = spec.icon;
      image.alt = "";
      image.setAttribute("aria-hidden", "true");
      badge.appendChild(image);
    }
    const text = document.createElement("span");
    text.className = "platform-badge__text";
    text.textContent = spec.label;
    badge.appendChild(text);
    return badge;
  }

  /**
   * WAS-318: the "Gel Al" marker of a customer pickup, beside the platform badge; the same marker the server pages draw
   * (_OrderFulfillmentBadge). Platform and restaurant courier orders, an unknown mode and practice orders have none.
   */
  function createFulfillmentBadge(order, compact) {
    if (!order || order.isDemo || order.fulfillmentMode !== "CustomerPickup") return null;
    const label = message("fulfillmentPickup");
    if (!label) return null;
    const hint = message("fulfillmentPickupHint") || "";
    const badge = document.createElement("span");
    // Compact (summary and Focus lines, which hold only the platform, the code and the time): the icon alone, with the
    // word read aloud and in the tooltip.
    badge.className = "wasla-fulfillment-badge wasla-fulfillment-badge--pickup" + (compact ? " wasla-fulfillment-badge--compact" : "");
    badge.setAttribute("data-fulfillment-badge", "CustomerPickup");
    badge.title = compact ? (hint ? label + ": " + hint : label) : hint;
    const icon = document.createElement("i");
    icon.className = "bi bi-bag-check";
    icon.setAttribute("aria-hidden", "true");
    const text = document.createElement("span");
    text.className = "wasla-fulfillment-badge__text" + (compact ? " visually-hidden" : "");
    text.textContent = label;
    badge.appendChild(icon);
    badge.appendChild(text);
    if (hint) {
      const spoken = document.createElement("span");
      spoken.className = "visually-hidden";
      spoken.textContent = ": " + hint;
      badge.appendChild(spoken);
    }
    return badge;
  }

  /** Adds, keeps or removes the fulfillment marker in its host so it matches the order. */
  function syncFulfillmentBadge(host, order, compact) {
    if (!host) return;
    const current = host.querySelector("[data-fulfillment-badge]");
    const wanted = createFulfillmentBadge(order, compact);
    if (!wanted) {
      if (current) current.remove();
      return;
    }
    if (current) return;
    host.appendChild(wanted);
  }

  // What happens at a requested time, by the kind the server sends. Any other kind shows the time alone.
  const REQUESTED_TIME_MESSAGES = {
    Delivery: "requestedDelivery",
    CourierPickup: "requestedCourierPickup",
    CustomerPickup: "requestedCustomerPickup"
  };

  /**
   * The marker of an order for a later time, with that time (and its date when it is not today); the same marker the
   * server pages draw (_OrderPreOrderBadge). Compact (summary lines): the icon alone, with the words read aloud and in
   * the tooltip.
   */
  function createPreOrderBadge(order, serverTimeUtc, compact) {
    const requested = order.requestedTime;
    const time = requested ? formatReceived(requested.atUtc, serverTimeUtc) : "";
    const kindKey = requested && Object.prototype.hasOwnProperty.call(REQUESTED_TIME_MESSAGES, requested.kind) ? REQUESTED_TIME_MESSAGES[requested.kind] : "";
    const kind = kindKey ? message(kindKey) : "";
    const label = message("preOrder");
    const meaning = [kind, time].filter(Boolean).join(": ");
    const badge = document.createElement("span");
    badge.className = "wasla-preorder-badge" + (compact ? " wasla-preorder-badge--compact" : "");
    badge.setAttribute("data-preorder-badge", "");
    badge.title = compact ? [label, meaning].filter(Boolean).join(" · ") : meaning;
    const icon = document.createElement("i");
    icon.className = "bi bi-calendar-event";
    icon.setAttribute("aria-hidden", "true");
    const text = document.createElement("span");
    text.className = "wasla-preorder-badge__text" + (compact ? " visually-hidden" : "");
    text.textContent = label;
    badge.appendChild(icon);
    badge.appendChild(text);
    if (time) {
      if (kind) {
        const spoken = document.createElement("span");
        spoken.className = "visually-hidden";
        spoken.textContent = " " + kind + ": ";
        badge.appendChild(spoken);
      }
      const value = document.createElement("bdi");
      value.className = "wasla-preorder-badge__time" + (compact ? " visually-hidden" : "");
      value.setAttribute("data-preorder-time", "");
      value.textContent = time;
      badge.appendChild(value);
    }
    return badge;
  }

  /**
   * Adds, replaces or removes the pre-order marker so it matches the order and today's date: root is the marker's host
   * (data-preorder-host) or an entry that holds one. It comes before the other markers.
   */
  function syncPreOrderBadge(root, order, serverTimeUtc) {
    if (!root || !root.querySelector) return;
    const host = root.hasAttribute && root.hasAttribute("data-preorder-host") ? root : root.querySelector("[data-preorder-host]");
    if (!host) return;
    const current = host.querySelector("[data-preorder-badge]");
    if (!api.preOrderSignature(order)) {
      if (current) current.remove();
      return;
    }
    const compact = host.getAttribute("data-preorder-host") === "compact";
    const wanted = createPreOrderBadge(order, serverTimeUtc, compact);
    if (current && current.title === wanted.title && current.textContent === wanted.textContent) return;
    if (current) current.remove();
    if (compact) host.appendChild(wanted);
    else host.insertBefore(wanted, host.firstChild);
  }

  // WAS-340: the words of each receipt problem the server can set on an order. Any other value shows nothing.
  const RECEIPT_PROBLEM_MESSAGES = {
    Waiting: "receiptProblemWaiting",
    Stuck: "receiptProblemStuck",
    Failed: "receiptProblemFailed"
  };

  function receiptProblemOf(order) {
    if (!order || order.isDemo || typeof order.receiptProblem !== "string") return null;
    return Object.prototype.hasOwnProperty.call(RECEIPT_PROBLEM_MESSAGES, order.receiptProblem) ? order.receiptProblem : null;
  }

  /**
   * WAS-340: the receipt marker of an order whose receipt has a problem (waiting for Print Bridge, stuck while printing,
   * or failed), from the snapshot's receiptProblem. Orders whose receipt is fine, or that have none, show nothing.
   * Compact (summary and Focus lines): the icon alone, with the words read aloud and in the tooltip.
   */
  function createReceiptBadge(order, compact) {
    const problem = receiptProblemOf(order);
    if (!problem) return null;
    const label = message(RECEIPT_PROBLEM_MESSAGES[problem]);
    const badge = document.createElement("span");
    badge.className = "wasla-receipt-badge wasla-receipt-badge--" + problem.toLowerCase()
      + (compact ? " wasla-receipt-badge--compact" : "");
    badge.setAttribute("data-receipt-badge", problem);
    if (compact) badge.title = label;
    const icon = document.createElement("i");
    icon.className = problem === "Failed" ? "bi bi-printer-fill" : "bi bi-printer";
    icon.setAttribute("aria-hidden", "true");
    const text = document.createElement("span");
    text.className = "wasla-receipt-badge__text" + (compact ? " visually-hidden" : "");
    text.textContent = label;
    badge.appendChild(icon);
    badge.appendChild(text);
    return badge;
  }

  /** Adds, replaces or removes the receipt marker in its host so it matches the order's receipt problem. */
  function syncReceiptBadge(host, order, compact) {
    if (!host) return;
    const current = host.querySelector("[data-receipt-badge]");
    const wanted = receiptProblemOf(order);
    if (current && current.getAttribute("data-receipt-badge") === wanted) return;
    if (current) current.remove();
    const badge = wanted ? createReceiptBadge(order, compact) : null;
    if (badge) host.appendChild(badge);
  }

  /**
   * The receipt marker of a rendered Board card, Board summary line or List row. It is not part of the card's content
   * signature, so a change of the receipt alone neither rebuilds the card nor reloads an open order detail.
   */
  function syncCardReceipt(card, order) {
    const layout = card.getAttribute("data-live-layout");
    if (layout === "board") syncReceiptBadge(card.querySelector("[data-fulfillment-host]"), order, false);
    else if (layout === "board-summary") syncReceiptBadge(card.querySelector(".orders-card-platform"), order, true);
    else if (layout === "list") syncReceiptBadge(card.querySelector("[data-fulfillment-host]"), order, false);
  }

  function metaRow(label, value, valueAttr) {
    const row = document.createElement("div");
    row.className = "orders-card-meta__row";
    const labelEl = document.createElement("span");
    labelEl.className = "orders-card-meta__label";
    labelEl.textContent = label + ":";
    const valueEl = document.createElement("span");
    valueEl.setAttribute(valueAttr, "");
    valueEl.textContent = " " + value;
    row.appendChild(labelEl);
    row.appendChild(valueEl);
    return row;
  }

  /**
   * A Board card's products, in the provider's order: the quantity (marked when 2 or more), the name, and under the name
   * the item's options and its note. Up to api.BOARD_ITEM_LIMIT products; a longer order shows one fewer and "+N".
   */
  function fillBoardItems(list, items) {
    while (list.firstChild) list.removeChild(list.firstChild);
    const shownCount = api.boardItemsShown(items.length);
    items.slice(0, shownCount).forEach(function (item) {
      const li = document.createElement("li");
      li.className = "wasla-live-screen-card__item";
      const qty = document.createElement("span");
      qty.className = "wasla-live-screen-card__qty" + (Number(item.quantity) > 1 ? " is-multiple" : "");
      qty.textContent = String(item.quantity) + "×";
      const line = document.createElement("div");
      line.className = "wasla-live-screen-card__line";
      const product = document.createElement("span");
      product.className = "wasla-live-screen-card__product";
      product.textContent = item.productName || "";
      line.appendChild(product);
      const removedMark = O.opts.removedOptionMark;
      api.itemOptionLines(item, removedMark).forEach(function (text) {
        const optionText = document.createElement("span");
        optionText.className = "wasla-live-screen-card__options" + (removedMark && text.endsWith(removedMark) ? " is-removed" : "");
        optionText.textContent = text;
        line.appendChild(optionText);
      });
      const noteText = item.notes == null ? "" : String(item.notes).trim();
      if (noteText) {
        const label = document.createElement("span");
        label.className = "visually-hidden";
        label.textContent = message("itemNote") + ": ";
        const note = document.createElement("span");
        note.className = "wasla-live-screen-card__note";
        note.textContent = noteText;
        line.appendChild(label);
        line.appendChild(note);
      }
      li.appendChild(qty);
      li.appendChild(document.createTextNode(" "));
      li.appendChild(line);
      if (O.itemChange) O.itemChange.markItem(li, line, item);
      list.appendChild(li);
    });
    list.hidden = items.length === 0;
    const viewport = list.parentElement;
    const shell = viewport && viewport.parentElement;
    const more = shell && shell.querySelector ? shell.querySelector("[data-items-more]") : null;
    if (more) {
      const hidden = items.length - shownCount;
      const text = hidden > 0 ? fillTemplate(message("boardItemsHidden"), [formatCount(hidden)]) : "";
      if (more.textContent !== text) more.textContent = text;
      more.hidden = hidden <= 0;
    }
  }

  function fillItems(list, items) {
    if (list.className.indexOf("wasla-live-list-row__items") >= 0) fillListItems(list, items);
    else fillBoardItems(list, items);
  }

  /**
   * A List row's products: as many as on a Board card, each with its added options, its removed ingredients and its note.
   * A longer order ends with "+N", and says when a product left out has a removed ingredient.
   */
  function fillListItems(list, items) {
    while (list.firstChild) list.removeChild(list.firstChild);
    const removedMark = O.opts.removedOptionMark;
    items.slice(0, api.boardItemsShown(items.length)).forEach(function (item) {
      const li = document.createElement("li");
      li.className = "wasla-live-screen-card__item";
      const qty = document.createElement("span");
      qty.className = "wasla-live-screen-card__qty" + (Number(item.quantity) > 1 ? " is-multiple" : "");
      qty.textContent = String(item.quantity) + "\u00d7";
      const line = document.createElement("div");
      line.className = "wasla-live-screen-card__line";
      const product = document.createElement("span");
      product.className = "wasla-live-screen-card__product";
      product.textContent = item.productName || "";
      line.appendChild(product);
      api.itemOptionGroups(item, removedMark).forEach(function (group) {
        const options = document.createElement("span");
        options.className = "wasla-live-screen-card__options" + (group.removed ? " is-removed" : "");
        group.names.forEach(function (name, index) {
          if (index) options.appendChild(document.createTextNode(" "));
          const option = document.createElement("span");
          option.textContent = (group.removed ? "- " : "+ ") + name;
          options.appendChild(option);
        });
        line.appendChild(options);
      });
      const noteText = item.notes == null ? "" : String(item.notes).trim();
      if (noteText) {
        const label = document.createElement("span");
        label.className = "visually-hidden";
        label.textContent = message("itemNote") + ": ";
        const note = document.createElement("span");
        note.className = "wasla-live-screen-card__note wasla-live-list-row__item-note";
        note.textContent = noteText;
        line.appendChild(label);
        line.appendChild(note);
      }
      li.appendChild(qty);
      li.appendChild(document.createTextNode(" "));
      li.appendChild(line);
      if (O.itemChange) O.itemChange.markItem(li, line, item);
      list.appendChild(li);
    });
    const hidden = api.hiddenItems(items, removedMark);
    if (hidden.count) {
      const more = document.createElement("li");
      more.className = "wasla-live-list-row__more";
      more.setAttribute("data-items-more", "");
      const count = document.createElement("span");
      count.textContent = fillTemplate(message("boardItemsHidden"), [formatCount(hidden.count)]);
      more.appendChild(count);
      if (hidden.removed) {
        const removed = document.createElement("span");
        removed.className = "is-removed";
        removed.setAttribute("data-items-more-removed", "");
        removed.textContent = fillTemplate(message("hiddenItemsRemoved"), [formatCount(hidden.removed)]);
        more.appendChild(document.createTextNode(" "));
        more.appendChild(removed);
      }
      list.appendChild(more);
    }
    list.hidden = items.length === 0;
    // Two columns from four products on; the order note then goes under them.
    const content = list.parentElement;
    if (content) content.classList.toggle("wasla-live-list-row__content--long", items.length > 3);
  }

  // The orders whose details button has already pulsed: a poll, another view or a new row of the same order never repeats it.
  const pulsedDetails = new Set();

  /**
   * Marks "View details" when the row leaves products out. The mark pulses three times when the order first shows it
   * (wasla-live-screen.css; not with reduced motion) and then stays.
   */
  function syncListDetails(row, order) {
    const details = row.querySelector("[data-order-detail]");
    if (!details) return;
    const marked = api.hiddenItems(cardLines(order), O.opts.removedOptionMark).count > 0;
    details.classList.toggle("is-marked", marked);
    const id = String(order.id);
    if (!marked || pulsedDetails.has(id)) return;
    pulsedDetails.add(id);
    details.classList.add("is-pulsing");
    details.addEventListener("animationend", function () { details.classList.remove("is-pulsing"); }, { once: true });
  }

  /** The order time stands without its label; the import time, which stands in for a missing one, keeps its own. */
  function syncListTimeLabel(root, order) {
    const label = root.querySelector("[data-order-time-label]");
    if (!label) return;
    setText(label, orderTimeLabel(order));
    label.className = "wasla-live-list-row__received-label" + (api.hasPlacedTime(order) ? " visually-hidden" : "");
  }

  function orderNoteText(order) {
    if (!order || order.customerNote == null) return "";
    return String(order.customerNote).trim();
  }

  function syncBoardOrderNote(root, order) {
    const card = root.getAttribute && root.getAttribute("data-live-layout") === "board"
      ? root
      : (root.closest ? root.closest(".wasla-live-screen-card") : null);
    const body = card && card.querySelector ? card.querySelector(".orders-card-body") : null;
    if (!body) return;
    const note = orderNoteText(order);
    let block = body.querySelector("[data-order-note]");
    if (!note) {
      if (block) block.remove();
      return;
    }
    if (!block) {
      block = document.createElement("div");
      block.className = "wasla-live-board-order-note";
      block.setAttribute("data-order-note", "");
      const label = document.createElement("span");
      label.className = "wasla-live-board-order-note__label";
      const icon = document.createElement("span");
      icon.className = "wasla-live-board-order-note__icon bi bi-chat-square-text";
      icon.setAttribute("aria-hidden", "true");
      const labelText = document.createElement("span");
      labelText.textContent = message("orderNote");
      label.appendChild(icon);
      label.appendChild(labelText);
      const text = document.createElement("p");
      text.className = "wasla-live-board-order-note__text";
      text.setAttribute("data-order-note-text", "");
      block.appendChild(label);
      block.appendChild(text);
    }
    // The order note follows the products, right above the total and the next action: it is read after what to cook
    // and before the order is approved or handed over.
    const next = body.querySelector("[data-accept-deadline]") || body.querySelector(".wasla-live-card__footer");
    if (block.parentElement !== body || (next && block.nextElementSibling !== next)) {
      if (next) body.insertBefore(block, next);
      else body.appendChild(block);
    }
    const textEl = block.querySelector("[data-order-note-text]");
    if (textEl && textEl.textContent !== note) textEl.textContent = note;
    if (textEl) textEl.title = note;
  }

  function syncListOrderNote(content, order) {
    const note = orderNoteText(order);
    let block = content.querySelector("[data-order-note]");
    if (!note) {
      if (block) block.remove();
      return;
    }
    if (!block) {
      block = document.createElement("div");
      block.className = "wasla-live-list-row__order-note";
      block.setAttribute("data-order-note", "");
      const label = document.createElement("span");
      label.className = "wasla-live-list-row__order-note-label";
      label.textContent = message("orderNote");
      const text = document.createElement("p");
      text.className = "wasla-live-list-row__order-note-text";
      text.setAttribute("data-order-note-text", "");
      block.appendChild(label);
      block.appendChild(text);
      content.appendChild(block);
    }
    setText(block.querySelector("[data-order-note-text]"), note);
  }

  function syncListCustomer(root, order) {
    const customer = root.className && root.className.indexOf("wasla-live-list-row__customer") >= 0
      ? root
      : root.querySelector(".wasla-live-list-row__customer");
    if (!customer) return;
    const name = order.customerName == null ? "" : String(order.customerName).trim();
    const address = order.customerAddress == null ? "" : String(order.customerAddress).trim();
    const nameEl = customer.querySelector("[data-customer-name]");
    setText(nameEl, name);
    if (nameEl) nameEl.hidden = !name;
    const addressEl = customer.querySelector("[data-customer-address]");
    setText(addressEl, address);
    if (addressEl) addressEl.hidden = !address;
    syncListAddressDirections(customer, addressEl, order);
    syncListDoorCode(customer, addressEl, order);
  }

  // WAS-330: the address directions, as the platform sent them, right under the address.
  function syncListAddressDirections(customer, addressEl, order) {
    const directions = order.customerAddressDirections == null ? "" : String(order.customerAddressDirections).trim();
    let block = customer.querySelector("[data-customer-address-directions]");
    if (!directions || !addressEl) {
      if (block) block.remove();
      return;
    }
    if (!block) {
      block = document.createElement("p");
      block.className = "wasla-live-list-row__customer-directions";
      block.setAttribute("data-customer-address-directions", "");
      const label = document.createElement("span");
      label.className = "wasla-live-list-row__customer-directions-label";
      label.textContent = message("addressDirections") + ": ";
      const text = document.createElement("span");
      text.setAttribute("data-customer-address-directions-text", "");
      text.dir = "auto";
      block.appendChild(label);
      block.appendChild(text);
    }
    if (block.previousElementSibling !== addressEl) addressEl.insertAdjacentElement("afterend", block);
    const textEl = block.querySelector("[data-customer-address-directions-text]");
    if (textEl && textEl.textContent !== directions) textEl.textContent = directions;
    block.title = directions;
  }

  // The code or name for the customer's door, right under the address and before its directions.
  function syncListDoorCode(customer, addressEl, order) {
    const code = order.customerDoorCode == null ? "" : String(order.customerDoorCode).trim();
    let block = customer.querySelector("[data-customer-door-code]");
    if (!code || !addressEl) {
      if (block) block.remove();
      return;
    }
    if (!block) {
      block = document.createElement("p");
      block.className = "wasla-live-list-row__customer-directions";
      block.setAttribute("data-customer-door-code", "");
      const label = document.createElement("span");
      label.className = "wasla-live-list-row__customer-directions-label";
      label.textContent = message("doorCode") + ": ";
      block.appendChild(label);
      block.appendChild(document.createElement("bdi"));
    }
    if (block.previousElementSibling !== addressEl) addressEl.insertAdjacentElement("afterend", block);
    const value = block.querySelector("bdi");
    if (value.textContent !== code) value.textContent = code;
    block.title = code;
  }

  const ORDER_NOTE_ATTENTION_MS = 10000;
  const ORDER_NOTE_ATTENTION_CLASS = "wasla-order-note-attention";
  const ORDER_NOTE_ATTENTION_STATIC_CLASS = "wasla-order-note-attention-static";
  const sequencedOrderNotes = new Set();
  const noteAttention = new Map();

  function noteNow() {
    const date = global.Date || Date;
    return date.now();
  }

  function noteLater(fn, ms) {
    const schedule = global.setTimeout || setTimeout;
    return schedule(fn, ms);
  }

  function noteCancel(timerId) {
    if (timerId == null) return;
    const clear = global.clearTimeout || clearTimeout;
    clear(timerId);
  }

  function prefersReducedMotion() {
    try {
      if (!global.matchMedia) return false;
      return !!global.matchMedia("(prefers-reduced-motion: reduce)").matches;
    } catch (error) {
      return false;
    }
  }

  function findLiveOrderNote(orderId) {
    const host = document.getElementById(hostId);
    if (!host) return null;
    const cards = host.querySelectorAll(".wasla-live-screen-card, .wasla-live-detail");
    const id = String(orderId);
    for (let i = 0; i < cards.length; i++) {
      const card = cards[i];
      if (card.getAttribute("data-order-id") !== id) continue;
      if (card.classList.contains("wasla-live-detail")) return card.querySelector("[data-order-note]");
      const layout = card.getAttribute("data-live-layout");
      if (layout !== "list" && layout !== "board") return null;
      return card.querySelector("[data-order-note]");
    }
    return null;
  }

  function snapshotHasOrderNote(orderId) {
    const orders = renderedSnapshot && renderedSnapshot.orders;
    if (!orders) return false;
    const id = String(orderId);
    for (let i = 0; i < orders.length; i++) {
      if (String(orders[i].id) === id) return orderNoteText(orders[i]).length > 0;
    }
    return false;
  }

  function clearOrderNoteAttentionPaint(block) {
    if (!block || !block.classList) return;
    block.classList.remove(ORDER_NOTE_ATTENTION_CLASS, ORDER_NOTE_ATTENTION_STATIC_CLASS);
    if (block.style && typeof block.style.removeProperty === "function") {
      block.style.removeProperty("--wasla-order-note-attention-delay");
    }
    if (typeof block.removeAttribute === "function") block.removeAttribute("data-order-note-attention-delay");
  }

  function paintOrderNoteAttention(orderId) {
    const state = noteAttention.get(String(orderId));
    if (!state || state.phase !== "running") return;
    const block = findLiveOrderNote(orderId);
    if (!block || !block.classList) return;
    const reduced = prefersReducedMotion();
    const active = reduced ? ORDER_NOTE_ATTENTION_STATIC_CLASS : ORDER_NOTE_ATTENTION_CLASS;
    const inactive = reduced ? ORDER_NOTE_ATTENTION_CLASS : ORDER_NOTE_ATTENTION_STATIC_CLASS;
    if (block.classList.contains(active) && !block.classList.contains(inactive)) return;
    block.classList.remove(ORDER_NOTE_ATTENTION_CLASS, ORDER_NOTE_ATTENTION_STATIC_CLASS);
    if (!reduced) {
      const elapsed = Math.max(0, noteNow() - (state.endsAt - ORDER_NOTE_ATTENTION_MS));
      const delay = (-elapsed) + "ms";
      block.setAttribute("data-order-note-attention-delay", delay);
      if (block.style && typeof block.style.setProperty === "function") {
        block.style.setProperty("--wasla-order-note-attention-delay", delay);
      }
    }
    block.classList.add(active);
  }

  function endOrderNoteAttention(orderId) {
    const id = String(orderId);
    const state = noteAttention.get(id);
    if (state && state.timer != null) {
      noteCancel(state.timer);
      state.timer = null;
    }
    if (state) state.phase = "done";
    clearOrderNoteAttentionPaint(findLiveOrderNote(id));
  }

  function beginOrderNoteAttention(orderId) {
    const id = String(orderId);
    if (sequencedOrderNotes.has(id)) return;
    sequencedOrderNotes.add(id);
    if (!snapshotHasOrderNote(id)) return;
    const endsAt = noteNow() + ORDER_NOTE_ATTENTION_MS;
    const state = { phase: "running", endsAt: endsAt, timer: null };
    noteAttention.set(id, state);
    paintOrderNoteAttention(id);
    state.timer = noteLater(function () {
      try {
        const current = noteAttention.get(id);
        if (!current || current !== state || current.phase !== "running") return;
        current.timer = null;
        endOrderNoteAttention(id);
      } catch (error) {
        if (typeof O.debugWarn === "function") O.debugWarn("orderNoteAttention", error);
      }
    }, ORDER_NOTE_ATTENTION_MS);
  }

  function syncOrderNoteAttention() {
    const orders = (renderedSnapshot && renderedSnapshot.orders) || [];
    const present = new Set();
    for (let i = 0; i < orders.length; i++) present.add(String(orders[i].id));
    Array.from(noteAttention.keys()).forEach(function (id) {
      const state = noteAttention.get(id);
      if (!state || state.phase !== "running") return;
      if (!present.has(id)) {
        if (state.timer != null) {
          noteCancel(state.timer);
          state.timer = null;
        }
        state.phase = "done";
        return;
      }
      if (noteNow() >= state.endsAt || !snapshotHasOrderNote(id)) {
        endOrderNoteAttention(id);
        return;
      }
      paintOrderNoteAttention(id);
    });
  }

  function finishRender(result) {
    try { syncFocusOrderNoteFromSnapshot(); } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("focusOrderNote", error);
    }
    try {
      // The highlight map is the duration source of truth. Re-paint after
      // reconciliation so a reused or replaced list row keeps the class for
      // the remaining window without scheduling another timer.
      if (O.table && typeof O.table.applyNewOrderVisualState === "function") {
        O.table.applyNewOrderVisualState();
      }
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("applyNewOrderVisualState", error);
    }
    try {
      syncOrderNoteAttention();
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("orderNoteAttention", error);
    }
    try {
      syncDialogCourier();
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("courierArrival", error);
    }
    try {
      if (toast) toast.sync();
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("acceptToast", error);
    }
    return result;
  }

  function orderNoteAttentionState(orderId) {
    const id = String(orderId);
    const state = noteAttention.get(id);
    let phase = "idle";
    if (state) phase = state.phase;
    else if (sequencedOrderNotes.has(id)) phase = "skipped";
    return {
      sequenced: sequencedOrderNotes.has(id),
      phase: phase,
      endsAt: state ? state.endsAt : null,
      durationMs: ORDER_NOTE_ATTENTION_MS
    };
  }

  function timeKey(order, serverTimeUtc) {
    return Math.floor(Date.parse(serverTimeUtc) / 3600000) + "|" + api.elapsedMinutes(serverTimeUtc, orderTimeUtc(order)) + "|" + orderTimeUtc(order);
  }

  function syncTimeLabels(card, order, serverTimeUtc) {
    const key = timeKey(order, serverTimeUtc);
    if (cardTimes.get(card) === key) return false;
    const elapsed = formatElapsed(serverTimeUtc, orderTimeUtc(order));
    const received = (card.getAttribute("data-live-layout") === "list" ? "" : " ") + formatReceived(orderTimeUtc(order), serverTimeUtc);
    let changed = false;
    const elapsedEl = card.querySelector("[data-elapsed]");
    if (elapsedEl && elapsedEl.textContent !== elapsed) {
      elapsedEl.textContent = elapsed;
      changed = true;
    }
    const receivedEl = card.querySelector("[data-received]");
    if (receivedEl && receivedEl.textContent !== received) {
      receivedEl.textContent = received;
      changed = true;
    }
    markReceivedDay(card.querySelector("[data-received-row]"), orderTimeUtc(order), serverTimeUtc);
    syncListTimeLabel(card, order);
    syncPreOrderBadge(card, order, serverTimeUtc);
    cardTimes.set(card, key);
    return changed;
  }

  function updateCard(card, order, serverTimeUtc) {
    const signature = api.orderContentSignature(order);
    if (card.getAttribute("data-live-signature") === signature) {
      syncTimeLabels(card, order, serverTimeUtc);
      return false;
    }
    const statusChanged = card.getAttribute("data-order-status") !== (order.status || "");
    const muted = order.status === "Delivered" || order.status === "Cancelled" || order.status === "Failed";
    card.classList.toggle("orders-card--muted", muted);
    card.setAttribute("data-order-status", order.status || "");
    card.setAttribute("data-received-at", order.receivedAtUtc || "");
    const image = card.querySelector("img");
    if (image && image.className.indexOf("platform-badge") < 0) {
      image.src = api.demoImageUrl(order);
      image.alt = (order.items && order.items[0] && order.items[0].productName)
        || (card.getAttribute("data-live-layout") === "board" ? "" : (order.customerName || ""));
    }
    const status = card.querySelector("[data-status-badge]");
    if (status) {
      status.className = statusClass(order.status);
      status.textContent = statusLabel(order.status);
      if (status.title) status.title = status.textContent;
    }
    const codeHost = card.querySelector(".wasla-live-screen-card__code");
    const mainCode = codeHost ? codeHost.firstElementChild : null;
    syncCodes(codeHost, mainCode, order, card.querySelector("[data-codes-host]"));
    if (mainCode && card.getAttribute("data-live-layout") === "board") mainCode.title = api.orderCodes(order).line;
    syncFulfillmentBadge(card.querySelector("[data-fulfillment-host]") || card.querySelector(".orders-card-platform"), order);
    syncPreOrderBadge(card, order, serverTimeUtc);
    if (card.getAttribute("data-live-layout") === "list") {
      syncListCustomer(card, order);
      syncListOrderNote(card.querySelector(".wasla-live-list-row__content"), order);
      syncListDetails(card, order);
      const fresh = card.querySelector("[data-new-badge]");
      if (fresh) fresh.hidden = order.status === "New";
    } else if (card.getAttribute("data-live-layout") === "board") {
      const customer = card.querySelector(".orders-card-customer");
      if (customer) customer.remove();
      syncBoardOrderNote(card, order);
    }
    const items = card.querySelector(".wasla-live-screen-card__items");
    const itemsSignature = JSON.stringify(cardLines(order));
    if (items && cardItems.get(card) !== itemsSignature) {
      fillItems(items, cardLines(order));
      cardItems.set(card, itemsSignature);
    }
    setText(
      card.querySelector("[data-total]"),
      card.getAttribute("data-live-layout") === "list"
        ? formatListMoney(order.totalAmount)
        : (" " + formatMoney(order.totalAmount)));
    setText(card.querySelector("[data-received]"), (card.getAttribute("data-live-layout") === "list" ? "" : " ") + formatReceived(orderTimeUtc(order), serverTimeUtc));
    setText(card.querySelector("[data-elapsed]"), formatElapsed(serverTimeUtc, orderTimeUtc(order)));
    markReceivedDay(card.querySelector("[data-received-row]"), orderTimeUtc(order), serverTimeUtc);
    syncListTimeLabel(card, order);
    const actions = card.querySelector("[data-order-actions]");
    const noticeChanged = !!actions
      && ((actions.getAttribute("data-auto-approve-unconfirmed") === "true") !== isAutoApproveUnconfirmed(order)
        || (actions.getAttribute("data-reported-steps") || "") !== api.reportedSteps(order));
    if (statusChanged || noticeChanged) {
      if (actions) fillActions(actions, order);
    } else {
      // The confirmation dialog reads the order's codes and total from its buttons.
      card.querySelectorAll("[data-order-total]").forEach(function (button) {
        setDialogOrder(button, order);
      });
    }
    card.setAttribute("data-live-signature", signature);
    cardTimes.set(card, timeKey(order, serverTimeUtc));
    return true;
  }

  const boardColumns = [
    { key: "new", label: "statusNew" },
    { key: "preparing", label: "statusPreparing" },
    { key: "ready", label: "statusReadyForPickup" },
    { key: "on-the-way", label: "statusOnTheWay" },
    { key: "completed", label: "boardCompleted" }
  ];

  function columnKey(status) {
    if (status === "New") return "new";
    if (status === "Preparing") return "preparing";
    if (status === "ReadyForPickup") return "ready";
    if (status === "OnTheWay") return "on-the-way";
    // The endpoint currently returns Delivered as its only terminal status.
    // If that contract expands, retain the actual status rather than dropping orders.
    return "completed";
  }

  function groupRank(status) {
    const key = columnKey(status);
    if (key === "new") return 0;
    if (key === "preparing") return 1;
    if (key === "ready") return 2;
    if (key === "on-the-way") return 3;
    return 4;
  }

  // Newest order time first within a visual group (WAS-125), then the immutable id.
  // Actual status must not reshuffle a group (Completed holds more than one).
  function comparePresentation(a, b) {
    const group = groupRank(a.status) - groupRank(b.status);
    if (group) return group;
    const timeA = Date.parse(orderTimeUtc(a));
    const timeB = Date.parse(orderTimeUtc(b));
    const validA = timeA === timeA;
    const validB = timeB === timeB;
    if (validA && validB && timeA !== timeB) return timeB - timeA;
    if (validA !== validB) return validA ? -1 : 1;
    const idA = String(a.id);
    const idB = String(b.id);
    if (idA < idB) return -1;
    if (idA > idB) return 1;
    return 0;
  }

  function presentationOrders(orders) {
    return orders.slice().sort(comparePresentation);
  }

  function createGroupedLayout(mode) {
    const board = mode === "board";
    const focus = mode === "focus";
    const root = document.createElement("div");
    root.className = board ? "wasla-live-board" : (focus ? "wasla-live-focus__groups" : "wasla-live-groups");
    const prefix = board ? "live-board-" : (focus ? "live-focus-" : "live-list-");
    // Board (3+2): New, Preparing and Ready are the three working columns; On the way and Completed are summaries on
    // the side, each with its own heading and count, opened and closed by the heading.
    const summaries = board ? document.createElement("div") : null;
    if (summaries) summaries.className = "wasla-live-board__summaries";
    boardColumns.forEach(function (spec) {
      const summary = focus || (board && SUMMARY_COLUMNS[spec.key]);
      const column = document.createElement("section");
      column.className = board
        ? "wasla-live-board__column" + (summary ? " wasla-live-board__summary" : "")
        : (focus ? "wasla-live-focus__group" : "wasla-live-group");
      column.setAttribute("data-board-column", spec.key);
      const heading = document.createElement("h2");
      heading.id = prefix + spec.key;
      heading.className = board ? "wasla-live-board__heading" : (focus ? "wasla-live-focus__heading" : "wasla-live-group__heading");
      column.setAttribute("aria-labelledby", heading.id);
      const title = document.createElement("span");
      title.className = board ? "wasla-live-board__title" : (focus ? "wasla-live-focus__title" : "");
      title.textContent = message(spec.label);
      const count = document.createElement("span");
      count.className = board ? "wasla-live-board__count" : (focus ? "wasla-live-focus__count" : "wasla-live-group__count");
      count.setAttribute("data-board-count", "");
      const list = document.createElement("div");
      list.className = board ? "wasla-live-board__orders" : (focus ? "wasla-live-focus__orders" : "wasla-live-group__orders");
      list.id = prefix + spec.key + "-orders";
      list.setAttribute("data-board-list", spec.key);
      list.setAttribute("role", "list");
      list.setAttribute("aria-labelledby", heading.id);
      if (summary) {
        const toggle = document.createElement("button");
        toggle.type = "button";
        toggle.className = board ? "wasla-live-board__toggle" : "wasla-live-focus__toggle";
        toggle.setAttribute("data-board-summary-toggle", spec.key);
        toggle.setAttribute("aria-controls", list.id);
        toggle.setAttribute("aria-expanded", String(!!readSummaryOpen()[spec.key]));
        const chevron = document.createElement("span");
        chevron.className = board ? "wasla-live-board__chevron bi bi-chevron-down" : "wasla-live-focus__chevron bi bi-chevron-right";
        chevron.setAttribute("aria-hidden", "true");
        toggle.appendChild(title);
        toggle.appendChild(count);
        toggle.appendChild(chevron);
        heading.appendChild(toggle);
      } else {
        heading.appendChild(title);
        heading.appendChild(count);
      }
      const empty = document.createElement("p");
      empty.className = board ? "wasla-live-board__empty" : (focus ? "wasla-live-focus__empty" : "wasla-live-group__empty");
      empty.setAttribute("data-board-empty", "");
      empty.textContent = message("boardEmpty");
      column.appendChild(heading);
      column.appendChild(list);
      column.appendChild(empty);
      (summary && summaries ? summaries : root).appendChild(column);
      if (summary) applySummaryState(column, spec.key);
    });
    if (summaries) root.appendChild(summaries);
    return root;
  }

  // A Board column, List group or Focus queue group renders at most a page of orders (newest first, as sorted), and
  // more pages on request. Every order stays one "Show more" away and the column says how many it shows; the column
  // and header counts still count every order. Thousands of rendered cards kept the page frozen for tens of seconds
  // (WAS-5); a restaurant-sized column stays below one page and looks as before.
  const GROUP_PAGE_SIZE = 100;
  const groupLimits = {};

  function groupPageSize() {
    const size = O.opts && O.opts.liveGroupPageSize;
    return typeof size === "number" && size > 0 ? size : GROUP_PAGE_SIZE;
  }

  function groupLimit(key) {
    return groupLimits[key] || groupPageSize();
  }

  // Orders that stay rendered beyond the page: the one holding keyboard focus, the Focus selection and the order whose
  // details are open, so neither focus nor an open dialog's return target is taken away by a poll.
  function pinnedOrderIds(focusedId) {
    const ids = new Set();
    if (focusedId) ids.add(String(focusedId));
    if (selectedOrderId) ids.add(String(selectedOrderId));
    const open = O.liveDetailModal && typeof O.liveDetailModal.getOpenOrderId === "function" ? O.liveDetailModal.getOpenOrderId() : null;
    if (open) ids.add(String(open));
    // An order about to be lost is among the oldest New ones, so a very long column would leave it behind "Show more".
    if (deadlines) deadlines.expiringIds().forEach(function (id) { ids.add(id); });
    return ids;
  }

  function createGroupPager() {
    return { shown: {}, totals: {} };
  }

  /** Counts the order in its group and says whether it is rendered. */
  function pageOrder(pager, key, order, pinned) {
    // The practice order is always rendered and, as in the column count, never counted (order training).
    if (order.isDemo) return true;
    pager.totals[key] = (pager.totals[key] || 0) + 1;
    const shown = pager.shown[key] || 0;
    if (shown >= groupLimit(key) && !pinned.has(String(order.id))) return false;
    pager.shown[key] = shown + 1;
    return true;
  }

  function formatCount(value) {
    return api.formatCount(value, culture());
  }

  function fillTemplate(template, values) {
    let text = String(template || "");
    values.forEach(function (value, index) { text = text.split("{" + index + "}").join(value); });
    return text;
  }

  function syncGroupMore(column, key, pager) {
    const shown = pager.shown[key] || 0;
    const total = pager.totals[key] || 0;
    let more = null;
    for (let i = 0; i < column.children.length; i++) {
      if (column.children[i].hasAttribute("data-live-more")) more = column.children[i];
    }
    if (total <= shown) {
      if (more) more.remove();
      return;
    }
    if (!more) {
      const list = column.querySelector("[data-board-list]");
      const statusId = (list && list.getAttribute("aria-labelledby") ? list.getAttribute("aria-labelledby") : "live-group-" + key) + "-more";
      more = document.createElement("div");
      more.className = "wasla-live-more";
      more.setAttribute("data-live-more", key);
      const status = document.createElement("p");
      status.className = "wasla-live-more__status";
      status.id = statusId;
      status.setAttribute("data-live-more-status", "");
      const button = document.createElement("button");
      button.type = "button";
      button.className = "btn btn-sm btn-outline-secondary wasla-live-more__button";
      button.setAttribute("data-live-show-more", key);
      button.setAttribute("aria-describedby", statusId);
      more.appendChild(status);
      more.appendChild(button);
      if (list && list.nextSibling) column.insertBefore(more, list.nextSibling);
      else column.appendChild(more);
    }
    const statusText = fillTemplate(message("groupShowing"), [formatCount(shown), formatCount(total)]);
    const buttonText = fillTemplate(message("groupShowMore"), [formatCount(Math.min(groupPageSize(), total - shown))]);
    const statusEl = more.querySelector("[data-live-more-status]");
    const buttonEl = more.querySelector("[data-live-show-more]");
    if (statusEl && statusEl.textContent !== statusText) statusEl.textContent = statusText;
    if (buttonEl && buttonEl.textContent !== buttonText) buttonEl.textContent = buttonText;
  }

  /** Renders the next page of a group from the snapshot on screen; no request is made. */
  function showMoreInGroup(key) {
    if (!renderedSnapshot || !boardColumns.some(function (spec) { return spec.key === key; })) return;
    const host = document.getElementById(hostId);
    const column = host ? host.querySelector('[data-board-column="' + key + '"]') : null;
    const list = column ? column.querySelector("[data-board-list]") : null;
    const before = list ? list.children.length : 0;
    groupLimits[key] = groupLimit(key) + groupPageSize();
    renderSnapshot(renderedSnapshot);
    // The button keeps focus while there is more; once everything is shown, focus moves to the first order it revealed.
    const button = column && column.querySelector("[data-live-show-more]");
    if (button || !list || !list.isConnected) return;
    const revealed = list.children[before];
    const target = revealed && (revealed.hasAttribute("data-focus-select") ? revealed
      : (revealed.querySelector("[data-order-action]") || revealed.querySelector("[data-order-detail]")));
    if (target && typeof target.focus === "function") target.focus({ preventScroll: false });
  }

  function currentLayout() {
    const view = O.liveView && O.liveView.getView();
    if (view === "list" || view === "focus") return view;
    return "board";
  }

  function isNarrow() {
    if (narrowMedia) return !!narrowMedia.matches;
    if (!global.matchMedia) return false;
    try {
      return !!global.matchMedia("(max-width: 767.98px)").matches;
    } catch (e) {
      return false;
    }
  }

  function findOrder(id) {
    const orders = renderedSnapshot && renderedSnapshot.orders ? renderedSnapshot.orders : [];
    for (let i = 0; i < orders.length; i++) {
      if (String(orders[i].id) === String(id)) return orders[i];
    }
    return null;
  }

  function detailNode() {
    const host = document.getElementById(hostId);
    return host ? host.querySelector("[data-focus-detail]") : null;
  }

  function productSummary(items) {
    const list = items || [];
    if (!list.length) return "";
    const max = 2;
    const parts = [];
    const count = Math.min(list.length, max);
    for (let i = 0; i < count; i++) {
      parts.push(String(list[i].quantity) + "× " + (list[i].productName || ""));
    }
    // The same "+N more" as the Board and List previews: no noun to inflect, the count in the page culture's digits.
    if (list.length > max) parts.push(fillTemplate(message("boardItemsHidden"), [formatCount(list.length - max)]));
    return parts.join(", ");
  }

  /** When the customer collects a pickup order ("Gel Al"), when the platform stated it. */
  function pickupTimeUtc(order) {
    if (!order || order.fulfillmentMode !== "CustomerPickup") return "";
    const requested = order.requestedTime;
    return requested && requested.kind === "CustomerPickup" ? requested.atUtc || "" : "";
  }

  function queueSignature(order) {
    const items = order.items || [];
    const itemPart = items.map(function (item) {
      return String(item.quantity) + "\u001f" + (item.productName || "");
    }).join("\u001e");
    return [order.status || "", api.orderCodes(order).line, order.platform || "", order.fulfillmentMode || "", api.preOrderSignature(order), pickupTimeUtc(order), itemPart].join("\u001d");
  }

  function createBrandedEmpty(kind) {
    const empty = document.createElement("div");
    empty.className = "wasla-live-empty";
    empty.setAttribute("data-live-empty", kind);
    empty.setAttribute("role", "status");
    const mark = document.createElement("div");
    mark.className = "wasla-live-empty__mark";
    mark.setAttribute("aria-hidden", "true");
    const title = document.createElement("h2");
    title.className = "wasla-live-empty__title";
    const description = document.createElement("p");
    description.className = "wasla-live-empty__text";
    if (kind === "selectOrder") {
      title.textContent = message("selectOrder");
      description.textContent = message("selectOrderDescription");
    } else if (kind === "practice") {
      title.textContent = message("noPracticeOrder");
      description.textContent = message("noPracticeOrderDescription");
    } else {
      title.textContent = message("noDisplayableOrders");
      description.textContent = message("noDisplayableOrdersDescription");
    }
    empty.appendChild(mark);
    empty.appendChild(title);
    empty.appendChild(description);
    return empty;
  }

  function removeLivePresentations(host) {
    const loading = host.querySelector("[data-live-loading]");
    if (loading) loading.remove();
    Array.from(host.querySelectorAll(".wasla-live-board")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".wasla-live-groups")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".wasla-live-focus")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".orders-card-grid")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".wasla-orders-empty")).forEach(function (el) { el.remove(); });
  }

  function hostEmpty(host) {
    const nodes = host.querySelectorAll(".wasla-live-empty");
    for (let i = 0; i < nodes.length; i++) {
      if (nodes[i].parentElement === host) return nodes[i];
    }
    return null;
  }

  function showAcceptedEmpty(host) {
    removeLivePresentations(host);
    // During order training the board holds only the practice order, so its empty state speaks of that order and never
    // says the restaurant has no orders (WAS-117).
    const kind = api.isIsolatedSnapshot(renderedSnapshot) ? "practice" : "none";
    const existing = hostEmpty(host);
    if (existing && existing.getAttribute("data-live-empty") === kind) return existing;
    if (existing) removeKeepingFocus(existing, host);
    const empty = createBrandedEmpty(kind);
    host.appendChild(empty);
    return empty;
  }

  /** Removes a host-level state; focus inside it (Try again) moves to the orders region instead of the page. */
  function removeKeepingFocus(node, host) {
    const hadFocus = typeof node.contains === "function" && node.contains(document.activeElement);
    node.remove();
    if (hadFocus && typeof host.focus === "function") host.focus({ preventScroll: true });
  }

  /**
   * The first snapshot could not be read (WAS-129). The coordinator keeps retrying with its backoff and Try again reads
   * at once; a signed-out page cannot recover by reading, so it offers a link that reloads it (and so leads to sign-in).
   * One state at a time, written only when its kind changes, so a repeated failure is not announced again. The next
   * accepted snapshot replaces it like any host-level empty state.
   */
  function showLoadError(host, kind) {
    const existing = hostEmpty(host);
    if (existing && existing.getAttribute("data-live-load-error") === kind) {
      const busy = existing.querySelector("[data-live-retry]");
      if (busy) busy.removeAttribute("aria-busy");
      return existing;
    }
    const loading = host.querySelector("[data-live-loading]");
    if (loading) loading.remove();
    const state = document.createElement("div");
    state.className = "wasla-live-empty wasla-live-load-error";
    state.setAttribute("data-live-empty", "load-error");
    state.setAttribute("data-live-load-error", kind);
    state.setAttribute("role", "alert");
    const mark = document.createElement("div");
    mark.className = "wasla-live-empty__mark";
    mark.setAttribute("aria-hidden", "true");
    const title = document.createElement("h2");
    title.className = "wasla-live-empty__title";
    title.textContent = message("liveScreenLoadFailed");
    const description = document.createElement("p");
    description.className = "wasla-live-empty__text";
    description.textContent = message(kind === "session" ? "liveScreenSessionExpired" : "liveScreenLoadFailedDescription");
    let action;
    if (kind === "session") {
      action = document.createElement("a");
      action.setAttribute("data-live-reload", "");
      const location = global.location;
      action.href = location ? String(location.pathname || "") + String(location.search || "") : "";
      action.textContent = message("liveScreenReloadPage");
    } else {
      action = document.createElement("button");
      action.type = "button";
      action.setAttribute("data-live-retry", "");
      action.textContent = message("detailRetry");
    }
    action.className = "btn btn-outline-secondary wasla-live-empty__action";
    state.appendChild(mark);
    state.appendChild(title);
    state.appendChild(description);
    state.appendChild(action);
    const hadFocus = !!existing && typeof existing.contains === "function" && existing.contains(document.activeElement);
    if (existing) existing.remove();
    host.appendChild(state);
    if (hadFocus) action.focus();
    return state;
  }

  /** Try again on the first-load error: reads at once (coalesced with a read already under way). */
  function retryFirstLoad(button) {
    if (button.getAttribute("aria-busy") === "true") return;
    button.setAttribute("aria-busy", "true");
    const done = function () {
      if (button.isConnected !== false) button.removeAttribute("aria-busy");
    };
    Promise.resolve(ensureCoordinator().requestRefresh()).then(done, done);
  }

  function createFocusShell() {
    const root = document.createElement("div");
    root.className = "wasla-live-focus";
    const queue = document.createElement("div");
    queue.className = "wasla-live-focus__queue";
    const queueHeading = document.createElement("h2");
    queueHeading.id = "ordersLiveFocusQueueHeading";
    queueHeading.className = "visually-hidden";
    queueHeading.textContent = message("focusQueue");
    queue.setAttribute("role", "region");
    queue.setAttribute("aria-labelledby", queueHeading.id);
    queue.appendChild(queueHeading);
    queue.appendChild(createGroupedLayout("focus"));
    const panel = document.createElement("div");
    panel.className = "wasla-live-focus__panel";
    const panelHeading = document.createElement("h2");
    panelHeading.id = "ordersLiveFocusPanelHeading";
    panelHeading.className = "visually-hidden";
    panelHeading.textContent = message("viewDetails");
    panel.setAttribute("role", "region");
    panel.setAttribute("aria-labelledby", panelHeading.id);
    const back = document.createElement("button");
    back.className = "wasla-live-focus__back";
    back.setAttribute("type", "button");
    back.setAttribute("data-focus-back", "");
    const backIcon = document.createElement("span");
    backIcon.className = "wasla-live-focus__back-icon bi bi-chevron-left";
    backIcon.setAttribute("aria-hidden", "true");
    const backText = document.createElement("span");
    backText.textContent = message("backToQueue");
    back.appendChild(backIcon);
    back.appendChild(backText);
    const detail = document.createElement("div");
    detail.id = "ordersLiveFocusDetail";
    detail.className = "wasla-live-focus__detail";
    detail.setAttribute("data-focus-detail", "");
    panel.appendChild(panelHeading);
    panel.appendChild(back);
    panel.appendChild(detail);
    root.appendChild(queue);
    root.appendChild(panel);
    return root;
  }

  /** A queue line shows the restaurant's number alone: the platform's codes are in its tooltip and read aloud. */
  function syncEntryCodes(host, main, order, codesHost) {
    syncCodes(host, main, order, codesHost);
    host.title = api.orderCodes(order).line;
  }

  /** "Pre-order · 19:30" and "Pickup · 14:45" under a queue line; a pre-order's pickup does not repeat the time. */
  function syncEntryExtra(entry, order, serverTimeUtc) {
    syncPreOrderBadge(entry, order, serverTimeUtc);
    const host = entry.querySelector("[data-pickup-host]");
    if (!host) return;
    syncFulfillmentBadge(host, order, false);
    const badge = host.querySelector("[data-fulfillment-badge]");
    const atUtc = badge && !api.preOrderSignature(order) ? pickupTimeUtc(order) : "";
    let time = host.querySelector("[data-pickup-line-time]");
    if (!atUtc) {
      if (time) time.remove();
      return;
    }
    if (!time) {
      time = document.createElement("bdi");
      time.className = "wasla-live-focus-entry__pickup-time";
      time.setAttribute("data-pickup-line-time", "");
      host.appendChild(time);
    }
    setText(time, formatReceived(atUtc, serverTimeUtc));
  }

  function createFocusEntry(order, serverTimeUtc) {
    const button = document.createElement("button");
    button.className = "wasla-live-focus-entry";
    button.setAttribute("type", "button");
    button.setAttribute("data-focus-select", "");
    button.setAttribute("data-order-id", String(order.id));
    button.setAttribute("data-order-status", order.status || "");
    button.setAttribute("data-received-at", order.receivedAtUtc || "");
    button.setAttribute("aria-pressed", "false");
    if (order.isDemo) button.setAttribute("data-wasla-demo", "true");

    const code = document.createElement("span");
    code.className = "wasla-live-focus-entry__code";
    const mainCode = document.createElement("span");
    mainCode.setAttribute("data-order-code", "");
    code.appendChild(mainCode);
    const codes = document.createElement("span");
    codes.className = "wasla-live-focus-entry__codes";
    codes.setAttribute("data-codes-host", "");
    syncEntryCodes(code, mainCode, order, codes);

    const platformHost = document.createElement("span");
    platformHost.className = "wasla-live-focus-entry__platform";
    platformHost.setAttribute("data-platform-host", "");
    platformHost.appendChild(createPlatformBadge(order.platform, order));
    const elapsed = document.createElement("span");
    elapsed.className = "wasla-live-focus-entry__elapsed";
    elapsed.setAttribute("data-elapsed", "");
    elapsed.setAttribute("data-tour", "live-timer");
    elapsed.textContent = entryTime(order, serverTimeUtc);

    const summary = document.createElement("span");
    summary.className = "wasla-live-focus-entry__summary";
    summary.setAttribute("data-product-summary", "");
    summary.textContent = productSummary(order.items);
    summary.title = summary.textContent;

    // A line of its own, only for a pre-order or a customer pickup.
    const extra = document.createElement("span");
    extra.className = "wasla-live-focus-entry__extra";
    const preOrderHost = document.createElement("span");
    preOrderHost.className = "wasla-live-focus-entry__preorder";
    preOrderHost.setAttribute("data-preorder-host", "");
    const pickupHost = document.createElement("span");
    pickupHost.className = "wasla-live-focus-entry__pickup";
    pickupHost.setAttribute("data-pickup-host", "");
    extra.appendChild(preOrderHost);
    extra.appendChild(pickupHost);

    // The group's heading, line and colour say the status; the words stay for a screen reader.
    const status = document.createElement("span");
    status.className = "visually-hidden";
    status.setAttribute("data-status-badge", "");
    status.textContent = statusLabel(order.status);

    button.appendChild(code);
    button.appendChild(codes);
    button.appendChild(platformHost);
    button.appendChild(elapsed);
    button.appendChild(summary);
    button.appendChild(extra);
    button.appendChild(status);
    syncEntryExtra(button, order, serverTimeUtc);
    button.setAttribute("data-live-signature", queueSignature(order));
    button.setAttribute("data-platform", order.platform || "");
    return button;
  }

  function updateFocusEntry(entry, order, serverTimeUtc) {
    const signature = queueSignature(order);
    const elapsed = entryTime(order, serverTimeUtc);
    syncEntryExtra(entry, order, serverTimeUtc);
    if (entry.getAttribute("data-live-signature") === signature) {
      const elapsedEl = entry.querySelector("[data-elapsed]");
      if (elapsedEl && elapsedEl.textContent !== elapsed) {
        elapsedEl.textContent = elapsed;
        return "time";
      }
      return "same";
    }
    entry.setAttribute("data-order-status", order.status || "");
    entry.setAttribute("data-received-at", order.receivedAtUtc || "");
    const code = entry.querySelector("[data-order-code]");
    if (code) syncEntryCodes(code.parentElement, code, order, entry.querySelector("[data-codes-host]"));
    const status = entry.querySelector("[data-status-badge]");
    if (status) status.textContent = statusLabel(order.status);
    if (entry.getAttribute("data-platform") !== (order.platform || "")) {
      const platformHost = entry.querySelector("[data-platform-host]");
      if (platformHost) {
        while (platformHost.firstChild) platformHost.removeChild(platformHost.firstChild);
        platformHost.appendChild(createPlatformBadge(order.platform, order));
      }
      entry.setAttribute("data-platform", order.platform || "");
    }
    const summary = entry.querySelector("[data-product-summary]");
    const summaryText = productSummary(order.items);
    if (summary && summary.textContent !== summaryText) {
      summary.textContent = summaryText;
      summary.title = summaryText;
    }
    const elapsedEl = entry.querySelector("[data-elapsed]");
    if (elapsedEl) elapsedEl.textContent = elapsed;
    entry.setAttribute("data-live-signature", signature);
    return "changed";
  }

  function markPressed() {
    const host = document.getElementById(hostId);
    if (!host) return;
    const entries = host.querySelectorAll("[data-focus-select]");
    for (let i = 0; i < entries.length; i++) {
      const on = entries[i].getAttribute("data-order-id") === selectedOrderId;
      entries[i].setAttribute("aria-pressed", on ? "true" : "false");
      entries[i].classList.toggle("is-selected", on);
    }
  }

  function syncDetailElapsed(order, serverTimeUtc, root) {
    const detail = root || detailNode();
    if (!detail || typeof detail.querySelector !== "function") return;
    const panel = detail.querySelector(".wasla-live-detail");
    if (!panel || panel.getAttribute("data-order-id") !== String(order.id)) return;
    const elapsed = formatElapsed(serverTimeUtc, orderTimeUtc(order));
    const elapsedEl = panel.querySelector("[data-elapsed]");
    if (elapsedEl && elapsedEl.textContent !== elapsed) elapsedEl.textContent = elapsed;
    syncDeadlineLine(panel, panel.querySelector(".wasla-focus-order__head"), order);
    syncOpenCourier(panel, order, serverTimeUtc);
    if (typeof order.totalAmount === "number" && isFinite(order.totalAmount)) {
      const totalEl = panel.querySelector(".wasla-live-detail__grand dd");
      const total = formatMoney(order.totalAmount);
      if (totalEl && totalEl.textContent !== total) totalEl.textContent = total;
    }
  }

  function syncFocusOrderNote(root, order) {
    if (!root || !order || typeof root.querySelector !== "function") return;
    const panel = root.classList && root.classList.contains("wasla-live-detail")
      ? root
      : root.querySelector(".wasla-live-detail");
    if (!panel) return;
    const id = String(order.id);
    const panelId = panel.getAttribute("data-order-id");
    if (panelId && panelId !== id) return;
    if (!panelId) panel.setAttribute("data-order-id", id);
    const note = orderNoteText(order);
    const info = panel.querySelector("[data-focus-info]");
    let block = panel.querySelector("[data-order-note]");
    if (!note) {
      if (block) block.remove();
    } else {
      if (!block) {
        block = document.createElement("div");
        block.className = "wasla-live-focus-order-note";
        block.setAttribute("data-order-note", "");
        const label = document.createElement("span");
        label.className = "wasla-live-focus-order-note__label";
        label.textContent = message("orderNote");
        const text = document.createElement("p");
        text.className = "wasla-live-focus-order-note__text";
        text.setAttribute("data-order-note-text", "");
        block.appendChild(label);
        block.appendChild(text);
        (info || panel).appendChild(block);
      }
      const textEl = block.querySelector("[data-order-note-text]");
      if (textEl && textEl.textContent !== note) textEl.textContent = note;
    }
    // The soft area holds the pre-order, the pickup and the note: without any of them there is no area.
    if (info) {
      const empty = info.children.length === 0;
      if (info.hidden !== empty) info.hidden = empty;
    }
  }

  function syncFocusOrderNoteFromSnapshot() {
    if (currentLayout() !== "focus" || !selectedOrderId || !renderedSnapshot) return;
    const order = findOrder(selectedOrderId);
    if (!order) return;
    syncFocusOrderNote(detailNode(), order);
  }

  function syncFocusedDetailPresentation(order, serverTimeUtc, root) {
    syncDetailElapsed(order, serverTimeUtc, root);
    syncFocusOrderNote(root || detailNode(), order);
    try {
      if (O.table && typeof O.table.applyNewOrderVisualState === "function") {
        O.table.applyNewOrderVisualState();
      }
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("applyNewOrderVisualState", error);
    }
    try { syncOrderNoteAttention(); } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("orderNoteAttention", error);
    }
  }

  function showDetailMessage(key) {
    const detail = detailNode();
    if (!detail) return;
    const existing = detail.querySelector(".wasla-live-empty");
    if (existing && existing.getAttribute("data-live-empty") === key && !detail.querySelector("[data-order-action]")) return;
    while (detail.firstChild) detail.removeChild(detail.firstChild);
    detail.appendChild(createBrandedEmpty(key));
    detail.setAttribute("aria-busy", "false");
  }

  function prepareDetail(detail, replaceAll) {
    detail.setAttribute("aria-busy", "true");
    if (replaceAll) {
      while (detail.firstChild) detail.removeChild(detail.firstChild);
      const paragraph = document.createElement("p");
      paragraph.className = "text-muted small mb-0";
      paragraph.setAttribute("role", "status");
      paragraph.textContent = message("commonLoading");
      detail.appendChild(paragraph);
      return;
    }
    const actions = detail.querySelector(".wasla-live-detail__actions");
    if (actions) while (actions.firstChild) actions.removeChild(actions.firstChild);
  }

  function abandonDetail() {
    detailGeneration += 1;
    loadingOrderId = null;
    loadingSignature = null;
    loadedOrderId = null;
    loadedSignature = null;
    failedOrderId = null;
    failedSignature = null;
    detailStale = false;
    if (O.liveDetailModal && O.liveDetailModal.cancelPanel) O.liveDetailModal.cancelPanel("focus");
  }

  function ensureDetail(order, force) {
    const id = String(order.id);
    const signature = api.orderContentSignature(order);
    if (!force && !detailStale && loadedOrderId === id && loadedSignature === signature) return;
    if (!force && !detailStale && failedOrderId === id && failedSignature === signature) return;
    if (!force && !detailStale && loadingOrderId === id && loadingSignature === signature) return;
    const detail = detailNode();
    if (detail && order.isDemo) {
      abandonDetail();
      while (detail.firstChild) detail.removeChild(detail.firstChild);
      const card = createCard(order, renderedSnapshot.serverTimeUtc);
      card.classList.add("wasla-demo-focus-card");
      card.setAttribute("role", "group");
      detail.appendChild(card);
      detail.setAttribute("aria-busy", "false");
      loadedOrderId = id;
      loadedSignature = signature;
      return;
    }
    const loader = O.liveDetailModal && O.liveDetailModal.loadPanel;
    if (!detail || !loader) return;
    const replaceAll = loadedOrderId !== id || !detail.querySelector(".wasla-live-detail");
    prepareDetail(detail, replaceAll);
    const shownProducts = replaceAll ? null : detail.querySelector("[data-detail-scroll]");
    let scrolledTo = 0;
    if (shownProducts) {
      scrolledTo = shownProducts.scrollTop || 0;
      shownProducts.addEventListener("scroll", function () { scrolledTo = shownProducts.scrollTop; }, { passive: true });
    }
    const generation = ++detailGeneration;
    loadingOrderId = id;
    loadingSignature = signature;
    detailStale = false;
    Promise.resolve(loader(detail, id, "focus")).then(function (ok) {
      if (generation !== detailGeneration) return;
      if (loadingOrderId === id) {
        loadingOrderId = null;
        loadingSignature = null;
      }
      if (selectedOrderId === id) {
        if (ok) {
          loadedOrderId = id;
          loadedSignature = signature;
          failedOrderId = null;
          failedSignature = null;
          // The same order read again: its products stay where the operator scrolled them.
          const products = detail.querySelector("[data-detail-scroll]");
          if (products && scrolledTo) products.scrollTop = scrolledTo;
          const refreshed = findOrder(id);
          if (refreshed && renderedSnapshot) syncFocusedDetailPresentation(refreshed, renderedSnapshot.serverTimeUtc, detail);
        } else {
          loadedOrderId = null;
          loadedSignature = null;
          failedOrderId = id;
          failedSignature = signature;
        }
        detail.setAttribute("aria-busy", "false");
      }
    }, function () {
      if (generation !== detailGeneration) return;
      if (loadingOrderId === id) {
        loadingOrderId = null;
        loadingSignature = null;
      }
    });
  }

  function selectedEntry(host) {
    if (!host || !selectedOrderId) return null;
    const entries = host.querySelectorAll("[data-focus-select]");
    for (let i = 0; i < entries.length; i++) {
      if (entries[i].getAttribute("data-order-id") === selectedOrderId) return entries[i];
    }
    return null;
  }

  /**
   * What takes keyboard focus in the queue: the wanted line, or the heading button of its closed group; without one the
   * first line on the page.
   */
  function queueFocusTarget(host, wanted) {
    if (!host) return null;
    const closedToggle = function (entry) {
      const list = entry.closest ? entry.closest("[data-board-list]") : null;
      if (!list || !list.hidden) return null;
      return host.querySelector('[data-board-summary-toggle="' + list.getAttribute("data-board-list") + '"]');
    };
    if (wanted) return closedToggle(wanted) || wanted;
    const entries = host.querySelectorAll("[data-focus-select]");
    for (let i = 0; i < entries.length; i++) {
      if (!closedToggle(entries[i])) return entries[i];
    }
    return entries.length ? closedToggle(entries[0]) : host;
  }

  /** At once: Bootstrap makes page scrolling smooth, and the queue would slide back into place. */
  function scrollPage(top) {
    if (typeof global.scrollTo === "function") global.scrollTo({ left: 0, top: top, behavior: "instant" });
  }

  /**
   * On a phone the opened order takes the whole screen (wasla-live-screen.css hides the bar, the counters and the
   * queue): it opens at its top with focus on "Back to orders", and the queue comes back where it was.
   */
  function showNarrowDetail(host) {
    const root = host.querySelector(".wasla-live-focus");
    if (!root || root.classList.contains("wasla-live-focus--show-detail")) return;
    pageScrollTop = global.scrollY || 0;
    narrowDetail = true;
    root.classList.add("wasla-live-focus--show-detail");
    scrollPage(0);
    const detail = root.querySelector("[data-focus-detail]");
    if (detail) detail.scrollTop = 0;
    const back = root.querySelector("[data-focus-back]");
    if (back && typeof back.focus === "function") back.focus({ preventScroll: true });
  }

  function selectOrder(id, fromUser) {
    if (!id || !findOrder(id)) return;
    const next = String(id);
    const host = document.getElementById(hostId);
    const changed = selectedOrderId !== next;
    selectionDismissed = false;
    selectedOrderId = next;
    if (fromUser && host) {
      focusOpener = selectedEntry(host);
      const queue = host.querySelector(".wasla-live-focus__queue");
      if (queue) queueScrollTop = queue.scrollTop || 0;
      if (isNarrow()) showNarrowDetail(host);
    }
    const root = host && host.querySelector(".wasla-live-focus");
    if (root) root.classList.toggle("wasla-live-focus--show-detail", !!(narrowDetail && isNarrow()));
    markPressed();
    const order = findOrder(next);
    if (order && (changed || loadedOrderId !== next || detailStale)) {
      ensureDetail(order, changed);
      if (changed && O.table && typeof O.table.applyNewOrderVisualState === "function") {
        try { O.table.applyNewOrderVisualState(); } catch (error) {
          if (typeof O.debugWarn === "function") O.debugWarn("applyNewOrderVisualState", error);
        }
      }
    }
  }

  function showQueue() {
    narrowDetail = false;
    const host = document.getElementById(hostId);
    if (!host) return;
    const root = host.querySelector(".wasla-live-focus");
    if (root) root.classList.toggle("wasla-live-focus--show-detail", false);
    const queue = host.querySelector(".wasla-live-focus__queue");
    if (queue) queue.scrollTop = queueScrollTop;
    if (isNarrow()) scrollPage(pageScrollTop);
    const target = queueFocusTarget(host, (focusOpener && focusOpener.parentElement && focusOpener) || selectedEntry(host));
    if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
  }

  function retrySelectedDetail() {
    const order = selectedOrderId ? findOrder(selectedOrderId) : null;
    if (!order) return;
    detailStale = true;
    loadedSignature = null;
    ensureDetail(order, true);
  }

  function onOrderAction(ev) {
    if (!focusActive || !selectedOrderId) return;
    const changedId = ev && ev.detail ? ev.detail.orderId : null;
    if (changedId && String(changedId) !== String(selectedOrderId)) return;
    const order = findOrder(selectedOrderId);
    if (!order) return;
    detailStale = true;
    loadedSignature = null;
    ensureDetail(order, true);
  }

  function moveFocusOutOfHidden(root) {
    const active = document.activeElement;
    if (!active || active === document.body || !root.contains(active)) return;
    const panel = root.querySelector(".wasla-live-focus__panel");
    const back = root.querySelector("[data-focus-back]");
    const panelHidden = isNarrow() && !narrowDetail;
    const backHidden = !isNarrow();
    const stuck = (panelHidden && panel && panel.contains(active)) || (backHidden && active === back);
    if (!stuck) return;
    const host = document.getElementById(hostId);
    const target = queueFocusTarget(host, selectedEntry(host));
    if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
  }

  function reconcileNarrowFocus() {
    if (!focusActive) return;
    const host = document.getElementById(hostId);
    const root = host && host.querySelector(".wasla-live-focus");
    if (!root) return;
    root.classList.toggle("wasla-live-focus--show-detail", !!(narrowDetail && isNarrow()));
    moveFocusOutOfHidden(root);
  }

  function bindNarrowWatcher() {
    if (narrowMedia || !global.matchMedia) return;
    try {
      narrowMedia = global.matchMedia("(max-width: 767.98px)");
    } catch (e) {
      narrowMedia = null;
      return;
    }
    const onChange = function () { reconcileNarrowFocus(); };
    if (typeof narrowMedia.addEventListener === "function") narrowMedia.addEventListener("change", onChange);
    else if (typeof narrowMedia.addListener === "function") narrowMedia.addListener(onChange);
  }

  function renderFocusSnapshot(snapshot) {
    const host = document.getElementById(hostId);
    if (!host) return { added: 0, removed: 0, changed: 0, unchanged: 0, timeUpdates: 0, moved: 0 };
    const orders = presentationOrders(snapshot.orders || []);
    const serverTimeUtc = snapshot.serverTimeUtc;
    const entering = !focusActive;
    focusActive = true;
    const focused = document.activeElement === document.body && actionFocus ? actionFocus : document.activeElement;
    actionFocus = null;
    const focusedEntry = focused && focused.closest ? focused.closest("[data-focus-select]") : null;
    const focusedId = focusedEntry && focusedEntry.getAttribute("data-order-id");
    const loading = host.querySelector("[data-live-loading]");
    if (loading) loading.remove();
    Array.from(host.querySelectorAll(".wasla-live-board")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".wasla-live-groups")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".orders-card-grid")).forEach(function (el) { el.remove(); });

    if (!orders.length) {
      focusHadOrders = false;
      abandonDetail();
      selectedOrderId = null;
      selectionDismissed = false;
      showAcceptedEmpty(host);
      if (focusedId && document.activeElement !== focused) host.focus({ preventScroll: true });
      return finishRender({ added: 0, removed: 0, changed: 0, unchanged: 0, timeUpdates: 0, moved: 0 });
    }

    const hadOrders = focusHadOrders;
    focusHadOrders = true;
    const hostLevelEmpty = hostEmpty(host);
    if (hostLevelEmpty) removeKeepingFocus(hostLevelEmpty, host);
    const legacyEmpty = host.querySelector(".wasla-orders-empty");
    if (legacyEmpty) legacyEmpty.remove();
    let root = host.querySelector(".wasla-live-focus");
    if (!root) {
      root = createFocusShell();
      host.appendChild(root);
    }
    if (!selectedOrderId && !selectionDismissed && !isNarrow() && (entering || !hadOrders)) {
      selectedOrderId = String(orders[0].id);
    }
    root.classList.toggle("wasla-live-focus--show-detail", !!(narrowDetail && isNarrow()));

    const lists = {};
    const counts = {};
    const anchors = {};
    boardColumns.forEach(function (spec) {
      lists[spec.key] = root.querySelector('[data-board-list="' + spec.key + '"]');
      counts[spec.key] = 0;
    });
    const byId = new Map();
    Array.from(root.querySelectorAll("[data-focus-select]")).forEach(function (entry) {
      byId.set(entry.getAttribute("data-order-id"), entry);
    });
    const seen = new Set();
    let added = 0;
    let changed = 0;
    let unchanged = 0;
    let timeUpdates = 0;
    let moved = 0;
    const pager = createGroupPager();
    const pinned = pinnedOrderIds(focusedId);
    orders.forEach(function (order) {
      const id = String(order.id);
      const key = columnKey(order.status);
      counts[key] += order.isDemo ? 0 : 1;
      if (!pageOrder(pager, key, order, pinned)) return;
      seen.add(id);
      let entry = byId.get(id);
      if (!entry) {
        entry = createFocusEntry(order, serverTimeUtc);
        added += 1;
      } else {
        const result = updateFocusEntry(entry, order, serverTimeUtc);
        if (result === "changed") changed += 1;
        else if (result === "time") timeUpdates += 1;
        else unchanged += 1;
      }
      syncReceiptBadge(entry.querySelector("[data-platform-host]"), order, true);
      syncEntryDeadline(entry, order);
      const list = lists[key];
      const anchor = anchors[key];
      const expected = anchor ? anchor.nextElementSibling : list.firstElementChild;
      if (entry !== expected) {
        list.insertBefore(entry, expected);
        moved += 1;
      }
      anchors[key] = entry;
      byId.set(id, entry);
    });
    let removed = 0;
    byId.forEach(function (entry, id) {
      if (!seen.has(id)) {
        entry.remove();
        removed += 1;
      }
    });
    boardColumns.forEach(function (spec) {
      const column = root.querySelector('[data-board-column="' + spec.key + '"]');
      const count = column.querySelector("[data-board-count]");
      const text = String(counts[spec.key]);
      if (count.textContent !== text) count.textContent = text;
      var hasCard = !!column.querySelector("[data-order-id]");
      column.querySelector("[data-board-empty]").hidden = counts[spec.key] !== 0 || hasCard;
      syncGroupMore(column, spec.key, pager);
      if (column.querySelector("[data-board-summary-toggle]")) applySummaryState(column, spec.key);
    });
    markPressed();

    if (selectedOrderId && !seen.has(selectedOrderId)) {
      selectedOrderId = null;
      selectionDismissed = true;
      focusOpener = null;
      abandonDetail();
      showDetailMessage("selectOrder");
    } else if (!selectedOrderId) {
      showDetailMessage("selectOrder");
    } else {
      const order = findOrder(selectedOrderId);
      if (order) {
        ensureDetail(order, false);
        syncDetailElapsed(order, serverTimeUtc);
      }
    }

    if (focusedId && document.activeElement !== focused) {
      const panel = root.querySelector(".wasla-live-focus__panel");
      const focusInPanel = panel && panel.contains(document.activeElement) && document.activeElement !== document.body;
      if (!focusInPanel) {
        const target = queueFocusTarget(host, seen.has(focusedId) ? byId.get(focusedId) : null);
        if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
      }
    }
    return finishRender({ added: added, removed: removed, changed: changed, unchanged: unchanged, timeUpdates: timeUpdates, moved: moved });
  }

  function renderSnapshot(snapshot) {
    const host = document.getElementById(hostId);
    if (!host) return { added: 0, removed: 0, changed: 0, unchanged: 0 };
    if (deadlines && snapshot !== renderedSnapshot) deadlines.take(snapshot);
    renderedSnapshot = snapshot;
    const layout = currentLayout();
    if (layout === "focus") return renderFocusSnapshot(snapshot);
    if (focusActive) {
      abandonDetail();
      focusActive = false;
      narrowDetail = false;
    }
    const focusShell = host.querySelector(".wasla-live-focus");
    if (focusShell) focusShell.remove();
    const orders = presentationOrders(snapshot.orders || []);
    const serverTimeUtc = snapshot.serverTimeUtc;
    const focused = document.activeElement === document.body && actionFocus ? actionFocus : document.activeElement;
    actionFocus = null;
    const focusedCard = focused && focused.closest ? focused.closest(".wasla-live-screen-card, .wasla-live-summary-row") : null;
    const focusedId = focusedCard && focusedCard.getAttribute("data-order-id");
    if (!orders.length) {
      showAcceptedEmpty(host);
      if (focusedId && document.activeElement !== focused) host.focus({ preventScroll: true });
      return finishRender({ added: 0, removed: 0, changed: 0, unchanged: 0, timeUpdates: 0, moved: 0 });
    }
    const loading = host.querySelector("[data-live-loading]");
    if (loading) loading.remove();
    const hostLevelEmpty = hostEmpty(host);
    if (hostLevelEmpty) removeKeepingFocus(hostLevelEmpty, host);
    const legacyEmpty = host.querySelector(".wasla-orders-empty");
    if (legacyEmpty) legacyEmpty.remove();
    let grid = host.querySelector(layout === "board" ? ".wasla-live-board" : ".wasla-live-groups");
    if (!grid) {
      grid = createGroupedLayout(layout);
      host.appendChild(grid);
    }
    const cards = Array.from(host.querySelectorAll(".wasla-live-screen-card, .wasla-live-summary-row"));
    const lists = {};
    const counts = {};
    const anchors = {};
    boardColumns.forEach(function (spec) {
      lists[spec.key] = grid.querySelector('[data-board-list="' + spec.key + '"]');
      counts[spec.key] = 0;
    });
    const byId = new Map();
    cards.forEach(function (card) { byId.set(card.getAttribute("data-order-id"), card); });
    const seen = new Set();
    let added = 0;
    let changed = 0;
    let unchanged = 0;
    let timeUpdates = 0;
    let moved = 0;
    // On the Board, On the way and Completed list one line per order (the practice order keeps its card, with its
    // countdown, in every column).
    function entryLayout(order) {
      if (layout !== "board") return layout;
      return SUMMARY_COLUMNS[columnKey(order.status)] && !order.isDemo ? "board-summary" : "board";
    }
    function createEntry(order) {
      const kind = entryLayout(order);
      if (kind === "board") return createCard(order, serverTimeUtc);
      if (kind === "board-summary") return createSummaryRow(order, serverTimeUtc);
      return createListRow(order, serverTimeUtc);
    }
    const pager = createGroupPager();
    const pinned = pinnedOrderIds(focusedId);
    orders.forEach(function (order) {
      const id = String(order.id);
      const key = columnKey(order.status);
      counts[key] += order.isDemo ? 0 : 1;
      // Not rendered on this page of its group: an existing card is removed below like any order that left.
      if (!pageOrder(pager, key, order, pinned)) return;
      seen.add(id);
      let card = byId.get(id);
      const kind = entryLayout(order);
      if (!card) {
        card = createEntry(order);
        added += 1;
      } else if (card.getAttribute("data-live-layout") !== kind || !card.getAttribute("data-live-signature")) {
        const replacement = createEntry(order);
        card.replaceWith(replacement);
        card = replacement;
        changed += 1;
      } else if (card.getAttribute("data-live-signature") === api.orderContentSignature(order)) {
        if (syncTimeLabels(card, order, serverTimeUtc)) timeUpdates += 1;
        unchanged += 1;
      } else if (kind === "board-summary") {
        // A summary line holds no more than its identity: an order that changed gets a new line, which keeps the
        // keyboard focus the old one had.
        const hadFocus = !!(focused && card.contains(focused));
        const replacement = createEntry(order);
        card.replaceWith(replacement);
        card = replacement;
        if (hadFocus) {
          const target = replacement.querySelector("[data-order-detail]");
          if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
        }
        changed += 1;
      } else if (updateCard(card, order, serverTimeUtc)) {
        changed += 1;
      } else {
        unchanged += 1;
      }
      syncCardReceipt(card, order);
      syncCardDeadline(card, order);
      if (kind !== "board-summary") {
        syncCardCourier(card, order, serverTimeUtc);
        syncCardItemChange(card, order);
      }
      const list = lists[key];
      const anchor = anchors[key];
      const expected = anchor ? anchor.nextElementSibling : list.firstElementChild;
      if (card !== expected) {
        // Moving a row would start its details button's pulse again.
        const pulsing = kind === "list" && byId.get(id) === card ? card.querySelector(".is-pulsing") : null;
        if (pulsing) pulsing.classList.remove("is-pulsing");
        list.insertBefore(card, expected);
        moved += 1;
      }
      anchors[key] = card;
      byId.set(id, card);
    });
    let removed = 0;
    byId.forEach(function (card, id) {
      if (!seen.has(id)) {
        card.remove();
        removed += 1;
      }
    });
    Array.from(host.querySelectorAll(layout === "board" ? ".wasla-live-groups" : ".wasla-live-board")).forEach(function (el) { el.remove(); });
    Array.from(host.querySelectorAll(".orders-card-grid")).forEach(function (el) { el.remove(); });
    boardColumns.forEach(function (spec) {
      const column = grid.querySelector('[data-board-column="' + spec.key + '"]');
      const count = column.querySelector("[data-board-count]");
      const text = String(counts[spec.key]);
      if (count.textContent !== text) count.textContent = text;
      var hasCard = !!column.querySelector("[data-order-id]");
      column.querySelector("[data-board-empty]").hidden = counts[spec.key] !== 0 || hasCard;
      syncGroupMore(column, spec.key, pager);
      if (layout === "board") applySummaryState(column, spec.key);
    });
    // Reparenting or replacing an action button may blur it. Never steal focus
    // from a modal or a header control that was active when reconciliation began.
    if (focusedId && document.activeElement !== focused) {
      const card = seen.has(focusedId) ? byId.get(focusedId) : null;
      const target = card && (card.contains(focused) ? focused :
        card.querySelector("[data-order-action]") || card.querySelector("[data-order-detail]"));
      (target || host).focus({ preventScroll: true });
    }
    return finishRender({ added: added, removed: removed, changed: changed, unchanged: unchanged, timeUpdates: timeUpdates, moved: moved });
  }

  async function fetchSnapshot(signal) {
    const started = (global.performance && performance.now) ? performance.now() : Date.now();
    const response = await fetch(O.opts.liveDataUrl || "/orders/live-data", {
      headers: { "Accept": "application/json", "X-Requested-With": "XMLHttpRequest" },
      signal: signal,
      cache: "no-store"
    });
    const text = await response.text();
    const parseStarted = (global.performance && performance.now) ? performance.now() : Date.now();
    const classified = api.classifyResponse(response, text, JSON.parse);
    const parseMs = ((global.performance && performance.now) ? performance.now() : Date.now()) - parseStarted;
    if (classified.kind === "ok") {
      classified.payloadBytes = text.length;
      classified.parseMs = parseMs;
      classified.fetchMs = parseStarted - started;
    }
    return classified;
  }

  async function onAccepted(snapshot, meta) {
    const renderStarted = (global.performance && performance.now) ? performance.now() : Date.now();
    let diff;
    try {
      diff = renderSnapshot(snapshot);
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("renderSnapshot", error);
      return { accepted: false };
    }
    const renderMs = ((global.performance && performance.now) ? performance.now() : Date.now()) - renderStarted;
    lastTimings.payloadBytes = meta.payloadBytes || 0;
    lastTimings.parseMs = meta.parseMs || 0;
    lastTimings.renderMs = renderMs;
    lastTimings.orderCount = snapshot.orders.length;
    lastTimings.changedCards = diff.changed;
    lastTimings.addedCards = diff.added;
    lastTimings.removedCards = diff.removed;
    lastTimings.unchangedCards = diff.unchanged;
    lastTimings.timeUpdates = diff.timeUpdates || 0;
    lastTimings.movedCards = diff.moved || 0;
    setSummary(snapshot);
    touchUpdated();
    // Listeners such as order training, the automation and platform sync status and the practice-order countdown read
    // the accepted snapshot instead of scraping one view's DOM. Neither the automation or sync section nor the practice
    // order's countdown deadline takes part in new-order detection; serverTimeUtc lets the countdown measure the
    // server's deadline.
    document.dispatchEvent(new CustomEvent("wasla:live-rendered", {
      detail: {
        orders: snapshot.orders,
        printing: snapshot.printing || null,
        refunds: snapshot.refunds || null,
        training: snapshot.training || null,
        automation: snapshot.automation || null,
        sync: snapshot.sync || null,
        serverTimeUtc: snapshot.serverTimeUtc
      }
    }));
    try {
      if (deadlines) deadlines.settle(snapshot.serverTimeUtc, !meta.isBaseline && !!meta.newIds && meta.newIds.length > 0);
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("acceptDeadline", error);
    }
  }

  /** The new-order sound with the user's own settings; nothing when it is off. A blocked sound is orders-audio.js's. */
  async function playOrderSound() {
    const settings = O.state && O.state.notificationSettings;
    if (settings && settings.newOrderSoundEnabled && O.audio && typeof O.audio.playSoundNow === "function") {
      try {
        await O.audio.playSoundNow({
          newOrderSoundEnabled: true,
          newOrderSoundName: settings.newOrderSoundName,
          newOrderSoundRepeatCount: settings.newOrderSoundRepeatCount,
          newOrderSoundVolumePercent: settings.newOrderSoundVolumePercent != null
            ? settings.newOrderSoundVolumePercent
            : Math.round((settings.newOrderSoundVolume || 1) * 100),
          showBrowserNotification: settings.showBrowserNotification
        });
      } catch (error) {
        if (typeof O.debugWarn === "function") O.debugWarn("playSoundNow", error);
      }
    }
  }

  async function onNotify(snapshot, meta) {
    if (meta.isBaseline || !meta.newIds || !meta.newIds.length) return;

    try {
      // During isolated order training the new real order has no card on the practice board to highlight or show;
      // its sound and browser notification below are the same as outside training.
      if (!meta.isolated) {
        openGroupsOf(meta.newIds);
        if (O.table && typeof O.table.markOrdersAsRecentlyNew === "function") {
          O.table.markOrdersAsRecentlyNew(meta.newIds);
          O.table.applyNewOrderVisualState();
          O.table.scheduleNewOrderHighlightCleanup();
        }
        document.dispatchEvent(new CustomEvent("wasla:real-order-arrived", {
          detail: { orderId: String(meta.newIds[0]) }
        }));
      }

      await playOrderSound();
      if (O.audio && typeof O.audio.showBrowserNotificationIfAllowed === "function") {
        O.audio.showBrowserNotificationIfAllowed();
      }
    } catch (error) {
      if (typeof O.debugWarn === "function") O.debugWarn("liveNotification", error);
    }
  }

  function ensureCoordinator() {
    if (coordinator) return coordinator;
    coordinator = api.createRefreshCoordinator({
      intervalMs: O.opts.pollingIntervalMs || 10000,
      timeoutMs: O.opts.liveDataTimeoutMs || 15000,
      setTimeout: function (fn, ms) { return global.setTimeout(fn, ms); },
      clearTimeout: function (id) { global.clearTimeout(id); },
      createAbortController: function () { return new AbortController(); },
      fetchSnapshot: fetchSnapshot,
      onStatus: onStatus,
      onAccepted: onAccepted,
      onNotify: onNotify,
      initialKnownIds: api.readKnownOrderHandoff(sessionStore(), Date.now())
    });
    return coordinator;
  }

  function sessionStore() {
    try {
      return global.sessionStorage || null;
    } catch (e) {
      return null;
    }
  }

  // Order training's forms (start practice, complete, end) leave this page for the Live Screen again: hand the ids this
  // page already knows to that next page (see readKnownOrderHandoff). The page keeps running until the next one replaces
  // it and the server may already have ended training, so it reads nothing more: what it would announce now, the next
  // page announces once instead.
  function onTrainingFormSubmit(ev) {
    const form = ev && ev.target;
    if (!form || typeof form.matches !== "function" || !form.matches("form[data-guided-setup-form]")) return;
    if (!coordinator || ev.defaultPrevented) return;
    if (api.writeKnownOrderHandoff(sessionStore(), coordinator.knownIds(), Date.now())) coordinator.handOver();
  }

  /**
   * Sets the New cards' tones for the user's highlight colour on the orders host, for both themes; the default amber
   * (no colour chosen, or "yellow") leaves the stylesheet's own values. Saved custom colours are used as they are.
   */
  function applyNewOrderTones(settings) {
    api.applyNewOrderTone(document.getElementById(hostId), settings ? settings.newOrderHighlightColor : null);
  }

  if (global && typeof global.addEventListener === "function") {
    // A page that handed over and comes back from the back/forward cache is this tab's Live Screen again.
    global.addEventListener("pageshow", function (ev) {
      if (ev && ev.persisted && coordinator) coordinator.resume();
    });
  }

  if (typeof document.addEventListener === "function") {
    document.addEventListener("submit", onTrainingFormSubmit);
    document.addEventListener("wasla:order-action-completed", onOrderAction);
    // Delegated once: the "Show more" controls are rebuilt with their column, and Try again with the first-load error.
    document.addEventListener("click", function (ev) {
      const target = ev && ev.target;
      const retry = target && target.closest ? target.closest("[data-live-retry]") : null;
      if (retry && retry.closest("#" + hostId)) {
        retryFirstLoad(retry);
        return;
      }
      if (toast && toast.click(target)) return;
      const summary = target && target.closest ? target.closest("[data-board-summary-toggle]") : null;
      if (summary && summary.closest("#" + hostId)) {
        toggleSummary(summary.getAttribute("data-board-summary-toggle"));
        return;
      }
      const button = target && target.closest ? target.closest("[data-live-show-more]") : null;
      if (!button || !button.closest("#" + hostId)) return;
      showMoreInGroup(button.getAttribute("data-live-show-more"));
    });
    // The New cards' tint and the arrival effect take the user's highlight colour (notification settings).
    document.addEventListener("wasla:notification-settings-applied", function (ev) {
      applyNewOrderTones(ev && ev.detail ? ev.detail.settings : null);
    });
  }
  bindNarrowWatcher();
  applyNewOrderTones(O.state && O.state.notificationSettings);
  if (O.table) {
    O.table.onRowHighlightEnded = function (orderId) {
      try {
        beginOrderNoteAttention(orderId);
      } catch (error) {
        if (typeof O.debugWarn === "function") O.debugWarn("orderNoteAttention", error);
      }
    };
  }

  return {
    start: function () { return ensureCoordinator().start(); },
    beginMutation: function (origin) {
      if (origin && document.activeElement === origin) actionFocus = origin;
      return ensureCoordinator().beginMutation();
    },
    requestRefresh: function () { return ensureCoordinator().requestRefresh(); },
    setPollingIntervalMs: function (ms) { ensureCoordinator().setIntervalMs(ms); },
    pollingIntervalMs: function () { return coordinator ? coordinator.intervalMs() : null; },
    /**
     * The order's ChangeVersion in the snapshot on screen, or -1 when the order is not shown (not loaded yet, not on
     * the Live Screen, or hidden by order training). A live OrderChanged at or below it is already shown.
     */
    shownChangeVersion: function (orderId) {
      const snapshot = coordinator && coordinator.lastSnapshot();
      if (!snapshot || !Array.isArray(snapshot.orders)) return -1;
      const wanted = String(orderId || "").toLowerCase();
      for (let i = 0; i < snapshot.orders.length; i++) {
        const order = snapshot.orders[i];
        if (String(order.id).toLowerCase() === wanted) {
          return typeof order.changeVersion === "number" ? order.changeVersion : -1;
        }
      }
      return -1;
    },
    refreshView: function () {
      const snapshot = coordinator && coordinator.lastSnapshot();
      if (snapshot) renderSnapshot(snapshot);
    },
    selectOrder: selectOrder,
    goToOrder: goToOrder,
    closeAcceptToast: function () { if (toast) toast.close(); },
    showMoreInGroup: showMoreInGroup,
    showQueue: showQueue,
    retrySelectedDetail: retrySelectedDetail,
    getSelectedOrderId: function () { return selectedOrderId; },
    lastTimings: lastTimings,
    renderSnapshot: renderSnapshot,
    orderNoteAttentionState: orderNoteAttentionState,
    applyNewOrderTones: applyNewOrderTones,
    toggleSummary: toggleSummary
  };
}
