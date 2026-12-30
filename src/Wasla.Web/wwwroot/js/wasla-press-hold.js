// The browser makes a click only when the element that was pressed is still there at the end of the press. A part of the
// page that is replaced by a script waits for that end, or the press is lost (WAS-383, WAS-384).
//   const hold = WaslaPressHold.on(function () { return element; });  element: what is replaced, or null
//   await hold.ended();  resolves at once without a press on it
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaPressHold = api;
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  // Leaves room for the click, which follows the end of a touch a moment later.
  const CLICK_WAIT_MS = 100;
  // The end of a press can be missed: after this time it holds nothing back any more.
  const PRESS_LIMIT_MS = 5000;

  function on(container) {
    let press = null;

    function endIn(ms) {
      if (!press) {
        press = { ended: null, end: null, timer: 0 };
        press.ended = new Promise(function (resolve) { press.end = resolve; });
      }
      root.clearTimeout(press.timer);
      press.timer = root.setTimeout(function () {
        const over = press;
        press = null;
        over.end();
      }, ms);
    }

    function release() { if (press) endIn(CLICK_WAIT_MS); }

    root.document.addEventListener("pointerdown", function (event) {
      const element = container();
      if (event.button === 0 && element && element.contains(event.target)) endIn(PRESS_LIMIT_MS);
    }, true);
    root.document.addEventListener("pointerup", release, true);
    root.document.addEventListener("pointercancel", release, true);
    root.addEventListener("blur", release);

    return { ended: async function () { while (press) await press.ended; } };
  }

  return { on: on };
});
