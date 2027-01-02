// The cart of the restaurant's own order page (WAS-416): what is in it, what it costs, and when it may change. No page and no
// server here, so it is tested on its own (storefront-cart.test.js). Prices are only shown with it: the server works them
// out again and takes no order whose total is not the one the customer saw.
//
// A cart is { key, lines: [{ productId, quantity, optionIds, note }], unsure }.
// - key goes with every attempt to send this cart. The server stores one order for it, however often it arrives.
// - unsure means that an attempt got no clear answer. The order may have been placed, so the cart must not change until an
//   answer comes: a changed cart with the same key would answer with the first order, and with a new key it could become a second.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaStorefrontCart = api;
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  /** Money in kuruş, so that sums are exact. */
  function cents(amount) {
    return Math.round(Number(amount || 0) * 100);
  }

  function newKey(random) {
    const bytes = random.getRandomValues(new Uint8Array(16));
    return Array.prototype.map.call(bytes, function (b) { return b.toString(16).padStart(2, "0"); }).join("");
  }

  function emptyCart(random) {
    return { key: newKey(random), lines: [], unsure: false };
  }

  function findProduct(menu, id) {
    return menu.products.find(function (p) { return p.id === id; }) || null;
  }

  /** The first group whose rule the chosen options break, or null. */
  function brokenGroup(product, optionIds) {
    return product.groups.find(function (group) {
      const count = group.options.filter(function (o) { return optionIds.indexOf(o.id) >= 0; }).length;
      return count < group.min || count > group.max;
    }) || null;
  }

  function chosenOptions(product, optionIds) {
    return product.groups.reduce(function (all, group) {
      return all.concat(group.options.filter(function (o) { return optionIds.indexOf(o.id) >= 0; }));
    }, []);
  }

  function unitCents(product, optionIds) {
    return chosenOptions(product, optionIds).reduce(function (sum, o) { return sum + cents(o.price); }, cents(product.price));
  }

  function canStay(menu, line) {
    const product = line && findProduct(menu, line.productId);
    return !!product
      && Number.isInteger(line.quantity) && line.quantity >= 1 && line.quantity <= menu.maxQuantity
      && Array.isArray(line.optionIds)
      && chosenOptions(product, line.optionIds).length === line.optionIds.length
      && !brokenGroup(product, line.optionIds);
  }

  /** The stored cart as it can be used with the menu of now. dropped says that something in it is no longer sold that way. */
  function restore(menu, stored, random) {
    if (!stored || typeof stored.key !== "string" || !/^[0-9a-f]{32}$/.test(stored.key) || !Array.isArray(stored.lines)) {
      return { cart: emptyCart(random), dropped: false };
    }
    const lines = stored.lines.filter(function (line) { return canStay(menu, line); });
    // An unanswered order keeps its key and its lock, also when nothing of it is on the menu any more.
    return {
      cart: { key: stored.key, lines: lines, unsure: stored.unsure === true },
      dropped: lines.length !== stored.lines.length
    };
  }

  function sameChoice(a, b) {
    return a.productId === b.productId
      && a.note === b.note
      && a.optionIds.length === b.optionIds.length
      && a.optionIds.every(function (id) { return b.optionIds.indexOf(id) >= 0; });
  }

  /** Adds a line, or adds to the line with the same choices. False when the cart or the line is full. */
  function add(menu, cart, line) {
    const same = cart.lines.find(function (l) { return sameChoice(l, line); });
    if (same) {
      if (same.quantity + line.quantity > menu.maxQuantity) return false;
      same.quantity += line.quantity;
      return true;
    }
    if (cart.lines.length >= menu.maxLines) return false;
    cart.lines.push(line);
    return true;
  }

  /** Sets a line's quantity; zero removes the line. */
  function setQuantity(menu, cart, index, quantity) {
    if (quantity <= 0) cart.lines.splice(index, 1);
    else if (quantity <= menu.maxQuantity) cart.lines[index].quantity = quantity;
  }

  /** How many of a product are in the cart, whatever was chosen with it. */
  function countOf(cart, productId) {
    return cart.lines.reduce(function (sum, line) { return line.productId === productId ? sum + line.quantity : sum; }, 0);
  }

  /** What the cart costs, in kuruş. missing is how much a delivery still needs to reach the least amount. */
  function totals(menu, cart, mode) {
    const goods = cart.lines.reduce(function (sum, line) {
      return sum + unitCents(findProduct(menu, line.productId), line.optionIds) * line.quantity;
    }, 0);
    const delivery = mode === "delivery";
    const fee = delivery ? cents(menu.deliveryFee) : 0;
    return {
      goods: goods,
      fee: fee,
      total: goods + fee,
      missing: delivery ? Math.max(0, cents(menu.minimumDeliveryAmount) - goods) : 0,
      count: cart.lines.reduce(function (sum, line) { return sum + line.quantity; }, 0)
    };
  }

  /**
   * What an answer to a sent order means:
   *   placed    the order is stored.
   *   refused   it is certain that nothing was stored: the server said so, or stopped the request before the order.
   *   unsure    anything else, such as no answer or an error of the server.
   *
   * When an earlier attempt was left without an answer (wasUnsure), only the 409 of the order service is a refusal: it
   * looked for the stored order first. Any other 4xx stopped this attempt alone and says nothing about the earlier one.
   */
  function readAnswer(status, body, wasUnsure) {
    if (status === 200 && body && body.statusUrl) return "placed";
    if (wasUnsure) return status === 409 && body && body.code ? "refused" : "unsure";
    if (status >= 400 && status < 500 && status !== 408) return "refused";
    return "unsure";
  }

  return {
    emptyCart: emptyCart,
    restore: restore,
    findProduct: findProduct,
    brokenGroup: brokenGroup,
    chosenOptions: chosenOptions,
    unitCents: unitCents,
    add: add,
    setQuantity: setQuantity,
    countOf: countOf,
    totals: totals,
    readAnswer: readAnswer
  };
});
