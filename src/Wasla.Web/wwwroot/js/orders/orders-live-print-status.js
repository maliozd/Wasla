// Live Screen header: receipt printing warning (WAS-340). Each Live Screen snapshot carries the server's reading of the
// tenant's receipt print jobs and Print Bridge devices (counts of waiting, stuck and failed receipts, and whether Print
// Bridge is seen); this script only shows it. The warning is hidden while nothing is wrong, and it clears on the first
// snapshot whose reading is clean. A snapshot without the section (the server could not read it) and a failed poll
// change nothing: the warning keeps what it showed. No request is sent and nothing is inferred.
(function (root, factory) {
  var api = factory(
    (root && root.WaslaLocale) || (typeof require === "function" ? require("../wasla-locale.js") : null));
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document && root.WaslaOrders && !root.WaslaLivePrintStatus) {
    root.WaslaLivePrintStatus = api;
    api.boot(root.document, root.WaslaOrders);
  }
})(typeof window !== "undefined" ? window : globalThis, function (locales) {
  "use strict";

  var STATUS_ID = "ordersLiveDisplayPrintStatus";
  var SEPARATOR = " · ";

  function count(value) {
    return typeof value === "number" && isFinite(value) && value > 0 ? Math.floor(value) : 0;
  }

  /**
   * The warning's parts, the most likely cause first: Print Bridge not seen, then failed, stuck and waiting receipts.
   * Each part has its own words, so the meaning never depends on color or icon. Counts are written by formatNumber (the
   * page's culture, like the Live Screen's other counts). One waiting receipt is named by its order's number, written as
   * on the cards, so a count is never read as an order number. Null when the section is missing or not an object (the page
   * then keeps what it showed); an empty list when nothing is wrong.
   */
  function parts(printing, message, formatNumber) {
    if (!printing || typeof printing !== "object" || Array.isArray(printing)) return null;
    var format = typeof formatNumber === "function" ? formatNumber : String;
    var withCount = function (key, value) { return String(message(key)).replace("{0}", format(value)); };
    var list = [];
    if (printing.printBridge === "NotSeen") list.push(message("printStatusPrintBridgeNotSeen"));
    var failed = count(printing.failedReceipts);
    if (failed) list.push(withCount("printStatusFailed", failed));
    var stuck = count(printing.stuckReceipts);
    if (stuck) list.push(withCount("printStatusStuck", stuck));
    var waiting = count(printing.waitingReceipts);
    var order = waiting === 1 ? count(printing.waitingOrderNumber) : 0;
    if (order) list.push(String(message("printStatusWaitingOrder")).replace("{0}", String(order)));
    else if (waiting) list.push(withCount("printStatusWaiting", waiting));
    return list;
  }

  /** A count in the page's culture, as the Live Screen's other counts; plain digits when the culture is unknown. */
  function numberFormatter(culture) {
    try {
      var format = new Intl.NumberFormat(locales.withLatinDigits(culture));
      return function (value) { return format.format(value); };
    } catch (e) {
      return String;
    }
  }

  /** Shows a snapshot's printing section. Returns false when the warning element is missing or the section is unusable. */
  function apply(doc, printing, message, formatNumber) {
    var el = doc.getElementById(STATUS_ID);
    if (!el) return false;
    var list = parts(printing, message, formatNumber);
    if (list === null) return false;

    var problem = list.length > 0;
    var state = problem ? "problem" : "ok";
    if (el.getAttribute("data-print-state") !== state) el.setAttribute("data-print-state", state);
    var text = el.querySelector("[data-print-status-text]");
    var words = list.join(SEPARATOR);
    // Only a real change is written, so the polite status region announces a change once, not on every poll.
    if (text && text.textContent !== words) text.textContent = words;
    var chip = el.querySelector("[data-print-status-chip]");
    if (chip && chip.hidden === problem) chip.hidden = !problem;
    return true;
  }

  function boot(doc, O) {
    var message = function (key) { return O.getMessage(key); };
    var formatNumber = numberFormatter(
      (O.opts && O.opts.displayCulture) || (doc.documentElement && doc.documentElement.lang) || "tr-TR");
    doc.addEventListener("wasla:live-rendered", function (event) {
      var detail = event && event.detail ? event.detail : null;
      if (!detail) return;
      apply(doc, detail.printing, message, formatNumber);
    });
  }

  return {
    parts: parts,
    numberFormatter: numberFormatter,
    apply: apply,
    boot: boot
  };
});
