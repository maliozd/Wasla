// Receipt settings preview: the receipt Print Bridge draws (WAS-332), with the Wasla logo on top while its switch is on
// (WAS-80). The restaurant's own order number stands large (WAS-358), the platform's name under it without a label (WAS-327)
// and the platform's codes below. The order note stands above the products, the discount and VAT rows above the total, and
// the address with its directions and door code, then the customer with the number to call and its code, below. Each part
// follows the switch Print Bridge reads for it. The pre-order frame is on a paper of its own, which no switch hides.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const { addRequests } = require("./wasla-requests-in-page.js");

const source = fs.readFileSync(
  require.resolve("../../../src/Wasla.Web/wwwroot/js/settings/receipt-printer-settings-page.js"),
  "utf8"
);

const labels = {
  tr: {
    order: "Sipariş", platformCodes: "Platform", total: "TOPLAM", call: "Arama", callCode: "Kod", orderNote: "Sipariş notu", note: "Not",
    doorCode: "Kapı kodu / zil", subtotal: "Ara Toplam", delivery: "Teslimat", discount: "İndirim", vat: "KDV", payment: "Ödeme",
    preOrder: "ÖN SİPARİŞ", requestedDelivery: "Beklenen teslimat"
  },
  ar: {
    order: "الطلب", platformCodes: "المنصة", total: "الإجمالي", call: "الهاتف", callCode: "الرمز", orderNote: "ملاحظة الطلب", note: "ملاحظة",
    doorCode: "رمز الباب / الجرس", subtotal: "المجموع الفرعي", delivery: "رسوم التوصيل", discount: "الخصم", vat: "ضريبة القيمة المضافة", payment: "الدفع",
    preOrder: "طلب مسبق", requestedDelivery: "التسليم المتوقع"
  }
};

const everything = {
  customerName: "Ayşe Y.", customerPhone: "0532 000 00 00", customerCallCode: "73941205",
  address: "Atatürk Cad. No:12", addressDirections: "Zil bozuk", customerDoorCode: "4512", orderNote: "Çatal <b>koymayın</b>",
  itemName: "Tavuk Pilav", itemNote: "Az acılı", itemOption: "Ekstra sos", paymentMethod: "Nakit",
  amounts: {
    tr: { item: "₺1.205,00", subtotal: "₺1.200,00", deliveryFee: "₺15,00", discount: "\u2212₺10,00", vat: "₺12,00", total: "₺1.217,00" },
    ar: { item: "₺1٬205٫00", subtotal: "₺1٬200٫00", deliveryFee: "₺15٫00", discount: "\u2212₺10٫00", vat: "₺12٫00", total: "₺1٬217٫00" }
  },
  received: { tr: { time: "19:42", date: "31.12.2026" }, ar: { time: "07:42 م", date: "31/12/2026" } }
};

const ALL_PARTS = ["showWaslaLogo", "showRestaurantName", "showPlatformName", "showReceivedTime", "showCustomerName", "showCustomerPhone",
  "showDeliveryAddress", "showProductNotes", "showProductOptions", "showSubtotal", "showDiscount", "showDeliveryFee", "showPaymentMethod", "showFooterMessage"];

/** The saved settings: everything on, except what is given. */
function template(language, changes) {
  const settings = { receiptLanguage: language, receiptFooterText: "Teşekkürler" };
  ALL_PARTS.forEach(function (part) { settings[part] = true; });
  return Object.assign(settings, changes);
}

/** What a reader sees, in reading order. */
function text(html) {
  return html.replace(/<div|<br/g, "\n$&").replace(/<[^>]*>/g, "").replace(/[ \n]*\n[ \n]*/g, "\n").trim();
}

function assertInOrder(html, parts) {
  const read = text(html);
  let from = 0;
  parts.forEach(function (part) {
    const at = read.indexOf(part, from);
    assert.ok(at >= 0, part + " is missing or stands too early in:\n" + read);
    from = at + part.length;
  });
}

async function renderedPreview(template, extraSample, preOrder) {
  const panel = { innerHTML: "" };
  let ready = null;
  const document = {
    getElementById: function (id) { return { receiptPreviewPanel: panel, receiptPreOrderPreview: preOrder }[id] || null; },
    querySelectorAll: function () { return []; },
    addEventListener: function (name, fn) { if (name === "DOMContentLoaded") ready = fn; }
  };
  const window = {
    waslaReceiptTemplateOptions: {
      tenantDisplayName: "Deneme Restoran",
      defaultReceiptLanguage: "tr",
      receiptLabels: labels,
      defaultFooters: { tr: "Teşekkürler" },
      logoUrl: "/images/brand/wasla-logo.svg",
      textPercents: { small: 88, normal: 100, large: 115, extraLarge: 130 },
      preOrderTime: "20:30",
      sample: Object.assign(
        { platform: "Trendyol Go by Uber Eats", orderNumber: "47", platformCodes: "TY-45821 / 1E1" },
        extraSample),
      messages: {}
    }
  };
  const fetch = function () {
    return Promise.resolve({ ok: true, json: function () { return Promise.resolve(template); } });
  };
  vm.runInNewContext(source, addRequests({ window: window, document: document, fetch: fetch }));
  ready();
  await new Promise(function (resolve) { setImmediate(resolve); });
  return panel.innerHTML;
}

test("the whole receipt reads in the order Print Bridge prints it, in the receipt's language", async function () {
  for (const language of ["tr", "ar"]) {
    const L = labels[language];
    const amounts = everything.amounts[language];
    const html = await renderedPreview(template(language), everything);
    assertInOrder(html, [
      "Deneme Restoran", L.order + " 47", everything.received[language].time, "Trendyol Go by Uber Eats", everything.received[language].date, "TY-45821 / 1E1",
      L.orderNote + ":", "Çatal &lt;b&gt;koymayın&lt;/b&gt;", "2x", "Tavuk Pilav", amounts.item, "+", "Ekstra sos", L.note + ": Az acılı",
      L.subtotal, amounts.subtotal, L.delivery, amounts.deliveryFee, L.discount, amounts.discount, L.vat, amounts.vat, L.total, amounts.total, L.payment, "Nakit",
      "Atatürk Cad. No:12", "Zil bozuk", L.doorCode + ": 4512", "Ayşe Y.", L.call + ":", "0532 000 00 00", L.callCode + ":", "73941205", "Teşekkürler"
    ]);
    assert.ok(html.includes("lang=\"" + language + "\" dir=\"" + (language === "ar" ? "rtl" : "ltr") + "\""), html);
    assert.ok(html.indexOf("wasla-receipt-preview-logo") < html.indexOf("Deneme Restoran"), html);
  }
});

test("each switch hides its part and nothing else", async function () {
  const hidden = {
    showRestaurantName: ["Deneme Restoran"], showPlatformName: ["Trendyol Go by Uber Eats"], showReceivedTime: ["19:42", "31.12.2026"],
    showCustomerName: ["Ayşe Y."], showCustomerPhone: ["Arama", "0532 000 00 00", "Kod:", "73941205"],
    showDeliveryAddress: ["Atatürk Cad. No:12", "Zil bozuk", "Kapı kodu / zil", "4512"],
    showProductNotes: ["Sipariş notu", "koymayın", "Az acılı"], showProductOptions: ["Ekstra sos"], showSubtotal: ["Ara Toplam", "KDV"],
    showDiscount: ["İndirim"], showDeliveryFee: ["Teslimat"], showPaymentMethod: ["Ödeme", "Nakit"], showFooterMessage: ["Teşekkürler"]
  };
  const parts = Object.values(hidden).flat();
  assert.deepEqual(Object.keys(hidden).sort(), ALL_PARTS.filter(function (part) { return part !== "showWaslaLogo"; }).sort());

  for (const part of Object.keys(hidden)) {
    const read = text(await renderedPreview(template("tr", { [part]: false }), everything));
    parts.forEach(function (value) { assert.equal(read.includes(value), !hidden[part].includes(value), part + ": " + value + " in:\n" + read); });
  }
});

test("the logo switch takes the logo away, and it is on for settings saved before it existed", async function () {
  assert.ok((await renderedPreview(template("tr"), everything)).includes("src=\"/images/brand/wasla-logo.svg\""));
  assert.ok(!(await renderedPreview(template("tr", { showWaslaLogo: false }), everything)).includes("wasla-logo"));

  const older = template("tr");
  delete older.showWaslaLogo;
  assert.ok((await renderedPreview(older, everything)).includes("wasla-logo.svg"));
});

test("the codes say whose they are when the platform's name is off, and the order number is always there", async function () {
  assert.ok(!text(await renderedPreview(template("tr"), everything)).includes("Platform"));
  const read = text(await renderedPreview(template("tr", { showPlatformName: false }), everything));
  assert.ok(read.includes("Sipariş 47") && read.includes("Platform: TY-45821 / 1E1"), read);
});

test("with every switch off the order, its products and the total are left", async function () {
  const off = {};
  ALL_PARTS.forEach(function (part) { off[part] = false; });
  const read = text(await renderedPreview(template("tr", off), everything));

  assert.deepEqual(read.split("\n"), ["Sipariş 47", "Platform: TY-45821 / 1E1", "2xTavuk Pilav₺1.205,00", "TOPLAM₺1.217,00"]);
});

test("the chosen text size and weight are on both papers, and Normal for settings that do not say them", async function () {
  async function look(changes) {
    const host = { innerHTML: "" };
    const html = await renderedPreview(template("tr", changes), everything, host);
    const papers = [html, host.innerHTML].map(function (paper) {
      return { size: /style="--receipt-text: ([\d.]+)"/.exec(paper)[1], bold: paper.includes("wasla-receipt-preview-paper--bold") };
    });
    assert.deepEqual(papers[0], papers[1]);
    return papers[0];
  }

  assert.deepEqual(await look({}), { size: "1", bold: false });
  assert.deepEqual(await look({ receiptTextSize: "small" }), { size: "0.88", bold: false });
  assert.deepEqual(await look({ receiptTextSize: "large", receiptTextWeight: "bold" }), { size: "1.15", bold: true });
  assert.deepEqual(await look({ receiptTextSize: "extraLarge" }), { size: "1.3", bold: false });
  assert.deepEqual(await look({ receiptTextSize: "huge", receiptTextWeight: "light" }), { size: "1", bold: false });
});

test("the pre-order frame is in the receipt's language, on a paper of its own, whatever the switches say", async function () {
  const host = { innerHTML: "" };
  const html = await renderedPreview(template("tr"), everything, host);
  assert.deepEqual(text(host.innerHTML).split("\n"), ["ÖN SİPARİŞ", "20:30", "Beklenen teslimat"]);
  assert.ok(!html.includes("ÖN SİPARİŞ"), "the sample receipt itself is not a pre-order: " + html);

  const off = {};
  ALL_PARTS.forEach(function (part) { off[part] = false; });
  await renderedPreview(template("ar", off), everything, host);
  assert.deepEqual(text(host.innerHTML).split("\n"), ["طلب مسبق", "20:30", "التسليم المتوقع"]);
  assert.ok(host.innerHTML.includes("dir=\"rtl\""), host.innerHTML);
});
