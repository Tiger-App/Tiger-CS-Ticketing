using TigerCS.Domain.Modules.CampaignTracking;

namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>How one read from Genesys ended. Anything but <see cref="Ok"/> means the data is not known - never that it is zero.</summary>
public enum GenesysReadStatus
{
    Ok,
    Disabled,
    NotConfigured,
    AuthenticationFailed,
    PermissionDenied,
    RateLimited,
    Unavailable
}

/// <summary><c>Detail</c> is safe to show: never a credential, a token or a response body.</summary>
public sealed record GenesysReadResult<T>(GenesysReadStatus Status, IReadOnlyList<T> Items, string? Detail = null)
{
    public bool IsOk => Status == GenesysReadStatus.Ok;
    public static GenesysReadResult<T> Ok(IReadOnlyList<T> items) => new(GenesysReadStatus.Ok, items);
    public static GenesysReadResult<T> Failed(GenesysReadStatus status, string detail) => new(status, [], detail);
}

public sealed record GenesysCampaignInfo(string Id, string Name, CampaignChannel Channel, string? DivisionName, string? Status);

/// <summary>One analytics figure: a metric of one campaign and media type.</summary>
public sealed record GenesysMetricRow(string CampaignId, string MediaType, string Metric, long Value);

/// <summary>
/// One campaign conversation: how it ended, when it started and whom it went to. <c>Address</c> is the dialled number or message address;
/// <c>ContactId</c> and <c>ContactListId</c> point at the dialer's contact. Held in memory for the report only, never stored or logged.
/// </summary>
public sealed record GenesysConversation(string Id, string CampaignId, string MediaType, bool Ended, IReadOnlyList<string> WrapUpCodes,
    string? Disposition, string? DeliveryStatus, DateTime StartUtc = default, string? Analyzer = null, string? ContactId = null,
    string? ContactListId = null, string? Address = null, int? DurationSeconds = null, string? Error = null, int? SipCode = null,
    bool Stale = false, bool Connected = false);

/// <summary>A dialer contact's name, number, e-mail, project and unit, as far as its contact list has such columns.</summary>
public sealed record GenesysContact(string Id, string? Name, string? Phone, string? Email, string? Project = null, string? UnitCode = null);

/// <summary>Read-only access to Genesys Cloud outbound campaigns and conversation aggregates. No member of this interface changes anything in Genesys.</summary>
public interface IGenesysCampaignReader
{
    Task<GenesysReadResult<GenesysCampaignInfo>> ListVoiceCampaignsAsync(CancellationToken cancellationToken);

    Task<GenesysReadResult<GenesysCampaignInfo>> ListMessagingCampaignsAsync(CancellationToken cancellationToken);

    /// <summary>Totals over [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) grouped by campaign and media type.</summary>
    Task<GenesysReadResult<GenesysMetricRow>> QueryAggregatesAsync(DateTime fromUtc, DateTime toUtc, IReadOnlyList<string> metrics,
        CancellationToken cancellationToken);

    /// <summary>Every campaign conversation that started in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>): all of them, or a failure.</summary>
    Task<GenesysReadResult<GenesysConversation>> ListCampaignConversationsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken);

    /// <summary>The named contacts of one contact list (a POST that reads). Contacts no longer in the list are simply absent.</summary>
    Task<GenesysReadResult<GenesysContact>> GetContactsAsync(string contactListId, IReadOnlyList<string> contactIds, CancellationToken cancellationToken);
}

/// <summary>The unit a TigerCS Collections upload recorded for one Genesys contact.</summary>
public sealed record DispatchedUnit(string GenesysContactId, string ProjectName, string UnitCode);

public interface ICampaignTrackingRepository
{
    Task<List<GenesysCampaign>> ListCampaignsAsync(CancellationToken cancellationToken);
    Task<GenesysCampaign?> FindCampaignAsync(int recordId, CancellationToken cancellationToken);
    Task<List<CampaignCompany>> ListCompaniesAsync(CancellationToken cancellationToken);
    Task<List<CampaignCompanyAccess>> ListAccessAsync(Guid? employeeId, CancellationToken cancellationToken);
    Task<List<(int DepartmentId, string Name, bool IsActive, string Code)>> ListDepartmentsAsync(CancellationToken cancellationToken);
    Task<List<(Guid EmployeeId, string Name)>> ListActiveEmployeesAsync(CancellationToken cancellationToken);
    /// <summary>The project and unit TigerCS itself uploaded with each of these dialer contacts (Collections campaigns only).</summary>
    Task<List<DispatchedUnit>> ListDispatchedUnitsAsync(IReadOnlyList<string> genesysContactIds, CancellationToken cancellationToken);
    void Add(GenesysCampaign campaign);
    void Add(CampaignCompany company);
    void Add(CampaignCompanyAccess access);
    void Remove(CampaignCompanyAccess access);
    Task SaveChangesAsync(CancellationToken cancellationToken);
}
