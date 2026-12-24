// Campaign Mapping: find campaigns by name, division or channel, and tick several at once.
// The header checkbox ticks the unassigned campaigns that are shown, so existing mappings and hidden rows are not changed by accident.
(function () {
    function rows() { return Array.prototype.slice.call(document.querySelectorAll('tr[data-campaign]')); }

    function filter() {
        var term = (document.querySelector('[data-find]') || {}).value || '';
        var channel = (document.querySelector('[data-find-channel]') || {}).value || '';
        var unassigned = !!(document.querySelector('[data-find-unassigned]') || {}).checked;
        var shown = 0;
        rows().forEach(function (row) {
            var box = row.querySelector('input[name="campaignIds"]');
            var visible = row.getAttribute('data-campaign').indexOf(term.trim().toLowerCase()) >= 0
                && (!channel || row.getAttribute('data-channel') === channel)
                && (!unassigned || box.getAttribute('data-unassigned') === 'true');
            row.hidden = !visible;
            // A hidden campaign is never assigned: what is ticked is what can be seen.
            if (!visible) box.checked = false; else shown++;
        });
        var status = document.querySelector('[data-find-status]');
        if (status) status.textContent = shown + ' of ' + rows().length + ' shown';
    }

    document.addEventListener('input', function (event) {
        if (event.target.matches('[data-find], [data-find-channel], [data-find-unassigned]')) filter();
    });

    document.addEventListener('change', function (event) {
        if (!event.target.matches('[data-tick-unassigned]')) return;
        rows().forEach(function (row) {
            var box = row.querySelector('input[name="campaignIds"]');
            if (!row.hidden && box.getAttribute('data-unassigned') === 'true') box.checked = event.target.checked;
        });
    });
})();
