// "What the customer will see" in the product form (WAS-427): the order page's own row in a frame, filled with what is typed.
// It only shows; the server reads and stores the form without it.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  /**
   * A typed amount as the order page writes it, or null when it is none. zero is that page's own way to write 0, so the
   * currency sign stands where the language puts it. Comma and point both mean decimals, as on the server.
   */
  function price(typed, zero, decimal, group) {
    const match = /^(\d{1,6})(?:[.,٫](\d{1,2}))?$/.exec(typed.replace("₺", "").trim());
    if (!match) return null;
    const whole = String(Number(match[1])).replace(/\B(?=(\d{3})+$)/g, group);
    return zero.replace("0" + decimal + "00", whole + decimal + (match[2] || "").padEnd(2, "0"));
  }

  function bind(doc) {
    const frame = doc.querySelector("[data-product-preview]");
    if (!frame) return;
    const settings = JSON.parse(frame.getAttribute("data-product-preview"));
    const form = frame.closest("form");
    const field = function (name) { return form.elements.namedItem(name); };
    let photo = null;
    let row = null;

    function draw() {
      if (!row) return;
      const name = field("Name").value.trim();
      row.name.textContent = name || settings.name;
      row.description.textContent = field("Description").value.trim();
      row.description.parentElement.hidden = !row.description.textContent;
      if (row.price) row.price.textContent = price(field("Price").value, settings.zero, settings.decimal, settings.group) || "–";
      // A row without a photo is laid out differently, so the picture is taken out and not hidden.
      if (photo) {
        row.photo.src = photo;
        if (!row.photo.isConnected) row.words.after(row.photo);
      } else {
        row.photo.remove();
      }
      const border = frame.offsetHeight - frame.clientHeight;
      frame.style.height = Math.ceil(row.list.getBoundingClientRect().height) + 2 * settings.edge + border + "px";
    }

    // Called at once and again when the frame has loaded, often for the same page: it can be read before its styles are here.
    // Its parts are looked up only once, because draw() may already have taken the picture out.
    function start() {
      const page = frame.contentDocument;
      if (!page || page.readyState === "loading") return;
      if (!row || row.page !== page) {
        const item = page.querySelector(".sf-product");
        if (!item) return;
        row = {
          page: page,
          list: item.parentElement,
          words: item.querySelector(".sf-product__words"),
          name: item.querySelector("h3 bdi"),
          description: item.querySelector(".sf-product__description bdi"),
          price: item.querySelector(".sf-product__foot span"),
          photo: item.querySelector(".sf-product__photo")
        };
        page.querySelector(".sf-main").style.paddingBlock = settings.edge + "px";
        row.photo.loading = "eager";
      }
      draw();
      // The typeface arrives after the page and can change where the lines break.
      page.fonts.ready.then(draw);
    }

    form.addEventListener("input", draw);
    form.addEventListener("productphoto", function (event) {
      photo = event.detail;
      draw();
    });
    root.addEventListener("resize", draw);
    frame.addEventListener("load", start);
    start();
  }

  return { price: price, bind: bind };
});
