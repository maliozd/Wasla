// "Must the customer choose?" of an option group (_ChoiceRule.cshtml): two answers in plain words over the two numbers that are
// stored. The numbers stay the only thing that is sent, and they open for who wants to set them exactly.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) {
    root.WaslaChoiceRule = api;
    api.bind(root.document);
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /** What an answer makes of the numbers. "Yes" keeps a stored rule such as 2 to 3, and is exactly one where nothing was required. */
  function answer(must, min, max) {
    if (!must) return { min: 0, max: max };
    return min > 0 ? { min: min, max: max } : { min: 1, max: 1 };
  }

  /** The numbers in words; texts are the page's own. */
  function words(min, max, texts) {
    const one = min <= 1 && max === 1;
    return {
      yes: min === 0 || one ? texts.one : texts.some.replace("{0}", String(min)),
      count: min === 0 ? texts.upTo.replace("{0}", String(max))
        : min === max ? texts.exactly.replace("{0}", String(max))
          : texts.between.replace("{0}", String(min)).replace("{1}", String(max))
    };
  }

  function parts(rule) {
    return { min: rule.querySelector("[data-choice-min]"), max: rule.querySelector("[data-choice-max]"), numbers: rule.querySelector("details") };
  }

  function draw(rule) {
    const fields = parts(rule);
    const min = fields.min.valueAsNumber;
    const max = fields.max.valueAsNumber;
    // A number that is missing says nothing yet; the words stay as they are until it is typed.
    if (Number.isNaN(min) || Number.isNaN(max)) return;
    const text = words(min, max, JSON.parse(rule.getAttribute("data-choice-rule")));
    rule.querySelector("[data-choice-yes]").textContent = text.yes;
    rule.querySelector("[data-choice-count]").textContent = text.count;
    rule.querySelectorAll("[data-choice-answer]").forEach(function (input) { input.checked = (input.value === "yes") === (min > 0); });
  }

  /** Shows the question of every rule inside an element, also of one that was just added. Refused numbers stay open. */
  function show(element) {
    element.querySelectorAll("[data-choice-rule]").forEach(function (rule) {
      const fields = parts(rule);
      rule.querySelector("[data-choice-question]").hidden = false;
      fields.numbers.open = fields.min.getAttribute("aria-invalid") === "true" || !fields.min.value || !fields.max.value;
      draw(rule);
    });
  }

  function bind(doc) {
    doc.addEventListener("input", function (event) {
      const rule = event.target.closest("[data-choice-rule]");
      if (!rule) return;
      if (event.target.matches("[data-choice-answer]")) {
        const fields = parts(rule);
        const next = answer(event.target.value === "yes", fields.min.valueAsNumber || 0, fields.max.valueAsNumber || 1);
        fields.min.value = String(next.min);
        fields.max.value = String(next.max);
      }
      draw(rule);
    });
    // The browser cannot point at a number it refuses while the numbers are folded away.
    doc.addEventListener("invalid", function (event) {
      const rule = event.target.closest("[data-choice-rule]");
      if (rule) parts(rule).numbers.open = true;
    }, true);
    show(doc);
  }

  return { answer: answer, words: words, show: show, bind: bind };
});
