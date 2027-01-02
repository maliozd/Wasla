const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

// The locale the page scripts give to Intl (wasla-locale.js): Latin digits in Arabic, and no change for the other languages.

const scripts = path.join(__dirname, "..", "..", "..", "src", "Wasla.Web", "wwwroot", "js");
const { withLatinDigits } = require(path.join(scripts, "wasla-locale.js"));

const AT = new Date("2027-01-02T17:23:05Z");
const LIRA = { style: "currency", currency: "TRY", currencyDisplay: "narrowSymbol" };
const TIME = { timeZone: "Europe/Istanbul", calendar: "gregory", timeStyle: "short" };
const DAY = { timeZone: "Europe/Istanbul", calendar: "gregory", dateStyle: "short", timeStyle: "short" };

/** Without the marks that only set the reading direction. */
const visible = text => text.replace(/[\u200e\u200f\u061c]/g, "").replace(/\u00a0/g, " ");
const money = (locale, amount) => new Intl.NumberFormat(locale, LIRA).format(amount);
const when = (locale, options) => new Intl.DateTimeFormat(locale, options).format(AT);

test("Arabic amounts, counts and times have Latin digits, a comma for thousands and a point for decimals", () => {
  const arabic = withLatinDigits("ar-SA");
  assert.equal(visible(money(arabic, 1080)), "1,080.00 ₺");
  assert.equal(visible(money(arabic, -1080.5)), "-1,080.50 ₺");
  assert.equal(new Intl.NumberFormat(arabic).format(1250), "1,250");
  assert.equal(when(arabic, TIME), "8:23 م");
  assert.equal(visible(when(arabic, DAY)), "2/1/2027، 8:23 م");
});

test("Turkish, English and Russian are written exactly as without it", () => {
  for (const culture of ["tr-TR", "en-US", "ru-RU"]) {
    const locale = withLatinDigits(culture);
    for (const amount of [0, 1080, -1234567.5]) {
      assert.equal(money(locale, amount), money(culture, amount), culture);
      assert.equal(new Intl.NumberFormat(locale).format(amount), new Intl.NumberFormat(culture).format(amount), culture);
    }
    for (const options of [TIME, DAY, { ...DAY, dateStyle: undefined, timeStyle: undefined, day: "numeric", month: "short" }])
      assert.equal(when(locale, options), when(culture, options), culture);
  }
});

test("without a culture it is Turkish", () => {
  assert.equal(money(withLatinDigits(undefined), 1080), "₺1.080,00");
  assert.equal(money(withLatinDigits(""), 1080), "₺1.080,00");
});

test("every page script that formats numbers or times says which digits it writes", () => {
  const unnamed = [];
  const files = fs.readdirSync(scripts, { recursive: true }).map(String).filter(file => file.endsWith(".js"));
  assert.ok(files.length > 50, "the scripts are found");
  for (const file of files) {
    fs.readFileSync(path.join(scripts, file), "utf8").split(/\r?\n/).forEach((line, i) => {
      if (!/Intl\.(NumberFormat|DateTimeFormat)\(|\.toLocale(Time|Date)?String\(/.test(line)) return;
      // A machine-readable day, Turkish, and a locale that was made with withLatinDigits before.
      if (/withLatinDigits|numberingSystem: "latn"|\("(en-CA|tr-TR)"|\(locale[,)]|\(undefined, options\)/.test(line)) return;
      unnamed.push(file + ":" + (i + 1) + ": " + line.trim());
    });
  }
  assert.deepEqual(unnamed, []);
});
