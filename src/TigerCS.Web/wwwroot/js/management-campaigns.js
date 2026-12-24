/* Management Dashboard > Latest Campaign Summary: loaded after the page, so reading Genesys never delays the ticket figures. The fragment is rendered
   server-side through the Campaign Tracking Api, which applies its own permission and company isolation. */
(function () {
  "use strict";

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

  var host = document.querySelector("[data-campaigns-src]");
  if (!host) return;

  fetch(host.getAttribute("data-campaigns-src"), { credentials: "same-origin", headers: { "X-Requested-With": "XMLHttpRequest" } })
    .then(function (response) {
      if (!response.ok || response.redirected) throw new Error("status " + response.status);
      return response.text();
    })
    .then(function (html) { host.innerHTML = html; })
    .catch(function () {
      var note = host.querySelector("p");
      if (note) note.textContent = "Campaign results could not be loaded. Reload the page, or open Campaign Tracking.";
    });
})();
