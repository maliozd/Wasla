// WAS-327 Receipt settings preview: the platform's name alone, centred on its own line, with no label, as Print Bridge
// prints it; hidden while the template's platform switch is off. WAS-358: the restaurant's own order number, then the
// platform's codes on the line below it.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(
  require.resolve("../../../src/Wasla.Web/wwwroot/js/settings/receipt-printer-settings-page.js"),
  "utf8"
);

const labels = {
  tr: { order: "Sipariş", platformCodes: "Platform", received: "Alınma", total: "TOPLAM" },
  ar: { order: "الطلب", platformCodes: "المنصة", received: "وقت الاستلام", total: "الإجمالي" }
};

async function renderedPreview(template) {
  const panel = { innerHTML: "" };
  let ready = null;
  const document = {
    getElementById: function (id) { return id === "receiptPreviewPanel" ? panel : null; },
    querySelectorAll: function () { return []; },
    addEventListener: function (name, fn) { if (name === "DOMContentLoaded") ready = fn; }
  };
  const window = {
    waslaReceiptTemplateOptions: {
      tenantDisplayName: "Deneme Restoran",
      defaultReceiptLanguage: "tr",
      receiptLabels: labels,
      defaultFooters: { tr: "Teşekkürler" },
      sample: { platform: "Trendyol Go by Uber Eats", orderNumber: "47", platformCodes: "TY-45821 / 1E1", total: "135.00" },
      messages: {}
    }
  };
  const fetch = function () {
    return Promise.resolve({ ok: true, json: function () { return Promise.resolve(template); } });
  };
  vm.runInNewContext(source, { window: window, document: document, fetch: fetch });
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
