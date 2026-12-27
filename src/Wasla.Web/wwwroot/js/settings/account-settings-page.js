/**
 * Account settings (WAS-301): the theme choice, the phone strip of section links, and the name and password forms.
 *
 * Theme: Light and Dark are explicit choices, "Match device" is stored too and makes the system theme apply; without
 * any stored choice the panel is light, and Light is shown as the current choice. All of
 * it is theme-preference.js (window.WaslaTheme), the same store as the sidebar's theme button; this only shows the
 * current choice and passes a new one on. A change made elsewhere (the sidebar button, another tab, the system theme)
 * is shown here too.
 *
 * Section links: the tapped section is shown as current; while the page scrolls by hand, the section under the strip
 * is. Plain in-page links, so they work without this script.
 *
 * Name and password: "Edit" and "Change password" open the form in their row; "Cancel" closes it, puts the saved name
 * back or empties the passwords, and hides the errors. The server checks and saves; a refused change comes back as the
 * page with its form open, and the first field with an error gets the focus. "Show" turns a password field into text
 * and back. The text of every control comes from the page.
 */
(function () {
    'use strict';

    var group = document.querySelector('[data-theme-choice]');
    var theme = window.WaslaTheme;
    if (!group || !theme || typeof theme.followSystem !== 'function') return;

    var radios = Array.prototype.slice.call(group.querySelectorAll('input[name="themeChoice"]'));

    function show(state) {
        var value = state.source === 'system' ? 'system' : state.theme;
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

    // While the page scrolls to a tapped section, that section stays current; the hand-scroll rule takes over once the
    // page has been still for a moment (or the browser reports the end of the scroll), however long the scroll took.
    var pinned = false;
    var idle = 0;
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

    // The last section whose top has reached the strip, counting the scroll margin a tapped section stops at; the last
    // one once the page cannot scroll further.
    function sectionUnderStrip() {
        if (window.getComputedStyle(nav).display === 'none') return null;
        var stripBottom = nav.getBoundingClientRect().bottom;
        var doc = document.documentElement;
        if (window.innerHeight + window.scrollY >= doc.scrollHeight - 2) return entries[entries.length - 1];
        var current = entries[0];
        entries.forEach(function (entry) {
            var margin = parseFloat(window.getComputedStyle(entry.section).scrollMarginTop) || 0;
            if (entry.section.getBoundingClientRect().top <= Math.max(stripBottom, margin) + 8) current = entry;
        });
        return current;
    }

    function update() {
        frame = 0;
        if (pinned) return;
        var entry = sectionUnderStrip();
        if (entry) mark(entry.link);
    }

    function unpinWhenStill() {
        window.clearTimeout(idle);
        idle = window.setTimeout(function () { pinned = false; }, 200);
    }

    entries.forEach(function (entry) {
        entry.link.addEventListener('click', function () {
            // The page scrolls to the tapped section; sections passed on the way are not shown as current.
            pinned = true;
            mark(entry.link);
            unpinWhenStill();
        });
    });

    window.addEventListener('scrollend', function () {
        if (!pinned) return;
        window.clearTimeout(idle);
        pinned = false;
    });

    window.addEventListener('scroll', function () {
        if (pinned) {
            unpinWhenStill();
            return;
        }
        if (!frame) frame = window.requestAnimationFrame(update);
    }, { passive: true });

    if (location.hash) {
        var target = entries.filter(function (entry) { return '#' + entry.section.id === location.hash; })[0];
        if (target) mark(target.link);
    }
})();

(function () {
    'use strict';

    function each(root, selector, action) {
        Array.prototype.forEach.call(root.querySelectorAll(selector), action);
    }

    function setPasswordVisible(button, input, visible) {
        input.type = visible ? 'text' : 'password';
        button.textContent = visible ? button.dataset.hideText : button.dataset.showText;
        button.setAttribute('aria-label', visible ? button.dataset.hideLabel : button.dataset.showLabel);
    }

    each(document, '[data-password-toggle]', function (button) {
        var input = document.getElementById(button.getAttribute('aria-controls'));
        if (!input) return;
        button.addEventListener('click', function () {
            setPasswordVisible(button, input, input.type === 'password');
        });
    });

    each(document, '[data-account-edit]', function (row) {
        var open = row.querySelector('[data-account-edit-open]');
        var form = row.querySelector('[data-account-edit-form]');
        var cancel = row.querySelector('[data-account-edit-cancel]');
        if (!open || !form) return;

        var submitting = false;

        function fields() {
            return Array.prototype.filter.call(form.querySelectorAll('input'), function (input) {
                return input.type !== 'hidden' && !input.readOnly;
            });
        }

        function setOpen(value) {
            form.hidden = !value;
            open.hidden = value;
            open.setAttribute('aria-expanded', value ? 'true' : 'false');
            row.classList.toggle('is-open', value);
        }

        // Back to how the row first looked: the saved name, empty and hidden passwords, no errors.
        function reset() {
            fields().forEach(function (input) {
                if (input.dataset.savedValue !== undefined) input.value = input.dataset.savedValue;
                else input.value = '';
                input.removeAttribute('aria-invalid');
                var describedBy = (input.getAttribute('aria-describedby') || '').split(/\s+/).filter(function (id) {
                    return id && !/Error$/.test(id);
                });
                if (describedBy.length) input.setAttribute('aria-describedby', describedBy.join(' '));
                else input.removeAttribute('aria-describedby');
            });
            each(form, '[data-password-toggle]', function (button) {
                var input = document.getElementById(button.getAttribute('aria-controls'));
                if (input) setPasswordVisible(button, input, false);
            });
            each(form, '[data-account-edit-error]', function (error) { error.hidden = true; });
            each(form, '.is-invalid', function (wrapper) { wrapper.classList.remove('is-invalid'); });
        }

        open.addEventListener('click', function () {
            setOpen(true);
            var first = fields()[0];
            if (first) first.focus();
        });

        if (cancel) {
            cancel.addEventListener('click', function () {
                reset();
                setOpen(false);
                open.focus();
            });
        }

        // One save at a time: a second click while the page is on its way is ignored. A page restored from the back-forward
        // cache can save again, and so can one whose save the user stopped in the browser.
        form.addEventListener('submit', function (event) {
            if (submitting) {
                event.preventDefault();
                return;
            }
            submitting = true;
            if (window.WaslaRequests) window.WaslaRequests.submissionStopped(function () { submitting = false; });
        });
        window.addEventListener('pageshow', function () { submitting = false; });

        // Shown again after a refused change: the first field with an error, else the first field, gets the focus. The
        // focus alone does not bring it into view while the page is still loading, so it is scrolled to the middle of the
        // screen (clear of the phone's strip of section links) once the page has loaded.
        if (!form.hidden) {
            var invalid = form.querySelector('input[aria-invalid="true"]') || fields()[0];
            if (invalid) {
                invalid.focus({ preventScroll: true });
                var reveal = function () {
                    if (document.activeElement === invalid) invalid.scrollIntoView({ block: 'center' });
                };
                if (document.readyState === 'complete') reveal();
                else window.addEventListener('load', reveal, { once: true });
            }
        }
    });
})();
