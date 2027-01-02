"use strict";

// The introduction's preview (WAS-410) over a small hand-made document: what it fills, what it says, and what stays when the
// server gives no picture. How it looks is not tested here.
const test = require("node:test");
const assert = require("node:assert/strict");
const intro = require("../../../src/Wasla.Web/wwwroot/js/own-channel/own-channel-intro.js");

function element(attributes) {
  return {
    hidden: true,
    srcdoc: null,
    getAttribute: function (name) { return attributes[name]; },
    setAttribute: function (name, value) { attributes[name] = value; },
    addEventListener: function (name, listener) { this.onLoad = listener; },
    attributes: attributes
  };
}

function page() {
  const frames = [element({}), element({})];
  const notes = ["Menu", "Orders", "Example"].map(function (source) { return element({ "data-preview-source": source }); });
  const note = element({});
  const stage = element({ "data-preview-url": "/own-channel/introduction/preview" });
  stage.hidden = false;
  stage.querySelectorAll = function () { return frames; };
  return {
    frames: frames, notes: notes, note: note, stage: stage,
    querySelector: function () { return stage; },
    querySelectorAll: function (selector) { return selector === "[data-preview-source]" ? notes : [note]; }
  };
}

const answer = function (ok, source) {
  return { ok: ok, headers: { get: function () { return source; } }, text: async function () { return "<p>page</p>"; } };
};

test("one answer fills both frames, and only its source is named", async () => {
  const doc = page();
  const asked = [];
  await intro.bind(doc, async function (url) { asked.push(url); return answer(true, "Orders"); });

  assert.deepEqual(asked, ["/own-channel/introduction/preview"]);
  assert.deepEqual(doc.frames.map(function (f) { return f.srcdoc; }), ["<p>page</p>", "<p>page</p>"]);
  assert.deepEqual(doc.notes.map(function (n) { return n.hidden; }), [true, false, true]);
  assert.equal(doc.note.hidden, false);
  doc.frames[0].onLoad();
  assert.equal(doc.frames[0].attributes["data-ready"], "");
});

test("without a picture its place goes and nothing is said", async () => {
  for (const fetch of [
    async function () { throw new TypeError("offline"); },
    async function () { return answer(false, null); },
    // The sign-in page of a session that has ended.
    async function () { return answer(true, null); }
  ]) {
    const doc = page();
    await intro.bind(doc, fetch);
    assert.equal(doc.stage.hidden, true);
    assert.equal(doc.note.hidden, true);
    assert.deepEqual(doc.frames.map(function (f) { return f.srcdoc; }), [null, null]);
  }
});

test("a page without the preview is left alone", async () => {
  await intro.bind({ querySelector: function () { return null; } }, async function () { throw new Error("asked"); });
});
