// The pages that fill the own channel's menu (WAS-425, WAS-426): refuses a file that is too large before it is sent, and on the
// review page counts what is selected and selects a whole category. Every page works without it.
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

  /** A category's own box: on with all of its products, off with none, and in between with some. */
  function categoryState(chosen, all) {
    return { checked: all > 0 && chosen === all, indeterminate: chosen > 0 && chosen < all };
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
    const count = form.querySelector("[data-import-count]");
    const categories = Array.prototype.map.call(form.querySelectorAll("[data-import-category]"), function (section) {
      const label = section.querySelector("[data-import-all]");
      label.hidden = false;
      return { all: label.querySelector("input"), boxes: Array.from(section.querySelectorAll("[data-import-add]")) };
    });

    function show() {
      let selected = 0;
      categories.forEach(function (category) {
        const chosen = category.boxes.filter(function (box) { return box.checked; }).length;
        selected += chosen;
        Object.assign(category.all, categoryState(chosen, category.boxes.length));
      });
      if (count && messages().selected) count.textContent = messages().selected.replace("{0}", String(selected));
    }

    form.addEventListener("change", function (event) {
      const category = categories.find(function (c) { return c.all === event.target; });
      if (category) category.boxes.forEach(function (box) { box.checked = category.all.checked; });
      if (category || event.target.matches("[data-import-add]")) show();
    });

    // Enter in the percentage changes the prices; in any other field it only looks at the list again.
    const percent = form.querySelector("[data-import-percent]");
    if (percent) percent.addEventListener("keydown", function (event) {
      if (event.key !== "Enter" || event.isComposing) return;
      event.preventDefault();
      form.querySelector("[data-import-percent-button]").click();
    });
    show();
  }

  function bind(doc) {
    const upload = doc.querySelector("[data-import-upload]");
    if (upload) bindUpload(upload);
    const review = doc.querySelector("[data-import-review]");
    if (review) bindReview(review);
  }

  return { categoryState: categoryState, fileFits: fileFits, bind: bind };
});
