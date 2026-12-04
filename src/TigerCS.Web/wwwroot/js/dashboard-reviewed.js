/* Dashboard > Reviewed count: opens the Reviewed Tickets modal.
   The modal's content is an HTML fragment rendered by the Dashboard page's "Reviewed" handler (server-side, scoped by the Api exactly like the count);
   this script only fetches it, swaps it in, and handles the dialog behaviour: search / rating / paging re-fetch the fragment, View Review swaps the list
   for the row's detail panel, Esc and the backdrop close, focus stays inside and returns to the Reviewed count afterwards. Without script the Reviewed count
   is still a link to the ticket queue. */
(function () {
  "use strict";

  var host = document.getElementById("reviewedModal");
  if (!host) return;
  var dialog = host.querySelector(".reviews-modal__dialog");
  var content = host.querySelector("[data-reviewed-content]");
  var FOCUSABLE = 'a[href], button:not([disabled]), select:not([disabled]), input:not([disabled]):not([type=hidden]), textarea:not([disabled])';
  var opener = null;
  var pending = null;

  function isOpen() { return !host.hidden; }

  function visible(el) { return el.offsetParent !== null || el === document.activeElement; }

  function focusables() {
    return Array.prototype.filter.call(dialog.querySelectorAll(FOCUSABLE), function (el) { return !el.closest("[hidden]") && visible(el); });
  }

  function focusFirst() {
    var search = content.querySelector("#reviewedSearch");
    var target = search || focusables()[0] || dialog;
    target.focus({ preventScroll: true });
  }

  function open(trigger) {
    opener = trigger;
    host.hidden = false;
    document.documentElement.classList.add("reviews-modal-open");
    content.innerHTML = '<div class="reviews-modal__body"><p class="reviews-modal__loading">Loading reviewed tickets…</p></div>';
    dialog.focus({ preventScroll: true });
  }

  function close() {
    if (pending) { pending.abort(); pending = null; }
    host.hidden = true;
    content.innerHTML = "";
    document.documentElement.classList.remove("reviews-modal-open");
    if (opener && document.contains(opener)) opener.focus();
    opener = null;
  }

  /* Fetches a fragment (the server answers with the list, or with an error fragment and a matching status) and swaps it in. */
  function load(url, keepFocusOn) {
    if (pending) pending.abort();
    var controller = window.AbortController ? new AbortController() : null;
    pending = controller;
    content.setAttribute("aria-busy", "true");
    fetch(url, { credentials: "same-origin", headers: { "X-Requested-With": "fetch" }, signal: controller ? controller.signal : undefined })
      .then(function (response) { return response.text().then(function (html) { return { ok: response.ok, html: html }; }); })
      .then(function (result) {
        if (pending !== controller || !isOpen()) return;
        content.innerHTML = result.html;
        content.removeAttribute("aria-busy");
        var again = keepFocusOn && content.querySelector(keepFocusOn);
        if (again) again.focus({ preventScroll: true }); else focusFirst();
      })
      .catch(function (error) {
        if (error && error.name === "AbortError") return;
        if (!isOpen()) return;
        content.removeAttribute("aria-busy");
        content.innerHTML = '<div class="reviews-modal__head"><h2 class="reviews-modal__title" id="reviewedModalTitle">Reviewed Tickets</h2>' +
          '<button type="button" class="action-modal__close" data-reviewed-close aria-label="Close">&times;</button></div>' +
          '<div class="reviews-modal__body"><div class="error-state" role="alert"><p>The reviewed tickets could not be loaded right now. Try again in a moment.</p></div></div>';
      });
  }

  function showDetail(id) {
    var list = content.querySelector("[data-reviewed-list]");
    var detail = content.querySelector('[data-review-detail="' + id + '"]');
    if (!list || !detail) return;
    list.hidden = true;
    detail.hidden = false;
    var back = detail.querySelector("[data-review-back]");
    if (back) back.focus({ preventScroll: true });
    dialog.scrollTop = 0;
  }

  function showList(returnTo) {
    var list = content.querySelector("[data-reviewed-list]");
    Array.prototype.forEach.call(content.querySelectorAll("[data-review-detail]"), function (d) { d.hidden = true; });
    if (list) list.hidden = false;
    var button = returnTo && content.querySelector('[data-review-view="' + returnTo + '"]');
    if (button) button.focus({ preventScroll: true });
  }

  function openDetailId() {
    var open = content.querySelector("[data-review-detail]:not([hidden])");
    return open ? open.getAttribute("data-review-detail") : null;
  }

  document.addEventListener("click", function (event) {
    var trigger = event.target.closest("a[data-reviewed-modal]");
    if (trigger) {
      /* A modified click (new tab / window) keeps the link's own destination, the ticket queue. */
      if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
      event.preventDefault();
      open(trigger);
      load(trigger.getAttribute("data-reviewed-modal"));
      return;
    }
    if (!isOpen() || !host.contains(event.target)) return;

    if (event.target.closest("[data-reviewed-close]")) { event.preventDefault(); close(); return; }

    var nav = event.target.closest("a[data-reviewed-nav]");
    if (nav) {
      if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
      event.preventDefault();
      load(nav.getAttribute("href"));
      return;
    }

    var view = event.target.closest("[data-review-view]");
    if (view) { showDetail(view.getAttribute("data-review-view")); return; }

    if (event.target.closest("[data-review-back]")) { var id = openDetailId(); showList(id); }
  });

  document.addEventListener("submit", function (event) {
    var form = event.target.closest("form[data-reviewed-form]");
    if (!form || !isOpen()) return;
    event.preventDefault();
    var params = new URLSearchParams();
    new FormData(form).forEach(function (value, key) { if (String(value).trim() !== "") params.append(key, String(value).trim()); });
    load(form.getAttribute("action") + "?" + params.toString(), "#reviewedSearch");
  });

  /* Changing the rating applies it straight away; the search box waits for Apply / Enter. */
  document.addEventListener("change", function (event) {
    if (event.target.id === "reviewedRating" && isOpen()) {
      var form = event.target.closest("form[data-reviewed-form]");
      if (form) form.requestSubmit ? form.requestSubmit() : form.dispatchEvent(new Event("submit", { cancelable: true, bubbles: true }));
    }
  });

  document.addEventListener("keydown", function (event) {
    if (!isOpen()) return;
    if (event.key === "Escape") {
      event.preventDefault();
      var id = openDetailId();
      if (id) showList(id); else close();
      return;
    }
    if (event.key !== "Tab") return;
    var items = focusables();
    if (items.length === 0) { event.preventDefault(); dialog.focus(); return; }
    var first = items[0], last = items[items.length - 1];
    if (!dialog.contains(document.activeElement) || document.activeElement === dialog) { event.preventDefault(); first.focus(); }
    else if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
    else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
  });
})();
