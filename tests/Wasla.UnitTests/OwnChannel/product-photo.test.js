"use strict";

// The arithmetic behind moving and zooming a product photo (WAS-427): whatever is pressed or dragged, the photo covers the
// square. Drawing and uploading need a browser.
const assert = require("node:assert");
const test = require("node:test");
const path = require("node:path");

const photo = require(path.join(__dirname, "../../../src/Wasla.Web/wwwroot/js/own-channel/product-photo.js"));

const MIDDLE = { x: 5000, y: 5000, zoom: 100 };

function assertCovered(crop, width, height) {
  const at = photo.square(crop, width, height);
  assert.ok(at.left >= 0 && at.top >= 0, JSON.stringify(at));
  assert.ok(at.left + at.side <= width + 1e-9 && at.top + at.side <= height + 1e-9, JSON.stringify(at));
}

test("a photo is scaled down to the longer side, and never up", () => {
  assert.deepStrictEqual(photo.fit(4000, 3000, 1600), { width: 1600, height: 1200 });
  assert.deepStrictEqual(photo.fit(3000, 4000, 1600), { width: 1200, height: 1600 });
  assert.deepStrictEqual(photo.fit(900, 700, 1600), { width: 900, height: 700 });
});

test("the square starts as large as the photo allows, in its middle", () => {
  assert.deepStrictEqual(photo.square(MIDDLE, 1600, 1200), { side: 1200, left: 200, top: 0 });
  assert.deepStrictEqual(photo.square({ x: 5000, y: 5000, zoom: 200 }, 1200, 1600), { side: 600, left: 300, top: 500 });
});

test("a dragged photo follows the finger and stops at its edge", () => {
  const pushed = photo.move(MIDDLE, 1600, 1200, 0.1, 0);
  // Pushed to the right, the square shows what is further left.
  assert.deepStrictEqual(photo.square(pushed, 1600, 1200), { side: 1200, left: 80, top: 0 });
  assert.deepStrictEqual(photo.square(photo.move(MIDDLE, 1600, 1200, 5, 5), 1600, 1200), { side: 1200, left: 0, top: 0 });
  assert.deepStrictEqual(photo.square(photo.move(MIDDLE, 1600, 1200, -5, -5), 1600, 1200), { side: 1200, left: 400, top: 0 });
});

test("zoom keeps to its limits, and zooming out at an edge brings the square back into the photo", () => {
  assert.strictEqual(photo.zoomTo(MIDDLE, 1600, 1200, 1000, 100, 300).zoom, 300);
  assert.strictEqual(photo.zoomTo(MIDDLE, 1600, 1200, 1, 100, 300).zoom, 100);
  const corner = photo.move(photo.zoomTo(MIDDLE, 1600, 1200, 300, 100, 300), 1600, 1200, -9, -9);
  const at = photo.square(corner, 1600, 1200);
  // The middle is kept in ten-thousandths, here to less than a tenth of a pixel.
  assert.deepStrictEqual([at.side, Math.round(at.left), Math.round(at.top)], [400, 1200, 800]);
  assert.deepStrictEqual(photo.square(photo.zoomTo(corner, 1600, 1200, 100, 100, 300), 1600, 1200), { side: 1200, left: 400, top: 0 });
});

test("the photo covers the square after any way there", () => {
  let seed = 1;
  const next = () => { seed = (seed * 16807) % 2147483647; return seed / 2147483647; };
  for (const [width, height] of [[1600, 1200], [1200, 1600], [1600, 533], [977, 1600], [500, 500]]) {
    let crop = MIDDLE;
    for (let i = 0; i < 500; i++) {
      crop = next() < 0.5
        ? photo.move(crop, width, height, next() * 2 - 1, next() * 2 - 1)
        : photo.zoomTo(crop, width, height, next() * 400, 100, 300);
      assertCovered(crop, width, height);
      for (const value of [crop.x, crop.y, crop.zoom]) assert.ok(Number.isInteger(value));
    }
  }
});
