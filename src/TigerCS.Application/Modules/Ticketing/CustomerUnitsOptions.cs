namespace TigerCS.Application.Modules.Ticketing;

/// <summary>
/// The Customer Units snapshot (<c>CustomerUnits:CrmSync</c>): CRM customer-unit relationships of every lead status, loaded in the background from
/// <c>GET /TicketingSystem/GetUnitOwners?includeAllStatuses=true</c>. Independent of <c>CollectionsSource:CrmOwners</c>: its own switch, schedule, tables and eligibility.
/// </summary>
public sealed class CustomerUnitsOptions
{
    public const string SectionName = "CustomerUnits:CrmSync";

    /// <summary>Off until CRM publishes <c>includeAllStatuses</c> (docs/Customer-Units-CRM-Change-Request.md).</summary>
    public bool Enabled { get; set; }
    public string RefreshCron { get; set; } = "30 * * * *";
    public bool RefreshOnStartup { get; set; } = true;
    public int PageSize { get; set; } = 1000;
    public int MaxPages { get; set; } = 500;
    /// <summary>How old the last successful load may be before the page warns that the data is out of date.</summary>
    public int MaxAgeMinutes { get; set; } = 360;
    /// <summary>CRM's <c>CustomerType</c> of a buyer (1). Null = every customer type. Other relations (tenants, representatives) are not unit customers by default.</summary>
    public int? BuyerCustomerType { get; set; } = 1;
}
