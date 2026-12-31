// What a customer wrote about one product goes on after the product's name: "Tavuk Dürüm – Soğan olmasın". The server writes
// it for the details (_OrderItemTitle.cshtml, OrderItemNoteText); this writes the same behind a name the Live Screen draws.
// The look is .wasla-item-note in wasla-order-items.css. Load before orders-live-store.js.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.WaslaOrders) root.WaslaOrders.itemNote = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /**
   * The note as it is shown, "" when it says nothing. Several line breaks count as one, and a dash the customer began with is
   * left out, because one already stands before the note. "-1" keeps its sign.
   */
  function text(note) {
    return String(note == null ? "" : note).trim()
      .replace(/\s*[\r\n]\s*/g, "\n")
      .replace(/^(?:[-\u2010-\u2015\u2212]\s*)+(?=[^\s\d])/, "");
  }

  /** Puts the note behind the name in the element that holds it; label is the word a screen reader hears for the dash. */
  function append(name, note, label) {
    const shown = text(note);
    if (!shown) return;
    [["", " \u2013 "], ["visually-hidden", " " + label + ": "], ["wasla-item-note", shown]].forEach(function (part) {
      const span = document.createElement("span");
      if (part[0]) span.className = part[0];
      else span.setAttribute("aria-hidden", "true");
      span.textContent = part[1];
      name.appendChild(span);
    });
  }

  return { text: text, append: append };
});
