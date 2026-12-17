using System.Globalization;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.Collections.Review;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// Customer Units: every CRM customer-unit relationship of ANY lead status, one row per relationship (lead), whether or not the customer ever had a ticket. Read from the Customer Units snapshot
/// (<see cref="ICustomerUnitsStore"/>), which is loaded apart from - and with different eligibility than - the Collections CRM owner snapshot: one set-based query per page, never a CRM call,
/// and no ticket, interaction, payment or document is loaded. The status shown is CRM's own name and id; nothing is remapped.
/// </summary>
public sealed class CustomerUnitsAppService(ICustomerUnitsStore store, CustomerUnitsOptions options, TimeProvider? clock = null)
{
    public const int DefaultPageSize = 50;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<CustomerUnitsListResultDto> ListAsync(CustomerUnitsListRequestDto request, CancellationToken cancellationToken = default)
    {
        var page = request.Page < 1 ? 1 : request.Page;
        const int pageSize = DefaultPageSize;   // fixed: the page size is a product rule, not a client choice
        var data = await ReadStateAsync(cancellationToken);
        if (IsMissing(data)) return new([], 0, 1, pageSize, data);

        var (e164, digits) = NormalisePhone(request.Phone);
        if (!string.IsNullOrWhiteSpace(request.Phone) && e164 is null && digits is null) return new([], 0, 1, pageSize, data);   // no usable digits: nothing can match

        try
        {
            var query = new CustomerUnitQuery(request.ProjectId, string.IsNullOrWhiteSpace(request.Unit) ? null : request.Unit.Trim(), e164, digits, request.LeadStatus, page, pageSize);
            var result = await store.ListAsync(query, cancellationToken);
            if (result.Rows.Count == 0 && page > 1)
            {
                // A page past the end: answer with the last page (its total comes from the first page).
                var first = await store.ListAsync(query with { Page = 1 }, cancellationToken);
                if (first.TotalCount == 0) return new([], 0, 1, pageSize, data);
                page = (first.TotalCount + pageSize - 1) / pageSize;
                result = await store.ListAsync(query with { Page = page }, cancellationToken);
            }
            return new(result.Rows.Select(ToRow).ToList(), result.TotalCount, page, pageSize, data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], 0, 1, pageSize, Unavailable(data));
        }
    }

    public async Task<CustomerUnitProjectsResultDto> ListProjectsAsync(CancellationToken cancellationToken = default)
    {
        var data = await ReadStateAsync(cancellationToken);
        if (IsMissing(data)) return new([], data);
        try { return new((await store.ListProjectsAsync(cancellationToken)).Select(p => new CustomerUnitProjectDto(p.ProjectId, p.Name)).ToList(), data); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new([], Unavailable(data)); }
    }

    /// <summary>The distinct CRM statuses in the snapshot - id and CRM's own name - for the Status dropdown. Never a hard-coded list.</summary>
    public async Task<CustomerUnitStatusesResultDto> ListStatusesAsync(CancellationToken cancellationToken = default)
    {
        var data = await ReadStateAsync(cancellationToken);
        if (IsMissing(data)) return new([], data);
        try { return new((await store.ListStatusesAsync(cancellationToken)).Select(s => new CustomerUnitStatusDto(s.LeadStatus, StatusName(s.LeadStatus, s.Name))).ToList(), data); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new([], Unavailable(data)); }
    }

    /// <summary>
    /// A phone filter in any written form, as (exact E.164, digits). A number the application's single normaliser confirms (+971..., 00971..., 971..., 05..., 5...) is an exact E.164 match; anything
    /// else with at least four digits matches by those digits anywhere in the stored number, with a leading <c>00</c>, <c>0</c> or <c>971</c> dropped (the stored form has no trunk zero).
    /// </summary>
    public static (string? E164, string? Digits) NormalisePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null);
        var normalised = PhoneNormalizer.Normalize(raw);
        if (normalised.IsValid) return (normalised.E164, null);
        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.StartsWith('0')) digits = digits[1..];
        if (digits.StartsWith("971", StringComparison.Ordinal) && digits.Length > 6) digits = digits[3..];
        return digits.Length >= 4 ? (null, digits) : (null, null);
    }

    /// <summary>CRM's status name as sent; a status CRM sent no name for is shown by its id, never guessed.</summary>
    public static string StatusName(int leadStatus, string? name) =>
        string.IsNullOrWhiteSpace(name) ? $"Status {leadStatus.ToString(CultureInfo.InvariantCulture)}" : name.Trim();

    private static CustomerUnitRowDto ToRow(CustomerUnitRow r)
    {
        var phone = !string.IsNullOrWhiteSpace(r.PhoneNorm) ? r.PhoneNorm : string.IsNullOrWhiteSpace(r.Mobile) ? null : r.Mobile.Trim();
        var name = string.IsNullOrWhiteSpace(r.FullName) ? $"CRM customer {r.CustomerId.ToString(CultureInfo.InvariantCulture)}" : r.FullName.Trim();
        var project = !string.IsNullOrWhiteSpace(r.ProjectName) ? r.ProjectName.Trim() : r.ProjectCode;
        return new(r.CustomerId, $"crm:{r.CustomerId.ToString(CultureInfo.InvariantCulture)}", name, phone, r.ProjectId, project, r.UnitId, r.UnitNumber,
            string.IsNullOrWhiteSpace(r.UnitCode) ? null : r.UnitCode, r.LeadId, r.LeadStatus, StatusName(r.LeadStatus, r.StatusName));
    }

    private static bool IsMissing(CustomerUnitsDataStateDto data) => data.Status is "NotConfigured" or "NotLoaded" or "Unavailable";

    private static CustomerUnitsDataStateDto Unavailable(CustomerUnitsDataStateDto data) =>
        new("Unavailable", data.LastSuccessUtc, "The CRM customer-unit data could not be read. Try again in a moment.");

    private async Task<CustomerUnitsDataStateDto> ReadStateAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return new("NotConfigured", null, "The Customer Units synchronisation is switched off, so no customer-unit data is available.");
        CustomerUnitsState state;
        try { state = await store.GetStateAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("Unavailable", null, "The CRM customer-unit data could not be read. Try again in a moment.");
        }
        if (!state.Loaded || state.LastSuccessUtc is null)
            return new("NotLoaded", null, state.LastAttemptStatus == "Failed"
                ? "The CRM customer-unit data has not loaded yet: the last synchronisation failed."
                : "The CRM customer-unit data has not loaded yet. It is loaded in the background; try again shortly.");
        if (state.LastAttemptStatus == "Failed")
            return new("SyncFailed", state.LastSuccessUtc, "The last CRM synchronisation failed; the previous complete data is shown.");
        if (_clock.GetUtcNow().UtcDateTime - state.LastSuccessUtc.Value > TimeSpan.FromMinutes(options.MaxAgeMinutes))
            return new("Stale", state.LastSuccessUtc, "The CRM data is out of date; it has not been refreshed within the expected time.");
        return new("Ready", state.LastSuccessUtc, null);
    }
}
