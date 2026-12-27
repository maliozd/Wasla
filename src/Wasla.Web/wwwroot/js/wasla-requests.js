// What every page says when a request cannot do its work because of the connection or the session, in one place:
//   offline    the browser has no network. Nothing is sent, and what was typed stays.
//   signedOut  the session has ended. The page offers to sign in; a sign-in page is never shown inside the page.
//   noAnswer   the request was sent and no answer came. It may have been carried out, so only the page can say what that
//              means (read the value again, or say that it is not known).
// Also: a form that is sent as a whole page can be sent again once the user stops it (submissionStopped), and the notice
// after signing in again (the layout's data-not-saved) is shown once. Sentences come from the script tag's data attributes.
(function (root, factory) {
  "use strict";

  var api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) root.WaslaRequests = api;
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  var doc = root && root.document;
  var script = doc && doc.currentScript;
  var FALLBACK_STOP_MS = 15000;

  function label(name) {
    return (script && script.getAttribute("data-label-" + name)) || "";
  }

  function isOffline() {
    return !!(root.navigator && root.navigator.onLine === false);
  }

  function leadsToSignIn(response) {
    if (response.status === 401) return true;
    if (!response.redirected) return false;
    try {
      return new URL(response.url).pathname.toLowerCase().indexOf("/auth/login") === 0;
    } catch (_) {
      return false;
    }
  }

  /** fetch, answered with { problem, response }: problem is null, "offline", "noAnswer" or "signedOut". Never rejects. */
  function send(url, options) {
    if (isOffline()) return Promise.resolve({ problem: "offline", response: null });
    return root.fetch(url, options).then(function (response) {
      return { problem: leadsToSignIn(response) ? "signedOut" : null, response: response };
    }, function (error) {
      return { problem: "noAnswer", response: null, error: error };
    });
  }

  /** An answer that says the change was not made: the server turned the request down. Any other error may have come after. */
  function isRefusal(response) {
    return response.redirected || (response.status >= 400 && response.status < 500 && response.status !== 408);
  }

  /** What to say when a save has no clear answer and the saved value cannot be read either. */
  function saveUnknownText() {
    return label("save-unknown");
  }

  function signInUrl() {
    var here = root.location;
    return "/auth/login?ReturnUrl=" + encodeURIComponent(here.pathname + here.search);
  }

  /**
   * Shows "offline" or "signedOut" and returns true; any other problem is the page's own to explain, and returns false.
   * options.change: a change was being saved. options.container: shown there, for a dialog that holds the focus; otherwise
   * above the toasts, in their place, so that neither covers the other.
   */
  function showProblem(problem, options) {
    if (problem !== "offline" && problem !== "signedOut") return false;
    var opts = options || {};
    clearProblem();

    var notice = doc.createElement("div");
    notice.className = "wasla-request-notice alert alert-warning";
    notice.setAttribute("role", "alert");
    notice.setAttribute("data-request-notice", problem);
    var text = doc.createElement("span");
    text.textContent = label(problem === "offline" ? "offline" : opts.change ? "signed-out-change" : "signed-out");
    notice.appendChild(text);

    if (problem === "signedOut") {
      var link = doc.createElement("a");
      link.className = "btn btn-sm btn-primary";
      link.href = signInUrl();
      link.textContent = label("sign-in");
      notice.appendChild(link);
    }

    (opts.container || root.WaslaToast.region()).prepend(notice);
    return true;
  }

  function clearProblem() {
    if (!doc) return;
    doc.querySelectorAll("[data-request-notice]").forEach(function (notice) { notice.remove(); });
  }

  /**
   * Call it in a form's submit handler: "again" runs when the page stays because the user stopped the submission, so the
   * form can be sent again. A browser that does not report that (no Navigation API) gets it after a while instead.
   */
  function submissionStopped(again) {
    var navigation = root.navigation;
    if (!navigation || typeof navigation.addEventListener !== "function") {
      root.setTimeout(again, FALLBACK_STOP_MS);
      return;
    }
    navigation.addEventListener("navigate", function (event) {
      if (event.signal) event.signal.addEventListener("abort", again, { once: true });
    }, { once: true });
  }

  /** The notice after signing in again belongs to this visit: a reload or a copied address must not repeat it. */
  function forgetNotSavedMark() {
    if (!root.history || typeof root.history.replaceState !== "function") return;
    var url = new URL(root.location.href);
    if (!url.searchParams.has("notSaved")) return;
    url.searchParams.delete("notSaved");
    root.history.replaceState(root.history.state, "", url.pathname + url.search + url.hash);
  }

  if (doc && typeof root.addEventListener === "function") {
    root.addEventListener("online", function () {
      var notice = doc.querySelector("[data-request-notice=\"offline\"]");
      if (notice) notice.remove();
    });
    forgetNotSavedMark();
  }

  return {
    isOffline: isOffline,
    send: send,
    isRefusal: isRefusal,
    saveUnknownText: saveUnknownText,
    showProblem: showProblem,
    clearProblem: clearProblem,
    submissionStopped: submissionStopped
  };
});
