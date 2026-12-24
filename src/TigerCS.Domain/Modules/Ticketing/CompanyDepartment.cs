namespace TigerCS.Domain.Modules.Ticketing;

/// <summary>
/// One department a company is reported through on the Management Dashboard. Configuration data, not code: the company is a
/// <c>CampaignCompanies</c> row (the existing company master) and the department an existing <c>Departments</c> row.
/// </summary>
public sealed class CompanyDepartment
{
    public int CompanyDepartmentId { get; private set; }
    public int CampaignCompanyId { get; private set; }
    public int DepartmentId { get; private set; }

    /// <summary>
    /// For a department shared by several companies: only the tickets whose recorded company (<c>Tickets.Company</c>) is this company belong to it.
    /// False: every ticket currently in the department belongs to this company.
    /// </summary>
    public bool RequiresTicketCompany { get; private set; }

    private CompanyDepartment() { }

    public CompanyDepartment(int campaignCompanyId, int departmentId, bool requiresTicketCompany)
    {
        CampaignCompanyId = campaignCompanyId;
        DepartmentId = departmentId;
        RequiresTicketCompany = requiresTicketCompany;
    }
}
