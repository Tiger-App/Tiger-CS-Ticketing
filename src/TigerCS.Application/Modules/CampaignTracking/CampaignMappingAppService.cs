using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.CampaignTracking;

namespace TigerCS.Application.Modules.CampaignTracking;

public enum CampaignMappingOutcome { Success, NotFound, Invalid, Duplicate }

public sealed record CampaignMappingResult(CampaignMappingOutcome Outcome, string? Error = null)
{
    public static readonly CampaignMappingResult Ok = new(CampaignMappingOutcome.Success);
    public static CampaignMappingResult Invalid(string error) => new(CampaignMappingOutcome.Invalid, error);
    public static CampaignMappingResult NotFound(string error) => new(CampaignMappingOutcome.NotFound, error);
}

/// <summary>Administration of campaign mapping, campaign companies and company access. Every change is audited. Nothing here writes to Genesys.</summary>
public sealed class CampaignMappingAppService(
    ICampaignTrackingRepository repository, IGenesysCampaignReader genesys, CampaignDiscovery discovery, CampaignSnapshotCache cache,
    IAuditEntryWriter audit, TimeProvider time)
{
    public async Task<CampaignMappingPageDto> GetMappingsAsync(bool discover, CancellationToken cancellationToken)
    {
        var sources = new List<CampaignSourceStatusDto>();
        if (discover)
        {
            await cache.Gate.WaitAsync(cancellationToken);
            try
            {
                var voice = await genesys.ListVoiceCampaignsAsync(cancellationToken);
                var messaging = await genesys.ListMessagingCampaignsAsync(cancellationToken);
                await discovery.SyncAsync(voice, messaging, [], time.GetUtcNow().UtcDateTime, cancellationToken);
                sources.Add(CampaignTrackingAppService.Source("Voice campaigns", voice.Status, voice.Detail));
                sources.Add(CampaignTrackingAppService.Source("Messaging campaigns", messaging.Status, messaging.Detail));
            }
            finally
            {
                cache.Gate.Release();
            }
        }

        var campaigns = (await repository.ListCampaignsAsync(cancellationToken))
            .Where(c => c.Channel != CampaignChannel.Sms)
            .OrderBy(c => c.CampaignCompanyId is not null).ThenBy(c => c.Channel).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new CampaignMappingRowDto(c.GenesysCampaignRecordId, c.GenesysCampaignId, CampaignTrackingAppService.NameOf(c),
                CampaignTrackingAppService.ChannelLabel(c.Channel), c.DivisionName, c.Status, c.IsMissingFromGenesys,
                c.CampaignCompanyId, c.Emirate, c.DepartmentId, c.MappedAtUtc))
            .ToList();
        // An inactive department a campaign still holds stays listed, or saving that row would silently clear it.
        var used = campaigns.Select(c => c.DepartmentId).ToHashSet();
        var departments = (await repository.ListDepartmentsAsync(cancellationToken))
            .Where(d => d.IsActive || used.Contains(d.DepartmentId)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new CampaignOptionDto(d.DepartmentId, d.IsActive ? d.Name : $"{d.Name} (inactive)")).ToList();

        return new(campaigns, await CompaniesAsync(cancellationToken), departments, CustomerProfileEditAppService.Emirates, sources);
    }

    public async Task<CampaignMappingResult> MapAsync(int campaignId, UpdateCampaignMappingDto request, Guid actor, CancellationToken cancellationToken)
    {
        var campaign = await repository.FindCampaignAsync(campaignId, cancellationToken);
        if (campaign is null) return CampaignMappingResult.NotFound("The campaign does not exist.");

        if (request.CompanyId is { } companyId)
        {
            var company = (await repository.ListCompaniesAsync(cancellationToken)).FirstOrDefault(c => c.CampaignCompanyId == companyId);
            if (company is null || (!company.IsActive && campaign.CampaignCompanyId != companyId))
                return CampaignMappingResult.Invalid("Choose an active company.");
        }

        string? emirate = null;
        if (!string.IsNullOrWhiteSpace(request.Emirate))
        {
            emirate = CustomerProfileEditAppService.Emirates.FirstOrDefault(e => string.Equals(e, request.Emirate.Trim(), StringComparison.OrdinalIgnoreCase));
            if (emirate is null) return CampaignMappingResult.Invalid("Choose a UAE emirate.");
        }

        if (request.DepartmentId is { } departmentId
            && !(await repository.ListDepartmentsAsync(cancellationToken)).Any(d => d.DepartmentId == departmentId && (d.IsActive || campaign.DepartmentId == departmentId)))
        {
            return CampaignMappingResult.Invalid("Choose an active department.");
        }

        if (await OtherCompanyDepartmentAsync(request.CompanyId, request.DepartmentId, cancellationToken))
            return CampaignMappingResult.Invalid(OtherCompanyMessage);

        if (campaign.CampaignCompanyId == request.CompanyId && campaign.Emirate == emirate && campaign.DepartmentId == request.DepartmentId)
            return CampaignMappingResult.Ok;

        var before = Describe(campaign);
        campaign.Map(request.CompanyId, emirate, request.DepartmentId, actor, time.GetUtcNow().UtcDateTime);
        await audit.WriteAsync(actor, "CampaignTracking.CampaignMapped", "GenesysCampaign", campaign.GenesysCampaignId, before, Describe(campaign),
            Guid.NewGuid(), cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return CampaignMappingResult.Ok;
    }

    /// <summary>Assigns a company to the chosen campaigns, all or none. Emirate and department are not touched.</summary>
    public async Task<CampaignMappingResult> AssignCompanyAsync(BulkCampaignCompanyDto request, Guid actor, CancellationToken cancellationToken)
    {
        var ids = request.CampaignIds?.Distinct().ToList() ?? [];
        if (ids.Count is 0 or > MaxBulkCampaigns) return CampaignMappingResult.Invalid($"Choose between 1 and {MaxBulkCampaigns} campaigns.");
        var company = (await repository.ListCompaniesAsync(cancellationToken)).FirstOrDefault(c => c.CampaignCompanyId == request.CompanyId);
        if (company is null || !company.IsActive) return CampaignMappingResult.Invalid("Choose an active company.");
        var campaigns = (await repository.ListCampaignsAsync(cancellationToken)).Where(c => ids.Contains(c.GenesysCampaignRecordId)).ToList();
        if (campaigns.Count != ids.Count) return CampaignMappingResult.NotFound("A chosen campaign does not exist. Reload the page.");

        string? emirate = null;
        if (!string.IsNullOrWhiteSpace(request.Emirate))
        {
            emirate = CustomerProfileEditAppService.Emirates.FirstOrDefault(e => string.Equals(e, request.Emirate.Trim(), StringComparison.OrdinalIgnoreCase));
            if (emirate is null) return CampaignMappingResult.Invalid("Choose a UAE emirate.");
        }

        if (request.DepartmentId is { } chosen
            && !(await repository.ListDepartmentsAsync(cancellationToken)).Any(d => d.DepartmentId == chosen && d.IsActive))
        {
            return CampaignMappingResult.Invalid("Choose an active department.");
        }

        foreach (var departmentId in campaigns.Select(c => request.DepartmentId ?? c.DepartmentId).Distinct())
        {
            if (await OtherCompanyDepartmentAsync(company.CampaignCompanyId, departmentId, cancellationToken))
                return CampaignMappingResult.Invalid(OtherCompanyMessage);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var correlation = Guid.NewGuid();
        foreach (var campaign in campaigns.Where(c => c.CampaignCompanyId != company.CampaignCompanyId
            || (emirate is not null && c.Emirate != emirate) || (request.DepartmentId is not null && c.DepartmentId != request.DepartmentId)))
        {
            var before = Describe(campaign);
            campaign.Map(company.CampaignCompanyId, emirate ?? campaign.Emirate, request.DepartmentId ?? campaign.DepartmentId, actor, now);
            await audit.WriteAsync(actor, "CampaignTracking.CampaignMapped", "GenesysCampaign", campaign.GenesysCampaignId, before, Describe(campaign),
                correlation, cancellationToken);
        }

        await repository.SaveChangesAsync(cancellationToken);
        return CampaignMappingResult.Ok;
    }

    private const int MaxBulkCampaigns = 500;

    private const string OtherCompanyMessage = "That department belongs to another company. Choose a department of the same company.";

    /// <summary>A campaign of one company is never mapped to another company's own Customer Services department.</summary>
    private async Task<bool> OtherCompanyDepartmentAsync(int? companyId, int? departmentId, CancellationToken cancellationToken)
    {
        if (companyId is null || departmentId is null) return false;
        var department = (await repository.ListDepartmentsAsync(cancellationToken)).FirstOrDefault(d => d.DepartmentId == departmentId);
        if (TicketCompanyRules.CustomerServicesCompany(department.Code) is not { } owner) return false;
        var company = (await repository.ListCompaniesAsync(cancellationToken)).FirstOrDefault(c => c.CampaignCompanyId == companyId);
        return company?.TicketCompany != owner;
    }

    private static string Describe(GenesysCampaign c) => $"CompanyId={c.CampaignCompanyId};Emirate={c.Emirate};DepartmentId={c.DepartmentId}";

    /// <summary>A null <c>companyId</c> adds a company; otherwise it is renamed, activated or deactivated.</summary>
    public async Task<CampaignMappingResult> SaveCompanyAsync(int? companyId, SaveCampaignCompanyDto request, Guid actor, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > CampaignCompany.NameMaxLength) return CampaignMappingResult.Invalid("Enter a company name of at most 100 characters.");
        var companies = await repository.ListCompaniesAsync(cancellationToken);
        if (companies.Any(c => c.CampaignCompanyId != companyId && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return new(CampaignMappingOutcome.Duplicate, "A company with that name already exists.");

        CampaignCompany company;
        string? before = null;
        if (companyId is null)
        {
            company = new CampaignCompany(name);
            company.SetActive(request.IsActive);
            repository.Add(company);
        }
        else
        {
            if (companies.FirstOrDefault(c => c.CampaignCompanyId == companyId) is not { } existing)
                return CampaignMappingResult.NotFound("The company does not exist.");
            company = existing;
            before = $"Name={company.Name};IsActive={company.IsActive}";
            company.Rename(name);
            company.SetActive(request.IsActive);
        }

        await audit.WriteAsync(actor, companyId is null ? "CampaignTracking.CompanyAdded" : "CampaignTracking.CompanyUpdated", "CampaignCompany",
            companyId?.ToString(), before, $"Name={company.Name};IsActive={company.IsActive}", Guid.NewGuid(), cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return CampaignMappingResult.Ok;
    }

    public async Task<CompanyAccessPageDto> GetAccessAsync(CancellationToken cancellationToken)
    {
        var companies = await CompaniesAsync(cancellationToken);
        var employees = await repository.ListActiveEmployeesAsync(cancellationToken);
        var names = employees.ToDictionary(e => e.EmployeeId, e => e.Name);
        var companyNames = companies.ToDictionary(c => c.CompanyId, c => c.Name);
        var grants = (await repository.ListAccessAsync(null, cancellationToken))
            .Select(a => new CompanyAccessDto(a.EmployeeId, names.GetValueOrDefault(a.EmployeeId, "(inactive employee)"), a.CampaignCompanyId,
                companyNames.GetValueOrDefault(a.CampaignCompanyId, "")))
            .OrderBy(g => g.EmployeeName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.CompanyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(grants, companies, employees.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => new EmployeeOptionDto(e.EmployeeId, e.Name)).ToList());
    }

    public async Task<CampaignMappingResult> SetAccessAsync(CompanyAccessChangeDto request, bool granted, Guid actor, CancellationToken cancellationToken)
    {
        var existing = (await repository.ListAccessAsync(request.EmployeeId, cancellationToken)).FirstOrDefault(a => a.CampaignCompanyId == request.CompanyId);
        if (granted)
        {
            if (existing is not null) return CampaignMappingResult.Ok;
            if (!(await repository.ListCompaniesAsync(cancellationToken)).Any(c => c.CampaignCompanyId == request.CompanyId))
                return CampaignMappingResult.NotFound("The company does not exist.");
            if (!(await repository.ListActiveEmployeesAsync(cancellationToken)).Any(e => e.EmployeeId == request.EmployeeId))
                return CampaignMappingResult.NotFound("The employee does not exist or is inactive.");
            repository.Add(new CampaignCompanyAccess(request.EmployeeId, request.CompanyId, actor, time.GetUtcNow().UtcDateTime));
        }
        else
        {
            if (existing is null) return CampaignMappingResult.Ok;
            repository.Remove(existing);
        }

        await audit.WriteAsync(actor, granted ? "CampaignTracking.CompanyAccessGranted" : "CampaignTracking.CompanyAccessRevoked", "CampaignCompanyAccess",
            request.EmployeeId.ToString(), null, $"CompanyId={request.CompanyId}", Guid.NewGuid(), cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return CampaignMappingResult.Ok;
    }

    private async Task<List<CampaignCompanyDto>> CompaniesAsync(CancellationToken cancellationToken) =>
        (await repository.ListCompaniesAsync(cancellationToken))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new CampaignCompanyDto(c.CampaignCompanyId, c.Name, c.IsActive, c.TicketCompany is not null))
            .ToList();
}
