/* Management Dashboard > Latest Campaign Summary: loaded after the page, so reading Genesys never delays the ticket figures. The fragment is rendered
   server-side through the Campaign Tracking Api, which applies its own permission and company isolation. */
(function () {
  "use strict";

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
