using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>One department of a company, as configured.</summary>
public sealed record ManagementUnit(int DepartmentId, string DepartmentName, bool RequiresTicketCompany);

/// <summary>A configured company and its departments.</summary>
public sealed record ManagementCompany(
    int CompanyId, string Key, string Name, TicketCompany? TicketCompany, IReadOnlyList<ManagementUnit> Units);

/// <summary>What marks a ticket as a Leasing ticket: the Leasing department (current or originating) or one of its request types.</summary>
public sealed record LeasingMarkers(IReadOnlyList<int> DepartmentIds, IReadOnlyList<int> RequestTypeIds)
{
    public static readonly LeasingMarkers None = new([], []);
}

/// <summary>
/// The configured companies and departments, and the one rule that places a ticket. A company that shares a department (Sabeel, Hirmas) is identified by the
/// company recorded on the ticket, wherever the ticket currently sits - so a shared intake queue such as the Call Center never takes it over. Inside HCS or SCS any recorded company wins. Otherwise the
/// department that belongs wholly to one company decides. A ticket that matches nothing is Unclassified - a company is never guessed.
/// <para/>
/// While <see cref="TicketCompanyRules.LeasingReportingCompany"/> is set, a Leasing ticket (<see cref="IsLeasing"/>), and every ticket the rule above would give
/// either Leasing company, is reported under that one company instead.
/// </summary>
public sealed class ManagementStructure(
    IReadOnlyList<ManagementCompany> companies, IReadOnlyDictionary<int, string>? departmentNames = null, LeasingMarkers? leasing = null)
{
    public IReadOnlyList<ManagementCompany> Companies { get; } = companies;

    public LeasingMarkers Leasing { get; } = leasing ?? LeasingMarkers.None;

    /// <summary>The company Leasing is reported under; null when the split is in force or that company is not configured.</summary>
    public ManagementCompany? LeasingReportingCompany =>
        TicketCompanyRules.LeasingReportingCompany is { } target ? Companies.FirstOrDefault(c => c.TicketCompany == target) : null;

    public bool IsLeasing(int currentDepartmentId, int originatingDepartmentId, int? requestTypeId) =>
        Leasing.DepartmentIds.Contains(currentDepartmentId) || Leasing.DepartmentIds.Contains(originatingDepartmentId)
        || (requestTypeId is { } type && Leasing.RequestTypeIds.Contains(type));

    public ManagementCompany? Find(int? companyId) => Companies.FirstOrDefault(c => c.CompanyId == companyId);

    public ManagementCompany? FindByKey(string? key) =>
        Companies.FirstOrDefault(c => string.Equals(c.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The URL key of a company name: its letters and digits ("Tiger Properties" → "TigerProperties").</summary>
    public static string KeyOf(string name) => new(name.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>The companies identified by the company recorded on the ticket: those with a shared department.</summary>
    public IEnumerable<ManagementCompany> Recorded => Companies.Where(c => c.TicketCompany is not null && c.Units.Any(u => u.RequiresTicketCompany));

    /// <summary>The departments that belong wholly to a company identified by the recorded company (HCS, SCS).</summary>
    public IEnumerable<int> RecordedCompanyDepartmentIds => Recorded.SelectMany(c => c.Units).Where(u => !u.RequiresTicketCompany).Select(u => u.DepartmentId);

    /// <summary>The company a ticket is reported under. <paramref name="isLeasing"/> is <see cref="IsLeasing"/> for that ticket.</summary>
    public int? CompanyIdOf(int departmentId, TicketCompany? ticketCompany, bool isLeasing)
    {
        if (LeasingReportingCompany is not { } leasingCompany)
        {
            return ConfiguredCompanyIdOf(departmentId, ticketCompany);
        }

        var configured = isLeasing ? null : ConfiguredCompanyIdOf(departmentId, ticketCompany);
        return isLeasing || TicketCompanyRules.IsLeasingCompany(Find(configured)?.TicketCompany) ? leasingCompany.CompanyId : configured;
    }

    private int? ConfiguredCompanyIdOf(int departmentId, TicketCompany? ticketCompany)
    {
        if (Recorded.FirstOrDefault(c => c.TicketCompany == ticketCompany) is { } recorded)
        {
            return recorded.CompanyId;
        }

        // Inside another company's own department the recorded company still wins: a Tiger Properties ticket moved into HCS stays Tiger Properties.
        var named = ticketCompany is not null && RecordedCompanyDepartmentIds.Contains(departmentId)
            ? Companies.FirstOrDefault(c => c.TicketCompany == ticketCompany)
            : null;
        return (named ?? Companies.FirstOrDefault(c => c.Units.Any(u => !u.RequiresTicketCompany && u.DepartmentId == departmentId)))?.CompanyId;
    }

    /// <summary>The name of any department, configured for a company or not.</summary>
    public string DepartmentName(int departmentId) =>
        departmentNames?.GetValueOrDefault(departmentId)
        ?? Companies.SelectMany(c => c.Units).FirstOrDefault(u => u.DepartmentId == departmentId)?.DepartmentName
        ?? $"Department {departmentId}";

    /// <summary>True for a department shared between companies, where a ticket needs a recorded company to be placed.</summary>
    public bool NeedsTicketCompany(int departmentId) =>
        Companies.Any(c => c.Units.Any(u => u.RequiresTicketCompany && u.DepartmentId == departmentId))
        && !Companies.Any(c => c.Units.Any(u => !u.RequiresTicketCompany && u.DepartmentId == departmentId));
}
