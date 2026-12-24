using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.CustomerVerification.CrmIntegration;
using TigerCS.Application.Modules.CustomerVerification.Dto;
using TigerCS.Application.Modules.CustomerVerification.Services;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// The Customers directory: the paginated list of customers TigerCS already
/// knows (from its own persisted tickets — never a CRM list call, which no
/// integrated system offers) and the per-customer profile behind each row.
/// Visibility is the ticket queue's own department scope, resolved by
/// <see cref="TicketQueryAppService"/> from the caller's roles and
/// memberships, so a customer only appears through tickets the caller may
/// see.
/// </summary>
public sealed class CustomerDirectoryAppService(
    ICustomerDirectoryRepository repository,
    TicketQueryAppService ticketQueryAppService,
    ICollectionsCrmOwnerStore? crmOwners = null,
    CrmBuyerLookupAppService? crmBuyerLookup = null,
    ILogger<CustomerDirectoryAppService>? logger = null)
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;

    public async Task<CustomerDirectoryListResultDto> ListAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        CustomerDirectoryListRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var page = request.Page < 1 ? 1 : request.Page;
        var pageSize = request.PageSize is < 1 or > MaxPageSize ? DefaultPageSize : request.PageSize;

        var query = await BuildQueryAsync(callerEmployeeId, callerRoles, request, page, pageSize, cancellationToken);
        var result = await repository.ListAsync(query, cancellationToken);

        var items = result.Items;
        if (items.Count > 0 && CustomerLocationKeys.Parse(request.Location) == CustomerLocation.Unknown)
        {
            // Unknown list: say, per customer, which number(s) as stored and why (the same customers, same order and page, one extra query).
            var diagnoses = (await repository.DiagnoseUnknownAsync(query, paged: true, cancellationToken)).ToDictionary(d => d.CustomerKey);
            items = items
                .Select(row => diagnoses.TryGetValue(row.CustomerKey, out var d)
                    ? row with { LocationReason = d.Reason.ToString(), LocationReasonText = CustomerLocationKeys.ReasonText(d.Reason), LocationPhone = d.OriginalPhone, LocationOtherPhone = d.OtherPhone }
                    : row)
                .ToList();
        }

        return new CustomerDirectoryListResultDto(items, result.TotalCount, page, pageSize);
    }

    /// <summary>The Unknown customers of the same query as the list and the Dashboard card, counted by why they are Unknown. Read-only.</summary>
    public async Task<CustomerLocationBreakdownDto> UnknownBreakdownAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        CustomerDirectoryListRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var diagnoses = await repository.DiagnoseUnknownAsync(
            await BuildQueryAsync(callerEmployeeId, callerRoles, request, 1, DefaultPageSize, cancellationToken), paged: false, cancellationToken);
        var reasons = diagnoses
            .GroupBy(d => d.Reason)
            .OrderByDescending(g => g.Count())
            .Select(g => new CustomerLocationReasonCountDto(g.Key.ToString(), CustomerLocationKeys.ReasonText(g.Key), g.Count()))
            .ToList();
        return new CustomerLocationBreakdownDto(diagnoses.Count, reasons, diagnoses.Count >= ICustomerDirectoryRepository.MaxDiagnosed);
    }

    /// <summary>
    /// Distinct customers by phone-derived location (Within UAE / Outside UAE / Unknown) for exactly the customers
    /// <see cref="ListAsync"/> returns for the same <paramref name="request"/> — same visibility scope, same filters, same query — so the
    /// Dashboard's Customers by Location card can never disagree with the list its counts open. A <c>Location</c> on the request is ignored.
    /// </summary>
    public async Task<CustomerLocationCounts> CountByLocationAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        CustomerDirectoryListRequestDto request,
        CancellationToken cancellationToken = default) =>
        await repository.CountByLocationAsync(
            await BuildQueryAsync(callerEmployeeId, callerRoles, request, 1, DefaultPageSize, cancellationToken), cancellationToken);

    private async Task<CustomerDirectoryQuery> BuildQueryAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, CustomerDirectoryListRequestDto request, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        var visibleDepartmentIds = await ticketQueryAppService.ResolveVisibleDepartmentIdsAsync(callerEmployeeId, callerRoles, cancellationToken);

        // The Dashboard's filters travel as a ticket filter, so a department outside the caller's scope still yields nobody (the scope
        // is applied first and a filter can only narrow it). Only built when one is set: the plain list is unchanged.
        var ticketStatus = request.TicketStatus is { } statusText && Enum.TryParse<TicketStatus>(statusText, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : (TicketStatus?)null;
        var hasTicketFilter = request.DateFrom is not null || request.DateTo is not null || request.OwnerEmployeeId is not null
            || request.ChannelId is not null || request.RequestTypeId is not null || ticketStatus is not null || request.PriorityId is not null;
        var ticketFilter = hasTicketFilter
            ? new CustomerDirectoryTicketFilter(
                UaeCalendar.DayStartUtcOrNull(request.DateFrom),
                UaeCalendar.DayEndUtcOrNull(request.DateTo),
                request.DepartmentId,
                request.OwnerEmployeeId,
                request.ChannelId,
                request.RequestTypeId,
                ticketStatus,
                request.PriorityId)
            : null;

        return new CustomerDirectoryQuery(
            visibleDepartmentIds,
            string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim(),
            string.IsNullOrWhiteSpace(request.VerificationSource) ? null : request.VerificationSource.Trim(),
            // With a ticket filter the department is part of it (one ticket must match everything at once).
            hasTicketFilter ? null : request.DepartmentId,
            request.OpenOnly,
            page,
            pageSize,
            ticketQueryAppService.ResolveAgentScope(callerEmployeeId, callerRoles),
            callerEmployeeId,
            CustomerLocationKeys.Parse(request.Location),
            ticketFilter);
    }

    public async Task<CustomerDirectoryProfileResult> GetProfileAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        string customerKey,
        CancellationToken cancellationToken = default,
        bool includeCrmContact = false)
    {
        if (!CustomerIdentity.TryParse(customerKey, out var identity))
        {
            return CustomerDirectoryProfileResult.Failure(CustomerDirectoryProfileOutcome.InvalidKey);
        }

        var visibleDepartmentIds = await ticketQueryAppService.ResolveVisibleDepartmentIdsAsync(callerEmployeeId, callerRoles, cancellationToken);
        var profile = await repository.GetProfileAsync(
            identity, visibleDepartmentIds, cancellationToken, ticketQueryAppService.ResolveAgentScope(callerEmployeeId, callerRoles),
            callerEmployeeId);

        if (profile is null && identity.Kind == CustomerIdentityKind.Crm && identity.CrmBuyerCustomerId is { } crmId)
        {
            // A CRM customer with no (visible) ticket: the Customer Units page lists every Sold / Contract customer, so its link must open. The profile is built from the same
            // local CRM owner snapshot - same identity (crm:{id}), no new customer record, never matched by phone - and carries no tickets or interactions.
            profile = await TryBuildCrmOnlyProfileAsync(identity, crmId, cancellationToken);
        }

        if (profile is not null && includeCrmContact && identity.Kind == CustomerIdentityKind.Crm && identity.CrmBuyerCustomerId is { } contactCrmId)
        {
            profile = profile with { CrmContact = await ResolveCrmContactAsync(contactCrmId, cancellationToken) };
        }

        return profile is null
            ? CustomerDirectoryProfileResult.Failure(CustomerDirectoryProfileOutcome.NotFound)
            : CustomerDirectoryProfileResult.Success(profile);
    }

    /// <summary>
    /// The CRM contact of one CRM customer, never from ticket history: the stored GetUnitOwners snapshot (name, Arabic name, e-mail, mobile) is the fallback, and CRM's own GetBuyerByPhone,
    /// asked with the snapshot's mobile, is the live read. The live record counts only when it is this exact CRM customer (never matched by phone alone, never another customer's data);
    /// a blank live value is filled from the snapshot. Best-effort: a failed read yields what it can, never an exception.
    /// </summary>
    private async Task<CustomerCrmContactDto?> ResolveCrmContactAsync(int crmId, CancellationToken cancellationToken)
    {
        IReadOnlyList<CrmCustomerUnitRow> rows = [];
        if (crmOwners is not null)
        {
            try { rows = await crmOwners.GetCustomerUnitsAsync(crmId, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "The CRM owner snapshot could not be read for the contact of CRM customer {CrmCustomerId}.", crmId);
            }
        }

        var snapshotArabic = Clean(rows.Select(r => r.FullNameArabic).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)));
        var snapshotName = Clean(rows.Select(r => r.FullName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)));
        // The snapshot keeps English, else Arabic, in one name: when it is the Arabic one it is not an English name.
        var snapshotEnglish = snapshotName is not null && !string.Equals(snapshotName, snapshotArabic, StringComparison.Ordinal) ? snapshotName : null;
        var snapshotEmail = Clean(rows.Select(r => r.Email).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)));
        var snapshotPhone = Clean(rows.Select(r => r.Mobile).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)))
            ?? Clean(rows.Select(r => r.PhoneNorm).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)));

        var liveStatus = "NotAttempted";
        CrmCustomerDto? live = null;
        if (crmBuyerLookup is not null)
        {
            if (snapshotPhone is null)
            {
                liveStatus = "NoPhone";
            }
            else
            {
                var lookup = await crmBuyerLookup.GetBuyerByPhoneAsync(snapshotPhone, cancellationToken);
                if (lookup.Outcome == CrmBuyerLookupOutcome.Success && lookup.Buyers is { Count: > 0 } buyers)
                {
                    live = buyers.FirstOrDefault(b => b.Customer.CustomerId == crmId)?.Customer;
                    liveStatus = live is null ? "NotFoundInCrm" : "Found";
                }
                else
                {
                    liveStatus = lookup.Outcome switch
                    {
                        CrmBuyerLookupOutcome.NotFound => "NotFoundInCrm",
                        CrmBuyerLookupOutcome.AmbiguousCustomerMatch => "AmbiguousCustomerMatch",
                        _ => "CrmUnavailable",
                    };
                    logger?.LogWarning("The live CRM contact lookup for CRM customer {CrmCustomerId} ended as {LiveStatus} (gateway outcome {Outcome}).", crmId, liveStatus, lookup.Outcome);
                }
            }
        }

        if (live is null && rows.Count == 0) return null;
        return new CustomerCrmContactDto(
            Clean(live?.FullNameEnglish) ?? snapshotEnglish,
            Clean(live?.FullNameArabic) ?? snapshotArabic,
            Clean(live?.Email) ?? snapshotEmail,
            Clean(live?.MobileNumber) ?? snapshotPhone,
            live is not null ? "Live" : "Snapshot",
            liveStatus);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<CustomerDirectoryProfileDto?> TryBuildCrmOnlyProfileAsync(CustomerIdentity identity, int crmId, CancellationToken cancellationToken)
    {
        if (crmOwners is null) return null;
        IReadOnlyList<CrmCustomerUnitRow> rows;
        DateTime seenAt;
        try
        {
            rows = await crmOwners.GetCustomerUnitsAsync(crmId, cancellationToken);
            if (rows.Count == 0) return null;
            seenAt = (await crmOwners.GetStateAsync(cancellationToken)).LastSuccessUtc ?? DateTime.UtcNow;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;   // an unreadable snapshot is "not found" here, exactly as before this feature
        }

        var name = rows.Select(r => r.FullName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))?.Trim();
        var phones = rows.Select(r => !string.IsNullOrWhiteSpace(r.PhoneNorm) ? r.PhoneNorm : r.Mobile.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        var units = rows
            .Select(r => new CustomerDirectoryUnitDto(
                string.IsNullOrWhiteSpace(r.ProjectName) ? r.ProjectCode : r.ProjectName.Trim(), r.UnitNumber, "Crm", 0, seenAt, r.UnitId, null))
            .ToList();
        var emails = rows.Select(r => r.Email.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new CustomerDirectoryProfileDto(
            identity.Key, identity.Kind.ToString(), name, phones, emails, "Crm", crmId, null, null, 0, 0, seenAt, seenAt, 0, units, [], []);
    }
}
