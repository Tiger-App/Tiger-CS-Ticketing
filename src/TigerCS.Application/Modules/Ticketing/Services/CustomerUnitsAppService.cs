using System.Globalization;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.Collections.Review;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// Customer Units: every CRM customer holding a Sold or Contract unit, one row per customer-unit relationship, whether or not they ever had a ticket.
/// Read from the existing local CRM owner snapshot (<see cref="ICollectionsCrmOwnerStore"/>, loaded by the existing hourly refresh) - one set-based query per page,
/// never a CRM call, and no ticket, interaction, payment or document is loaded.
/// <para>
/// CRM's LeadStatus enum (confirmed by the CRM owners, see docs/Collections/CRM-GetUnitOwners-Contract.md): <b>Sold = 8</b>, <b>Contract = 9</b>, Approved = 4, Cancelled = 6.
/// The snapshot only ever holds Sold and Contract buyers; both are shown under their CRM names, "Sold" and "Contract" (no remapping). Approved, Cancelled and every other status are never in the list.
/// </para>
/// </summary>
public sealed class CustomerUnitsAppService(ICollectionsCrmOwnerStore store, CollectionsCrmOwnersOptions options, TimeProvider? clock = null)
{
    public const int DefaultPageSize = 50;
    public const int SoldLeadStatus = 8;
    public const int ContractLeadStatus = 9;
    public const string Sold = "Sold";
    public const string Contract = "Contract";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public static string StatusLabel(int leadStatus) => leadStatus == SoldLeadStatus ? Sold : Contract;

    public async Task<CustomerUnitsListResultDto> ListAsync(CustomerUnitsListRequestDto request, CancellationToken cancellationToken = default)
    {
        var page = request.Page < 1 ? 1 : request.Page;
        const int pageSize = DefaultPageSize;   // fixed: the page size is a product rule, not a client choice
        var data = await ReadStateAsync(cancellationToken);
        if (data.Status is "NotConfigured" or "NotLoaded" or "Unavailable") return new([], 0, 1, pageSize, data);

        int? leadStatus = request.Status?.Trim().ToLowerInvariant() switch { "sold" => SoldLeadStatus, "contract" => ContractLeadStatus, _ => null };
        var digits = NormalisePhone(request.Phone);
        if (!string.IsNullOrWhiteSpace(request.Phone) && digits is null) return new([], 0, 1, pageSize, data);   // no digits at all: nothing can match

        try
        {
            var query = new CrmCustomerUnitQuery(request.ProjectId, NormaliseUnit(request.Unit), digits, leadStatus, page, pageSize);
            var result = await store.ListCustomerUnitsAsync(query, cancellationToken);
            if (result.Rows.Count == 0 && page > 1)
            {
                // A page past the end: answer with the last page (its total comes from the first page).
                var first = await store.ListCustomerUnitsAsync(query with { Page = 1 }, cancellationToken);
                if (first.TotalCount == 0) return new([], 0, 1, pageSize, data);
                page = (first.TotalCount + pageSize - 1) / pageSize;
                result = await store.ListCustomerUnitsAsync(query with { Page = page }, cancellationToken);
            }
            return new(result.Rows.Select(ToRow).ToList(), result.TotalCount, page, pageSize, data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], 0, 1, pageSize, new("Unavailable", data.LastSuccessUtc, "The CRM customer-unit data could not be read. Try again in a moment."));
        }
    }

    public async Task<CustomerUnitProjectsResultDto> ListProjectsAsync(CancellationToken cancellationToken = default)
    {
        var data = await ReadStateAsync(cancellationToken);
        if (data.Status is "NotConfigured" or "NotLoaded" or "Unavailable") return new([], data);
        try
        {
            var projects = await store.ListUnitProjectsAsync(cancellationToken);
            return new(projects.Select(p => new CustomerUnitProjectDto(p.ProjectId, p.Name)).ToList(), data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], new("Unavailable", data.LastSuccessUtc, "The CRM customer-unit data could not be read. Try again in a moment."));
        }
    }

    /// <summary>The unit search term: trimmed, runs of white space collapsed to one space; null when nothing is left. Matching is "contains", case-insensitive, on the unit number AND the unit code.</summary>
    public static string? NormaliseUnit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var term = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return term.Length == 0 ? null : term;
    }

    /// <summary>
    /// The phone search term as digits to find INSIDE the normalised (E.164, digits only) stored number, whatever the written form: <c>+971 50 123</c>, <c>00971 50 123</c>, <c>050 123</c> and <c>50123</c> all
    /// become digits that occur in 971501234567. A leading <c>00</c> (international prefix) or <c>0</c> (local trunk zero) is dropped because the stored form has neither. Fewer than four typed digits
    /// are too broad to mean anything: null (matches nothing).
    /// </summary>
    public static string? NormalisePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 4) return null;
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.StartsWith('0')) digits = digits[1..];
        return digits.Length >= 3 ? digits : null;
    }

    private static CustomerUnitRowDto ToRow(CrmCustomerUnitRow r)
    {
        var phone = !string.IsNullOrWhiteSpace(r.PhoneNorm) ? r.PhoneNorm : string.IsNullOrWhiteSpace(r.Mobile) ? null : r.Mobile.Trim();
        var name = string.IsNullOrWhiteSpace(r.FullName) ? $"CRM customer {r.CustomerId.ToString(CultureInfo.InvariantCulture)}" : r.FullName.Trim();
        var project = !string.IsNullOrWhiteSpace(r.ProjectName) ? r.ProjectName.Trim() : r.ProjectCode;
        return new(r.CustomerId, $"crm:{r.CustomerId.ToString(CultureInfo.InvariantCulture)}", name, phone, r.ProjectId, project, r.UnitId, r.UnitNumber, r.UnitKey, StatusLabel(r.LeadStatus),
            string.IsNullOrWhiteSpace(r.Email) ? null : r.Email.Trim());
    }

    private async Task<CustomerUnitsDataStateDto> ReadStateAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return new("NotConfigured", null, "The CRM owner synchronisation is switched off, so no customer-unit data is available.");
        CrmOwnerState state;
        try { state = await store.GetStateAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("Unavailable", null, "The CRM customer-unit data could not be read. Try again in a moment.");
        }
        if (!state.Loaded || state.LastSuccessUtc is null)
            return new("NotLoaded", null, state.LastAttemptStatus == "Failed"
                ? "The CRM customer-unit data has not loaded yet: the last synchronisation failed."
                : "The CRM customer-unit data has not loaded yet. It is loaded in the background; try again shortly.");
        var age = _clock.GetUtcNow().UtcDateTime - state.LastSuccessUtc.Value;
        if (state.LastAttemptStatus == "Failed")
            return new("SyncFailed", state.LastSuccessUtc, "The last CRM synchronisation failed; the previous complete data is shown.");
        if (age > TimeSpan.FromMinutes(options.MaxAgeMinutes))
            return new("Stale", state.LastSuccessUtc, "The CRM data is out of date; it has not been refreshed within the expected time.");
        return new("Ready", state.LastSuccessUtc, null);
    }
}
