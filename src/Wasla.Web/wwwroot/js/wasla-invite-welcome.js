// Pilot invitation opening page (Views/Signup/InviteWelcome.cshtml).
// Runs the one-time opening (heading, printed ticket, actions) and slides the background photos in an endless loop:
// each photo stays about 6 s and the slide takes 1.2 s; after the last photo the first one follows without a jump.
// The photo credit under the page follows the photo on screen. Under prefers-reduced-motion nothing moves and the
// first photo stays. The loop pauses while the tab is hidden and stops once the invitation is opened.
// The page carries every visible string (the credits are data-credit attributes written by Razor).
(function () {
    "use strict";

    var root = document.querySelector("[data-invite-welcome]");
    if (!root) {
        return;
    }

    var reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
    if (!reduceMotion.matches) {
        root.classList.add("wm-invite--animate");
    }

    var track = root.querySelector("[data-invite-photos]");
    var slides = track ? Array.prototype.slice.call(track.querySelectorAll("[data-invite-photo]")) : [];
    var credit = root.querySelector("[data-invite-credit]");
    if (!track || slides.length < 2) {
        return;
    }

    var HOLD_MS = 6000;
    var SLIDE_MS = 1200;
    var count = slides.length;
    var index = 0;
    var timer = null;
    var stopped = false;

    // A copy of the first photo after the last one lets the loop slide forward into it and then jump back to the real
    // first photo without a visible change.
    var loopCopy = slides[0].cloneNode(true);
    loopCopy.removeAttribute("data-invite-photo");
    track.appendChild(loopCopy);

    function direction() {
        return document.documentElement.getAttribute("dir") === "rtl" ? 1 : -1;
    }

    function place(position, animate) {
        track.style.transition = animate ? "" : "none";
        track.style.transform = "translateX(" + direction() * position * 100 + "%)";
    }

    function showCredit(position) {
        if (credit) {
            credit.textContent = slides[position % count].getAttribute("data-credit") || credit.textContent;
        }
    }

    function next() {
        index += 1;
        place(index, true);
        showCredit(index);
        if (index === count) {
            window.setTimeout(function () {
                index = 0;
                place(0, false);
                void track.offsetWidth;
                track.style.transition = "";
            }, SLIDE_MS + 50);
        }
    }

    function start() {
        if (stopped || timer !== null || reduceMotion.matches || document.hidden) {
            return;
        }
        timer = window.setInterval(next, HOLD_MS + SLIDE_MS);
    }

    function pause() {
        if (timer !== null) {
            window.clearInterval(timer);
            timer = null;
        }
    }

    document.addEventListener("visibilitychange", function () {
        if (document.hidden) {
            pause();
        } else {
            start();
        }
    });

    var onMotionChange = function () {
        if (reduceMotion.matches) {
            pause();
            index = 0;
            place(0, false);
            showCredit(0);
            root.classList.remove("wm-invite--animate");
        } else {
            start();
        }
    };
    if (typeof reduceMotion.addEventListener === "function") {
        reduceMotion.addEventListener("change", onMotionChange);
    } else if (typeof reduceMotion.addListener === "function") {
        reduceMotion.addListener(onMotionChange);
    }

    var open = root.querySelector("[data-invite-open]");
    if (open) {
        open.addEventListener("click", function () {
            stopped = true;
            pause();
        });
    }

    place(0, false);
    start();
})();
