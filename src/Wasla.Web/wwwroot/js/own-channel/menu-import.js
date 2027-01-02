// The pages that fill the own channel's menu (WAS-425, WAS-426): refuses a file that is too large before it is sent, and on the
// review page follows the answers: a question that is answered is ticked, the list shows it, and the last one closes the block. What is
// right is decided by the server; every page works without this script.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  function messages() {
    return root.waslaMenuImportMessages || {};
  }

  /** An amount as the server reads it: comma or point before at most two digits, no group separator. Null when it is none. */
  function amount(text) {
    const match = /^(\d{1,9})(?:[.,٫](\d{1,2}))?$/.exec(String(text).trim());
    return match ? Number(match[1] + "." + (match[2] || "0")) : null;
  }

  /** An amount as the page writes money; the pattern is the server's 1234.5. */
  function money(value, pattern) {
    const parts = /1(\D?)234(\D)50/.exec(pattern);
    if (!parts) return String(value);
    const digits = value.toFixed(2).split(".");
    return pattern.replace(parts[0], digits[0].replace(/\B(?=(\d{3})+$)/g, parts[1]) + parts[2] + digits[1]);
  }

  /** Whether a customer can follow "at least, at most" with this many options. */
  function choicesFit(min, max, options) {
    return /^\d+$/.test(min) && /^\d+$/.test(max) && Number(max) >= 1 && Number(min) <= Number(max) && Number(max) <= options;
  }

  /** Whether a picked file may be sent. No file is the browser's own "required" message. */
  function fileFits(size, maxBytes) {
    return !(maxBytes > 0 && size > maxBytes);
  }

  function bindUpload(form) {
    const input = form.querySelector("input[type='file']");
    const error = form.querySelector("[data-file-error]");
    const maxBytes = Number(form.getAttribute("data-max-bytes"));
    function check() {
      const file = input.files && input.files[0];
      const fits = !file || fileFits(file.size, maxBytes);
      error.textContent = fits ? "" : messages().tooLarge || "";
      error.hidden = fits;
      if (fits) input.removeAttribute("aria-invalid"); else input.setAttribute("aria-invalid", "true");
      return fits;
    }
    input.addEventListener("change", check);
    form.addEventListener("submit", function (event) {
      if (!check()) event.preventDefault();
    });
  }

  function bindReview(form) {
    const field = function (name) { return form.elements.namedItem(name); };
    const all = function (selector, within) { return Array.from((within || form).querySelectorAll(selector)); };
    const text = function (key, value) { return String(messages()[key] || "").replace("{0}", String(value)); };
    const isAdded = function (name) { const box = field(name); return !box || box.checked; };

    const block = form.querySelector("[data-questions]");
    const options = form.querySelector("[data-options]");
    const categories = all("[data-import-category]").map(function (section) { return { section: section, boxes: all("[data-import-add]", section) }; });
    const boxes = all("[data-import-add]");
    const mirrors = all("[data-mirror]:not([data-mirror=''])");
    const questions = all("[data-question]").map(function (element) {
      return { element: element, kind: element.getAttribute("data-question"), group: element.getAttribute("data-group") || null, products: (element.getAttribute("data-products") || "").split(" ").filter(Boolean) };
    });
    // Razor writes a data attribute without a value as an empty one, so only "true" means yes.
    const mark = function (element, name, on) { element.setAttribute(name, on ? "true" : ""); };
    const marked = function (element, name) { return element.getAttribute(name) === "true"; };
    let shown = Number(form.getAttribute("data-shown")) || questions.length;
    form.classList.add("is-live");

    function optionsOf(group) {
      const picks = form.querySelector("[data-pick-group='" + group + "']");
      return Number(picks.getAttribute("data-fixed")) + all("[data-pick-box='option']:checked", picks).length;
    }

    function fieldAnswered(input) {
      const option = input.closest("[data-option]");
      if (option && !isAdded(option.getAttribute("data-option"))) return true;
      const kind = input.getAttribute("data-answer");
      if (kind === "text") return input.value.trim().length > 0 && input.value.trim().length <= Number(input.getAttribute("data-max"));
      const value = amount(input.value);
      return value !== null && (kind === "extra" || value > 0);
    }

    function answered(question) {
      switch (question.kind) {
        case "ProductGroups":
        case "GroupEmpty":
          return false;
        case "GroupOptions":
          return optionsOf(question.group) > 0 && optionsOf(question.group) <= 50;
        case "GroupRule": {
          const chosen = question.element.querySelector("input[type='radio']:checked");
          if (!chosen || chosen.value !== "other") return !!chosen;
          const number = function (end) { return question.element.querySelector("[data-rule-number='" + end + "']").value.trim(); };
          return choicesFit(number("min"), number("max"), optionsOf(question.group));
        }
        default:
          return all("[data-answer]", question.element).every(fieldAnswered);
      }
    }

    /** Questions and their state. Closing waits for settle, so that nothing moves while somebody types. */
    function showQuestions(settle) {
      if (!block) return;
      let active = 0;
      const open = questions.filter(function (q) {
        const isActive = q.products.some(function (p) { return isAdded("p" + p + ".add"); }) && (q.group === null || isAdded("g" + q.group + ".add"));
        const done = isActive && answered(q);
        q.element.hidden = !isActive;
        mark(q.element, "data-open", isActive && !done);
        mark(q.element, "data-answered", done);
        if (isActive) active += 1;
        return isActive && !done;
      });
      // A long row of questions comes in parts: the next ones when these are answered.
      let waiting = 0;
      const visible = questions.filter(function (q) { return !q.element.hidden; });
      while (shown < visible.length && open.length > 0 && !visible.slice(0, shown).some(function (q) { return open.includes(q); })) shown += Number(form.getAttribute("data-shown"));
      visible.slice(shown).forEach(function (q) { q.element.hidden = true; waiting += 1; });
      const more = block.querySelector("[data-questions-more]");
      more.hidden = waiting === 0;
      more.textContent = text("more", waiting);

      block.hidden = active === 0;
      const title = open.length > 0 ? text("ask", open.length) : text("done");
      block.querySelector("[data-questions-title]").textContent = title;
      const status = form.querySelector("[data-import-status]");
      status.hidden = open.length === 0;
      status.textContent = title;
      const before = block.getAttribute("data-state");
      if (open.length > 0) {
        block.setAttribute("data-state", "open");
        block.open = true;
      } else if (settle && before === "open") {
        const hadFocus = block.contains(form.ownerDocument.activeElement);
        block.setAttribute("data-state", "done");
        block.open = false;
        if (hadFocus && active > 0) block.querySelector("summary").focus({ preventScroll: true });
      }
    }

    /** What is off sale, by name: what stays out and what was taken in. Only what an added product would offer counts. */
    function offSale() {
      const found = { out: [], added: [], boxes: [] };
      all("[data-pick-group]", options).forEach(function (picks) {
        if (marked(picks, "data-asked") || !picks.getAttribute("data-products").split(" ").some(function (p) { return isAdded("p" + p + ".add"); })) return;
        const group = picks.querySelector("[data-pick-box='group']");
        all("[data-off='true'] [data-pick-box]", picks).forEach(function (box) {
          if (box !== group && group && !group.checked) return;
          const name = box.closest("label").getAttribute("data-name");
          const names = box.checked ? found.added : found.out;
          if (!names.includes(name)) names.push(name);
          found.boxes.push(box);
        });
      });
      return found;
    }

    function showPicks() {
      if (!options) return;
      const list = options.querySelector("[data-picks]");
      const off = offSale();
      all("[data-pick-group]", options).forEach(function (picks) {
        const group = picks.querySelector("[data-pick-box='group']");
        all("[data-pick-box]", picks).forEach(function (box) {
          box.closest("label").hidden = !(off.boxes.includes(box) || (box !== group && marked(picks, "data-asked") && (!group || group.checked)));
        });
        picks.hidden = all("label", picks).every(function (label) { return label.hidden; });
      });
      if (all("[data-pick-group]", options).every(function (picks) { return picks.hidden; })) mark(list, "data-open", false);

      const line = options.querySelector("[data-off-sale]");
      const names = off.out.length > 0 ? off.out : off.added;
      const named = names.slice(0, 3).join(", ") + (names.length > 3 ? " " + text("andMore", names.length - 3) : "");
      line.hidden = names.length === 0;
      line.querySelector("[data-off-sale-text]").textContent = text(off.out.length > 0 ? "offSale" : "offSaleAdded", named);
      const button = line.querySelector("[data-off-sale-add]");
      button.textContent = messages()[off.out.length > 0 ? "addAnyway" : "undo"];
      button.hidden = marked(list, "data-open");
      all("[data-left-group]", options).forEach(function (left) { left.hidden = isAdded("g" + left.getAttribute("data-left-group") + ".add"); });
      all("[data-pick]:not([data-pick=''])").forEach(function (piece) { mark(piece, "data-out", !isAdded(piece.getAttribute("data-pick"))); });
    }

    /** One name needs no list: the press takes it in, or out again. With several the restaurant ticks the ones it wants. */
    function addOffSale() {
      const off = offSale();
      const several = new Set(off.out.concat(off.added)).size > 1;
      if (several) openPicks();
      else {
        off.boxes.forEach(function (box) { box.checked = off.out.length > 0; });
        show(true);
      }
    }

    function openPicks() {
      const list = options.querySelector("[data-picks]");
      mark(list, "data-open", true);
      show(true);
      list.focus();
    }

    function showCounts() {
      const added = boxes.filter(function (box) { return box.checked; }).length;
      form.querySelector("[data-import-approve]").textContent = text("approve", added);
      form.querySelector("[data-import-left-out]").textContent = added < boxes.length ? text("leftOut", boxes.length - added) : "";
      categories.forEach(function (c) { mark(c.section, "data-empty", c.boxes.length > 0 && c.boxes.every(function (box) { return !box.checked; })); });
    }

    /** The list shows what was typed. */
    function showTyped(input) {
      const name = input.name || input.getAttribute("data-mirror");
      const named = field(name);
      if (named && named !== input) named.value = input.value;
      mirrors.forEach(function (mirror) { if (mirror !== input && mirror.getAttribute("data-mirror") === name) mirror.value = input.value; });
      all("[data-show-name='" + name + "'], [data-show-category='" + name + "']").forEach(function (target) {
        target.textContent = input.value.trim() || text(target.hasAttribute("data-show-category") ? "noCategory" : "noName");
      });
      all("[data-show-price='" + name + "']").forEach(function (target) {
        const value = amount(input.value);
        mark(target, "data-missing", !(value > 0));
        target.textContent = value > 0 ? money(value, messages().money || "") : text("noPrice");
      });
    }

    function show(settle) {
      showPicks();
      showCounts();
      showQuestions(settle);
    }

    /** Takes something in or out. When its question goes with it, the focus goes on to the next one. */
    function toggle(name, add, from) {
      const box = field(name);
      box.checked = add;
      show(true);
      if (!from.getClientRects().length) focusNext(from.closest("[data-question]"));
    }

    function focusNext(question) {
      const places = questions.map(function (q) { return q.element; });
      const after = places.slice(places.indexOf(question) + 1).concat(places);
      const next = after.find(function (element) { return !element.hidden && marked(element, "data-open"); });
      const target = next ? next.querySelector("input:not([type='hidden']), textarea, a, button") : block.hidden ? form.querySelector("[data-import-approve]") : block.querySelector("summary");
      target.focus();
    }

    form.addEventListener("input", function (event) {
      const input = event.target;
      if (input.hasAttribute("data-rule-number")) input.closest("[data-rule]").querySelector("[value='other']").checked = true;
      if (input.matches("[data-answer], [data-item] input[type='text'], [data-import-rename]")) showTyped(input);
      if (input.closest("[data-question], [data-item]")) showQuestions(false);
    });
    // After a moment: a press on something else that ended the typing must still find it in its place.
    form.addEventListener("change", function () { root.setTimeout(function () { show(true); }, 200); });

    form.addEventListener("click", function (event) {
      const button = event.target.closest("button, a");
      if (!button) return;
      if (button.hasAttribute("data-toggle")) toggle(button.getAttribute("data-toggle"), !field(button.getAttribute("data-toggle")).checked, button);
      else if (button.hasAttribute("data-import-edit")) {
        const row = button.closest("[data-item]").querySelector("details");
        row.open = !row.open;
        if (row.open) row.querySelector("input, textarea").focus();
      } else if (button.hasAttribute("data-leave")) toggle(button.getAttribute("data-leave"), false, button);
      else if (button.hasAttribute("data-import-all")) {
        const category = categories.find(function (c) { return c.section.contains(button); });
        const add = category.boxes.every(function (box) { return !box.checked; });
        category.boxes.forEach(function (box) { box.checked = add; });
        show(true);
      } else if (button.hasAttribute("data-questions-more")) {
        const first = questions.filter(function (q) { return !q.element.hidden; }).length;
        shown = questions.length;
        showQuestions(false);
        focusNext(questions[first - 1].element);
      } else if (button.hasAttribute("data-show-options")) {
        event.preventDefault();
        openPicks();
        options.scrollIntoView({ block: "center" });
      } else if (button.hasAttribute("data-off-sale-add")) addOffSale();
      else if (button.hasAttribute("data-import-status")) block.open = true;
    });

    // Enter in the percentage changes the prices. In a question it goes on to the next one; elsewhere it only takes the value.
    form.addEventListener("keydown", function (event) {
      const input = event.target;
      if (event.key !== "Enter" || event.isComposing || !input.matches("input[type='text'], input[type='radio']")) return;
      event.preventDefault();
      if (input.hasAttribute("data-import-percent")) {
        form.querySelector("[data-import-percent-button]").click();
        return;
      }
      // In a new product or category Enter adds it.
      if (input.closest("[data-import-new]")) {
        input.closest("[data-import-new]").querySelector("[type='submit']").click();
        return;
      }
      show(true);
      const question = input.closest("[data-question]");
      if (question && !marked(question, "data-open") && block.open) focusNext(question);
    });
    show(true);
  }

  function bind(doc) {
    const upload = doc.querySelector("[data-import-upload]");
    if (upload) bindUpload(upload);
    const review = doc.querySelector("[data-import-review]");
    if (review) bindReview(review);
  }

  return { amount: amount, money: money, choicesFit: choicesFit, fileFits: fileFits, bind: bind };
});
