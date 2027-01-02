// The menu import's review page keeps its work in the tab (WAS-425, WAS-426): what menu-import-kept.js keeps, brings back and
// forgets, against a small stand-in for the page. A real reload is OwnChannelMenuImportBrowserTests.
const test = require("node:test");
const assert = require("node:assert/strict");
const kept = require("../../../src/Wasla.Web/wwwroot/js/own-channel/menu-import-kept.js");

const ADDRESS = "/own-channel/menu/import/review";

/** One tab: its storage lives on while pages come and go. */
function storage({ refuses = false, limit = Infinity } = {}) {
  const entries = new Map();
  const check = function () { if (refuses) throw new Error("storage is switched off"); };
  return {
    entries,
    getItem(key) { check(); return entries.has(key) ? entries.get(key) : null; },
    setItem(key, value) {
      check();
      if (value.length > limit) throw new Error("storage is full");
      entries.set(key, value);
    },
    removeItem(key) { check(); entries.delete(key); }
  };
}

function open(sessionStorage, { review, restore, over, top = 0 } = {}) {
  const listeners = { doc: {}, win: {} };
  const on = (target) => (name, run) => { (listeners[target][name] ||= []).push(run); };
  const fire = (target, name, event) => (listeners[target][name] || []).forEach((run) => run(event || {}));
  const language = { href: "/culture/set?culture=ar-SA&returnUrl=%2Fown-channel%2Fmenu%2Fimport%2Ftrendyol-go",
    getAttribute() { return this.href; }, setAttribute(_, value) { this.href = value; } };
  const reviewForm = review && { getAttribute: (name) => ({ action: ADDRESS })[name] };
  const restoreForm = restore && { posted: null, inputs: [],
    getAttribute: (name) => ({ "data-lost": ADDRESS + "?lost=True" })[name],
    appendChild(input) { this.inputs.push(input); },
    submit() { this.posted = this.inputs.map((input) => [input.name, input.value]); } };
  const page = { address: null, replaced: null, reloads: 0, language, form: restoreForm, fields: review, scrolledTo: null };
  const win = {
    sessionStorage,
    scrollY: top,
    FormData: function () { return page.fields; },
    history: { state: null, replaceState(_, __, address) { page.address = address; } },
    location: { hash: "", replace(address) { page.replaced = address; }, reload() { page.reloads += 1; } },
    scrollTo(_, y) { page.scrolledTo = y; },
    addEventListener: on("win"),
    document: {
      hidden: false,
      addEventListener: on("doc"),
      createElement: () => ({}),
      querySelector: (selector) => ({ "[data-import-over]": over, "[data-import-review]": reviewForm, "[data-import-restore]": restoreForm })[selector] || null,
      querySelectorAll: () => [language]
    }
  };
  kept.bind(win);
  page.hide = () => { win.document.hidden = true; fire("doc", "visibilitychange"); };
  page.leave = () => fire("win", "pagehide");
  page.comeBack = () => fire("win", "pageshow", { persisted: true });
  page.click = (isLeave, event) => fire("doc", "click", { button: 0, ...event, target: { closest: () => (isLeave ? {} : null) } });
  return page;
}

const LIST = [["__RequestVerificationToken", "old"], ["list", "sealed"], ["applied", "-10"], ["p0.name", "Künefe"], ["p0.price", "120,00"], ["p0.add", "1"]];

test("what is typed until the page goes comes back, with the new page's own antiforgery token", () => {
  for (const how of ["hide", "leave"]) {
    const tab = storage();
    const review = open(tab, { review: LIST });
    assert.equal(review.address, ADDRESS);
    // The language menu of a page that came from Trendyol Go or a file leads back to the list, not to a new one.
    assert.equal(review.language.href, "/culture/set?culture=ar-SA&returnUrl=" + encodeURIComponent(ADDRESS));

    // A price changes, and the product is left out: a cleared box sends nothing.
    review.fields = [["__RequestVerificationToken", "old"], ["list", "sealed"], ["applied", "-10"], ["p0.name", "Künefe"], ["p0.price", "99"], ["p0.description", "two\nlines"]];
    review[how]();
    assert.deepEqual(open(tab, { restore: true }).form.posted, [["list", "sealed"], ["applied", "-10"], ["p0.name", "Künefe"], ["p0.price", "99"], ["p0.description", "two\nlines"]]);
  }
});

test("the list opens at the same height after a reload, and a new one at its top", () => {
  const tab = storage();
  open(tab, { review: LIST, top: 640 }).leave();
  open(tab, { restore: true });
  const again = open(tab, { review: LIST });
  assert.equal(again.scrolledTo, 640);
  again.leave();
  assert.equal(open(tab, { review: [["list", "another"]] }).scrolledTo, null);
});

test("a new list takes the place of the old one at once", () => {
  const tab = storage();
  open(tab, { review: LIST });
  open(tab, { review: [["list", "another"]] });
  assert.deepEqual(open(tab, { restore: true }).form.posted, [["list", "another"]]);
});

test("nothing is kept after the list was added or the restaurant left it", () => {
  const tab = storage();
  open(tab, { review: LIST }).leave();
  open(tab, { over: {} });
  assert.equal(tab.entries.size, 0);

  const left = open(tab, { review: LIST });
  left.click(true);
  left.leave();
  left.hide();
  assert.equal(tab.entries.size, 0);

  // The list in a new tab's link, a press that was stopped and went on, and any other link of the panel keep it.
  for (const clicks of [[[true, { ctrlKey: true }]], [[true], [false]], [[false]]]) {
    const stays = open(tab, { review: LIST });
    clicks.forEach((click) => stays.click(...click));
    stays.leave();
    assert.equal(tab.entries.size, 1);
  }
});

test("a page the browser still had is loaded again when its list is over", () => {
  const tab = storage();
  const review = open(tab, { review: LIST });
  review.leave();
  review.comeBack();
  assert.equal(review.reloads, 0);
  review.leave();
  open(tab, { over: {} });
  review.comeBack();
  assert.equal(review.reloads, 1);
});

test("without anything kept the page says so once, and so does one that cannot be read", () => {
  for (const value of [null, "{", "null", "{\"fields\":5}"]) {
    const tab = storage();
    if (value) tab.entries.set(kept.STORAGE_KEY, value);
    const page = open(tab, { restore: true });
    assert.deepEqual([page.replaced, page.form.posted, tab.entries.size], [ADDRESS + "?lost=True", null, 0]);
  }
});

test("a list that never arrives is not asked for without end", () => {
  const tab = storage();
  open(tab, { review: LIST }).leave();
  for (let i = 0; i < kept.MOST_TRIES; i++) assert.ok(open(tab, { restore: true }).form.posted);
  const last = open(tab, { restore: true });
  assert.deepEqual([last.replaced, last.form.posted, tab.entries.size], [ADDRESS + "?lost=True", null, 0]);

  // One that arrived starts counting again.
  open(tab, { review: LIST }).leave();
  open(tab, { restore: true });
  open(tab, { review: LIST }).leave();
  for (let i = 0; i < kept.MOST_TRIES; i++) assert.ok(open(tab, { restore: true }).form.posted);
});

test("with storage switched off or full the page works as before and nothing old is left", () => {
  for (const tab of [storage({ refuses: true }), storage({ limit: 60 })]) {
    tab.entries.set(kept.STORAGE_KEY, "{\"fields\":[[\"list\",\"old\"]]}");
    const review = open(tab, { review: LIST });
    assert.equal(review.address, null);
    assert.match(review.language.href, /trendyol-go$/);
    review.click(true);
    review.leave();
    review.comeBack();
    assert.equal(review.reloads, 0);
    assert.equal(open(tab, { restore: true }).replaced, ADDRESS + "?lost=True");
    open(tab, { over: {} });
  }

  // Full only after something was typed: the older state does not come back in its place.
  const tab = storage({ limit: 200 });
  const review = open(tab, { review: LIST });
  review.fields = LIST.concat([["p0.description", "x".repeat(200)]]);
  review.leave();
  assert.equal(tab.entries.size, 0);
});
