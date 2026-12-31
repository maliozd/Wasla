// The customer's note behind a product's name on the Live Screen's cards (orders-item-note.js). OrderItemNoteTextTests has the
// same cases for the screens the server draws.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const web = path.join(__dirname, "../../../src/Wasla.Web/");
const { text } = require(path.join(web, "wwwroot/js/orders/orders-item-note.js"));

test("a note is shown as the customer wrote it, without empty lines and without a dash of its own at the start", () => {
  const cases = [
    [null, ""], [undefined, ""], ["", ""], ["  \r\n\t ", ""],
    ["  Soğan olmasın ", "Soğan olmasın"],
    ["- Soğan olmasın", "Soğan olmasın"], ["–Soğan olmasın", "Soğan olmasın"], ["- — Soğan olmasın", "Soğan olmasın"], ["-\n- بدون بصل", "بدون بصل"],
    ["-1 ayran", "-1 ayran"], ["-", "-"], ["Az acılı - çok pişmiş", "Az acılı - çok pişmiş"],
    ["Acı olmasın\r\n\r\n  Bol limon", "Acı olmasın\nBol limon"], ["Az tuz \n Az yağ", "Az tuz\nAz yağ"],
    ["<b>Az</b> pişmiş", "<b>Az</b> pişmiş"]
  ];
  cases.forEach(([note, shown]) => assert.equal(text(note), shown, JSON.stringify(note)));
});

test("the Live Screen loads the note's script before the one that draws the cards", () => {
  const view = fs.readFileSync(path.join(web, "Areas/Tenant/Views/Orders/LiveDisplay.cshtml"), "utf8");
  const at = view.indexOf("js/orders/orders-item-note.js");
  assert.ok(at > 0 && at < view.indexOf("js/orders/orders-live-store.js\""));
});
