"use strict";

// The setup page of the own order page (WAS-410): what setup.js, setup-preview.js, share-card.js and orders-live-own-page.js decide
// without a page. The pages themselves are OwnChannelSetupBrowserTests.
const assert = require("node:assert/strict");
const test = require("node:test");
const path = require("node:path");

const scripts = path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js");
const setup = require(path.join(scripts, "own-channel/setup.js"));
const preview = require(path.join(scripts, "own-channel/setup-preview.js"));
const card = require(path.join(scripts, "own-channel/share-card.js"));
const live = require(path.join(scripts, "orders/orders-live-own-page.js"));

/** A tab's storage that holds so many characters and no more. */
function tab(room = Infinity) {
  const values = new Map();
  return {
    sessionStorage: {
      getItem: (key) => (values.has(key) ? values.get(key) : null),
      setItem: (key, value) => {
        if (value.length > room) throw new Error("QuotaExceededError");
        values.set(key, value);
      }
    }
  };
}

test("each form is kept by itself, and forgotten when it is saved", () => {
  const win = tab();
  setup.keep(win, "phone", [["ContactPhone", "0212"]]);
  setup.keep(win, "product-new", [["Name", "Künefe"]]);
  setup.keep(win, "phone", null);
  assert.deepEqual(setup.readKept(win), { "product-new": [["Name", "Künefe"]] });
});

test("a photo that does not fit is left out rather than the words", () => {
  const win = tab(200);
  setup.keep(win, "product-new", [["Name", "Künefe"], ["Photo.Small", "x".repeat(300)], ["Photo.Zoom", "100"]]);
  assert.deepEqual(setup.readKept(win), { "product-new": [["Name", "Künefe"]] });
});

test("what one person typed is not for the next one in the same tab", () => {
  const win = tab();
  setup.claim(win, "ayse");
  setup.keep(win, "phone", [["ContactPhone", "0212"]]);
  setup.claim(win, "ayse");
  assert.deepEqual(setup.readKept(win).phone, [["ContactPhone", "0212"]]);
  setup.claim(win, "mehmet");
  assert.deepEqual(setup.readKept(win), { user: "mehmet" });
});

test("a step keeps only what was changed, and that stands over what is stored by then", () => {
  const served = [["OffersPickup", "true"], ["PickupAddress", "Old"], ["DeliveryFee", "40"], ["MealCards", "1"], ["MealCards", "2"]];
  const typed = [["PickupAddress", "New"], ["DeliveryFee", "40"], ["MealCards", "1"]];
  const kept = setup.changedFields(served, typed);
  assert.deepEqual(kept, [["OffersPickup", null], ["PickupAddress", "New"], ["MealCards", "1"]]);
  // A colleague changed the fee and the address meanwhile.
  const stored = [["OffersPickup", "true"], ["PickupAddress", "Theirs"], ["DeliveryFee", "55"], ["MealCards", "1"], ["MealCards", "2"]];
  assert.deepEqual(setup.over(stored, kept), [["DeliveryFee", "55"], ["PickupAddress", "New"], ["MealCards", "1"]]);
  assert.deepEqual(setup.changedFields(served, served), []);
});

test("what cannot be read is nothing that was typed", () => {
  for (const text of ["", "null", "7", "{"]) {
    const win = tab();
    win.sessionStorage.setItem(setup.STORAGE_KEY, text);
    assert.deepEqual(setup.readKept(win), {});
  }
  assert.deepEqual(setup.readKept({ get sessionStorage() { throw new Error("SecurityError"); } }), {});
});

test("the address of a state does not say again what was just saved", () => {
  assert.equal(setup.lasting("https://a.test/own-channel?step=menu&saved=1", "https://a.test/"), "/own-channel?step=menu");
  assert.equal(setup.lasting("/own-channel?step=menu&product=2", "https://a.test/own-channel"), "/own-channel?step=menu&product=2");
});

test("the same hours go to every day once, and again only when they are others", () => {
  const first = setup.copyHours(null, "11:00", "23:00");
  assert.notEqual(first, null);
  assert.equal(setup.copyHours(first, "11:00", "23:00"), null);
  assert.notEqual(setup.copyHours(first, "12:00", "23:00"), null);
});

function form(fields) {
  return { fields, elements: { namedItem: (name) => (name in fields ? { value: fields[name] } : null) } };
}

// Node has FormData, but not one of a form.
class FormData {
  constructor(source) { this.values = new Map(Object.entries(source ? source.fields : {})); }
  get(name) { return this.values.has(name) ? this.values.get(name) : null; }
  set(name, value) { this.values.set(name, value); }
  delete(name) { this.values.delete(name); }
  keys() { return this.values.keys(); }
}
globalThis.FormData = FormData;

test("the preview is told that there is a photo, and is not sent it", () => {
  const sent = preview.fieldsOf(form({ Name: "Künefe", "Photo.Small": "AA", "Photo.Large": "BB", "Photo.Source": "CC", "Photo.Remove": "false" }), { draft: "Product", product: "7" });
  assert.deepEqual(Object.fromEntries(sent.values), { Name: "Künefe", "Photo.Remove": "false", for: "Product", product: "7", photo: "true" });
  assert.equal(preview.fieldsOf(form({ "Photo.Small": "", "Photo.Remove": "true" }), { draft: "Product" }).get("photo"), "false");
  assert.equal(preview.fieldsOf(form({ "Photo.Small": "", "Photo.Remove": "false" }), { draft: "Product" }).get("photo"), null);
});

test("the photo in the form stands where the page left its place", () => {
  const html = "<img src=\"about:blank#draft-small\">{\"large\":\"about:blank#draft-large\"}";
  assert.equal(preview.withPhoto(html, form({ "Photo.Small": "AA", "Photo.Large": "BB" })), "<img src=\"data:image/jpeg;base64,AA\">{\"large\":\"data:image/jpeg;base64,BB\"}");
  assert.equal(preview.withPhoto(html, form({ "Photo.Small": "" })), html);
});

test("a long name or address becomes smaller until it fits the card", () => {
  const measure = (letters) => (size) => letters * size * 0.5;
  assert.equal(card.fitted(95, 950, measure(10)), 95);
  const size = card.fitted(95, 950, measure(40));
  assert.ok(size < 95 && measure(40)(size) <= 950, `${size}`);
});

test("the live screen shows a closed page until it was opened again, whatever an older answer says", () => {
  const at = (minute, stopped) => ({ serverTimeUtc: `2027-01-02T10:0${minute}:00Z`, ownPageStopped: stopped });
  assert.equal(live.isClosed(at(1, true), null), true);
  assert.equal(live.isClosed(at(1, false), null), false);
  const reopened = live.momentOf({ headers: new Headers({ Date: "Sat, 02 Jan 2027 10:01:58 GMT" }) });
  assert.equal(live.isClosed(at(1, true), reopened), false);
  assert.equal(live.isClosed(at(2, true), reopened), false);
  // Somebody closed it once more.
  assert.equal(live.isClosed(at(3, true), reopened), true);
});
