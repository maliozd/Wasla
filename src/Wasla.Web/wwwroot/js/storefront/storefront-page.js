// The restaurant's own order page (WAS-416, WAS-418): choosing products, the cart and sending the order. The rules are in
// storefront-cart.js; the menu, the sentences and the addresses come from the page.
(function () {
  "use strict";

  const Cart = window.WaslaStorefrontCart;
  const page = document.querySelector("[data-storefront]");
  if (!page || !Cart) return;

  // The restaurant looks at its own page (storefront-preview.js): a basket of this tab only, and no order.
  const preview = window.WaslaStorefrontPreview || null;
  const CART_STORE = preview ? "sessionStorage" : "localStorage";
  const CART_KEY = preview ? "Wasla.preview.cart" : "Wasla.order.cart";
  const LAST_KEY = "Wasla.order.last";
  const DRAFT_KEY = "Wasla.order.draft";
  const LAST_LIFETIME_MS = 3 * 24 * 60 * 60 * 1000;

  const menu = JSON.parse(document.getElementById("storefrontMenu").textContent);
  const texts = JSON.parse(document.getElementById("storefrontTexts").textContent);
  const money = new Intl.NumberFormat(window.WaslaLocale.withLatinDigits(document.documentElement.lang), { style: "currency", currency: "TRY", currencyDisplay: "narrowSymbol" });

  const productDialog = document.getElementById("productDialog");
  const cartDialog = document.getElementById("cartDialog");
  const form = document.getElementById("orderForm");
  const bar = page.querySelector("[data-cart-bar]");
  const alertBox = form.querySelector("[data-order-alert]");
  const submitButton = form.querySelector("[type=submit]");

  let sending = false;
  let product = null;

  // --- Small helpers ---

  function text(key, values) {
    return Object.keys(values || {}).reduce(function (sentence, name) {
      return sentence.split("{" + name + "}").join(values[name]);
    }, texts[key] || "");
  }

  function price(kurus) {
    return money.format(kurus / 100);
  }

  /** Storage may be off (private browsing); the page then works without remembering. */
  function read(storage, key) {
    try { return JSON.parse(window[storage].getItem(key)); } catch (_) { return null; }
  }

  function write(storage, key, value) {
    try {
      if (value === null) window[storage].removeItem(key);
      else window[storage].setItem(key, JSON.stringify(value));
    } catch (_) { /* nothing to remember with */ }
  }

  function el(tag, className, content) {
    const element = document.createElement(tag);
    if (className) element.className = className;
    if (content !== undefined) element.textContent = content;
    return element;
  }

  function show(element, visible) {
    element.hidden = !visible;
  }

  function say(message) {
    alertBox.textContent = message || "";
    show(alertBox, !!message);
    if (message) alertBox.scrollIntoView({ block: "nearest" });
  }

  // --- Cart ---

  const restored = Cart.restore(menu, read(CART_STORE, CART_KEY), window.crypto);
  let cart = restored.cart;

  function saveCart() {
    write(CART_STORE, CART_KEY, cart.lines.length || cart.unsure ? cart : null);
  }

  function mode() {
    const chosen = form.querySelector("[name=Mode]:checked");
    return chosen ? chosen.value : "";
  }

  function drawCart() {
    const sums = Cart.totals(menu, cart, mode());
    const locked = cart.unsure || sending;
    const list = cartDialog.querySelector("[data-cart-lines]");
    const focused = document.activeElement && document.activeElement.getAttribute("data-step");

    list.textContent = "";
    cart.lines.forEach(function (line, index) {
      const item = Cart.findProduct(menu, line.productId);
      const row = el("li", "sf-line");
      const words = el("div", "sf-line__words");
      words.append(el("strong", "", item.name));
      const options = Cart.chosenOptions(item, line.optionIds).map(function (o) { return o.name; }).join(", ");
      if (options) words.append(el("span", "sf-line__options", options));
      if (line.note) words.append(el("span", "sf-line__options", line.note));

      const steps = el("div", "sf-steps");
      [[-1, "−", line.quantity === 1 ? "remove" : "less"], [1, "+", "more"]].forEach(function (step) {
        const button = el("button", "sf-steps__button", step[1]);
        button.type = "button";
        button.disabled = locked || (step[0] > 0 && line.quantity >= menu.maxQuantity);
        button.setAttribute("aria-label", text(step[2], { product: item.name }));
        button.setAttribute("data-step", index + ":" + step[0]);
        button.addEventListener("click", function () {
          Cart.setQuantity(menu, cart, index, line.quantity + step[0]);
          saveCart();
          drawCart();
        });
        steps.append(button);
        if (step[0] < 0) steps.append(el("span", "sf-steps__count", String(line.quantity)));
      });

      row.append(words, steps, el("span", "sf-line__price", price(Cart.unitCents(item, line.optionIds) * line.quantity)));
      list.append(row);
    });

    const again = focused && list.querySelector("[data-step=\"" + focused + "\"]");
    if (again) again.focus();
    else if (focused) cartDialog.querySelector("[data-close]").focus();

    // Without lines there is still something to send while an answer is missing: the key asks whether the order exists.
    const empty = cart.lines.length === 0 && !cart.unsure;
    show(cartDialog.querySelector("[data-cart-empty]"), empty);
    show(form, !empty);
    show(form.querySelector("[data-cart-locked]"), cart.unsure);
    form.querySelector("[data-goods]").textContent = price(sums.goods);
    form.querySelector("[data-fee]").textContent = price(sums.fee);
    show(form.querySelector("[data-fee-row]"), mode() === "delivery");
    form.querySelector("[data-total]").textContent = price(sums.total);
    const missing = form.querySelector("[data-missing]");
    missing.textContent = sums.missing > 0 ? text("missing", { amount: price(sums.missing) }) : "";
    show(missing, sums.missing > 0);

    submitButton.disabled = sending || (!cart.unsure && (!menu.isOpen || sums.missing > 0));
    submitButton.textContent = text(sending ? "sending" : cart.unsure ? "sendAgain" : "send");
    page.querySelectorAll("[data-product]").forEach(function (button) { button.disabled = locked || !menu.isOpen; });
    page.querySelectorAll("[data-in-cart]").forEach(function (tag) {
      const count = Cart.countOf(cart, tag.getAttribute("data-in-cart"));
      tag.textContent = count ? text("inCart", { count: count }) : "";
      show(tag, count > 0);
    });

    show(bar, !empty);
    page.classList.toggle("sf-has-bar", !empty);
    bar.querySelector("[data-cart-count]").textContent = text("count", { count: sums.count });
    bar.querySelector("[data-cart-total]").textContent = price(sums.goods);
  }

  // --- Product window ---

  function chosenIds() {
    return Array.prototype.map.call(productDialog.querySelectorAll("[data-option]:checked"), function (input) { return input.value; });
  }

  function quantity() {
    return Number(productDialog.querySelector("[data-quantity]").textContent);
  }

  function drawProductPrice() {
    productDialog.querySelector("[data-add-price]").textContent = price(Cart.unitCents(product, chosenIds()) * quantity());
    // With as many options as a group allows, the others wait until one is taken back.
    productDialog.querySelectorAll("fieldset[data-max]").forEach(function (group) {
      const full = group.querySelectorAll(":checked").length >= Number(group.dataset.max);
      group.querySelectorAll("[type=checkbox]").forEach(function (box) { box.disabled = full && !box.checked; });
    });
  }

  function ruleText(group) {
    if (group.min === 0) return text("chooseUpTo", { max: group.max });
    return group.min === group.max ? text("chooseExactly", { count: group.min }) : text("chooseBetween", { min: group.min, max: group.max });
  }

  function drawGroup(group) {
    const set = el("fieldset", "sf-group");
    const legend = el("legend", "", group.name);
    legend.append(el("span", "sf-group__rule", ruleText(group)));
    set.append(legend);
    const single = group.min === 1 && group.max === 1;
    if (!single) set.dataset.max = group.max;
    const choices = el("div", "sf-card sf-choices");
    set.append(choices);
    group.options.forEach(function (option) {
      const label = el("label", "sf-choice");
      const input = el("input");
      input.type = single ? "radio" : "checkbox";
      input.name = "group-" + group.id;
      input.value = option.id;
      input.setAttribute("data-option", "");
      label.append(input, el("span", "sf-choice__name", option.name));
      if (option.price > 0) label.append(el("span", "sf-choice__price", "+" + price(Math.round(option.price * 100))));
      choices.append(label);
    });
    const error = el("p", "sf-error");
    error.setAttribute("role", "alert");
    error.hidden = true;
    set.append(error);
    set.dataset.group = group.id;
    return set;
  }

  /** The row's small photo stands behind the large one, so the window does not open with an empty place. */
  function drawPhoto() {
    const photo = productDialog.querySelector("[data-photo]");
    show(photo, !!product.photo);
    photo.removeAttribute("src");
    photo.style.backgroundImage = product.photo ? "url(\"" + product.photo.small + "\")" : "";
    if (product.photo) photo.src = product.photo.large;
  }

  function openProduct(id) {
    product = Cart.findProduct(menu, id);
    if (!product) return;
    drawPhoto();
    productDialog.querySelector("[data-name]").textContent = product.name;
    const description = productDialog.querySelector("[data-description]");
    description.firstElementChild.textContent = product.description || "";
    show(description, !!product.description);
    const groups = productDialog.querySelector("[data-groups]");
    groups.textContent = "";
    product.groups.forEach(function (group) { groups.append(drawGroup(group)); });
    productDialog.querySelector("[data-note]").value = "";
    productDialog.querySelector("[data-quantity]").textContent = "1";
    show(productDialog.querySelector("[data-full]"), false);
    drawProductPrice();
    productDialog.showModal();
    productDialog.querySelector(".sf-dialog__body").scrollTop = 0;
  }

  function addProduct() {
    const ids = chosenIds();
    const broken = Cart.brokenGroup(product, ids);
    productDialog.querySelectorAll("[data-group]").forEach(function (set) {
      const error = set.querySelector(".sf-error");
      const isBroken = !!broken && set.dataset.group === broken.id;
      error.textContent = isBroken ? ruleText(broken) : "";
      error.hidden = !isBroken;
      if (isBroken) set.querySelector("input").focus();
    });
    if (broken) return;

    const added = Cart.add(menu, cart, {
      productId: product.id,
      quantity: quantity(),
      optionIds: ids,
      note: productDialog.querySelector("[data-note]").value.trim()
    });
    show(productDialog.querySelector("[data-full]"), !added);
    if (!added) return;
    saveCart();
    drawCart();
    productDialog.close();
    page.querySelector("[data-announce]").textContent = text("added", { product: product.name });
  }

  // --- Order form ---

  function field(name) {
    return form.querySelector("[name=\"" + name + "\"]");
  }

  function fieldError(name, message) {
    const error = form.querySelector("[data-error-for=\"" + name + "\"]");
    if (!error) return;
    error.textContent = message || "";
    show(error, !!message);
    form.querySelectorAll("[name=\"" + name + "\"]").forEach(function (input) {
      if (message) input.setAttribute("aria-invalid", "true");
      else input.removeAttribute("aria-invalid");
    });
  }

  function clearErrors() {
    form.querySelectorAll("[data-error-for]").forEach(function (error) { fieldError(error.getAttribute("data-error-for"), ""); });
  }

  function checked(name) {
    const input = form.querySelector("[name=" + name + "]:checked");
    return input ? input.value : "";
  }

  /** The fields that cannot be right, so that an obvious slip needs no answer from the server. */
  function missingFields() {
    const delivery = mode() === "delivery";
    const names = ["Mode", "Payment", "CustomerName", "CustomerPhone"]
      .concat(delivery ? ["Area", "Address"] : [], checked("Payment") === "mealcard" ? ["MealCard"] : []);
    return names.filter(function (name) {
      if (name === "Mode" || name === "Payment" || name === "MealCard") return !checked(name);
      const value = field(name).value.trim();
      return name === "CustomerPhone" ? value.replace(/\D/g, "").length < 10 : !value;
    });
  }

  function showFieldErrors(errors) {
    Object.keys(errors).forEach(function (name) { fieldError(name, errors[name]); });
    const first = form.querySelector("[aria-invalid=true]");
    if (first) first.focus();
  }

  function drawMode() {
    const delivery = mode() === "delivery";
    form.querySelectorAll("[data-only=delivery]").forEach(function (part) { show(part, delivery); });
    form.querySelectorAll("[data-only=pickup]").forEach(function (part) { show(part, mode() === "pickup"); });
    drawCart();
  }

  /** What belongs to the chosen payment: whose meal card, or the cash the customer will hand over. */
  function drawPayment() {
    form.querySelectorAll("[data-pays]").forEach(function (part) { show(part, part.getAttribute("data-pays") === checked("Payment")); });
  }

  function value(name) {
    const input = field(name);
    return input ? input.value : null;
  }

  function orderBody() {
    return {
      key: cart.key,
      mode: mode(),
      payment: checked("Payment"),
      brand: checked("MealCard"),
      cashGiven: value("CashGiven"),
      customerName: value("CustomerName"),
      customerPhone: value("CustomerPhone"),
      area: value("Area"),
      address: value("Address"),
      directions: value("Directions"),
      note: value("Note"),
      total: Cart.totals(menu, cart, mode()).total / 100,
      lines: cart.lines
    };
  }

  function typedFields() {
    const fields = {};
    form.querySelectorAll("input[name], select[name], textarea[name]").forEach(function (input) {
      if (input.type === "hidden") return;
      if (input.type === "radio") { if (input.checked) fields[input.name] = input.value; }
      else fields[input.name] = input.value;
    });
    return fields;
  }

  function fillFields(fields) {
    Object.keys(fields).forEach(function (name) {
      form.querySelectorAll("[name=\"" + name + "\"]").forEach(function (input) {
        if (input.type === "radio") input.checked = input.value === fields[name] || (input.checked && !fields[name]);
        else input.value = fields[name];
      });
    });
  }

  /** What was typed, kept only while the page loads the menu again. */
  function keepDraft(message) {
    write("sessionStorage", DRAFT_KEY, { message: message, fields: typedFields() });
  }

  function restoreDraft() {
    const draft = read("sessionStorage", DRAFT_KEY);
    write("sessionStorage", DRAFT_KEY, null);
    if (!draft || !draft.fields) return null;
    fillFields(draft.fields);
    return draft.message;
  }

  function refused(status, body) {
    cart.unsure = false;
    saveCart();
    if (body && body.fields && Object.keys(body.fields).length) {
      say(body.message);
      showFieldErrors(body.fields);
      return;
    }
    // A page that is too old to send (400 without an answer of ours), a changed menu or a closed page: show what holds now.
    if (!body || body.code === "MenuChanged" || body.code === "Closed" || body.code === "OutsideHours") {
      if (status !== 429) {
        if (!body || body.code !== "Closed") keepDraft(body ? body.message : text("pageOld"));
        window.location.reload();
        return;
      }
    }
    say(body && body.message ? body.message : text("tooOften"));
  }

  /** The preview's order: what the page shows, answered with the status page a customer would see. */
  async function sendPreview(body) {
    sending = true;
    drawCart();
    const lines = cart.lines.map(function (line) {
      const item = Cart.findProduct(menu, line.productId);
      return {
        name: item.name, quantity: line.quantity, total: Cart.unitCents(item, line.optionIds) * line.quantity / 100,
        options: Cart.chosenOptions(item, line.optionIds).map(function (o) { return o.name; })
      };
    });
    const shown = await preview.order(body, lines, Cart.totals(menu, cart, mode()).fee / 100, field("__RequestVerificationToken").value, form.action);
    sending = false;
    if (!shown) say(text("noAnswer"));
    drawCart();
  }

  async function send(event) {
    event.preventDefault();
    if (sending) return;
    clearErrors();
    say("");
    // Asking again about an order that may exist needs no fields: the server answers with it by its key.
    const missing = cart.unsure ? [] : missingFields();
    if (missing.length) {
      showFieldErrors(missing.reduce(function (all, name) { all[name] = texts["field" + name]; return all; }, {}));
      return;
    }

    const body = orderBody();
    if (preview) {
      await sendPreview(body);
      return;
    }
    const wasUnsure = cart.unsure;
    sending = true;
    // Before sending: should the page go away now, the next one knows that the answer is missing.
    cart.unsure = true;
    saveCart();
    drawCart();

    let status = 0;
    let answer = null;
    try {
      const response = await fetch(form.action, {
        method: "POST",
        headers: { "Content-Type": "application/json", "Accept": "application/json", "RequestVerificationToken": field("__RequestVerificationToken").value },
        body: JSON.stringify(body)
      });
      status = response.status;
      answer = await response.json().catch(function () { return null; });
    } catch (_) { /* no answer: status stays 0 */ }

    sending = false;
    const meaning = Cart.readAnswer(status, answer, wasUnsure);
    if (meaning === "placed") {
      write("localStorage", CART_KEY, null);
      write("localStorage", LAST_KEY, { key: answer.statusKey, at: Date.now() });
      window.location.assign(answer.statusUrl);
      return;
    }
    if (meaning === "refused") refused(status, answer);
    else if (status === 400) {
      // The page is too old to send. A new one has the same locked cart, and can ask again with the same key.
      keepDraft(text("noAnswer"));
      window.location.reload();
      return;
    } else say(text(status === 429 ? "tooOften" : "noAnswer"));
    drawCart();
  }

  // --- Categories ---

  /** Marks the category that is being read, and keeps its link in view in the row of links. */
  function followCategories() {
    const links = Array.prototype.slice.call(page.querySelectorAll("[data-category]"));
    if (!links.length || !window.IntersectionObserver) return;
    const row = links[0].parentElement;
    const inView = new Set();
    let current = null;
    // The last categories may be too short to reach the top: a pressed link stays marked until the customer scrolls on.
    let pressed = null;

    function mark() {
      const next = pressed || links.find(function (link) { return inView.has(link.hash.slice(1)); });
      if (!next || next === current) return;
      if (current) current.removeAttribute("aria-current");
      next.setAttribute("aria-current", "true");
      current = next;
      row.scrollBy({ left: next.getBoundingClientRect().left - row.getBoundingClientRect().left - (row.clientWidth - next.offsetWidth) / 2 });
    }

    const observer = new IntersectionObserver(function (entries) {
      entries.forEach(function (entry) {
        if (entry.isIntersecting) inView.add(entry.target.id);
        else inView.delete(entry.target.id);
      });
      mark();
    }, { rootMargin: "-" + (row.offsetHeight + 8) + "px 0px -60% 0px" });
    links.forEach(function (link) {
      observer.observe(document.getElementById(link.hash.slice(1)));
      link.addEventListener("click", function () { pressed = link; mark(); });
    });
    ["wheel", "touchmove", "keydown"].forEach(function (name) {
      window.addEventListener(name, function () { pressed = null; }, { passive: true });
    });
  }

  // --- Start ---

  page.addEventListener("click", function (event) {
    const button = event.target.closest("button");
    if (!button) return;
    if (button.hasAttribute("data-product")) openProduct(button.getAttribute("data-product"));
    else if (button.hasAttribute("data-open-cart")) { drawCart(); cartDialog.showModal(); }
  });
  [productDialog, cartDialog].forEach(function (dialog) {
    dialog.addEventListener("click", function (event) {
      if (event.target === dialog || event.target.closest("[data-close]")) dialog.close();
    });
  });
  productDialog.addEventListener("change", drawProductPrice);
  productDialog.querySelectorAll("[data-quantity-step]").forEach(function (button) {
    button.addEventListener("click", function () {
      const next = quantity() + Number(button.getAttribute("data-quantity-step"));
      if (next < 1 || next > menu.maxQuantity) return;
      productDialog.querySelector("[data-quantity]").textContent = String(next);
      drawProductPrice();
    });
  });
  productDialog.querySelector("form").addEventListener("submit", function (event) { event.preventDefault(); addProduct(); });
  form.addEventListener("change", function (event) {
    if (event.target.name === "Mode") drawMode();
    else if (event.target.name === "Payment") drawPayment();
  });
  form.addEventListener("input", function (event) { if (event.target.name) fieldError(event.target.name, ""); });
  form.addEventListener("submit", send);
  if (window.WaslaSignupPhone) window.WaslaSignupPhone.bindMobileInput(field("CustomerPhone"));

  const last = read("localStorage", LAST_KEY);
  const lastLink = page.querySelector("[data-last-order]");
  if (lastLink && last && typeof last.key === "string" && Date.now() - last.at < LAST_LIFETIME_MS) {
    lastLink.querySelector("a").hash = last.key;
    show(lastLink, true);
  }

  if (preview) {
    drawMode();
    drawPayment();
    followCategories();
    preview.start({
      field: field, fields: typedFields,
      setFields: function (fields) { fillFields(fields); drawMode(); drawPayment(); },
      isEmpty: function () { return cart.lines.length === 0; },
      /** The product with the first options it needs. */
      addFirst: function (id) {
        const item = Cart.findProduct(menu, id);
        const optionIds = item.groups.flatMap(function (group) { return group.options.slice(0, group.min).map(function (option) { return option.id; }); });
        const added = Cart.add(menu, cart, { productId: id, quantity: 1, optionIds: optionIds, note: "" });
        saveCart();
        return added;
      },
      clear: function () {
        cart = Cart.restore(menu, null, window.crypto).cart;
        saveCart();
        cartDialog.close();
        drawCart();
      },
      openCart: function () { drawMode(); drawPayment(); if (!cartDialog.open) cartDialog.showModal(); },
      openProduct: openProduct,
      openedProduct: function () { return product && product.id; },
      redraw: function () { drawMode(); drawPayment(); }
    });
    return;
  }

  const message = restoreDraft() || (restored.dropped ? text("dropped") : "");
  if (restored.dropped) saveCart();
  drawMode();
  drawPayment();
  followCategories();
  if (cart.unsure || (cart.lines.length && message)) {
    cartDialog.showModal();
    say(message || text("noAnswer"));
  } else if (message) {
    const notice = page.querySelector("[data-page-notice]");
    notice.textContent = message;
    show(notice, true);
  }
  // Another tab of this page changed or sent the cart.
  window.addEventListener("storage", function (event) {
    if (event.key !== CART_KEY || sending) return;
    cart = Cart.restore(menu, read(CART_STORE, CART_KEY), window.crypto).cart;
    drawCart();
  });
})();
