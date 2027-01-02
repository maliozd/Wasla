// The order page as its restaurant sees it beside the setup (WAS-410). The page works as for a customer, with a basket of this tab
// only, and "send" shows the status page a customer would see. Nothing leaves the page. setup-preview.js puts one page after the
// other into the frame; state() and apply() carry over what was pressed, and show the part that is being set up.
(function () {
  "use strict";

  const page = document.querySelector("[data-storefront]");
  const shown = document.querySelector("[data-preview]");
  const PICKUP = ["OffersPickup", "PickupAddress"];
  const DELIVERY = ["OffersDelivery", "DeliveryFee", "MinimumDeliveryAmount", "DeliveryAreas"];
  const PAYMENTS = { AcceptsCash: "cash", AcceptsCard: "card", TakesMealCards: "mealcard", MealCards: "mealcard" };
  const EXAMPLE_KEY = "Wasla.preview.example";
  let shop = null;

  /** Whether the basket was only opened to show the delivery step. It is kept beside the basket, which outlives the page. */
  function isExample() {
    return sessionStorage.getItem(EXAMPLE_KEY) !== null;
  }

  function setExample(value) {
    if (value) sessionStorage.setItem(EXAMPLE_KEY, "1"); else sessionStorage.removeItem(EXAMPLE_KEY);
  }

  /** A customer to look at, so that the form is not empty. */
  function fillExample() {
    const words = JSON.parse(shown.getAttribute("data-example"));
    Object.keys(words).forEach(function (name) {
      const field = shop.field(name);
      if (field && !field.value) field.value = words[name];
    });
    const area = shop.field("Area");
    if (area && !area.value && area.options && area.options.length > 1) area.selectedIndex = 1;
    // Delivery stands last and shows the most.
    const modes = document.querySelectorAll("[name='Mode']");
    if (modes.length && !document.querySelector("[name='Mode']:checked")) modes[modes.length - 1].checked = true;
  }

  /** The setup page opens the basket, not a person in it, so nothing in it has the focus. */
  function openCart() {
    shop.openCart();
    document.activeElement.blur();
  }

  /** The basket with the first product, as soon as there is one a customer can order. */
  function openBasket() {
    if (shop.isEmpty()) {
      const add = document.querySelector(".sf-product:not(.sf-product--pale) [data-product]");
      if (!add || !shop.addFirst(add.getAttribute("data-product"))) return false;
      setExample(true);
    }
    fillExample();
    openCart();
    return true;
  }

  function choose(name, value) {
    const input = document.querySelector("[name='" + name + "'][value='" + value + "']");
    if (!input) return null;
    input.checked = true;
    shop.redraw();
    return input.closest("fieldset") || input;
  }

  function scrollTo(element, block) {
    if (element) element.scrollIntoView({ block: block || "center" });
  }

  function state() {
    if (!shop) return null;
    const cart = document.getElementById("cartDialog");
    const product = document.getElementById("productDialog");
    return {
      top: window.scrollY, cart: cart.open ? cart.querySelector(".sf-dialog__body").scrollTop : null, product: product.open ? shop.openedProduct() : null,
      fields: shop.fields(), status: document.querySelector("[data-preview-status]") ? document.querySelector("[data-preview-status]").innerHTML : null
    };
  }

  /** hint: what the restaurant opened (moved) or typed in (field) on the setup page. */
  function apply(before, hint) {
    if (!shop) return;
    if (before) shop.setFields(before.fields);
    const step = hint && hint.step;
    if (hint && (hint.moved || hint.field)) {
      if (step === "Delivery") {
        // Without a press on the page the basket is there only to be looked at; it goes with the step.
        if (!openBasket()) { window.scrollTo(0, 0); return; }
        const way = PICKUP.includes(hint.field) ? choose("Mode", "pickup") : DELIVERY.includes(hint.field) ? choose("Mode", "delivery") : null;
        const payment = PAYMENTS[hint.field] ? choose("Payment", PAYMENTS[hint.field]) : null;
        const body = document.querySelector("#cartDialog .sf-dialog__body");
        if (hint.field === "DeliveryAreas") scrollTo(shop.field("Area"));
        else if (hint.field === "DeliveryFee" || hint.field === "MinimumDeliveryAmount") body.scrollTop = body.scrollHeight;
        else if (way || payment) scrollTo(payment || way);
        else body.scrollTop = before && before.cart !== null ? before.cart : 0;
        return;
      }
      if (isExample()) {
        shop.clear();
        setExample(false);
      }
      if (step === "Phone") { window.scrollTo(0, document.documentElement.scrollHeight); return; }
      const target = shown.getAttribute("data-target") || hint.saved;
      const row = target && document.getElementById("product-" + target);
      if (row) { window.scrollTo(0, before ? before.top : 0); scrollTo(row.closest("li"), "nearest"); return; }
      window.scrollTo(0, hint.moved ? 0 : before ? before.top : 0);
      return;
    }
    if (!before) return;
    window.scrollTo(0, before.top);
    if (before.status !== null) showStatus(before.status);
    else if (before.cart !== null) { openCart(); document.querySelector("#cartDialog .sf-dialog__body").scrollTop = before.cart; }
    else if (before.product) shop.openProduct(before.product);
  }

  function showStatus(html) {
    document.querySelectorAll("dialog[open]").forEach(function (dialog) { dialog.close(); });
    document.querySelectorAll("[data-preview-status]").forEach(function (old) { old.remove(); });
    page.classList.add("sf-has-status");
    const status = document.createElement("div");
    status.setAttribute("data-preview-status", "");
    status.innerHTML = html;
    page.append(status);
    page.classList.remove("sf-has-bar");
    window.scrollTo(0, 0);
  }

  /** The order as the page shows it goes to the panel, which answers with the customer's status page; it is stored nowhere. */
  async function order(body, lines, fee, token, address) {
    const response = await fetch(address, {
      method: "POST", headers: { "Content-Type": "application/json", "RequestVerificationToken": token, "X-Requested-With": "XMLHttpRequest" },
      body: JSON.stringify({ mode: body.mode, payment: body.payment, brand: body.brand, cashGiven: body.cashGiven, deliveryFee: fee, lines: lines })
    }).catch(function () { return null; });
    if (!response || !response.ok) return false;
    showStatus(await response.text());
    shop.clear();
    setExample(false);
    return true;
  }

  window.WaslaStorefrontPreview = { start: function (parts) { shop = parts; }, state: state, apply: apply, order: order };

  document.addEventListener("click", function (event) {
    if (event.target.closest("[data-preview-again]")) {
      document.querySelector("[data-preview-status]").remove();
      page.classList.remove("sf-has-status");
      shop.redraw();
      window.scrollTo(0, 0);
      return;
    }
    // The frame has no address of its own, so a link inside it would leave for the panel's page.
    const link = event.target.closest("a[href]");
    if (!link) return;
    event.preventDefault();
    const href = link.getAttribute("href");
    if (href.charAt(0) === "#") scrollTo(document.getElementById(href.slice(1)), "start");
    else if (/^https?:/.test(href)) window.open(href, "_blank", "noopener");
  });
})();
