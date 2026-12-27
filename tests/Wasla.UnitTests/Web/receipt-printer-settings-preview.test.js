// WAS-327 Receipt settings preview: the platform's name alone, centred on its own line, with no label, as Print Bridge
// prints it; hidden while the template's platform switch is off. WAS-358: the restaurant's own order number, then the
// platform's codes on the line below it. The call code stands under the phone, the address directions under the address
// and the order note above the products, each under the switch Print Bridge reads for it. The door code stands under the
// address and the discount and VAT rows above the total. The pre-order block is on a paper of its own, which no switch hides.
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
    order: "Sipariş", platformCodes: "Platform", received: "Alınma", total: "TOPLAM",
    phone: "Telefon", callCode: "Kod", address: "Adres", addressDirections: "Adres tarifi", orderNote: "Sipariş notu", note: "Not",
    doorCode: "Kapı kodu / zil", subtotal: "Ara Toplam", discount: "İndirim", vat: "KDV"
  },
  ar: {
    order: "الطلب", platformCodes: "المنصة", received: "وقت الاستلام", total: "الإجمالي",
    phone: "الهاتف", callCode: "الرمز", address: "العنوان", addressDirections: "إرشادات العنوان", orderNote: "ملاحظة الطلب", note: "ملاحظة",
    doorCode: "رمز الباب / الجرس", subtotal: "المجموع الفرعي", discount: "الخصم", vat: "ضريبة القيمة المضافة"
  }
};

const customerTexts = {
  customerPhone: "0532 000 00 00", customerCallCode: "73941205",
  address: "Atatürk Cad. No:12", addressDirections: "Zil bozuk", orderNote: "Çatal <b>koymayın</b>",
  itemName: "Tavuk Pilav", itemNote: "Az acılı"
};

async function renderedPreview(template, extraSample, preOrderBlock) {
  const panel = { innerHTML: "" };
  let ready = null;
  const document = {
    getElementById: function (id) { return { receiptPreviewPanel: panel, receiptPreOrderPreview: preOrderBlock }[id] || null; },
    querySelectorAll: function () { return []; },
    addEventListener: function (name, fn) { if (name === "DOMContentLoaded") ready = fn; }
  };
  const window = {
    waslaReceiptTemplateOptions: {
      tenantDisplayName: "Deneme Restoran",
      defaultReceiptLanguage: "tr",
      receiptLabels: labels,
      defaultFooters: { tr: "Teşekkürler" },
      preOrderLines: { tr: ["####", "ÖN SİPARİŞ <b>"], ar: ["####", "طلب مسبق"] },
      sample: Object.assign(
        { platform: "Trendyol Go by Uber Eats", orderNumber: "47", platformCodes: "TY-45821 / 1E1", total: "135.00" },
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

test("the platform's name is its own centred line, without a label, before the order line", async function () {
  const html = await renderedPreview({ showPlatformName: true, receiptLanguage: "tr" });

  const platformLine = "<div class=\"wasla-receipt-preview-platform\">Trendyol Go by Uber Eats</div>";
  assert.ok(html.includes(platformLine), html);
  assert.ok(html.indexOf(platformLine) < html.indexOf("Sipariş"), html);
  assert.ok(html.indexOf("Platform<") > html.indexOf("Sipariş"), "no label before the name: " + html);
});

test("an Arabic receipt keeps the name in Latin letters on its own line", async function () {
  const html = await renderedPreview({ showPlatformName: true, receiptLanguage: "ar" });

  assert.ok(html.includes("dir=\"rtl\""), html);
  assert.ok(html.includes("<div class=\"wasla-receipt-preview-platform\">Trendyol Go by Uber Eats</div>"), html);
  assert.ok(html.indexOf("المنصة") > html.indexOf("الطلب"), "no label before the name: " + html);
});

test("the own order number comes before the platform's codes, whatever the platform switch says", async function () {
  for (const showPlatformName of [true, false]) {
    const html = await renderedPreview({ showPlatformName: showPlatformName, receiptLanguage: "tr" });
    const own = html.indexOf(">47<");
    const codes = html.indexOf(">TY-45821 / 1E1<");
    assert.ok(own > 0 && codes > own, html);
  }
});

test("the platform switch off leaves the name out", async function () {
  const html = await renderedPreview({ showPlatformName: false, receiptLanguage: "tr" });

  assert.ok(!html.includes("Trendyol Go by Uber Eats"), html);
  assert.ok(!html.includes("wasla-receipt-preview-platform"), html);
  assert.ok(html.includes("Sipariş"), html);
});

test("the directions stand under the address and the order note above the products, in the receipt's language", async function () {
  for (const language of ["tr", "ar"]) {
    const html = await renderedPreview({ receiptLanguage: language }, customerTexts);
    const order = [
      ">" + labels[language].address + "<", ">Atatürk Cad. No:12<",
      ">" + labels[language].addressDirections + "<", ">Zil bozuk<",
      ">" + labels[language].orderNote + ":<", ">Çatal &lt;b&gt;koymayın&lt;/b&gt;<",
      "2x Tavuk Pilav", ">" + labels[language].note + "<", ">Az acılı<"
    ].map(function (text) { return html.indexOf(text); });

    assert.ok(order.every(function (at) { return at >= 0; }), language + ": " + html);
    assert.deepEqual(order, order.slice().sort(function (a, b) { return a - b; }), language + ": " + html);
  }
});

test("the call code stands right under the phone, and the phone switch hides both", async function () {
  for (const language of ["tr", "ar"]) {
    const html = await renderedPreview({ receiptLanguage: language }, customerTexts);
    const lines = html.split("<div ").filter(function (line) { return line.startsWith("class=\"wasla-receipt-preview-line\""); });
    const phone = lines.findIndex(function (line) { return line.includes(">" + labels[language].phone + "<"); });
    assert.ok(phone >= 0 && lines[phone].includes(">0532 000 00 00<"), language + ": " + html);
    assert.ok(lines[phone + 1].includes(">" + labels[language].callCode + "<") && lines[phone + 1].includes(">73941205<"), language + ": " + html);
  }

  const noPhone = await renderedPreview({ showCustomerPhone: false, receiptLanguage: "tr" }, customerTexts);
  assert.ok(!noPhone.includes("73941205") && !noPhone.includes(">Kod<") && !noPhone.includes("0532"), noPhone);
  assert.ok(noPhone.includes("Zil bozuk"), noPhone);
});

test("the door code stands under the address and the VAT row between the subtotal and the total, under their switches", async function () {
  const sample = Object.assign({ customerDoorCode: "4512", subtotal: "120.00", vat: "12.00" }, customerTexts);
  for (const language of ["tr", "ar"]) {
    const html = await renderedPreview({ receiptLanguage: language }, sample);
    const order = [
      ">Atatürk Cad. No:12<", ">" + labels[language].doorCode + "<", ">4512<", ">Zil bozuk<",
      ">120.00</", ">" + labels[language].vat + "<", ">12.00<", ">" + labels[language].total + "<"
    ].map(function (text) { return text === ">120.00</" ? html.lastIndexOf(text) : html.indexOf(text); });
    assert.ok(order.every(function (at) { return at >= 0; }), language + ": " + html);
    assert.deepEqual(order, order.slice().sort(function (a, b) { return a - b; }), language + ": " + html);
  }

  const noAddress = await renderedPreview({ showDeliveryAddress: false, receiptLanguage: "tr" }, sample);
  assert.ok(!noAddress.includes("4512") && noAddress.includes("KDV"), noAddress);
  const noSubtotal = await renderedPreview({ showSubtotal: false, receiptLanguage: "tr" }, sample);
  assert.ok(!noSubtotal.includes("KDV") && !noSubtotal.includes("12.00<") && noSubtotal.includes("4512"), noSubtotal);
});

test("the discount row stands between the subtotal and the VAT row, under its own switch, which is on by itself", async function () {
  const sample = { subtotal: "120.00", discount: "-10.00", vat: "12.00" };
  for (const language of ["tr", "ar"]) {
    const html = await renderedPreview({ receiptLanguage: language }, sample);
    const order = [
      ">120.00</", ">" + labels[language].discount + "<", ">-10.00<", ">" + labels[language].vat + "<", ">" + labels[language].total + "<"
    ].map(function (text) { return html.lastIndexOf(text); });
    assert.ok(order.every(function (at) { return at >= 0; }), language + ": " + html);
    assert.deepEqual(order, order.slice().sort(function (a, b) { return a - b; }), language + ": " + html);
  }

  const noSubtotal = await renderedPreview({ showSubtotal: false, receiptLanguage: "tr" }, sample);
  assert.ok(noSubtotal.includes("İndirim") && !noSubtotal.includes("KDV"), noSubtotal);
  const noDiscount = await renderedPreview({ showDiscount: false, receiptLanguage: "tr" }, sample);
  assert.ok(!noDiscount.includes("İndirim") && !noDiscount.includes("-10.00") && noDiscount.includes("KDV"), noDiscount);
});

test("the pre-order block is the server's lines in the receipt's language, as text, whatever the switches say", async function () {
  const block = { textContent: "" };
  const html = await renderedPreview({ receiptLanguage: "tr" }, null, block);
  assert.equal(block.textContent, "####\nÖN SİPARİŞ <b>");
  assert.ok(!html.includes("ÖN SİPARİŞ"), "the sample receipt itself is not a pre-order: " + html);

  const off = { receiptLanguage: "ar" };
  ["showRestaurantName", "showPlatformName", "showReceivedTime", "showCustomerName", "showCustomerPhone", "showDeliveryAddress",
    "showProductNotes", "showProductOptions", "showSubtotal", "showDeliveryFee", "showPaymentMethod", "showFooterMessage"]
    .forEach(function (name) { off[name] = false; });
  await renderedPreview(off, null, block);
  assert.equal(block.textContent, "####\nطلب مسبق");
});

test("the address switch hides the directions, and the notes switch the order note and the product's note", async function () {
  const noAddress = await renderedPreview({ showDeliveryAddress: false, receiptLanguage: "tr" }, customerTexts);
  assert.ok(!noAddress.includes("Zil bozuk") && !noAddress.includes("Adres"), noAddress);
  assert.ok(noAddress.includes("Sipariş notu:"), noAddress);

  const noNotes = await renderedPreview({ showProductNotes: false, receiptLanguage: "tr" }, customerTexts);
  assert.ok(!noNotes.includes("koymayın") && !noNotes.includes("Sipariş notu") && !noNotes.includes("Az acılı"), noNotes);
  assert.ok(noNotes.includes("Zil bozuk"), noNotes);
});
