// Counts down the time left to answer a refund request (WAS-379) wherever _OrderRefundLeft is on the page, also in details
// that are read later. The server names the seconds left; the page only measures how long ago it first saw them, so the
// computer's own time of day never decides. The words come with the markup.
(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document && !root.WaslaRefundTime) {
    root.WaslaRefundTime = api;
    const clock = api.createClock({ document: root.document, now: function () { return Date.now(); },
      over: function (el) { el.dispatchEvent(new root.CustomEvent("wasla:refund-over", { bubbles: true })); } });
    root.setInterval(clock.tick, api.TICK_MS);
    root.document.addEventListener("visibilitychange", clock.tick);
    clock.tick();
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  const TICK_MS = 15000;

  /** Whole minutes that are certainly left; 1 in the last minute and 0 when the time is up (OrderRefundText.MinutesLeft). */
  function minutesLeft(ms) {
    return ms <= 0 ? 0 : Math.max(1, Math.floor(ms / 60000));
  }

  /** "3 sa 42 dk kaldı"; texts: hours ({0}, {1}), minutes ({0}) and none. */
  function leftText(minutes, texts) {
    if (minutes <= 0) return texts.none;
    if (minutes < 60) return texts.minutes.replace("{0}", String(minutes));
    return texts.hours.replace("{0}", String(Math.floor(minutes / 60))).replace("{1}", String(minutes % 60));
  }

  function createClock(options) {
    const seen = new WeakMap();

    function show(el) {
      if (!seen.has(el)) seen.set(el, options.now() + Number(el.getAttribute("data-refund-left")) * 1000);
      const left = seen.get(el) - options.now();
      if (!isFinite(left)) return;
      const text = el.querySelector("[data-refund-left-text]");
      const words = leftText(minutesLeft(left), {
        hours: el.getAttribute("data-text-hours"), minutes: el.getAttribute("data-text-minutes"), none: el.getAttribute("data-text-none")
      });
      if (text && text.textContent !== words) text.textContent = words;
      el.classList.toggle("is-late", left <= Number(el.getAttribute("data-refund-late")) * 1000);
      // Whoever shows more than the time reads the request again (orders-refund-answer.js); said until it is gone.
      if (left <= 0 && typeof options.over === "function") options.over(el);
    }

    return { tick: function () { options.document.querySelectorAll("[data-refund-left]").forEach(show); } };
  }

  return { TICK_MS: TICK_MS, minutesLeft: minutesLeft, leftText: leftText, createClock: createClock };
});
