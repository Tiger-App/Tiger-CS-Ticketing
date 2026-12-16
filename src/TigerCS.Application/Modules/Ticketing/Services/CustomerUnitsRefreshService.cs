using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Collections;
using TigerCS.Domain.Modules.Collections.Review;

namespace TigerCS.Application.Modules.Ticketing.Services;

public sealed record CustomerUnitsRefreshResult(bool Succeeded, int Fetched, int Stored, int Skipped, string? Message, IReadOnlyDictionary<int, int>? ByStatus = null);

/// <summary>
/// Loads the Customer Units snapshot: pages the CRM owner feed WITH <c>includeAllStatuses=true</c> and stores every customer-unit relationship whatever its lead status.
/// Independent of the Collections owner refresh and of <c>CrmSaleEligibility</c>: the only rules are a usable customer, unit and (by default) buyer relation.
/// A CRM that has not been upgraded ignores the parameter - such a page is refused (never stored as if it were the full feed) and the previous data stays.
/// </summary>
public sealed class CustomerUnitsRefreshService(CustomerUnitsOptions options, ICrmUnitOwnersGateway gateway, ICustomerUnitsStore store, ILogger<CustomerUnitsRefreshService> logger)
{
    public async Task<CustomerUnitsRefreshResult> RefreshAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled) return new(false, 0, 0, 0, "The Customer Units synchronisation is disabled.");
        var fetched = 0;
        var rows = new Dictionary<(int Lead, int Customer, int Unit), CustomerUnitRow>();
        var skipped = 0;
        var pageSize = Math.Clamp(options.PageSize, 10, 5000);
        for (var page = 1; ; page++)
        {
            if (page > Math.Max(1, options.MaxPages)) return await FailAsync("The CRM feed did not end within the page limit.", cancellationToken);
            var result = await gateway.GetAllStatusesPageAsync(page, pageSize, cancellationToken);
            if (result.Outcome != CrmUnitOwnersOutcome.Success)
                return await FailAsync($"CRM owner feed {result.Outcome}{(string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message)}", cancellationToken);
            if (!result.AllStatusesAcknowledged)
                return await FailAsync("CRM did not acknowledge includeAllStatuses=true, so it may still be sending Sold / Contract leads only. Nothing was published; the previous data was kept.", cancellationToken);
            foreach (var owner in result.Owners)
            {
                fetched++;
                var row = ToRow(owner);
                if (row is null) { skipped++; continue; }
                rows[(row.LeadId, row.CustomerId, row.UnitId)] = row;
            }
            if (result.Owners.Count < pageSize) break;
        }
        if (rows.Count == 0) return await FailAsync("CRM returned no customer-unit relationship at all; the previous data was kept.", cancellationToken);
        var byStatus = rows.Values.GroupBy(r => r.LeadStatus).ToDictionary(g => g.Key, g => g.Count());
        var note = $"By status: {string.Join(", ", byStatus.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))}" + (skipped == 0 ? "" : $"; not stored (no usable customer/unit or not a buyer): {skipped}");
        try
        {
            await store.ReplaceAsync([.. rows.Values], note, cancellationToken);
            logger.LogInformation("Customer Units loaded: {Fetched} fetched, {Stored} stored, {Skipped} skipped. {Note}", fetched, rows.Count, skipped, note);
            return new(true, fetched, rows.Count, skipped, null, byStatus);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            logger.LogWarning("Customer Units could not be stored ({ExceptionType}).", ex.GetType().Name);
            return await FailAsync($"The Customer Units snapshot could not be stored ({ex.GetType().Name}).", cancellationToken);
        }
    }

    /// <summary>Null when the relation has no usable customer / unit, or is not the configured customer type. The lead status is NEVER a reason to skip.</summary>
    public CustomerUnitRow? ToRow(CrmUnitOwnerDto owner)
    {
        if (options.BuyerCustomerType is { } type && owner.CustomerType != type) return null;
        if (owner.CustomerId <= 0 || owner.UnitId <= 0 || string.IsNullOrWhiteSpace(owner.UnitNumber)) return null;
        var name = !string.IsNullOrWhiteSpace(owner.FullNameEnglish) ? owner.FullNameEnglish!.Trim() : owner.FullNameArabic?.Trim() ?? "";
        var mobile = owner.MobileNumber?.Trim() ?? "";
        var projectCode = owner.ProjectCode?.Trim() ?? "";
        var unitCode = projectCode.Length == 0 ? "" : CollectionsUnitKey.FromCrm(projectCode, owner.UnitNumber) ?? "";
        return new(owner.LeadId, owner.LeadStatus, owner.LeadStatusName?.Trim() ?? "", owner.CustomerId, name, mobile, PhoneNormalizer.Normalize(mobile).E164,
            owner.ProjectId, projectCode, owner.ProjectName?.Trim() ?? "", owner.UnitId, owner.UnitNumber.Trim(), unitCode);
    }

    private async Task<CustomerUnitsRefreshResult> FailAsync(string message, CancellationToken cancellationToken)
    {
        logger.LogWarning("Customer Units load failed: {Message}", message);
        try { await store.RecordFailureAsync(message, cancellationToken); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException) { logger.LogWarning("The Customer Units failure could not be recorded ({ExceptionType}).", ex.GetType().Name); }
        return new(false, 0, 0, 0, message);
    }
}
