// The locale a page script gives to Intl. Numbers, amounts and times are written with Latin digits in every language, in
// Arabic too: "1,080.00" and "8:23 م" (owner's decision), as the server writes them (LatinNumbers.cs). A browser would
// write Arabic-Indic digits for ar-SA; for the other languages the addition changes nothing. Load before the scripts that use it.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaLocale = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /** "ar-SA" as "ar-SA-u-nu-latn"; Turkish without a culture. */
  function withLatinDigits(culture) {
    return (culture || "tr-TR") + "-u-nu-latn";
  }

  return { withLatinDigits: withLatinDigits };
});
