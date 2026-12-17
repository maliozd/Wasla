/**
 * Account settings (WAS-301): the theme choice and the phone strip of section links.
 *
 * Theme: Light and Dark are explicit choices, "Match device" drops the choice so the system theme applies again. All of
 * it is theme-preference.js (window.WaslaTheme), the same store as the sidebar's theme button; this only shows the
 * current choice and passes a new one on. A change made elsewhere (the sidebar button, another tab, the system theme)
 * is shown here too.
 *
 * Section links: the tapped section is shown as current; while the page scrolls by hand, the section under the strip
 * is. Plain in-page links, so they work without this script.
 */
(function () {
    'use strict';

    var group = document.querySelector('[data-theme-choice]');
    var theme = window.WaslaTheme;
    if (!group || !theme || typeof theme.followSystem !== 'function') return;

    var radios = Array.prototype.slice.call(group.querySelectorAll('input[name="themeChoice"]'));

    function show(state) {
        var value = state.source === 'explicit' ? state.theme : 'system';
        radios.forEach(function (radio) { radio.checked = radio.value === value; });
    }

    show(theme.current());
    theme.subscribe(show);

    group.addEventListener('change', function (event) {
        var radio = event.target;
        if (!radio || radio.name !== 'themeChoice' || !radio.checked) return;
        if (radio.value === 'system') theme.followSystem();
        else theme.choose(radio.value);
    });
})();

(function () {
    'use strict';

    var nav = document.querySelector('[data-settings-sections]');
    if (!nav) return;

    var links = Array.prototype.slice.call(nav.querySelectorAll('a[href^="#"]'));
    var entries = links
        .map(function (link) { return { link: link, section: document.getElementById(link.getAttribute('href').slice(1)) }; })
        .filter(function (entry) { return entry.section; });
    if (!entries.length) return;

    var pinned = null;
    var pinnedUntil = 0;
    var frame = 0;

    function mark(link) {
        entries.forEach(function (entry) {
            if (entry.link === link) entry.link.setAttribute('aria-current', 'true');
            else entry.link.removeAttribute('aria-current');
        });
        // Keep the current link in view inside the strip without scrolling the page.
        var linkBox = link.getBoundingClientRect();
        var navBox = nav.getBoundingClientRect();
        if (linkBox.left < navBox.left || linkBox.right > navBox.right) {
            nav.scrollLeft += linkBox.left - navBox.left - (navBox.width - linkBox.width) / 2;
        }
    }

    // The last section whose top has passed the strip; the last one once the page cannot scroll further.
    function sectionUnderStrip() {
        if (window.getComputedStyle(nav).display === 'none') return null;
        var line = nav.getBoundingClientRect().bottom + 8;
        var doc = document.documentElement;
        if (window.innerHeight + window.scrollY >= doc.scrollHeight - 2) return entries[entries.length - 1];
        var current = entries[0];
        entries.forEach(function (entry) {
            if (entry.section.getBoundingClientRect().top <= line) current = entry;
        });
        return current;
    }

    function update() {
        frame = 0;
        if (pinned && Date.now() < pinnedUntil) return;
        pinned = null;
        var entry = sectionUnderStrip();
        if (entry) mark(entry.link);
    }

    entries.forEach(function (entry) {
        entry.link.addEventListener('click', function () {
            // The page scrolls to the tapped section; sections passed on the way are not shown as current.
            pinned = entry.link;
            pinnedUntil = Date.now() + 1200;
            mark(entry.link);
        });
    });

    window.addEventListener('scrollend', function () {
        if (!pinned) return;
        pinnedUntil = 0;
        pinned = null;
    });

    window.addEventListener('scroll', function () {
        if (!frame) frame = window.requestAnimationFrame(update);
    }, { passive: true });

    if (location.hash) {
        var target = entries.filter(function (entry) { return '#' + entry.section.id === location.hash; })[0];
        if (target) mark(target.link);
    }
})();
