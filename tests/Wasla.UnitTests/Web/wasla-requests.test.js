// The shared request helper of the tenant layouts (wasla-requests.js): what counts as no internet, an ended session or a
// missing answer, what the page says, and when a stopped form can be sent again.
const test = require("node:test");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const { source } = require("./wasla-requests-in-page.js");

const LABELS = { offline: "No internet.", "signed-out": "Session ended.", "signed-out-change": "Session ended, not saved.", "sign-in": "Sign in" };

function element() {
  return {
    attrs: {}, children: [], className: "", textContent: "", removed: false,
    setAttribute(name, value) { this.attrs[name] = value; },
    getAttribute(name) { return this.attrs[name] ?? null; },
    appendChild(child) { this.children.push(child); },
    prepend(child) { this.children.unshift(child); },
    remove() { this.removed = true; }
  };
}

function page({ online = true, answer = null, href = "https://alpha.app.wasla.local/settings/orders?a=1", navigation } = {}) {
  const toasts = element();
  const inDialog = element();
  const listeners = {};
  const sent = [];
  const timers = [];
  const replaced = [];
  const notices = () => [...toasts.children, ...inDialog.children].filter((n) => !n.removed);
  const url = new URL(href);
  const window = {
    navigator: { onLine: online },
    location: { href, pathname: url.pathname, search: url.search },
    history: { state: null, replaceState: (state, title, to) => { replaced.push(to); } },
    navigation,
    WaslaToast: { region: () => toasts },
    document: {
      currentScript: { getAttribute: (name) => LABELS[name.replace("data-label-", "")] ?? null },
      createElement: element,
      querySelectorAll: () => notices(),
      querySelector: () => notices().find((n) => n.attrs["data-request-notice"] === "offline") ?? null
    },
    addEventListener: (name, fn) => { listeners[name] = fn; },
    setTimeout: (fn, ms) => { timers.push({ fn, ms }); },
    fetch: (to) => { sent.push(to); return answer instanceof Error ? Promise.reject(answer) : Promise.resolve(answer); }
  };
  vm.runInNewContext(source, { window, URL, Promise });
  return { requests: window.WaslaRequests, window, inDialog, notices, listeners, sent, timers, replaced };
}

test("without a network nothing is sent", async () => {
  const p = page({ online: false });
  assert.equal((await p.requests.send("/x")).problem, "offline");
  assert.deepEqual(p.sent, []);
});

test("an ended session is a 401 or a redirect to the sign-in page, and nothing else", async () => {
  const problem = async (answer) => (await page({ answer }).requests.send("/x")).problem;
  assert.equal(await problem({ status: 401 }), "signedOut");
  assert.equal(await problem({ status: 200, redirected: true, url: "https://alpha.app.wasla.local/auth/login?ReturnUrl=%2Fx" }), "signedOut");
  assert.equal(await problem({ status: 200, redirected: true, url: "https://alpha.app.wasla.local/settings/orders" }), null);
  assert.equal(await problem({ status: 500 }), null);
  assert.equal(await problem(new TypeError("Failed to fetch")), "noAnswer");
});

test("no internet is said once, and goes when the connection is back", () => {
  const p = page();
  assert.equal(p.requests.showProblem("offline", { change: true }), true);
  assert.equal(p.requests.showProblem("offline"), true);
  assert.equal(p.notices().length, 1);
  assert.equal(p.notices()[0].children[0].textContent, LABELS.offline);
  p.listeners.online();
  assert.equal(p.notices().length, 0);
});

test("an ended session offers to sign in and to come back here, inside the dialog when there is one", () => {
  const p = page();
  p.requests.showProblem("signedOut", { change: true, container: p.inDialog });
  const [notice] = p.inDialog.children;
  assert.equal(notice.children[0].textContent, LABELS["signed-out-change"]);
  assert.equal(notice.children[1].href, "/auth/login?ReturnUrl=" + encodeURIComponent("/settings/orders?a=1"));
  p.listeners.online();
  assert.equal(p.notices().length, 1, "only the no-internet notice goes with the connection");

  p.requests.showProblem("signedOut");
  assert.equal(p.notices().length, 1);
  assert.equal(p.notices()[0].children[0].textContent, LABELS["signed-out"]);
  assert.equal(p.inDialog.children.filter((n) => !n.removed).length, 0, "outside a dialog it stands with the toasts");
});

test("a missing answer is left to the page to explain", () => {
  const p = page();
  assert.equal(p.requests.showProblem("noAnswer", { change: true }), false);
  assert.equal(p.requests.showProblem(null), false);
  assert.equal(p.notices().length, 0);
});

test("a stopped submission can be sent again: at once where the browser reports it, otherwise after a while", () => {
  let navigate = null;
  const p = page({ navigation: { addEventListener: (name, fn) => { if (name === "navigate") navigate = fn; } } });
  let again = 0;
  p.requests.submissionStopped(() => again++);
  const signal = { addEventListener: (name, fn) => { if (name === "abort") signal.abort = fn; } };
  navigate({ signal });
  assert.equal(again, 0, "not while the submission is on its way");
  signal.abort();
  assert.equal(again, 1);
  assert.equal(p.timers.length, 0);

  const old = page();
  old.requests.submissionStopped(() => again++);
  assert.equal(old.timers[0].ms, 15000);
});

test("the mark that a form was not saved leaves the address, and only it", () => {
  assert.deepEqual(page({ href: "https://alpha.app.wasla.local/settings/users/create?notSaved=1" }).replaced, ["/settings/users/create"]);
  assert.deepEqual(page({ href: "https://alpha.app.wasla.local/x?a=1&notSaved=1#b" }).replaced, ["/x?a=1#b"]);
  assert.deepEqual(page().replaced, []);
});
