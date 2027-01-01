// The product's photo in the product form (WAS-427): choosing it, moving and zooming it inside the circle, and drawing the
// pictures the server stores. The file itself never leaves the browser: what is sent is drawn anew from it, without the place
// and time a phone writes into a photo. The server checks the result and does not rely on this script.
//
// A crop is { x, y, zoom }: the middle of the square in ten-thousandths of the photo's width and height, and the zoom in
// percent. At 100 the square is as large as the photo allows, so the photo always covers it.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) api.bind(root.document);
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  const WHOLE = 10000;
  const MIDDLE = { x: WHOLE / 2, y: WHOLE / 2, zoom: 100 };
  // The small picture is shown at two or three times its dots, where a lower quality does not show and the menu loads faster.
  const QUALITY = { small: 0.72, large: 0.78, source: 0.82 };
  const QUALITY_STEP = 0.12;
  const LOWEST_QUALITY = 0.35;
  const KEYS = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] };
  const KEY_STEP = 0.03;
  const KEY_ZOOM = 5;

  function between(value, low, high) {
    return Math.min(Math.max(value, low), high);
  }

  /** The size of a width x height photo whose longer side is at most longest. */
  function fit(width, height, longest) {
    const scale = Math.min(1, longest / Math.max(width, height));
    return { width: Math.round(width * scale), height: Math.round(height * scale) };
  }

  /** The chosen square in the photo's own pixels, never over its edge. */
  function square(crop, width, height) {
    const side = Math.min(width, height) * 100 / crop.zoom;
    return {
      side: side,
      left: between(crop.x / WHOLE * width - side / 2, 0, width - side),
      top: between(crop.y / WHOLE * height - side / 2, 0, height - side)
    };
  }

  /** The crop with its middle moved back to where the photo covers the square. */
  function cover(crop, width, height) {
    const at = square(crop, width, height);
    return {
      x: Math.round((at.left + at.side / 2) / width * WHOLE),
      y: Math.round((at.top + at.side / 2) / height * WHOLE),
      zoom: crop.zoom
    };
  }

  /** The photo pushed by dx and dy, in parts of the square's side. */
  function move(crop, width, height, dx, dy) {
    const side = square(crop, width, height).side;
    return cover({ x: crop.x - dx * side / width * WHOLE, y: crop.y - dy * side / height * WHOLE, zoom: crop.zoom }, width, height);
  }

  function zoomTo(crop, width, height, zoom, lowest, highest) {
    return cover({ x: crop.x, y: crop.y, zoom: Math.round(between(zoom, lowest, highest)) }, width, height);
  }

  function problem(name) {
    return Object.assign(new Error(name), { problem: name });
  }

  function load(src) {
    return new Promise(function (resolve, reject) {
      const image = new root.Image();
      image.onload = function () { resolve(image); };
      image.onerror = function () { reject(problem("NotAPhoto")); };
      image.src = src;
    });
  }

  /** A part of a picture on a canvas of its own. JPEG has no transparency, so a cut-out photo gets a white ground. */
  function draw(picture, from, width, height) {
    const canvas = root.document.createElement("canvas");
    canvas.width = width;
    canvas.height = height;
    const context = canvas.getContext("2d");
    context.fillStyle = "#ffffff";
    context.fillRect(0, 0, width, height);
    context.imageSmoothingQuality = "high";
    context.drawImage(picture, from.left, from.top, from.width, from.height, 0, 0, width, height);
    return canvas;
  }

  function toText(blob) {
    return new Promise(function (resolve, reject) {
      const reader = new root.FileReader();
      reader.onload = function () { resolve(reader.result.slice(reader.result.indexOf(",") + 1)); };
      reader.onerror = reject;
      reader.readAsDataURL(blob);
    });
  }

  /** The canvas as JPEG in Base64, in less than its usual quality only when the server would not take as many bytes. */
  async function encode(canvas, best, bytes) {
    for (let quality = best; quality > LOWEST_QUALITY; quality -= QUALITY_STEP) {
      const blob = await new Promise(function (resolve) { canvas.toBlob(resolve, "image/jpeg", quality); });
      if (blob && blob.size <= bytes) return toText(blob);
    }
    throw problem("TooLarge");
  }

  function jpeg(text) {
    return "data:image/jpeg;base64," + text;
  }

  function show(element, visible) {
    element.hidden = !visible;
  }

  // --- The editor: one photo in its window ---

  function bindEditor(dialog) {
    const stage = dialog.querySelector("[data-photo-stage]");
    const slider = dialog.querySelector("[data-photo-slider]");
    const use = dialog.querySelector("[data-photo-use]");
    const error = dialog.querySelector("[data-photo-editor-error]");
    const lowest = Number(slider.min);
    const highest = Number(slider.max);
    const fingers = new Map();
    let photo = null;
    let crop = MIDDLE;
    let chosen = null;
    let pinch = null;

    function place(next) {
      crop = next;
      const at = square(crop, photo.width, photo.height);
      // In parts of the stage, so its size on the screen does not matter.
      photo.style.width = photo.width / at.side * 100 + "%";
      photo.style.height = photo.height / at.side * 100 + "%";
      photo.style.left = -at.left / at.side * 100 + "%";
      photo.style.top = -at.top / at.side * 100 + "%";
      slider.value = String(crop.zoom);
    }

    function push(dx, dy) { place(move(crop, photo.width, photo.height, dx, dy)); }
    function zoom(percent) { place(zoomTo(crop, photo.width, photo.height, percent, lowest, highest)); }

    /** The middle of the fingers on the stage and how far two of them are apart. */
    function touch() {
      const points = Array.from(fingers.values());
      const sum = points.reduce(function (all, p) { return { x: all.x + p.x, y: all.y + p.y }; }, { x: 0, y: 0 });
      return {
        x: sum.x / points.length,
        y: sum.y / points.length,
        apart: points.length > 1 ? Math.hypot(points[0].x - points[1].x, points[0].y - points[1].y) : 0
      };
    }

    stage.addEventListener("pointerdown", function (event) {
      if (event.button !== 0 || fingers.size > 1) return;
      stage.setPointerCapture(event.pointerId);
      fingers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      // Measured from where the second finger came down: a slow pinch is less than one percent from one event to the next.
      pinch = { apart: touch().apart, zoom: crop.zoom };
    });
    stage.addEventListener("pointermove", function (event) {
      if (!fingers.has(event.pointerId)) return;
      const before = touch();
      fingers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      const now = touch();
      if (now.apart > 0 && pinch.apart > 0) zoom(pinch.zoom * now.apart / pinch.apart);
      push((now.x - before.x) / stage.clientWidth, (now.y - before.y) / stage.clientWidth);
    });
    ["pointerup", "pointercancel"].forEach(function (name) {
      stage.addEventListener(name, function (event) { fingers.delete(event.pointerId); });
    });
    stage.addEventListener("wheel", function (event) {
      event.preventDefault();
      zoom(crop.zoom - Math.sign(event.deltaY) * KEY_ZOOM);
    }, { passive: false });
    stage.addEventListener("keydown", function (event) {
      if (event.ctrlKey || event.metaKey || event.altKey) return;
      const way = KEYS[event.key];
      if (way) push(way[0] * KEY_STEP, way[1] * KEY_STEP);
      else if (event.key === "+" || event.key === "=") zoom(crop.zoom + KEY_ZOOM);
      else if (event.key === "-") zoom(crop.zoom - KEY_ZOOM);
      else return;
      event.preventDefault();
    });
    slider.addEventListener("input", function () { zoom(Number(slider.value)); });

    dialog.querySelector("[data-photo-cancel]").addEventListener("click", function () { dialog.close(); });
    use.addEventListener("click", async function () {
      if (use.getAttribute("aria-busy") === "true") return;
      use.setAttribute("aria-busy", "true");
      try {
        const keep = await chosen(crop);
        // The window may have been closed while the pictures were drawn.
        if (!dialog.open) return;
        keep();
        dialog.close();
      } catch (failure) {
        error.lastElementChild.textContent = failure.message;
        show(error, true);
      } finally {
        use.removeAttribute("aria-busy");
      }
    });

    /**
     * onUse(crop) gets the chosen square and answers with what keeps its result. The window stays open when it fails, with
     * the failure's message.
     */
    return function open(canvas, start, onUse) {
      photo = canvas;
      chosen = onUse;
      fingers.clear();
      show(error, false);
      stage.replaceChildren(canvas);
      place(cover(start, canvas.width, canvas.height));
      dialog.showModal();
      stage.focus();
    };
  }

  // --- The field in the form ---

  function bind(doc) {
    const field = doc.querySelector("[data-product-photo]");
    if (!field) return;
    const settings = JSON.parse(field.getAttribute("data-product-photo"));
    const openEditor = bindEditor(doc.querySelector("[data-photo-editor]"));
    const part = function (name) { return field.querySelector("[data-photo-" + name + "]"); };
    const values = { small: part("small"), large: part("large"), source: part("source"), x: part("x"), y: part("y"), zoom: part("zoom") };
    const removed = part("removed");
    const file = part("file");
    const choose = part("choose");
    const state = part("state");
    const error = part("error");
    let busy = false;

    /** What the field shows follows from the values that Save will send, and nothing else. */
    function drawField() {
      const isNew = values.small.value !== "";
      const isRemoved = removed.value === "true";
      const src = isNew ? jpeg(values.large.value) : isRemoved ? null : settings.stored;
      const shown = part("shown");
      if (src) shown.src = src; else shown.removeAttribute("src");
      show(shown, !!src);
      choose.textContent = src ? settings.replace : settings.add;
      show(part("adjust"), !!src);
      show(part("remove"), !!src);
      show(part("undo"), !!settings.stored && (isNew || isRemoved));
      state.textContent = isNew ? settings.pending : isRemoved ? settings.pendingRemoval : "";
      // The preview of the order page's row (product-preview.js) shows the small picture, as that page does.
      const small = isNew ? jpeg(values.small.value) : src && settings.small;
      field.dispatchEvent(new root.CustomEvent("productphoto", { bubbles: true, detail: small }));
    }

    function say(message) {
      error.lastElementChild.textContent = message || "";
      show(error, !!message);
    }

    function clear(remove) {
      values.small.value = values.large.value = values.source.value = "";
      removed.value = String(remove);
      say("");
      drawField();
      // The pressed button may be gone.
      choose.focus();
    }

    /** source is the whole photo in Base64 when it is there already; drawn and encoded again it would lose quality each time. */
    function edit(canvas, source, start) {
      openEditor(canvas, start, async function (crop) {
        try {
          const at = square(crop, canvas.width, canvas.height);
          const from = { left: at.left, top: at.top, width: at.side, height: at.side };
          const small = await encode(draw(canvas, from, settings.smallSide, settings.smallSide), QUALITY.small, settings.smallBytes);
          const large = await encode(draw(canvas, from, settings.largeSide, settings.largeSide), QUALITY.large, settings.largeBytes);
          const whole = source || await encode(canvas, QUALITY.source, settings.sourceBytes);
          return function () {
            const result = { small: small, large: large, source: whole, x: crop.x, y: crop.y, zoom: crop.zoom };
            Object.keys(result).forEach(function (name) { values[name].value = result[name]; });
            removed.value = "false";
            drawField();
          };
        } catch (failure) {
          throw new Error(settings.problems[failure.problem] || settings.problems.NotLoaded);
        }
      });
    }

    /** One photo at a time; what goes wrong is said at the field. */
    async function prepare(work) {
      if (busy) return;
      busy = true;
      say("");
      state.textContent = settings.preparing;
      try {
        await work();
      } catch (failure) {
        say(settings.problems[failure.problem] || settings.problems.NotLoaded);
      } finally {
        busy = false;
        drawField();
      }
    }

    async function openFile(chosen) {
      if (chosen.size > settings.fileBytes) throw problem("TooLarge");
      const address = root.URL.createObjectURL(chosen);
      try {
        // The browser turns the photo the way the phone was held; the sizes are those of the turned photo.
        const image = await load(address);
        const size = fit(image.naturalWidth, image.naturalHeight, settings.sourceSide);
        if (Math.min(size.width, size.height) < settings.sourceMinSide) throw problem("TooSmall");
        edit(draw(image, { left: 0, top: 0, width: image.naturalWidth, height: image.naturalHeight }, size.width, size.height), null, MIDDLE);
      } finally {
        root.URL.revokeObjectURL(address);
      }
    }

    async function openAgain() {
      let source = values.source.value;
      let crop = { x: Number(values.x.value), y: Number(values.y.value), zoom: Number(values.zoom.value) };
      if (!source) {
        const response = await root.fetch(settings.whole);
        if (!response.ok) throw problem("NotLoaded");
        source = await toText(await response.blob());
        crop = settings.crop;
      }
      const image = await load(jpeg(source));
      edit(draw(image, { left: 0, top: 0, width: image.naturalWidth, height: image.naturalHeight }, image.naturalWidth, image.naturalHeight), source, crop);
    }

    choose.addEventListener("click", function () { if (!busy) file.click(); });
    file.addEventListener("change", function () {
      const chosen = file.files[0];
      // The same file can be chosen again.
      file.value = "";
      if (chosen) prepare(function () { return openFile(chosen); });
    });
    part("adjust").addEventListener("click", function () { prepare(openAgain); });
    part("remove").addEventListener("click", function () { clear(!!settings.stored); });
    part("undo").addEventListener("click", function () { clear(false); });
    // The empty place is the button's as well, for a mouse or a finger.
    part("place").addEventListener("click", function () { if (part("shown").hidden) choose.click(); });
    drawField();
    // "Add a photo" in the menu leads here. No element has this id: the browser would move the focus to it afterwards.
    if (root.location.hash === "#photo") choose.focus();
  }

  return { fit: fit, square: square, cover: cover, move: move, zoomTo: zoomTo, bind: bind };
});
