// The language list of the customer's pages (WAS-416). It opens without a script; this closes it again like any other menu.
(function () {
  "use strict";

  const list = document.querySelector("[data-languages]");
  if (!list) return;

  document.addEventListener("click", function (event) {
    if (!list.contains(event.target)) list.open = false;
  });
  list.addEventListener("keydown", function (event) {
    if (event.key !== "Escape" || !list.open) return;
    list.open = false;
    list.querySelector("summary").focus();
  });
})();
