// New-order tones (B2, 2026-12-16). A New order on the Live Screen Board keeps a soft tint of the user's highlight colour
// until it is approved or rejected, and a newly arrived order plays its effect in a stronger tone of the same colour with
// a ring. In the List all New orders stand on one band of the colour, which is stronger. The Board (orders-live-store.js) and the notification settings preview (orders-notification-settings.js) use
// these same tones, so the preview shows what the Board paints. Pure functions and one style setter; the Node tests load
// the same file.
(function (root, factory) {
  "use strict";

  const api = factory();
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  } else if (root) {
    root.WaslaNewOrderTones = api;
  }
})(typeof window !== "undefined" ? window : globalThis, function () {
  "use strict";

  // The default ("yellow", the setting's stored default, and any value that is not a known preset or #rrggbb) is the
  // B2 amber, drawn by the stylesheet (site.css) in both themes; every other colour is mixed here into the card surface
  // of each theme, as weak as it must be for the card's text to stay legible on it. The surfaces and text colours are
  // the Live Screen's light card and the night palette's.
  const NEW_ORDER_PRESET_HUES = { orange: "#ff6b35", blue: "#3b82f6", green: "#10b981", red: "#ef4444" };
  const TONE_SURFACE = { light: [255, 255, 255], dark: [35, 32, 28] };
  // The dimmest text a New card shows on its tint (secondary lines and the total), per theme.
  const TONE_TEXT = { light: [84, 84, 81], dark: [177, 168, 156] };
  const TONE_SHARES = { pale: 0.12, edge: 0.42, strong: 0.32 };

  function parseHex(hex) {
    const match = /^#([0-9a-f]{6})$/i.exec(String(hex || "").trim());
    if (!match) return null;
    const value = parseInt(match[1], 16);
    return [(value >> 16) & 255, (value >> 8) & 255, value & 255];
  }

  function toHex(rgb) {
    return "#" + rgb.map(function (c) { return Math.round(c).toString(16).padStart(2, "0"); }).join("");
  }

  function mixRgb(hue, surface, share) {
    return [0, 1, 2].map(function (i) { return hue[i] * share + surface[i] * (1 - share); });
  }

  function luminance(rgb) {
    const c = rgb.map(function (v) {
      const s = v / 255;
      return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
    });
    return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
  }

  function contrastRatio(a, b) {
    const la = luminance(a);
    const lb = luminance(b);
    return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
  }

  /** The strongest mix of hue into the surface, up to share, on which text keeps 4.5:1. */
  function legibleMix(hue, theme, share) {
    for (let s = share; s > 0; s -= 0.02) {
      const tone = mixRgb(hue, TONE_SURFACE[theme], s);
      if (contrastRatio(tone, TONE_TEXT[theme]) >= 4.5) return tone;
    }
    return TONE_SURFACE[theme].slice();
  }

  // The effect's ring must show against the card (3:1, non-text contrast): a colour too close to the surface (white in
  // the light theme, black in the dark one) is moved toward the theme's text colour until it does.
  const TONE_RING_ANCHOR = { light: [33, 33, 33], dark: [230, 223, 212] };

  // The List's band: its words are the primary ink of the light theme and white in the dark one, and in the light theme the
  // green Approve button must stand out from it as well (3:1). In the dark one the button has a light edge of its own.
  const BAND_SHARES = { light: 0.45, dark: 0.38 };
  const BAND_INK = { light: [29, 29, 27], dark: [255, 255, 255] };
  const APPROVE = [46, 122, 80];

  function bandMix(hue, theme) {
    for (let s = BAND_SHARES[theme]; s > 0; s -= 0.02) {
      const tone = mixRgb(hue, TONE_SURFACE[theme], s).map(Math.round);
      if (contrastRatio(tone, BAND_INK[theme]) >= 4.5 && (theme === "dark" || contrastRatio(tone, APPROVE) >= 3)) return tone;
    }
    return TONE_SURFACE[theme].slice();
  }

  function visibleRing(hue, theme) {
    for (let s = 1; s >= 0; s -= 0.05) {
      const ring = mixRgb(hue, TONE_RING_ANCHOR[theme], s);
      if (contrastRatio(ring, TONE_SURFACE[theme]) >= 3) return ring;
    }
    return TONE_RING_ANCHOR[theme].slice();
  }

  /**
   * The tones of a highlight colour for both themes ({ light: { pale, edge, strong, ring, band }, dark: {…} }), or null for
   * the default amber, which the stylesheet draws.
   */
  function newOrderTones(color) {
    const value = String(color || "").trim().toLowerCase();
    const hue = parseHex(NEW_ORDER_PRESET_HUES[value] || value);
    if (!hue) return null;
    const tones = {};
    ["light", "dark"].forEach(function (theme) {
      tones[theme] = {
        pale: toHex(legibleMix(hue, theme, TONE_SHARES.pale)),
        edge: toHex(mixRgb(hue, TONE_SURFACE[theme], TONE_SHARES.edge)),
        strong: toHex(legibleMix(hue, theme, TONE_SHARES.strong)),
        ring: toHex(visibleRing(hue, theme)),
        band: toHex(bandMix(hue, theme))
      };
    });
    return tones;
  }

  const TONE_NAMES = ["pale", "edge", "strong", "ring", "band"];

  /**
   * Sets the tones of a highlight colour on an element for both themes (--lv-new-light-* and --lv-new-dark-*, with
   * data-new-tone="custom"), which the stylesheet maps to the theme in use. The default amber removes them and leaves
   * the stylesheet's own values. Returns whether a colour of its own was set.
   */
  function applyTo(element, color) {
    if (!element || !element.style || typeof element.style.setProperty !== "function") return false;
    const tones = newOrderTones(color);
    if (!tones) {
      element.removeAttribute("data-new-tone");
      TONE_NAMES.forEach(function (name) {
        element.style.removeProperty("--lv-new-light-" + name);
        element.style.removeProperty("--lv-new-dark-" + name);
      });
      return false;
    }
    TONE_NAMES.forEach(function (name) {
      element.style.setProperty("--lv-new-light-" + name, tones.light[name]);
      element.style.setProperty("--lv-new-dark-" + name, tones.dark[name]);
    });
    element.setAttribute("data-new-tone", "custom");
    return true;
  }

  return {
    newOrderTones: newOrderTones,
    contrastRatio: contrastRatio,
    applyTo: applyTo
  };
});
