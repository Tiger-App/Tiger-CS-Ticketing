using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>One department of a company, as configured.</summary>
public sealed record ManagementUnit(int DepartmentId, string DepartmentName, bool RequiresTicketCompany);

/// <summary>A configured company and its departments.</summary>
public sealed record ManagementCompany(
    int CompanyId, string Key, string Name, TicketCompany? TicketCompany, IReadOnlyList<ManagementUnit> Units);

/// <summary>
/// The configured companies and departments, and the one rule that places a ticket: its current department and, for a shared department, the company
/// recorded on it. A ticket that matches nothing is Unclassified - a company is never guessed.
/// </summary>
public sealed class ManagementStructure(IReadOnlyList<ManagementCompany> companies)
{
    public IReadOnlyList<ManagementCompany> Companies { get; } = companies;

    public ManagementCompany? Find(int? companyId) => Companies.FirstOrDefault(c => c.CompanyId == companyId);

    public ManagementCompany? FindByKey(string? key) =>
        Companies.FirstOrDefault(c => string.Equals(c.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The URL key of a company name: its letters and digits ("Tiger Properties" → "TigerProperties").</summary>
    public static string KeyOf(string name) => new(name.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>A recorded company match wins over an unconditional department, so no ticket is ever counted twice.</summary>
    public int? CompanyIdOf(int departmentId, TicketCompany? ticketCompany) =>
        (Companies.FirstOrDefault(c => ticketCompany is not null && c.TicketCompany == ticketCompany
                && c.Units.Any(u => u.RequiresTicketCompany && u.DepartmentId == departmentId))
            ?? Companies.FirstOrDefault(c => c.Units.Any(u => !u.RequiresTicketCompany && u.DepartmentId == departmentId)))?.CompanyId;

    /// <summary>True for a department shared between companies, where a ticket needs a recorded company to be placed.</summary>
    public bool NeedsTicketCompany(int departmentId) =>
        Companies.Any(c => c.Units.Any(u => u.RequiresTicketCompany && u.DepartmentId == departmentId))
        && !Companies.Any(c => c.Units.Any(u => !u.RequiresTicketCompany && u.DepartmentId == departmentId));
}
