// The card with which a restaurant shares its order page's address (WAS-410): one plate, the restaurant's name and the address, in the size
// of an Instagram story. It is drawn in the browser from the pictures the panel shows anyway, so nothing is stored for it.
// Instagram covers 250 dots at the top and 300 at the bottom with its own buttons: everything to read is between them.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaShareCard = api;
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  const WIDTH = 1080;
  const HEIGHT = 1920;
  const EDGE = 64;
  const PLATE = { x: 610, y: 594, r: 670 };
  const FAMILY = "\"Bricolage Grotesque\", system-ui, \"Segoe UI\", sans-serif";

  /** The largest size up to "most" at which the text is no wider than "room"; measure(size) is its width. */
  function fitted(most, room, measure) {
    const width = measure(most);
    return width <= room ? most : Math.floor(most * room / width);
  }

  function load(address) {
    return new Promise(function (resolve) {
      if (!address) { resolve(null); return; }
      const image = new root.Image();
      image.onload = function () { resolve(image); };
      image.onerror = function () { resolve(null); };
      image.src = address;
    });
  }

  /** The whole picture inside a square, in its own shape. An SVG may have no size of its own. */
  function contain(ctx, image, x, y, side) {
    const width = image.naturalWidth || side;
    const height = image.naturalHeight || side;
    const scale = side / Math.max(width, height);
    ctx.drawImage(image, x + (side - width * scale) / 2, y + (side - height * scale) / 2, width * scale, height * scale);
  }

  function circle(ctx, r) {
    ctx.beginPath();
    ctx.arc(PLATE.x, PLATE.y, r, 0, Math.PI * 2);
  }

  function drawPlate(ctx, photo, logo, name) {
    [["rgba(41, 31, 23, .10)", 4, 10], ["rgba(41, 31, 23, .30)", 34, 80]].forEach(function (shadow) {
      ctx.save();
      ctx.shadowColor = shadow[0];
      ctx.shadowOffsetY = shadow[1];
      ctx.shadowBlur = shadow[2];
      ctx.fillStyle = "#fffefa";
      circle(ctx, PLATE.r - (shadow[2] > 40 ? 10 : 0));
      ctx.fill();
      ctx.restore();
    });
    ctx.fillStyle = "#fffefa";
    circle(ctx, PLATE.r);
    ctx.fill();
    if (photo) {
      const side = Math.min(photo.naturalWidth, photo.naturalHeight);
      ctx.save();
      circle(ctx, PLATE.r);
      ctx.clip();
      ctx.drawImage(photo, (photo.naturalWidth - side) / 2, (photo.naturalHeight - side) / 2, side, side, PLATE.x - PLATE.r, PLATE.y - PLATE.r, PLATE.r * 2, PLATE.r * 2);
      ctx.restore();
      return;
    }
    ctx.strokeStyle = "#ece6dc";
    ctx.lineWidth = 2;
    circle(ctx, PLATE.r * 0.74);
    ctx.stroke();
    const mark = PLATE.r * 0.92;
    if (logo) {
      contain(ctx, logo, PLATE.x - mark / 2, PLATE.y - mark / 2, mark);
      return;
    }
    ctx.fillStyle = "#28231f";
    ctx.textAlign = "center";
    ctx.textBaseline = "middle";
    ctx.font = "700 420px " + FAMILY;
    ctx.fillText(Array.from(name.trim())[0] || "", PLATE.x, PLATE.y);
  }

  async function draw(card) {
    const pictures = await Promise.all([load(card.photo), load(card.logo), root.document.fonts.load("700 95px " + FAMILY, card.name + card.page).catch(function () { /* the system's font */ })]);
    const photo = pictures[0];
    const logo = pictures[1];
    const canvas = root.document.createElement("canvas");
    canvas.width = WIDTH;
    canvas.height = HEIGHT;
    const ctx = canvas.getContext("2d");
    ctx.fillStyle = "#f7f4ee";
    ctx.fillRect(0, 0, WIDTH, HEIGHT);
    drawPlate(ctx, photo, logo, card.name);

    ctx.fillStyle = "#28231f";
    ctx.textAlign = "left";
    ctx.textBaseline = "middle";
    const line = function (text, size, spacing, x, y) {
      const font = function (s) { ctx.font = "700 " + s + "px " + FAMILY; if ("letterSpacing" in ctx) ctx.letterSpacing = spacing * s + "px"; };
      font(fitted(size, WIDTH - EDGE - x, function (s) { font(s); return ctx.measureText(text).width; }));
      ctx.fillText(text, x, y);
    };
    if (photo && logo) contain(ctx, logo, EDGE, 1360, 104);
    line(card.name, photo ? 52 : 64, -0.01, photo && logo ? EDGE + 130 : EDGE, photo ? 1412 : 1425);
    line(card.page + card.rest, 95, -0.025, EDGE - 3, 1556);
    return new Promise(function (resolve) { canvas.toBlob(resolve, "image/jpeg", 0.9); });
  }

  // The card that was drawn last. The setup page replaces its left side with every press: the same card is there at once, so nothing moves.
  let drawn = null;

  function show(figure, card) {
    const share = figure.querySelector("[data-card-share]");
    figure.querySelector("img").src = card.address;
    figure.querySelector("[data-card-download]").href = card.address;
    share.hidden = !(root.navigator.canShare && root.navigator.canShare({ files: [card.file] }));
    share.addEventListener("click", function () {
      root.navigator.share({ files: [card.file] }).catch(function (error) {
        // Closing the phone's own window is no failure.
        if (error.name !== "AbortError") root.WaslaToast.error((root.waslaOwnChannelMessages || {}).cardFailed);
      });
    });
    figure.classList.remove("is-drawing");
  }

  function bind(scope) {
    const figure = scope.querySelector("[data-share-card]");
    if (!figure) return;
    const text = figure.getAttribute("data-share-card");
    if (drawn && drawn.text === text) {
      show(figure, drawn);
      return;
    }
    // Without a canvas the address alone is shared.
    const giveUp = function () { figure.hidden = true; };
    draw(JSON.parse(text)).then(function (blob) {
      if (!blob) { giveUp(); return; }
      if (drawn) root.URL.revokeObjectURL(drawn.address);
      drawn = {
        text: text, address: root.URL.createObjectURL(blob),
        file: new root.File([blob], figure.querySelector("[data-card-download]").getAttribute("download"), { type: blob.type })
      };
      if (figure.isConnected) show(figure, drawn);
    }).catch(giveUp);
  }

  return { fitted: fitted, bind: bind };
});
