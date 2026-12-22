// Campaign Mapping: the header checkbox ticks the unassigned campaigns only, so existing mappings are not changed by accident.
document.addEventListener('change', function (event) {
    if (!event.target.matches('[data-tick-unassigned]')) return;
    document.querySelectorAll('input[name="campaignIds"][data-unassigned="true"]').forEach(function (box) { box.checked = event.target.checked; });
});
