// WAS-405: the open tabs of one browser follow a language change. A fake browser with several tabs on one address: they
// share the culture cookie and localStorage, whose changes reach every tab but the one that made them, and a manual clock.
const test = require("node:test");
const assert = require("node:assert/strict");
const language = require("../../../src/Wasla.Web/wwwroot/js/wasla-language.js");

function settle() {
  return new Promise(function (resolve) { setImmediate(resolve); });
}

function browser(first) {
  let now = 1000;
  let seq = 1;
  const timers = new Map();
  const tabs = [];
  const stored = new Map();
  const web = {
    cookie: first || "tr-TR",
    // What the server answers for a page: its language comes from the cookie.
    answer: function () { return { ok: true, redirected: false, body: "<!DOCTYPE html>\n<html lang=\"" + web.cookie + "\" dir=\"ltr\">" }; },
    asked: 0
  };

  async function advance(ms) {
    const until = now + ms;
    await settle();
    for (;;) {
      const due = [...timers.entries()].filter(function (t) { return t[1].at <= until; }).sort(function (a, b) { return a[1].at - b[1].at; })[0];
      if (!due) break;
      timers.delete(due[0]);
      now = due[1].at;
      due[1].fn();
      await settle();
    }
    now = until;
    await settle();
  }

  /** A tab whose page came from the server now. on(...) fires an event; open is what doc.querySelector(OPEN) finds. */
  function tab(options) {
    const listeners = { window: {}, document: {} };
    const listen = function (target) {
      return function (type, fn) { (listeners[target][type] = listeners[target][type] || []).push(fn); };
    };
    const it = { open: false, reloads: 0, requests: [], lang: (options && options.lang) || web.cookie };
    const doc = {
      documentElement: { lang: it.lang },
      hidden: false,
      get cookie() { return "x=1; .AspNetCore.Culture=" + encodeURIComponent("c=" + web.cookie + "|uic=" + web.cookie); },
      querySelector: function (selector) { return selector === language.OPEN && it.open ? {} : null; },
      addEventListener: listen("document")
    };
    const win = {
      document: doc,
      location: { href: "http://a.test/orders?page=2", reload: function () { it.reloads += 1; } },
      Date: { now: function () { return now; } },
      setTimeout: function (fn, ms) { const id = seq++; timers.set(id, { fn: fn, at: now + ms }); return id; },
      clearTimeout: function (id) { timers.delete(id); },
      addEventListener: listen("window"),
      localStorage: {
        getItem: function (key) { return stored.has(key) ? stored.get(key) : null; },
        setItem: function (key, value) {
          stored.set(key, value);
          tabs.forEach(function (other) { if (other !== it) other.on("window", "storage", { key: key }); });
        }
      },
      fetch: function (url, init) {
        if (init && init.method === "POST") return new Promise(function (resolve) { it.requests.push(resolve); });
        web.asked += 1;
        it.askedFor = url;
        const answer = web.answer();
        if (answer instanceof Error) return Promise.reject(answer);
        return Promise.resolve({ ok: answer.ok, redirected: answer.redirected, text: function () { return Promise.resolve(answer.body); } });
      }
    };
    it.window = win;
    it.document = doc;
    it.on = function (target, type, event) { (listeners[target][type] || []).forEach(function (fn) { fn(event || {}); }); };
    tabs.push(it);
    it.api = language.start(win);
    return it;
  }

  return {
    web: web,
    tab: tab,
    advance: advance,
    /** The language is chosen in a tab: the server sets the cookie, and that tab's next page comes in it. */
    choose: async function (culture) {
      web.cookie = culture;
      const changed = tab();
      await settle();
      return changed;
    }
  };
}

function field(values) {
  return Object.assign({ isConnected: true, type: "text", value: "", defaultValue: "", closest: function () { return null; } }, values);
}

test("every other tab follows once, at its own address; the tab that changed the language does not load again", async function () {
  const b = browser();
  const orders = b.tab();
  const settings = b.tab();

  const changed = await b.choose("ar-SA");
  await b.advance(60000);

  assert.equal(orders.reloads, 1);
  assert.equal(settings.reloads, 1);
  assert.equal(changed.reloads, 0);
  assert.equal(orders.askedFor, "http://a.test/orders?page=2");
});

test("no loop: the pages that followed tell nobody, and a page already in the language stays", async function () {
  const b = browser();
  b.tab();
  await b.choose("ar-SA");
  await b.advance(5000);
  const asked = b.web.asked;

  // What the reload brings: a page in the new language.
  const followed = b.tab();
  const alreadyRight = b.tab();
  followed.on("window", "storage", { key: language.STORAGE_KEY });
  alreadyRight.on("document", "visibilitychange");
  await b.advance(60000);

  assert.equal(followed.reloads + alreadyRight.reloads, 0);
  assert.equal(b.web.asked, asked);
});

test("a tab waits while something is open and follows when it is closed", async function () {
  const b = browser();
  const tab = b.tab();
  tab.open = true;
  await b.choose("en-US");
  await b.advance(120000);
  assert.equal(tab.reloads, 0);
  assert.equal(b.web.asked, 0);

  tab.open = false;
  await b.advance(1000);
  assert.equal(tab.reloads, 1);
});

test("the places where something is open are the ones the application uses", function () {
  [".modal.show", ".offcanvas.show", ".dropdown-menu.show", "dialog[open]", ".wasla-toast", "[data-request-notice]", "[data-language-stays]"].forEach(function (selector) {
    assert.ok(language.OPEN.includes(selector), selector);
  });
});

test("typed text that is not saved holds the page; taken back, sent away with its form or saved at once it does not", async function () {
  const b = browser();
  const tab = b.tab();
  const name = field({ value: "Ayşe" });
  tab.on("document", "input", { target: name });
  tab.on("document", "change", { target: field({ type: "checkbox", value: "on", checked: true, defaultChecked: false, closest: function (s) { return s === "[data-saves-itself]" ? {} : null; } }) });
  await b.choose("ru-RU");
  await b.advance(120000);
  assert.equal(tab.reloads, 0);

  name.value = "";
  await b.advance(1000);
  assert.equal(tab.reloads, 1);
});

test("what counts as changed, for each kind of control", function () {
  const option = function (selected, defaultSelected) { return { selected: selected, defaultSelected: defaultSelected }; };
  assert.equal(language.isChanged(field({ value: "a", defaultValue: "a" })), false);
  assert.equal(language.isChanged(field({ value: "b", defaultValue: "a" })), true);
  assert.equal(language.isChanged({ type: "radio", checked: true, defaultChecked: false }), true);
  assert.equal(language.isChanged({ type: "checkbox", checked: true, defaultChecked: true }), false);
  assert.equal(language.isChanged({ type: "file", files: [{}] }), true);
  assert.equal(language.isChanged({ type: "select-one", options: [option(true, false), option(false, false)] }), false);
  assert.equal(language.isChanged({ type: "select-one", options: [option(false, false), option(true, false)] }), true);
  assert.equal(language.isChanged({ type: "select-one", options: [option(false, false), option(true, true)] }), false);
});

test("an approval, print or save on its way is never cut off, and its answer can still be read", async function () {
  const b = browser();
  const tab = b.tab();
  const answer = tab.window.fetch("/orders/1/approve", { method: "POST" });
  await b.choose("ar-SA");
  await b.advance(60000);
  assert.equal(tab.reloads, 0);

  tab.requests[0]("approved");
  assert.equal(await answer, "approved");
  await b.advance(1000);
  assert.equal(tab.reloads, 0, "the page still shows the answer");
  await b.advance(4000);
  assert.equal(tab.reloads, 1);
});

test("a held press and the moments after it hold the page", async function () {
  const b = browser();
  const tab = b.tab();
  tab.on("document", "pointerdown");
  await b.choose("ar-SA");
  await b.advance(20000);
  assert.equal(tab.reloads, 0);
  tab.on("document", "pointerup");
  await b.advance(2000);
  assert.equal(tab.reloads, 0);
  await b.advance(2000);
  assert.equal(tab.reloads, 1);
});

test("a page that is leaving, for example with a form the server is still working on, is not loaded again", async function () {
  const b = browser();
  const tab = b.tab();
  tab.on("window", "beforeunload");
  await b.choose("ar-SA");
  await b.advance(240000);
  assert.equal(tab.reloads, 0);
});

test("a page's own reason holds it, and it can keep something right before it goes", async function () {
  const b = browser();
  const tab = b.tab();
  let stays = true;
  const order = [];
  tab.api.holdWhile(function () { return stays; });
  tab.api.beforeReload(function () { order.push("kept, reloads " + tab.reloads); });
  await b.choose("ar-SA");
  await b.advance(30000);
  assert.deepEqual(order, []);
  stays = false;
  await b.advance(1000);
  assert.deepEqual(order, ["kept, reloads 0"]);
  assert.equal(tab.reloads, 1);
});

test("without a connection the page stays and asks again later", async function () {
  const b = browser();
  const tab = b.tab();
  const answer = b.web.answer;
  b.web.answer = function () { return new Error("offline"); };
  await b.choose("ar-SA");
  await b.advance(29000);
  assert.equal(b.web.asked, 1);
  assert.equal(tab.reloads, 0);
  b.web.answer = answer;
  await b.advance(2000);
  assert.equal(tab.reloads, 1);
});

test("a page that would become a sign-in page, an error or a page in another language stays, without asking again", async function () {
  for (const answer of [
    { ok: true, redirected: true, body: "<html lang=\"ar-SA\">" },
    { ok: false, redirected: false, body: "<html lang=\"ar-SA\">" },
    { ok: true, redirected: false, body: "<html lang=\"tr-TR\">" }
  ]) {
    const b = browser();
    const tab = b.tab();
    b.web.answer = function () { return answer; };
    await b.choose("ar-SA");
    await b.advance(300000);
    assert.equal(tab.reloads, 0);
    assert.equal(b.web.asked, 1);
  }
});

test("changed back before a waiting tab followed: nothing to do", async function () {
  const b = browser("tr-TR");
  const tab = b.tab();
  tab.open = true;
  await b.choose("ar-SA");
  await b.advance(5000);
  await b.choose("tr-TR");
  tab.open = false;
  await b.advance(60000);
  assert.equal(tab.reloads, 0);
  assert.equal(tab.askedFor, undefined, "it did not even ask");
});

test("a tab that was asleep looks when it is shown again, also from the back/forward cache", async function () {
  const b = browser();
  const slept = b.tab();
  const cached = b.tab();
  b.web.cookie = "ar-SA"; // changed on a page that does not tell the others

  slept.document.hidden = true;
  slept.on("document", "visibilitychange");
  await b.advance(5000);
  assert.equal(slept.reloads, 0);
  slept.document.hidden = false;
  slept.on("document", "visibilitychange");
  cached.on("window", "beforeunload");
  cached.on("window", "pageshow", { persisted: true });
  await b.advance(100);
  assert.equal(slept.reloads, 1);
  assert.equal(cached.reloads, 1);
});

test("blocked storage, no cookie and an unreadable cookie change nothing", async function () {
  assert.equal(language.cookieLanguage(""), null);
  assert.equal(language.cookieLanguage(".AspNetCore.Culture=%E0%A4%A"), null);
  assert.equal(language.cookieLanguage("a=b; .AspNetCore.Culture=c%3Dru-RU%7Cuic%3Dru-RU"), "ru-RU");

  const b = browser();
  const tab = b.tab();
  tab.window.localStorage.getItem = function () { throw new Error("blocked"); };
  assert.doesNotThrow(function () { language.start(tab.window); });
});
