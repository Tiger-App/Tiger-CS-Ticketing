/* Management Dashboard: keeps the figures current (every 60 seconds and on Refresh) and loads the campaign summary after the page.
   A refresh re-reads this page's own URL and swaps the whole figures block, so every number on screen comes from one server snapshot. */
(function () {
  "use strict";

  var INTERVAL_MS = 60000;
  var live = document.getElementById("mgmt-live");
  var form = document.querySelector("form.mgmt-filters");

  // Choosing a company offers only its departments.
  var company = document.getElementById("company");
  var department = document.getElementById("departmentId");
  if (company && department) {
    var options = Array.prototype.slice.call(department.options);
    var narrow = function () {
      var key = company.value;
      var selected = department.value;
      department.textContent = "";
      options.forEach(function (option) {
        var keys = (option.getAttribute("data-companies") || "").split(" ");
        if (!option.value || !key || keys.indexOf(key) >= 0) department.appendChild(option);
      });
      department.value = selected;
      if (department.selectedIndex < 0) department.value = "";
    };
    company.addEventListener("change", narrow);
    narrow();
  }

  // Apply must not freeze the default period into the URL: unchanged default dates are left out, so tomorrow still shows the last 30 days.
  if (form) {
    form.addEventListener("submit", function () {
      var from = form.elements.dateFrom;
      var to = form.elements.dateTo;
      if (form.getAttribute("data-pinned") === "false" && from.value === from.defaultValue && to.value === to.defaultValue) {
        from.disabled = true;
        to.disabled = true;
      }
    });
    window.addEventListener("pageshow", function () {
      form.elements.dateFrom.disabled = false;
      form.elements.dateTo.disabled = false;
    });
  }

  if (!live) return;

  function get(url) {
    return fetch(url, { credentials: "same-origin", cache: "no-store", headers: { "X-Requested-With": "XMLHttpRequest" } })
      .then(function (response) {
        if (response.redirected) throw new Error("signed-out");
        if (!response.ok) throw new Error("status " + response.status);
        return response.text();
      });
  }

  function loadCampaigns(refresh) {
    var host = live.querySelector("[data-campaigns-src]");
    if (!host) return;
    get(host.getAttribute("data-campaigns-src") + (refresh ? "&refresh=true" : ""))
      .then(function (html) { host.innerHTML = html; })
      .catch(function () {
        var note = host.querySelector("p");
        if (note) note.textContent = "Campaign results could not be loaded. Press Refresh, or open Campaign Tracking.";
      });
  }

  function problem(message) {
    var note = live.querySelector("[data-mgmt='refresh-problem']");
    if (!note) return;
    note.textContent = message;
    note.hidden = !message;
  }

  var busy = false;
  var lastAttempt = Date.now();

  function refresh(manual) {
    if (busy) return;
    busy = true;
    lastAttempt = Date.now();
    get(window.location.href)
      .then(function (html) {
        var next = new DOMParser().parseFromString(html, "text/html");
        var fresh = next.getElementById("mgmt-live");
        if (!fresh) throw new Error("unavailable");

        // Keep what the viewer opened, and the campaign rows on screen until the new ones arrive.
        var departments = document.getElementById("mgmt-show-departments").checked;
        var more = document.getElementById("mgmt-more").open;
        var campaigns = live.querySelector("[data-campaigns-src]").innerHTML;
        live.innerHTML = fresh.innerHTML;
        document.getElementById("mgmt-show-departments").checked = departments;
        document.getElementById("mgmt-more").open = more;
        live.querySelector("[data-campaigns-src]").innerHTML = campaigns;

        // The default period moves at UAE midnight; follow it unless the viewer is editing the dates.
        ["dateFrom", "dateTo"].forEach(function (id) {
          var input = document.getElementById(id);
          var updated = next.getElementById(id);
          if (input && updated && input.value === input.defaultValue) {
            input.defaultValue = updated.defaultValue;
            input.value = updated.defaultValue;
          }
        });
        loadCampaigns(manual);
      })
      .catch(function (error) {
        problem(error.message === "signed-out"
          ? "Your session has ended. Reload the page to sign in; these figures are not being updated."
          : "Update failed. The figures shown are from the time above.");
      })
      .then(function () { busy = false; });
  }

  live.addEventListener("click", function (event) {
    if (event.target.closest("[data-mgmt='open-more']")) {
      var more = document.getElementById("mgmt-more");
      more.open = !more.open;
      if (more.open) more.scrollIntoView({ behavior: "smooth", block: "nearest" });
      return;
    }
    if (!event.target.closest("[data-mgmt='refresh']")) return;
    event.preventDefault();
    refresh(true);
  });

  setInterval(function () { if (!document.hidden) refresh(false); }, INTERVAL_MS);
  document.addEventListener("visibilitychange", function () {
    if (!document.hidden && Date.now() - lastAttempt >= INTERVAL_MS) refresh(false);
  });

  loadCampaigns(false);
})();
