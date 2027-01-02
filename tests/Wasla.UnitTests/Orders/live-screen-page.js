// The Live Screen as a whole page, without a browser (WAS-372). openLiveScreen() runs the scripts LiveDisplay.cshtml
// names, in its order, on a small made-up page with its own clock and server. A test then does what a person and the
// server do and looks at what stands on the page and what was sent. It never names a file or a function of the Live
// Screen, so it goes on telling the same when their code moves to other files.
//
// What it is not: a browser. It knows no styles, so it lays orders out by a plain rule (rectOf) and does not tell whether
// something looks right. The pictures and the browser tests do that.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { pathToFileURL } = require("node:url");

const WEB = path.join(__dirname, "../../../src/Wasla.Web");
const VIEW = path.join(WEB, "Areas/Tenant/Views/Orders/LiveDisplay.cshtml");

// ---------------------------------------------------------------- the page's elements

const VOID = new Set(["input", "img", "br", "hr"]);
const ENTITIES = { amp: "&", lt: "<", gt: ">", quot: "\"", "#039": "'", "#39": "'" };
const decode = text => text.replace(/&(amp|lt|gt|quot|#0?39);/g, (_, name) => ENTITIES[name]);
const encode = text => String(text).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;" }[c]));

class Target {
  constructor() { this.listeners = []; }
  addEventListener(type, handler, options) {
    const capture = options === true || !!(options && options.capture);
    if (!handler || this.listeners.some(l => l.type === type && l.handler === handler && l.capture === capture)) return;
    this.listeners.push({ type, handler, capture, once: !!(options && options.once) });
  }
  removeEventListener(type, handler, options) {
    const capture = options === true || !!(options && options.capture);
    this.listeners = this.listeners.filter(l => !(l.type === type && l.handler === handler && l.capture === capture));
  }
  /** Down from the window to the element and up again, like a browser. */
  dispatchEvent(event) {
    event.target = this;
    const way = [];
    for (let node = this; node; node = node.parentElement || (node === node.ownerDocument?.documentElement ? node.ownerDocument : node.defaultView || null)) way.push(node);
    const call = (node, capture) => {
      for (const l of node.listeners.slice()) {
        if (event.stoppedAtOnce) return;
        if (l.type !== event.type || l.capture !== capture || !node.listeners.includes(l)) continue;
        if (l.once) node.listeners = node.listeners.filter(other => other !== l);
        event.currentTarget = node;
        l.handler.call(node, event);
      }
    };
    for (const node of way.slice().reverse()) if (!event.stopped) call(node, true);
    for (const node of event.bubbles ? way : way.slice(0, 1)) if (!event.stopped) call(node, false);
    return !event.defaultPrevented;
  }
}

class PageEvent {
  constructor(type, init) { Object.assign(this, { bubbles: false, detail: null, button: 0, defaultPrevented: false }, init); this.type = type; }
  preventDefault() { this.defaultPrevented = true; }
  stopPropagation() { this.stopped = true; }
  stopImmediatePropagation() { this.stopped = true; this.stoppedAtOnce = true; }
}

/** Notes that something was written on the page, also when it is what stood there before: page.written() lists it. */
function wrote(el, what) { if (el.ownerDocument.written && el.isConnected) el.ownerDocument.written.push({ el, what }); }

// The way up is private in both, so a failed comparison prints the element and not the whole page through it.
class Text {
  #parent = null;
  constructor(text) { this.nodeType = 3; this.data = String(text); }
  get parentElement() { return this.#parent; }
  set parentElement(node) { this.#parent = node; }
  get textContent() { return this.data; }
  set textContent(value) { this.data = String(value); }
  get nextSibling() { return sibling(this, this.parentElement?.childNodes); }
  remove() { this.parentElement?.removeChild(this); }
}

function sibling(node, nodes) { return (nodes && nodes[nodes.indexOf(node) + 1]) || null; }

class Element extends Target {
  #parent = null;
  #doc;
  get parentElement() { return this.#parent; }
  set parentElement(node) { this.#parent = node; }
  get ownerDocument() { return this.#doc; }
  constructor(tag, doc) {
    super();
    this.nodeType = 1; this.tagName = tag.toUpperCase(); this.#doc = doc;
    this.childNodes = []; this.attrs = new Map();
    this.scrollTop = 0; this.value = ""; this.checked = false; this.dataset = {};
    const values = new Map();
    this.style = { setProperty: (name, value) => values.set(name, String(value)), removeProperty: name => values.delete(name), getPropertyValue: name => values.get(name) || "", get cssText() { return [...values].map(([name, value]) => name + ": " + value + ";").sort().join(" "); } };
    const self = this;
    const names = () => (self.attrs.get("class") || "").split(/\s+/).filter(Boolean);
    const write = list => { if (list.length || self.attrs.has("class")) self.setAttribute("class", list.join(" ")); };
    this.classList = {
      contains: name => names().includes(name),
      add: (...more) => { if (more.some(name => !names().includes(name))) write([...new Set([...names(), ...more])]); },
      remove: (...gone) => { if (gone.some(name => names().includes(name))) write(names().filter(name => !gone.includes(name))); },
      toggle: (name, on) => {
        const wanted = on === undefined ? !names().includes(name) : !!on;
        if (wanted !== names().includes(name)) write(wanted ? [...names(), name] : names().filter(other => other !== name));
        return wanted;
      }
    };
  }
  get parentNode() { return this.parentElement; }
  get children() { return this.childNodes.filter(node => node.nodeType === 1); }
  get firstChild() { return this.childNodes[0] || null; }
  get firstElementChild() { return this.children[0] || null; }
  get nextSibling() { return sibling(this, this.parentElement?.childNodes); }
  get nextElementSibling() { return sibling(this, this.parentElement?.children); }
  get isConnected() { return this.ownerDocument.documentElement.contains(this); }
  get textContent() { return this.childNodes.map(node => node.textContent).join(""); }
  set textContent(value) { wrote(this, "text"); this.empty(); if (value != null && value !== "") this.append(new Text(value)); }
  get innerHTML() { return this.childNodes.map(markup).join(""); }
  set innerHTML(html) { this.empty(); parse(html, this.ownerDocument).forEach(node => this.append(node)); }
  setAttribute(name, value) { wrote(this, name); this.attrs.set(name, String(value)); }
  getAttribute(name) { return this.attrs.has(name) ? this.attrs.get(name) : null; }
  hasAttribute(name) { return this.attrs.has(name); }
  removeAttribute(name) { if (this.attrs.has(name)) wrote(this, name); this.attrs.delete(name); }
  contains(node) { for (; node; node = node.parentElement) if (node === this) return true; return false; }
  closest(selector) { for (let node = this; node; node = node.parentElement) if (node.matches(selector)) return node; return null; }
  matches(selector) { return alternatives(selector).some(way => fits(this, way, way.length - 1)); }
  querySelector(selector) { return this.find(selector, true)[0] || null; }
  querySelectorAll(selector) { return this.find(selector, false); }
  find(selector, first) {
    const ways = alternatives(selector), found = [];
    (function walk(node) {
      for (const child of node.childNodes) {
        if (child.nodeType !== 1) continue;
        if (ways.some(way => fits(child, way, way.length - 1))) { found.push(child); if (first) return true; }
        if (walk(child)) return true;
      }
      return false;
    })(this);
    return found;
  }
  empty() { while (this.childNodes.length) this.removeChild(this.childNodes[0]); }
  append(node) { this.insertBefore(node, null); }
  appendChild(node) { return this.insertBefore(node, null); }
  insertBefore(node, next) {
    // An order that already stood on the page and is put somewhere else.
    if (this.attrs.has("data-board-list") && node.nodeType === 1 && node.isConnected) this.ownerDocument.movedOrders += 1;
    node.remove();
    const at = next ? this.childNodes.indexOf(next) : this.childNodes.length;
    if (at < 0) throw new Error("insertBefore: the next node is not a child here");
    this.childNodes.splice(at, 0, node);
    node.parentElement = this;
    wrote(this, "parts");
    return node;
  }
  removeChild(node) {
    // A browser takes the keyboard focus from what leaves the page, also when it is put back at once.
    if (node.nodeType === 1 && node.contains(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = this.ownerDocument.body;
    this.childNodes.splice(this.childNodes.indexOf(node), 1);
    node.parentElement = null;
    wrote(this, "parts");
    return node;
  }
  remove() { if (this.parentElement) this.parentElement.removeChild(this); }
  replaceWith(node) { const parent = this.parentElement, next = this.nextSibling; this.remove(); parent.insertBefore(node, next); }
  get disabled() { return this.attrs.has("disabled"); }
  set disabled(on) {
    if (!on) { this.attrs.delete("disabled"); return; }
    this.attrs.set("disabled", "");
    if (this.ownerDocument.activeElement === this) this.ownerDocument.activeElement = this.ownerDocument.body;
  }
  focus() {
    const canTakeIt = (/^(BUTTON|INPUT|SELECT)$/.test(this.tagName) || this.attrs.has("tabindex") || (this.tagName === "A" && this.attrs.has("href"))) && !this.disabled;
    if (canTakeIt && isDrawn(this)) this.ownerDocument.activeElement = this;
  }
  blur() { if (this.ownerDocument.activeElement === this) this.ownerDocument.activeElement = this.ownerDocument.body; }
  getBoundingClientRect() { return rectOf(this); }
  getClientRects() { return isDrawn(this) ? [rectOf(this)] : []; }
  get offsetHeight() { return isDrawn(this) ? rectOf(this).height : 0; }
  scrollIntoView(options) { this.ownerDocument.scrolledTo.push({ element: this, options }); }
  get clientWidth() { return SCREEN.width; }
  get clientHeight() { return SCREEN.height; }
}
for (const [property, attribute] of [["className", "class"], ["id", "id"], ["title", "title"], ["type", "type"], ["href", "href"], ["target", "target"], ["rel", "rel"], ["alt", "alt"], ["src", "src"], ["lang", "lang"]]) {
  Object.defineProperty(Element.prototype, property, { get() { return this.attrs.get(attribute) || ""; }, set(value) { this.setAttribute(attribute, value); } });
}
Object.defineProperty(Element.prototype, "hidden", { get() { return this.attrs.has("hidden"); }, set(on) { if (on) this.setAttribute("hidden", ""); else this.removeAttribute("hidden"); } });

/** On the page and not inside something hidden. */
function isDrawn(el) {
  if (!el.isConnected) return false;
  for (let node = el; node; node = node.parentElement) if (node.hidden) return false;
  return true;
}

const SCREEN = { width: 1600, height: 900 };
const CARD = { width: 280, height: 120, step: 130 };

/**
 * Where something stands: each group is a column, its orders stand under each other, and the buttons of an order stand
 * side by side at its bottom. Enough to press a place and find another order there after a refresh.
 */
function rectOf(el) {
  const box = (left, top, width, height) => ({ left, top, width, height, right: left + width, bottom: top + height });
  if (!isDrawn(el)) return box(0, 0, 0, 0);
  const order = el.closest("article[data-order-id], .wasla-live-line, [data-focus-select]");
  if (!order && el.closest("#ordersLiveAcceptToast")) return box(SCREEN.width - 420, 70, 400, 60);
  if (!order) return el.matches(".wasla-live-display-header") ? box(0, 0, SCREEN.width, 60) : box(0, 60, SCREEN.width, SCREEN.height - 60);
  const doc = el.ownerDocument, column = order.closest("[data-board-column]");
  const left = column ? doc.querySelectorAll("[data-board-column]").indexOf(column) * (CARD.width + 20) : 0;
  const top = 100 + order.parentElement.children.indexOf(order) * CARD.step - doc.defaultView.scrollY;
  if (el === order) return box(left, top, CARD.width, CARD.height);
  const control = order.querySelectorAll("button, a").indexOf(el);
  return control < 0 ? box(left, top, CARD.width, 20) : box(left + 5 + control * 65, top + 80, 60, 30);
}

function elementAt(doc, x, y) {
  const inside = el => { const b = rectOf(el); return b.width > 0 && x >= b.left && x <= b.right && y >= b.top && y <= b.bottom; };
  const host = doc.getElementById("ordersLiveScreenHost");
  const order = host.querySelectorAll("article[data-order-id], .wasla-live-line, [data-focus-select]").find(inside);
  return order ? order.querySelectorAll("button, a").find(inside) || order : host;
}

const SELECTORS = new Map();

/** A selector as its alternatives, each a list of { tests, child } from left to right. */
function alternatives(selector) {
  if (SELECTORS.has(selector)) return SELECTORS.get(selector);
  const ways = split(selector, ",").map(way => {
    const steps = [];
    let child = false;
    for (const word of split(way.trim().replace(/\s*>\s*/g, " > "), " ").filter(Boolean)) {
      if (word === ">") { child = true; continue; }
      steps.push({ child, tests: tests(word) });
      child = false;
    }
    return steps;
  });
  SELECTORS.set(selector, ways);
  return ways;
}

/** Splits outside of brackets and parentheses. */
function split(text, by) {
  const parts = [""];
  let depth = 0;
  for (const c of text) {
    if ("[(".includes(c)) depth += 1;
    if (")]".includes(c)) depth -= 1;
    if (c === by && !depth) parts.push(""); else parts[parts.length - 1] += c;
  }
  return parts;
}

function tests(word) {
  const found = [];
  const rest = word.replace(/^[a-z][\w-]*|#[\w-]+|\.[\w-]+|\[([\w-]+)(?:=["']?([^"'\]]*)["']?)?\]|:not\(([^)]*\)?[^)]*)\)|:checked|\*/gi, (part, name, value, not) => {
    if (name) found.push(value === undefined ? el => el.attrs.has(name) : el => el.attrs.get(name) === value);
    else if (not) found.push(el => !el.matches(not));
    else if (part === ":checked") found.push(el => el.checked);
    else if (part[0] === "#") found.push(el => el.id === part.slice(1));
    else if (part[0] === ".") found.push(el => el.classList.contains(part.slice(1)));
    else if (part !== "*") found.push(el => el.tagName === part.toUpperCase());
    return "";
  });
  if (rest) throw new Error("The made-up page does not know this selector: " + word);
  return found;
}

function fits(el, way, at) {
  if (!way[at].tests.every(test => test(el))) return false;
  if (at === 0) return true;
  for (let up = el.parentElement; up; up = up.parentElement) {
    if (fits(up, way, at - 1)) return true;
    if (way[at].child) return false;
  }
  return false;
}

/** Well-formed markup only, as the server and the scripts write it. */
function parse(html, doc) {
  const top = { childNodes: [], append(node) { this.childNodes.push(node); } }, open = [top];
  for (const part of html.replace(/<!--.*?-->/gs, "").match(/<[^>]+>|[^<]+/g) || []) {
    const into = open[open.length - 1];
    if (part[0] !== "<") { if (part.trim()) into.append(new Text(decode(part.replace(/\s+/g, " ")))); continue; }
    if (part[1] === "/") { open.pop(); continue; }
    const [, tag, rest] = /^<([\w-]+)([^]*?)\/?>$/.exec(part);
    const el = new Element(tag, doc);
    for (const [, name, value] of rest.matchAll(/([\w-]+)(?:="([^"]*)")?/g)) el.setAttribute(name, decode(value || ""));
    el.checked = el.hasAttribute("checked");
    into.append(el);
    if (!VOID.has(tag)) open.push(el);
  }
  if (open.length !== 1) throw new Error("Markup that does not close: " + html.slice(0, 120));
  return top.childNodes.slice().map(node => { node.parentElement = null; return node; });
}

function markup(node) {
  if (node.nodeType === 3) return encode(node.data);
  const tag = node.tagName.toLowerCase(), attrs = [...node.attrs].map(([name, value]) => value === "" ? " " + name : ` ${name}="${encode(value)}"`).join("");
  return VOID.has(tag) ? `<${tag}${attrs}>` : `<${tag}${attrs}>${node.innerHTML}</${tag}>`;
}

/**
 * An element and what is in it, one line each, to compare two pages and to read where they differ. anyOrder: a selector
 * of elements whose parts are compared in any order.
 */
function outline(node, anyOrder, depth) {
  const lead = "  ".repeat(depth || 0);
  if (node.nodeType === 3) return [lead + JSON.stringify(node.data)];
  const attrs = [...node.attrs].map(([name, value]) => name === "title" && !value ? "" : " " + name + (value === "" ? "" : "=" + JSON.stringify(name === "class" ? value.split(/\s+/).sort().join(" ") : value))).sort().join("");
  const parts = node.childNodes.map(child => outline(child, anyOrder, (depth || 0) + 1));
  if (anyOrder && node.matches(anyOrder)) parts.sort((a, b) => a.join() < b.join() ? -1 : 1);
  return [lead + node.tagName.toLowerCase() + attrs].concat(...parts);
}

/** Where an element stands, in short: "article 00…01 > button approve". */
function nameOf(el) {
  if (!el) return "nothing";
  const own = el.tagName.toLowerCase() + (el.id ? "#" + el.id : "") + [...el.attrs].filter(([name]) => name.startsWith("data-")).slice(0, 3).map(([name, value]) => " " + name + "=" + value).join("");
  const order = el.parentElement && el.parentElement.closest("[data-order-id]");
  return (order ? nameOf(order) + " > " : "") + own + (el.isConnected ? "" : " (no longer on the page)");
}

/** The very same element. assert.equal would print everything in it. */
function assertElement(actual, expected, said) {
  assert.ok(actual === expected, [said, nameOf(actual) + " instead of " + nameOf(expected)].filter(Boolean).join(": "));
}

// ---------------------------------------------------------------- the page around the orders

/** What LiveDisplay.cshtml puts around the orders and the scripts write into. */
const SKELETON = `
<div id="ordersLiveDisplayRoot">
  <header class="wasla-live-display-header">
    <span id="ordersLiveDisplaySyncStatus" data-sync-state="pending"><i class="wasla-live-display-status__icon" hidden></i><span data-sync-status-text></span></span>
    <span id="ordersLiveDisplayPrintStatus" data-print-state="pending"><span data-print-status-chip hidden><span data-print-status-text></span></span></span>
    <button type="button" id="ordersLiveRefundChip" hidden><span data-refund-chip-count></span><span data-refund-chip-left></span></button>
    <span id="ordersLiveDisplayLastUpdated">-</span>
    <span id="ordersLiveDisplayLastSyncItem" hidden><time id="ordersLiveDisplayLastSync"></time></span>
    <span id="ordersLiveDisplayConnection" hidden></span>
    <button type="button" id="ordersLiveDisplayStopSound" hidden></button>
    <button type="button" data-live-screen-view="board" aria-pressed="true"></button>
    <button type="button" data-live-screen-view="list" aria-pressed="false"></button>
    <button type="button" data-live-screen-view="focus" aria-pressed="false"></button>
  </header>
  <div id="ordersLiveAcceptToast" hidden>
    <span data-accept-toast-icon></span>
    <bdi data-accept-toast-code></bdi><span data-accept-toast-platform></span><span data-accept-toast-more></span><span data-accept-toast-more-words></span><p data-accept-toast-left></p>
    <button type="button" data-accept-toast-go></button><button type="button" data-accept-toast-close></button>
  </div>
  <div class="wasla-live-summary">
    <div class="wasla-live-summary__metric"><span id="ordersLiveDisplayTodayCount">0</span></div>
    <div class="wasla-live-summary__metric is-zero"><span id="ordersLiveDisplayActiveCount">…</span></div>
    <div class="wasla-live-summary__metric is-zero"><span id="ordersLiveDisplayCancelledCount">…</span></div>
  </div>
  <div id="ordersLiveScreenHost" class="wasla-live-screen-host" data-live-screen-view="board" tabindex="-1"><p data-live-loading role="status">commonLoading</p></div>
  <div id="ordersLiveAcceptDeadline"></div>
  <div id="ordersLiveRefundAnnouncement"></div>
</div>
<div class="modal" id="ordersLiveDetailModal" tabindex="-1" hidden>
  <button type="button" data-bs-dismiss="modal"></button>
  <div class="wasla-od-window__body"><div id="ordersLiveDetailModalBody"></div></div>
</div>
<form id="ordersLiveDisplayCsrfForm"><input name="__RequestVerificationToken"></form>`;

/** The words that carry a value; every other message is its own key. */
const MESSAGES = {
  elapsedMinutes: "{0} dk",
  elapsedHoursMinutes: "{0} sa {1} dk",
  groupShowing: "{0} / {1}",
  groupShowMore: "+{0}",
  boardItemsHidden: "+{0} more",
  acceptDeadlineLeft: "{0} dk left",
  acceptDeadlineLeftShort: "{0} dk left",
  acceptDeadlineAnnouncement: "{0}: {1}",
  acceptDeadlineMoreOrders: "{0} more",
  focusTimeLeft: "in {0}",
  focusTimePassed: "{0} ago",
  printStatusWaitingOrder: "{0} waits"
};

/** The page's own scripts in the page's order. The live connection is made up (page.live), so its two files are not. */
function pageScripts() {
  const view = fs.readFileSync(VIEW, "utf8");
  return [...view.matchAll(/<script src="~\/(js\/[^"]+)"/g)].map(match => match[1]).filter(file => file !== "js/restaurant-logo.js");
}

const COMPILED = new Map();

function compiled(file) {
  if (!COMPILED.has(file)) {
    const full = path.join(WEB, "wwwroot", file);
    COMPILED.set(file, new vm.Script(fs.readFileSync(full, "utf8"), { filename: pathToFileURL(full).href }));
  }
  return COMPILED.get(file);
}

const START = Date.parse("2026-09-23T08:00:00Z");

/** An order id from a number, so a test can say "order 7". */
const orderId = n => "00000000-0000-4000-8000-" + String(n).padStart(12, "0");

/** And back: the 7 of its id. */
const numberOf = id => parseInt(id.slice(-12), 10);

/** One order as the server sends it. minutesAgo: how long it waits at the start of the test. */
function order(n, status, minutesAgo, more) {
  return Object.assign({
    id: orderId(n), displayNumber: "TY-" + n, waslaOrderNumber: n, platform: "TrendyolYemek", status,
    receivedAtUtc: new Date(START - (minutesAgo || 0) * 60000).toISOString(), deliveredAtUtc: null, customerName: "Ada",
    customerNote: null, totalAmount: 10 * n, items: [{ productName: "Dish " + n, quantity: 1, notes: null }]
  }, more);
}

/**
 * Opens the page and waits for its first orders.
 * options: orders, view ("board", "list" or "focus"), canManageOrders, phone, reducedMotion, settings (the user's
 * notification settings), opts (page options), before(page) (runs before the scripts), wait: false (the first read does not
 * answer by itself), at (how many ms after the start of the test the page is opened), without (a script that did not load).
 */
async function openLiveScreen(options) {
  const wanted = options || {};
  const win = new Target(), doc = new Target();
  const page = { win, doc, sounds: [], questions: [], posts: [], reads: [], detailReads: [], announced: [], answer: true, problems: [] };

  // ---- a clock of its own
  const opened = START + (wanted.at || 0);
  let now = 0, nextTimer = 1;
  const timers = new Map();
  const addTimer = (fn, ms, every) => { const id = nextTimer++; timers.set(id, { fn, at: now + Math.max(0, ms || 0), every }); return id; };
  const settle = () => new Promise(resolve => setImmediate(resolve));
  page.settle = settle;
  page.timers = () => timers.size;
  /** How many listeners wait on the page and its fixed parts. */
  page.listeners = () => [win, doc, doc.body, ...doc.body.querySelectorAll("[id]")].reduce((sum, el) => sum + el.listeners.length, 0);
  /** What is written on the orders while something happens: { el, what: "text", "parts" or an attribute's name }. */
  page.written = async act => {
    doc.written = [];
    await act();
    const all = doc.written.filter(({ el }) => page.host.contains(el));
    doc.written = null;
    return all;
  };
  page.later = async ms => {
    await settle();
    const until = now + ms;
    for (;;) {
      const due = [...timers].filter(([, t]) => t.at <= until).sort((a, b) => a[1].at - b[1].at || a[0] - b[0])[0];
      if (!due) break;
      now = Math.max(now, due[1].at);
      if (due[1].every) due[1].at = now + due[1].every; else timers.delete(due[0]);
      due[1].fn();
      await settle();
    }
    now = until;
    await settle();
  };
  class PageDate extends Date {
    constructor(...args) { if (args.length) super(...args); else super(opened + now); }
    static now() { return opened + now; }
  }

  // ---- the server
  page.server = {
    orders: wanted.orders || [], today: null, cancelled: 0, sync: null, printing: null, automation: null,
    detail: id => `<div class="wasla-live-detail wasla-focus-order" data-order-id="${id}"><header class="wasla-focus-order__head"><span data-elapsed></span></header>`
      + `<div class="wasla-focus-when" data-focus-when hidden><span data-when-label></span><bdi data-when-time></bdi><span data-when-left></span><span data-when-travel hidden>travel</span></div>`
      + `<div data-focus-when hidden><span data-when-label></span><span data-when-time></span><span data-when-left></span><span data-when-travel hidden></span></div>`
      + `<div class="wasla-live-detail__actions"><button type="button" data-order-action="approve" data-order-id="${id}" data-order-platform="TrendyolYemek">approve</button></div>`
      + `<div data-focus-info hidden></div><section data-detail-scroll></section><dl><div class="wasla-live-detail__grand"><dd></dd></div></dl></div>`,
    sheet: id => `<div data-od-sheet data-order-id="${id}"><h3 data-od-heading tabindex="-1">${id}</h3><div data-od-scroll><div data-od-detail><button type="button" data-order-action="approve" data-order-id="${id}" data-order-platform="TrendyolYemek">approve</button></div></div></div>`,
    action: () => ({ status: 200 })
  };
  page.snapshot = () => Object.assign({
    serverTimeUtc: new Date(opened + now).toISOString(), todayOrderCount: page.server.today == null ? page.server.orders.length : page.server.today,
    cancelledOrderCount: page.server.cancelled, orders: JSON.parse(JSON.stringify(page.server.orders))
  }, ...["sync", "printing", "automation"].map(key => page.server[key] ? { [key]: page.server[key] } : {}));
  const reply = (status, body, type) => ({
    status, ok: status >= 200 && status < 300, redirected: false, url: "", headers: { get: () => type || "application/json" },
    text: async () => typeof body === "string" ? body : JSON.stringify(body), json: async () => typeof body === "string" ? JSON.parse(body) : body
  });
  page.reply = reply;
  /** One request that waits for the test when its kind is held; its answer is then given with .answer(reply). */
  const held = { reads: wanted.wait === false, details: false, actions: false };
  page.hold = (kind, on) => { held[kind] = on !== false; };
  const ask = (list, kind, request, usual) => new Promise((resolve, reject) => {
    request.answer = async given => { resolve(given || usual()); await settle(); };
    request.fail = async () => { reject(new TypeError("Failed to fetch")); await settle(); };
    list.push(request);
    if (!held[kind]) resolve(usual());
    else if (request.signal) request.signal.addEventListener("abort", () => { request.aborted = true; if (!page.ignoreAborts) reject(Object.assign(new Error("aborted"), { name: "AbortError" })); });
  });
  win.fetch = (url, init) => {
    const post = /^\/orders\/([^/]+)\/([a-z-]+)$/.exec(url), detail = /^\/orders\/([^/]+)\/detail-panel(\?view=focus)?$/.exec(url);
    if (url === "/orders/live-data") return ask(page.reads, "reads", { signal: init && init.signal, at: now }, () => reply(200, page.snapshot()));
    if (init && init.method === "POST" && post) return ask(page.posts, "actions", { id: post[1], action: post[2] }, () => { const a = page.server.action(post[1], post[2]) || { status: 200 }; return reply(a.status, a.body || {}); });
    if (detail) return ask(page.detailReads, "details", { id: detail[1], focus: !!detail[2], signal: init && init.signal }, () => reply(200, page.server[detail[2] ? "detail" : "sheet"](detail[1]), "text/html"));
    if (url === "/notification-settings/current") return Promise.resolve(reply(200, settings));
    if (url === "/order-action-preference/current") return Promise.resolve(reply(200, { confirmRoutineActions: true }));
    page.problems.push("unknown request: " + url);
    return Promise.resolve(reply(404, {}));
  };
  const settings = Object.assign({
    newOrderSoundEnabled: true, newOrderSoundName: "bell1", newOrderSoundRepeatCount: 1, newOrderSoundVolumePercent: 80, showBrowserNotification: false,
    newOrderHighlightColor: "yellow", newOrderHighlightBehavior: "fade", newOrderHighlightDurationSeconds: 30
  }, wanted.settings);

  // ---- the browser around it
  const storage = () => { const kept = new Map(); return { getItem: key => kept.has(key) ? kept.get(key) : null, setItem: (key, value) => kept.set(key, String(value)), removeItem: key => kept.delete(key) }; };
  const media = { phone: !!wanted.phone, listeners: [] };
  const live = { handlers: {}, state: null };
  page.live = { send: (type, message) => (live.handlers[type] || []).forEach(fn => fn(Object.assign({ type }, message))), connected: on => live.state({ state: on ? "connected" : "disconnected", reconnected: false }) };
  Object.assign(win, {
    window: win, document: doc, console: { debug() { }, log() { }, warn: (...words) => page.problems.push(words.map(w => w && w.stack || String(w)).join(" ")), error: (...words) => page.problems.push(words.map(String).join(" ")) },
    setTimeout: (fn, ms) => addTimer(fn, ms), clearTimeout: id => timers.delete(id), setInterval: (fn, ms) => addTimer(fn, ms, ms), clearInterval: id => timers.delete(id),
    requestAnimationFrame: fn => addTimer(fn, 16), Date: PageDate, performance: { now: () => now }, AbortController, CustomEvent: PageEvent, Event: PageEvent,
    localStorage: wanted.localStorage || storage(), sessionStorage: wanted.sessionStorage || storage(), navigator: {}, location: { pathname: "/orders/live", search: "", href: "" },
    scrollY: 0, scrollTo: to => { win.scrollY = to.top; }, getSelection: () => "", getComputedStyle: () => ({ top: "70px" }), close() { },
    matchMedia: query => query.includes("reduced-motion") ? { matches: !!wanted.reducedMotion } : { get matches() { return media.phone; }, addEventListener: (type, fn) => media.listeners.push(fn) },
    Audio: class extends Target { constructor(src) { super(); this.src = src; } play() { page.sounds.push(this.src); addTimer(() => this.dispatchEvent(new PageEvent("ended")), 1000); return Promise.resolve(); } pause() { this.dispatchEvent(new PageEvent("pause")); } },
    bootstrap: { Modal: { getOrCreateInstance: el => ({ show: () => page.dialog(el, true), hide: () => page.dialog(el, false) }) } },
    WaslaToast: { success() { }, error: text => page.announced.push(text), warning: text => page.announced.push(text), info() { }, icon: () => "" },
    WaslaConfirm: { isOpen: () => false, announce() { }, whenHidden: async () => true, renderIdentity() { }, ask: async question => { page.questions.push(question); return page.answer; } },
    WaslaRealtime: { get: () => ({ on: (type, fn) => (live.handlers[type] = live.handlers[type] || []).push(fn), onState: fn => { live.state = fn; }, state: () => "connecting", start() { } }) },
    waslaOrdersOptions: Object.assign({
      pageMode: "liveDisplay", liveDataUrl: "/orders/live-data", canManageOrders: wanted.canManageOrders !== false, displayCulture: "tr-TR", timeZoneId: "Europe/Istanbul",
      orderDetailPanelUrl: "/orders/{id}/detail-panel", orderActionPreferenceUrl: "/order-action-preference", realtimeHubUrl: "/hubs/tenant-events",
      viewModeStorageKey: "Wasla.liveScreen.viewMode", pollingIntervalMs: 10000, connectedPollingIntervalMs: 30000, removedOptionMark: " (çıkarıldı)", messages: MESSAGES
    }, wanted.opts)
  });
  win.defaultView = null;
  doc.defaultView = win;
  doc.scrolledTo = [];
  doc.movedOrders = 0;
  doc.ownerDocument = null;
  doc.documentElement = new Element("html", doc);
  doc.body = new Element("body", doc);
  doc.documentElement.append(doc.body);
  doc.documentElement.lang = "tr-TR";
  doc.activeElement = doc.body;
  Object.assign(doc, {
    hidden: false, visibilityState: "visible",
    createElement: tag => new Element(tag, doc), createTextNode: text => new Text(text),
    getElementById: id => doc.querySelector("#" + id), querySelector: s => doc.documentElement.querySelector(s), querySelectorAll: s => doc.documentElement.querySelectorAll(s),
    elementFromPoint: (x, y) => elementAt(doc, x, y)
  });
  doc.body.innerHTML = SKELETON;
  doc.querySelector("input[name=\"__RequestVerificationToken\"]").value = "token";
  win.localStorage.setItem("Wasla.ordersDebug", "true"); // what a script swallows is seen in page.problems
  if (wanted.view) win.localStorage.setItem("Wasla.liveScreen.viewMode", wanted.view);

  // ---- what a person does and sees
  page.host = doc.getElementById("ordersLiveScreenHost");
  page.$ = selector => doc.querySelector(selector);
  page.all = selector => doc.querySelectorAll(selector);
  const ORDERS = "article[data-order-id], .wasla-live-line, [data-focus-select]";
  /** The drawn order: a card, a line, or a line of the Focus queue. */
  page.order = n => page.host.querySelectorAll(ORDERS).find(el => el.getAttribute("data-order-id") === orderId(n)) || null;
  /** What stands in each group, top to bottom: { new: [3, 1], preparing: [2] }; a group without orders is left out. */
  page.groups = () => {
    const found = {};
    page.host.querySelectorAll("[data-board-list]").forEach(list => {
      const ids = list.children.map(el => numberOf(el.getAttribute("data-order-id")));
      if (ids.length) found[list.getAttribute("data-board-list")] = ids;
    });
    return found;
  };
  page.action = (n, action) => page.order(n).querySelector(`[data-order-action="${action}"]`);
  page.panel = () => page.host.querySelector("[data-focus-detail]");
  page.opened = () => { const shown = page.host.querySelector("[data-focus-select].is-selected"); return shown ? numberOf(shown.getAttribute("data-order-id")) : null; };
  page.focused = () => doc.activeElement;
  const send = (target, type, init) => target.dispatchEvent(new PageEvent(type, Object.assign({ bubbles: true }, init)));
  page.send = send;
  const middle = el => { const box = rectOf(el); return { clientX: box.left + box.width / 2, clientY: box.top + box.height / 2 }; };
  page.placeOf = middle;
  page.down = (target, at) => send(target, "pointerdown", Object.assign({ button: 0 }, at || middle(target)));
  page.up = (target, at) => send(target, "pointerup", Object.assign({ button: 0 }, at || middle(target)));
  page.click = (target, at) => { if (!target.disabled) { if (target.matches("button, a, [tabindex]")) target.focus(); send(target, "click", Object.assign({ button: 0, detail: 1 }, at || middle(target))); } };
  /** A whole press on an element. */
  page.press = async target => { const at = middle(target); page.down(target, at); page.up(target, at); page.click(target, at); await settle(); };
  /** A whole press on a place: it reaches whatever stands there now. */
  page.pressAt = async at => { const target = elementAt(doc, at.clientX, at.clientY); page.down(target, at); page.up(target, at); page.click(target, at); await settle(); };
  page.dialog = (el, open) => {
    if (open === !el.hidden) return;
    el.hidden = !open;
    el.classList.toggle("show", open);
    doc.body.classList.toggle("modal-open", open);
    if (open) el.focus();
    else if (el.contains(doc.activeElement)) doc.activeElement = doc.body;
    send(el, open ? "shown.bs.modal" : "hidden.bs.modal");
  };
  page.view = async name => { await page.press(page.$(`button[data-live-screen-view="${name}"]`)); send(page.host, "animationend"); };
  page.phone = on => { media.phone = on; media.listeners.forEach(fn => fn()); };
  /** The next poll. */
  page.poll = () => page.later(10000);
  /** The server's orders change, and the next poll brings them. */
  page.next = async orders => { page.server.orders = orders; await page.poll(); };

  doc.addEventListener("click", event => { if (event.target.closest("[data-bs-dismiss=\"modal\"]")) page.dialog(event.target.closest(".modal"), false); });
  if (wanted.before) wanted.before(page);
  vm.createContext(win);
  page.scripts = pageScripts().filter(file => file !== wanted.without);
  // Like a browser: a script that breaks is reported, and the next one runs.
  page.scripts.forEach(file => { try { compiled(file).runInContext(win); } catch (error) { if (!wanted.without) throw error; page.problems.push(error); } });
  doc.dispatchEvent(new PageEvent("DOMContentLoaded", { bubbles: true }));
  await settle();
  return page;
}

module.exports = { openLiveScreen, order, orderId, numberOf, outline, assertElement, VIEW, WEB };
