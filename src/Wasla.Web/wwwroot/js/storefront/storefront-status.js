// The status page of an order (WAS-419). The order's key is in the address after "#", which the browser never sends; the
// script puts it in a header. It reads often while the restaurant has not answered, less often afterwards, and stops at
// the end. What the order looks like comes from the server as a piece of the page.
(function () {
  "use strict";

  const place = document.querySelector("[data-order-status-page]");
  if (!place) return;

  const LAST_KEY = "Wasla.order.last";
  const WAITING_MS = 5000;
  const LATER_MS = 15000;
  const content = place.querySelector("[data-content]");
  const problem = place.querySelector("[data-problem]");
  const announce = place.querySelector("[data-announce]");
  let timer = 0;
  let shown = "";
  let reading = false;
  let headline = "";

  function key() {
    const fromAddress = window.location.hash.slice(1);
    if (fromAddress) return fromAddress;
    try { return (JSON.parse(window.localStorage.getItem(LAST_KEY)) || {}).key || ""; } catch (_) { return ""; }
  }

  function say(message) {
    problem.textContent = message || "";
    problem.hidden = !message;
  }

  function next(delay) {
    window.clearTimeout(timer);
    if (delay) timer = window.setTimeout(read, delay);
  }

  async function read() {
    if (reading) return;
    const current = key();
    if (!current) { say(place.dataset.textNotFound); return; }

    reading = true;
    let delay = LATER_MS;
    try {
      const response = await fetch(place.dataset.url, { headers: { "X-Order-Key": current }, cache: "no-store" });
      if (response.status === 404) {
        content.textContent = "";
        say(place.dataset.textNotFound);
        delay = 0;
      } else if (!response.ok) {
        say(place.dataset.textNoAnswer);
      } else {
        const html = await response.text();
        say("");
        if (html !== shown) {
          shown = html;
          content.innerHTML = html;
          const title = content.querySelector("[data-state]");
          if (title.textContent !== headline) {
            headline = title.textContent;
            announce.textContent = headline;
            document.title = headline;
          }
        }
        const state = content.querySelector("[data-state]");
        delay = state.dataset.ended === "true" ? 0 : state.dataset.state === "New" ? WAITING_MS : LATER_MS;
      }
    } catch (_) {
      say(place.dataset.textNoAnswer);
    } finally {
      reading = false;
    }
    next(document.hidden ? 0 : delay);
  }

  document.addEventListener("visibilitychange", function () { if (!document.hidden) read(); });
  window.addEventListener("hashchange", function () { shown = ""; read(); });
  // The language links lead back here; the key after "#" goes along.
  document.querySelectorAll("[data-language]").forEach(function (link) {
    link.addEventListener("click", function () { link.hash = window.location.hash; });
  });
  read();
})();
