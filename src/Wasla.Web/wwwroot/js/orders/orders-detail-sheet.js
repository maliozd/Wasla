// The order in one column (_OrderDetailSheet.cshtml) inside something that opens over a list: the side window of the
// Orders list (orders-window.js) and the Live Screen's order dialog (orders-live-detail-modal.js). It keeps what the user
// had when a fresh read replaces the markup, and shows the order's history in the sheet's own place. Loading, opening and
// closing belong to its two users. Load after orders-detail-view.js.
(function (global) {
  "use strict";

  const O = global.WaslaOrders;
  if (!O || !O.detailView) return;

  const doc = global.document;
  const view = O.detailView;

  /**
   * content holds the sheet; read() reads it again; isCovered() says whether another dialog stands on top, which then has
   * the focus.
   */
  O.createDetailSheet = function (options) {
    const content = options.content;
    let kept = null; // what the user had in the details when a fresh read replaces them
    let orderPlace = null; // where the order was scrolled to while its history takes its place

    function scroller() {
      return content.querySelector("[data-od-scroll]");
    }

    // On a wide screen the sheet's middle scrolls, on a phone what holds the sheet.
    function placeNow() {
      return { middle: scroller() ? scroller().scrollTop : 0, around: content.parentElement.scrollTop };
    }

    function goTo(place) {
      if (scroller()) scroller().scrollTop = place.middle;
      content.parentElement.scrollTop = place.around;
    }

    function historyIsOpen() {
      const section = content.querySelector("[data-od-history]");
      return !!section && !section.hidden;
    }

    function showHistory(open) {
      const section = content.querySelector("[data-od-history]");
      const detail = content.querySelector("[data-od-detail]");
      if (!section || !detail) return;
      if (open && !detail.hidden) orderPlace = placeNow();
      section.hidden = !open;
      detail.hidden = open;
      if (open) content.parentElement.scrollTop = 0;
      else if (orderPlace) goTo(orderPlace);
    }

    function focusOn(selector) {
      const target = content.querySelector(selector);
      if (target) target.focus({ preventScroll: true });
    }

    function openHistory() {
      showHistory(true);
      focusOn("#orderSheetHistoryTitle");
      // The receipt moved on after the server rendered these entries.
      if (view.isReceiptStale()) options.read();
    }

    function closeHistory() {
      showHistory(false);
      focusOn("[data-od-history-open]");
    }

    return {
      historyIsOpen: historyIsOpen,
      closeHistory: closeHistory,

      /** Before the markup is replaced. byItself: by a read that followed no action (orders-detail-view.js). */
      keepPlace: function (byItself) {
        kept = scroller()
          ? {
            focus: options.isCovered() ? null : view.focusKey(doc.activeElement, content, byItself),
            place: placeNow(),
            // Behind an open history the order is hidden and tells no place of its own.
            orderPlace: orderPlace,
            history: historyIsOpen() ? view.historyFilter(content) : null
          }
          : null;
      },

      /** After it was replaced. Resolves the user's place; false for an order that has just been opened. */
      restorePlace: function (orderId) {
        // An open history follows its receipt; a closed one is read again when it opens.
        view.follow(content, function () { if (historyIsOpen()) options.read(); });
        // A notification that came while this read was under way was not for anything on screen.
        if (O.printStatus) O.printStatus.refresh(orderId);
        if (!kept) return false;
        if (kept.history) {
          showHistory(true);
          orderPlace = kept.orderPlace;
          view.setHistoryFilter(content, kept.history);
        }
        goTo(kept.place);
        view.restoreFocus(content, kept.focus, kept.history ? "#orderSheetHistoryTitle" : null);
        kept = null;
        return true;
      },

      /** The history's own buttons. Returns whether the click was for one. */
      handleClick: function (ev) {
        if (!ev.target.closest) return false;
        if (ev.target.closest("[data-od-history-open]")) openHistory();
        else if (ev.target.closest("[data-od-history-close]")) closeHistory();
        else return false;
        return true;
      },

      /** The sheet left the screen. */
      clear: function () {
        view.unfollow();
        kept = null;
        orderPlace = null;
        content.textContent = "";
      }
    };
  };
})(window);
