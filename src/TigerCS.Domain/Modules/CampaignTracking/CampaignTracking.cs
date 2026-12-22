using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Domain.Modules.CampaignTracking;

/// <summary>The channel of a Genesys outbound campaign. Stored: never renumber.</summary>
public enum CampaignChannel : byte
{
    /// <summary>Seen only in analytics with a messaging media type; which kind of messaging is not known yet.</summary>
    Unknown = 0,
    Voice = 1,
    Email = 2,
    WhatsApp = 3,
    /// <summary>Discovered so it is never mistaken for WhatsApp; the Campaign Tracking report does not include SMS.</summary>
    Sms = 4
}

/// <summary>
/// A company campaigns can be mapped to. Master data, not code: the group companies tickets already use (<see cref="TicketCompany"/>) are linked
/// by <see cref="TicketCompany"/>, and further companies are added by an authorized user. A location or business line (for example "Hirmas Dubai"
/// or "Sabeel Leasing") is not a company of its own: it is the company plus the mapping's Emirate or Department.
/// </summary>
public sealed class CampaignCompany
{
    public const int NameMaxLength = 100;

    public int CampaignCompanyId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public TicketCompany? TicketCompany { get; private set; }
    public bool IsActive { get; private set; } = true;

    private CampaignCompany() { }

    public CampaignCompany(string name, TicketCompany? ticketCompany = null)
    {
        Rename(name);
        TicketCompany = ticketCompany;
    }

    /// <summary>For reference data only (the group companies seeded with the table).</summary>
    public static CampaignCompany Seed(int id, string name, TicketCompany? ticketCompany) => new(name, ticketCompany) { CampaignCompanyId = id };

    public void Rename(string name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > NameMaxLength)
        {
            throw new ArgumentException($"A company name of 1-{NameMaxLength} characters is required.", nameof(name));
        }

        Name = trimmed;
    }

    public void SetActive(bool active) => IsActive = active;
}

/// <summary>
/// A Genesys outbound campaign TigerCS has discovered, and its business mapping. <see cref="GenesysCampaignId"/> is the only identity: the name and
/// the Genesys division are informational and never decide ownership. An unmapped campaign has no company ("Unassigned").
/// </summary>
public sealed class GenesysCampaign
{
    public const int ExternalIdMaxLength = 64;
    public const int NameMaxLength = 200;

    public int GenesysCampaignRecordId { get; private set; }
    public string GenesysCampaignId { get; private set; } = string.Empty;
    public string? Name { get; private set; }
    public CampaignChannel Channel { get; private set; }
    public string? DivisionName { get; private set; }
    public string? Status { get; private set; }
    public int? CampaignCompanyId { get; private set; }
    public string? Emirate { get; private set; }
    public int? DepartmentId { get; private set; }
    public DateTime FirstDiscoveredAtUtc { get; private set; }
    public DateTime LastSeenAtUtc { get; private set; }
    /// <summary>True when the last complete campaign listing no longer returned it (deleted, or the OAuth client can no longer see it).</summary>
    public bool IsMissingFromGenesys { get; private set; }
    public Guid? MappedByEmployeeId { get; private set; }
    public DateTime? MappedAtUtc { get; private set; }

    private GenesysCampaign() { }

    public GenesysCampaign(string genesysCampaignId, CampaignChannel channel, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(genesysCampaignId) || genesysCampaignId.Length > ExternalIdMaxLength)
        {
            throw new ArgumentException("A Genesys campaign id is required.", nameof(genesysCampaignId));
        }

        GenesysCampaignId = genesysCampaignId.Trim().ToLowerInvariant();
        Channel = channel;
        FirstDiscoveredAtUtc = LastSeenAtUtc = nowUtc;
    }

    /// <summary>What the campaign listing says now. The mapping is never touched by discovery.</summary>
    public void Observe(string? name, CampaignChannel channel, string? divisionName, string? status, DateTime nowUtc)
    {
        Name = Truncate(name, NameMaxLength) ?? Name;
        if (channel != CampaignChannel.Unknown) Channel = channel;
        DivisionName = Truncate(divisionName, NameMaxLength) ?? DivisionName;
        Status = Truncate(status, 40) ?? Status;
        LastSeenAtUtc = nowUtc;
        IsMissingFromGenesys = false;
    }

    public void MarkMissing() => IsMissingFromGenesys = true;

    public void Map(int? campaignCompanyId, string? emirate, int? departmentId, Guid actorEmployeeId, DateTime nowUtc)
    {
        CampaignCompanyId = campaignCompanyId;
        Emirate = emirate;
        DepartmentId = departmentId;
        MappedByEmployeeId = actorEmployeeId;
        MappedAtUtc = nowUtc;
    }

    private static string? Truncate(string? value, int max)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}

/// <summary>Company-level data isolation: an employee without cross-company visibility sees only the campaigns of the companies listed for them.</summary>
public sealed class CampaignCompanyAccess
{
    public int CampaignCompanyAccessId { get; private set; }
    public Guid EmployeeId { get; private set; }
    public int CampaignCompanyId { get; private set; }
    public DateTime GrantedAtUtc { get; private set; }
    public Guid GrantedByEmployeeId { get; private set; }

    private CampaignCompanyAccess() { }

    public CampaignCompanyAccess(Guid employeeId, int campaignCompanyId, Guid grantedByEmployeeId, DateTime nowUtc)
    {
        if (employeeId == Guid.Empty) throw new ArgumentException("EmployeeId is required.", nameof(employeeId));
        EmployeeId = employeeId;
        CampaignCompanyId = campaignCompanyId;
        GrantedByEmployeeId = grantedByEmployeeId;
        GrantedAtUtc = nowUtc;
    }
}
