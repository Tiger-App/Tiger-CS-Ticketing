using TigerCS.Domain.Modules.ClassificationAndRouting;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Tests.Ticketing.Dashboard;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// The Management Dashboard end to end over a real relational database: the configured companies split every figure, the companies plus Unclassified reconcile
/// with the overall total, each number's drill-down lists exactly what it counted, every Leasing ticket (whatever its emirate or recorded company) is reported
/// under Sabeel while Hirmas stays configured, and only the management roles get in.
/// </summary>
public sealed class ManagementDashboardTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] Management = [Roles.CsManager];

    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private ManagementDashboardAppService CreateService(TigerCS.Infrastructure.Persistence.TigerCsDbContext context)
    {
        var time = new DashboardSqliteFixture.FixedTimeProvider(Now);
        return new ManagementDashboardAppService(
            new ManagementDashboardQueryRepository(context), _db.CreateService(context),
            new TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService(
                new TigerCS.Infrastructure.Modules.Reporting.Repositories.TeamPerformanceQueryRepository(context), time),
            time);
    }

    private Ticket Seed(
        TicketCompany? company, TicketStatus status = TicketStatus.Open, DateTime? createdAtUtc = null, bool breached = false,
        string? closureAction = null, DateTime? closedAtUtc = null, int? departmentId = null)
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(
            context, departmentId ?? _db.CustomerServiceId, createdAtUtc: createdAtUtc, status: status, slaBreached: breached, closedAtUtc: closedAtUtc);
        if (company is { } assigned)
        {
            ticket.SetCompanyIfUnset(assigned);
            context.SaveChanges();
        }

        if (closureAction is not null)
        {
            _db.AddClosureAudit(context, ticket, closureAction, Guid.NewGuid());
        }

        return ticket;
    }

    private async Task<ManagementDashboardDto> GetAsync(DateOnly? from = null, DateOnly? to = null)
    {
        using var context = _db.CreateContext();
        var result = await CreateService(context).GetAsync(Management, new ManagementDashboardRequestDto(from, to));
        Assert.Equal(ManagementDashboardOutcome.Success, result.Outcome);
        return result.Value!;
    }

    private int Lcs => _db.EnsureLeasingDepartment();
    private int Fm => _db.EnsureFacilitiesDepartment();
    private int Unknown => _db.EnsureUnknownDepartment();

    private void SeedMixedPortfolio()
    {
        // Tiger Properties: 3 tickets (1 open, 1 breached open, 1 closed by a person); Tasleeh: 2 (1 open, 1 closed by AI);
        // Leasing (LCS), all reported under Sabeel: 2 recorded Sabeel open, 1 recorded Hirmas closed by a person, 1 with no location yet; plus 2 in a department with an unknown code.
        Seed(TicketCompany.TigerProperties);
        Seed(TicketCompany.TigerProperties, breached: true);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent);
        Seed(TicketCompany.Tasleeh, departmentId: Fm);
        Seed(TicketCompany.Tasleeh, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAi, departmentId: Fm);
        Seed(TicketCompany.Sabeel, departmentId: Lcs);
        Seed(TicketCompany.Sabeel, departmentId: Lcs);
        Seed(TicketCompany.Hermas, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent, departmentId: Lcs);
        Seed(null, departmentId: Lcs);
        Seed(null, departmentId: Unknown);
        Seed(null, TicketStatus.InProgress, departmentId: Unknown);
    }

    // ---- company assignment and reconciliation ----

    [Fact]
    public async Task EachCompanyCountsOnlyItsOwnTickets()
    {
        SeedMixedPortfolio();

        var data = await GetAsync();

        var byKey = data.Companies.ToDictionary(c => c.CompanyKey);
        Assert.Equal(["TigerProperties", "Tasleeh", "Sabeel", "Hirmas"], data.Companies.Select(c => c.CompanyKey));
        Assert.Equal(["Tiger Properties", "Tasleeh", "Sabeel", "Hirmas"], data.Companies.Select(c => c.CompanyName));
        Assert.Equal([null, null, "Sharjah", "Dubai"], data.Companies.Select(c => c.Location));
        Assert.Equal(3, byKey["TigerProperties"].TotalTickets);
        Assert.Equal(2, byKey["TigerProperties"].OpenTickets);
        Assert.Equal(1, byKey["TigerProperties"].ClosedTickets);
        Assert.Equal(1, byKey["TigerProperties"].SlaBreachedTickets);
        Assert.Equal(1, byKey["TigerProperties"].ClosedByHumanAgent);
        Assert.Equal(2, byKey["Tasleeh"].TotalTickets);
        Assert.Equal(1, byKey["Tasleeh"].ClosedByAiAgent);
        Assert.Equal((4, 3, 1), (byKey["Sabeel"].TotalTickets, byKey["Sabeel"].OpenTickets, byKey["Sabeel"].ClosedTickets));
        Assert.Equal(1, byKey["Sabeel"].ClosedByHumanAgent);
        Assert.Equal((0, 0, 0), (byKey["Hirmas"].TotalTickets, byKey["Hirmas"].OpenTickets, byKey["Hirmas"].ClosedTickets));
        Assert.Equal(2, data.Unclassified.TotalTickets);
        Assert.Equal(0, data.UnclassifiedNeedingCompany);
    }

    [Fact]
    public async Task CompanyTotalsReconcileWithTheOverallTotals_ForEveryFigure()
    {
        SeedMixedPortfolio();

        var data = await GetAsync();
        var parts = data.Companies.Append(data.Unclassified).ToList();

        Assert.Equal(11, data.Overall.TotalTickets);
        Assert.Equal(data.Overall.TotalTickets, parts.Sum(p => p.TotalTickets));
        Assert.Equal(data.Overall.OpenTickets, parts.Sum(p => p.OpenTickets));
        Assert.Equal(data.Overall.ClosedTickets, parts.Sum(p => p.ClosedTickets));
        Assert.Equal(data.Overall.SlaBreachedTickets, parts.Sum(p => p.SlaBreachedTickets));
        Assert.Equal(data.Overall.ClosedByHumanAgent, parts.Sum(p => p.ClosedByHumanAgent));
        Assert.Equal(data.Overall.ClosedByAiAgent, parts.Sum(p => p.ClosedByAiAgent));
    }

    [Fact]
    public async Task OverallEqualsTheRealTicketCount_NothingIsDroppedOrDoubleCounted()
    {
        SeedMixedPortfolio();
        using var context = _db.CreateContext();

        var data = await GetAsync();

        Assert.Equal(context.Tickets.Count(), data.Overall.TotalTickets);
    }

    [Theory]
    [InlineData(TicketStatus.Open)]
    [InlineData(TicketStatus.Closed)]
    public async Task HistoricalLeasingTicket_WithoutACompany_IsReportedUnderSabeel(TicketStatus status)
    {
        Seed(null, status, departmentId: Lcs);

        var data = await GetAsync();

        Assert.Equal((0, 0, 1), (data.Unclassified.TotalTickets, data.UnclassifiedNeedingCompany, data.Overall.TotalTickets));
        Assert.Equal(1, data.Companies.Single(c => c.CompanyKey == "Sabeel").TotalTickets);
        Assert.Equal(1, await DrillCountAsync("Sabeel"));
        Assert.Equal(0, await DrillCountAsync("Unclassified"));
    }

    [Fact]
    public async Task ALeasingTicketMovedElsewhere_WithNoCompany_StaysSabeels_AndIsCountedOnce()
    {
        var moved = Seed(null, departmentId: Lcs);
        var tiger = Seed(TicketCompany.TigerProperties, departmentId: Lcs);
        using (var context = _db.CreateContext())
        {
            foreach (var ticket in context.Tickets.Where(t => t.TicketId == moved.TicketId || t.TicketId == tiger.TicketId))
            {
                ticket.TransferToDepartment(_db.CollectionsId);
            }

            context.SaveChanges();
        }

        var data = await GetAsync();

        var sabeel = data.Companies.Single(c => c.CompanyKey == "Sabeel");
        Assert.Equal(2, sabeel.TotalTickets);
        Assert.Equal(2, sabeel.Departments!.Single(d => d.CompanyKey == _db.CollectionsId.ToString()).TotalTickets);
        Assert.Equal(0, data.Companies.Single(c => c.CompanyKey == "TigerProperties").TotalTickets);
        Assert.Equal(2, data.Overall.TotalTickets);
        Assert.Equal(2, await DrillCountAsync("Sabeel"));
        Assert.Equal(0, await DrillCountAsync("TigerProperties"));
        Assert.Equal(0, await DrillCountAsync("Unclassified"));
        Assert.Contains("Sabeel", (await OptionsAsync()).Single(d => d.DepartmentId == _db.CollectionsId).CompanyKeys!);
    }

    [Fact]
    public async Task EveryLeasingTicket_IsReportedUnderSabeel_InCardsDepartmentsAndDrilldowns()
    {
        Seed(TicketCompany.Sabeel, departmentId: Lcs);
        Seed(TicketCompany.Sabeel, departmentId: Lcs);
        Seed(TicketCompany.Hermas, departmentId: Lcs);
        Seed(TicketCompany.TigerProperties, departmentId: Lcs);   // moved into Leasing: a Leasing ticket too

        var data = await GetAsync();
        var byKey = data.Companies.ToDictionary(c => c.CompanyKey);

        Assert.Equal((4, 0, 0, 0), (byKey["Sabeel"].TotalTickets, byKey["Hirmas"].TotalTickets, byKey["TigerProperties"].TotalTickets, data.Unclassified.TotalTickets));
        var department = Assert.Single(byKey["Sabeel"].Departments!);
        Assert.Equal(("Leasing Customer Services", 4), (department.CompanyName, department.TotalTickets));
        using var context = _db.CreateContext();
        var service = CreateService(context);
        var sabeel = (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("Sabeel", "Total", DepartmentId: Lcs))).Value!;
        Assert.Equal(4, sabeel.TotalCount);
        Assert.All(sabeel.Tickets, t => Assert.Equal(("Sabeel", "Sabeel"), (t.Company, t.CompanyName)));
        Assert.Equal(0, await DrillCountAsync("Hirmas"));
    }

    [Fact]
    public async Task ASecondDepartment_IsConfigurationOnly_AndCountsIndependently()
    {
        int customerServices;
        using (var context = _db.CreateContext())
        {
            var department = new Department("Hirmas Customer Services", "HCS");
            context.Departments.Add(department);
            context.SaveChanges();
            customerServices = department.DepartmentId;
            var hirmas = context.CampaignCompanies.Single(c => c.TicketCompany == TicketCompany.Hermas);
            context.CompanyDepartments.Add(new CompanyDepartment(hirmas.CampaignCompanyId, customerServices, requiresTicketCompany: false));
            context.SaveChanges();
        }

        Seed(TicketCompany.Hermas, departmentId: Lcs);
        Seed(null, departmentId: customerServices);   // the whole department is Hirmas's: no company needed on the ticket

        var card = (await GetAsync()).Companies.Single(c => c.CompanyKey == "Sabeel");
        Assert.Equal(2, card.TotalTickets);
        Assert.Equal([1, 1], card.Departments!.Select(d => d.TotalTickets));

        using var listContext = _db.CreateContext();
        var service = CreateService(listContext);
        var narrowed = (await service.GetAsync(Management, new ManagementDashboardRequestDto(Company: "Sabeel", DepartmentId: customerServices))).Value!;
        Assert.Equal(1, narrowed.Overall.TotalTickets);
        Assert.Equal("Hirmas Customer Services", Assert.Single(Assert.Single(narrowed.Companies).Departments!).CompanyName);
        var options = narrowed.Departments!.Single(d => d.DepartmentId == customerServices);
        Assert.Equal(["Hirmas", "Sabeel"], options.CompanyKeys!);
        Assert.Equal(2, (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("Sabeel", "Total"))).Value!.TotalCount);
    }

    [Fact]
    public async Task LeasingLocationAndCompanyAreLeftAsStored_TheGroupingNeverWritesThem()
    {
        var ticket = Seed(null, departmentId: Lcs);

        await GetAsync();

        using var context = _db.CreateContext();
        Assert.Null(context.Tickets.Single(t => t.TicketId == ticket.TicketId).Company);
    }

    [Theory]
    [InlineData("Sabeel")]
    [InlineData("Hirmas")]
    [InlineData("PendingLocation")]
    public async Task SabeelHirmasAndPendingLocation_AreNotGroupsAnymore(string key)
    {
        using var context = _db.CreateContext();
        var service = CreateService(context);

        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(key, "Total"))).Outcome);
        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetCompanyOverviewAsync(Guid.NewGuid(), Management, key, new ManagementDashboardRequestDto())).Outcome);
    }

    [Theory]
    [InlineData("CS", "TigerProperties")]
    [InlineData("COL", "TigerProperties")]
    [InlineData("REG", "TigerProperties")]
    [InlineData("HO", "TigerProperties")]
    [InlineData("CC", "TigerProperties")]
    [InlineData("ACC", "TigerProperties")]
    [InlineData("FM", "Tasleeh")]
    [InlineData("ZZ", "Unclassified")]
    public async Task EachDepartmentsTickets_LandInTheirConfiguredCompany_InTheCards_TheDrilldownsAndTheOverallTotal(string code, string expectedKey)
    {
        int departmentId;
        using (var context = _db.CreateContext())
        {
            var department = context.Departments.SingleOrDefault(d => d.Code == code);
            if (department is null)
            {
                department = new Department(code + " department", code);
                context.Departments.Add(department);
                context.SaveChanges();
                DashboardSqliteFixture.ConfigureCompanies(context);
            }

            departmentId = department.DepartmentId;
        }

        // A department that belongs wholly to one company decides alone, whatever company the ticket carries.
        Seed(null, departmentId: departmentId);
        Seed(TicketCompany.Sabeel, departmentId: departmentId);

        var data = await GetAsync();

        foreach (var card in data.Companies.Append(data.Unclassified))
        {
            Assert.Equal(card.CompanyKey == expectedKey ? 2 : 0, card.TotalTickets);
        }

        using var listContext = _db.CreateContext();
        Assert.Equal(2, (await CreateService(listContext).GetTicketsAsync(Management, new ManagementTicketsRequestDto(expectedKey, "Total"))).Value!.TotalCount);
    }

    [Fact]
    public async Task ConfirmingTheLocation_MovesALeasingTicketFromUnclassifiedToItsCompany()
    {
        var ticket = Seed(null, departmentId: Lcs);
        using (var context = _db.CreateContext())
        {
            var stored = context.Tickets.Single(t => t.TicketId == ticket.TicketId);
            stored.ConfirmLeasingLocation(LeasingLocation.Sharjah);
            context.SaveChanges();
        }

        var data = await GetAsync();

        Assert.Equal(0, data.Unclassified.TotalTickets);
        Assert.Equal(1, data.Companies.Single(c => c.CompanyKey == "Sabeel").TotalTickets);
        Assert.Equal(1, data.Overall.TotalTickets);
    }

    [Fact]
    public async Task ARecordedSabeelOrHirmasCompany_StaysWithTheTicket_InWhicheverDepartmentItSits()
    {
        _ = Lcs;                      // the shared department is what makes the recorded company count
        Seed(TicketCompany.Hermas);   // recorded company alone, never in the Leasing department

        var data = await GetAsync();

        var card = data.Companies.Single(c => c.CompanyKey == "Sabeel");
        Assert.Equal(1, card.TotalTickets);
        Assert.Equal(1, card.Departments!.Single(d => d.CompanyKey == _db.CustomerServiceId.ToString()).TotalTickets);   // listed, so the rows add up to the card
        Assert.Equal(0, data.Companies.Single(c => c.CompanyKey == "TigerProperties").TotalTickets);
        Assert.Equal(1, await DrillCountAsync("Sabeel"));
        Assert.Equal(0, await DrillCountAsync("TigerProperties"));
        Assert.Contains("Sabeel", (await OptionsAsync()).Single(d => d.DepartmentId == _db.CustomerServiceId).CompanyKeys!);
    }

    [Fact]
    public async Task HirmasAndSabeelCustomerServices_BothReportUnderSabeel()
    {
        var (hcs, scs) = AddCustomerServicesDepartments();
        Seed(TicketCompany.Hermas, departmentId: hcs);
        Seed(TicketCompany.Hermas, departmentId: Lcs);
        Seed(null, departmentId: scs);   // the department alone says it is Sabeel's
        Seed(TicketCompany.TigerProperties);

        var data = await GetAsync();

        var sabeel = data.Companies.Single(c => c.CompanyKey == "Sabeel");
        Assert.Equal(0, data.Companies.Single(c => c.CompanyKey == "Hirmas").TotalTickets);
        Assert.Equal(3, sabeel.TotalTickets);
        Assert.Equal(1, sabeel.Departments!.Single(d => d.CompanyKey == hcs.ToString()).TotalTickets);
        Assert.Equal(1, data.Companies.Single(c => c.CompanyKey == "TigerProperties").TotalTickets);
        Assert.Equal(data.Overall.TotalTickets, data.Companies.Append(data.Unclassified).Sum(c => c.TotalTickets));
        Assert.Equal(0, await DrillCountAsync("Hirmas"));
        Assert.Equal(3, await DrillCountAsync("Sabeel"));
    }

    private async Task<IReadOnlyList<ManagementDepartmentOptionDto>> OptionsAsync()
    {
        using var context = _db.CreateContext();
        return (await CreateService(context).GetStructureAsync(Management)).Value!.Departments;
    }

    private async Task<int> DrillCountAsync(string companyKey)
    {
        using var context = _db.CreateContext();
        return (await CreateService(context).GetTicketsAsync(Management, new ManagementTicketsRequestDto(companyKey, "Total"))).Value!.TotalCount;
    }

    [Fact]
    public async Task ATicketRecordedForTigerProperties_StaysTigerProperties_WhenHeldByHirmasCustomerServices()
    {
        var (hcs, _) = AddCustomerServicesDepartments();
        Seed(TicketCompany.TigerProperties, departmentId: hcs);   // logged under CS, then transferred

        var data = await GetAsync();

        Assert.Equal(0, data.Companies.Single(c => c.CompanyKey == "Hirmas").TotalTickets);
        var tiger = data.Companies.Single(c => c.CompanyKey == "TigerProperties");
        Assert.Equal(1, tiger.Departments!.Single(d => d.CompanyKey == hcs.ToString()).TotalTickets);
        Assert.Equal(0, await DrillCountAsync("Hirmas"));
        Assert.Equal(1, await DrillCountAsync("TigerProperties"));
        Assert.Contains("TigerProperties", (await OptionsAsync()).Single(d => d.DepartmentId == hcs).CompanyKeys!);
    }

    private (int Hirmas, int Sabeel) AddCustomerServicesDepartments()
    {
        _ = Lcs;
        using var context = _db.CreateContext();
        var hirmas = new Department("Hirmas Customer Services", TicketCompanyRules.HirmasCustomerServicesCode);
        var sabeel = new Department("Sabeel Customer Services", TicketCompanyRules.SabeelCustomerServicesCode);
        context.Departments.AddRange(hirmas, sabeel);
        context.SaveChanges();
        DashboardSqliteFixture.ConfigureCompanies(context);
        return (hirmas.DepartmentId, sabeel.DepartmentId);
    }

    // ---- date range (UAE time) ----

    [Fact]
    public async Task Total_FollowsTheCreatedDateRange_WhileOpenIsTheCurrentBacklog()
    {
        Seed(TicketCompany.Sabeel, createdAtUtc: Now.AddDays(-60), departmentId: Lcs);   // old, still open: in the backlog, not in this period's volume
        Seed(TicketCompany.Sabeel, departmentId: Lcs);

        var data = await GetAsync();

        var leasing = data.Companies.Single(c => c.CompanyKey == "Sabeel");
        Assert.Equal(1, leasing.TotalTickets);
        Assert.Equal(2, leasing.OpenTickets);
    }

    [Fact]
    public async Task TheRange_IsUaeCalendarDays_NotUtc()
    {
        // 21:00 UTC on Sept 9 is 01:00 on Sept 10 in the UAE, so it belongs to the UAE day Sept 10 and not Sept 9.
        Seed(TicketCompany.TigerProperties, createdAtUtc: new DateTime(2026, 9, 9, 21, 0, 0, DateTimeKind.Utc));

        var sep10 = await GetAsync(new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 10));
        var sep9 = await GetAsync(new DateOnly(2026, 9, 9), new DateOnly(2026, 9, 9));

        Assert.Equal(1, sep10.Overall.TotalTickets);
        Assert.Equal(0, sep9.Overall.TotalTickets);
    }

    [Fact]
    public async Task ADateRangeWithoutDates_DefaultsToTheLast30UaeDays()
    {
        var data = await GetAsync();
        Assert.Equal(new DateOnly(2026, 9, 10), data.DateTo);
        Assert.Equal(new DateOnly(2026, 8, 12), data.DateFrom);
    }

    // ---- drill-downs list exactly what was counted ----

    [Theory]
    [InlineData(ManagementMetric.Total)]
    [InlineData(ManagementMetric.Open)]
    [InlineData(ManagementMetric.Closed)]
    [InlineData(ManagementMetric.SlaBreached)]
    [InlineData(ManagementMetric.ClosedByHuman)]
    [InlineData(ManagementMetric.ClosedByAi)]
    public async Task EachCompanyNumber_OpensTheMatchingTickets(ManagementMetric metric)
    {
        SeedMixedPortfolio();
        var data = await GetAsync();

        foreach (var company in data.Companies.Append(data.Unclassified).Append(data.Overall))
        {
            using var context = _db.CreateContext();
            var listed = await CreateService(context).GetTicketsAsync(
                Management, new ManagementTicketsRequestDto(company.CompanyKey, metric.ToString()));

            Assert.Equal(ManagementDashboardOutcome.Success, listed.Outcome);
            var expected = metric switch
            {
                ManagementMetric.Total => company.TotalTickets,
                ManagementMetric.Open => company.OpenTickets,
                ManagementMetric.Closed => company.ClosedTickets,
                ManagementMetric.SlaBreached => company.SlaBreachedTickets,
                ManagementMetric.ClosedByHuman => company.ClosedByHumanAgent,
                _ => company.ClosedByAiAgent
            };
            Assert.Equal(expected, listed.Value!.TotalCount);
            Assert.Equal(expected, listed.Value.Tickets.Count);
            if (company.CompanyKey is not ("All"))
            {
                Assert.All(listed.Value.Tickets, t => Assert.Equal(company.CompanyKey, t.Company));
            }
        }
    }

    [Fact]
    public async Task Drilldown_IsPaged_AndRejectsAnUnknownCompanyOrMetric()
    {
        for (var i = 0; i < 5; i++) Seed(TicketCompany.Hermas, departmentId: Lcs);
        using var context = _db.CreateContext();
        var service = CreateService(context);

        var page = await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("Sabeel", "Total", Page: 2, PageSize: 2));
        Assert.Equal(5, page.Value!.TotalCount);
        Assert.Equal(2, page.Value.Tickets.Count);
        Assert.Equal(2, page.Value.Page);

        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("Contoso"))).Outcome);
        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("Sabeel", "Bogus"))).Outcome);
        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto("3"))).Outcome);
    }

    // ---- company detail reuses the existing dashboard read ----

    [Fact]
    public async Task CompanyDashboard_NarrowsTheExistingOverviewToThatCompany_AndLeavesTheOperationalDashboardAlone()
    {
        SeedMixedPortfolio();
        using var context = _db.CreateContext();
        var service = CreateService(context);
        var operational = await _db.CreateService(context).GetOverviewAsync(Guid.NewGuid(), [Roles.CsManager], new DashboardOverviewRequestDto());

        var leasing = await service.GetCompanyOverviewAsync(Guid.NewGuid(), Management, "Sabeel", new ManagementDashboardRequestDto());
        var unclassified = await service.GetCompanyOverviewAsync(Guid.NewGuid(), Management, "Unclassified", new ManagementDashboardRequestDto());

        Assert.Equal(3, leasing.Value!.Kpis.OpenTickets);
        Assert.Equal(4, leasing.Value.VolumeTotal);
        Assert.Equal(2, unclassified.Value!.VolumeTotal);
        // The operational Dashboard still sees every ticket: nothing about it changed.
        Assert.Equal(11, operational.VolumeTotal);
        Assert.Equal(8, operational.Kpis.OpenTickets);
    }

    [Fact]
    public async Task CompanyDashboard_RequiresARealCompany()
    {
        using var context = _db.CreateContext();
        var service = CreateService(context);

        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetCompanyOverviewAsync(Guid.NewGuid(), Management, "All", new ManagementDashboardRequestDto())).Outcome);
        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await service.GetCompanyOverviewAsync(Guid.NewGuid(), Management, "Nope", new ManagementDashboardRequestDto())).Outcome);
    }

    // ---- authorization ----

    [Theory]
    [InlineData("CS Manager")]
    [InlineData("General Manager")]
    [InlineData("Chairman/CEO")]
    [InlineData("System Administrator")]
    public async Task TheManagementRoles_AreAllowed_OnEveryEntryPoint(string role)
    {
        _ = Lcs;
        using var context = _db.CreateContext();
        var service = CreateService(context);
        string[] roles = [role];

        Assert.Equal(ManagementDashboardOutcome.Success, (await service.GetAsync(roles, new ManagementDashboardRequestDto())).Outcome);
        Assert.Equal(ManagementDashboardOutcome.Success, (await service.GetTicketsAsync(roles, new ManagementTicketsRequestDto("Sabeel", "Open"))).Outcome);
        Assert.Equal(ManagementDashboardOutcome.Success, (await service.GetCompanyOverviewAsync(Guid.NewGuid(), roles, "Sabeel", new ManagementDashboardRequestDto())).Outcome);
    }

    [Theory]
    [InlineData("CS Agent")]
    [InlineData("CS Supervisor")]
    [InlineData("Department Employee")]
    [InlineData("Department Head")]
    [InlineData("Reporting User")]
    public async Task EveryOtherRole_IsRefused_OnEveryEntryPoint(string role)
    {
        SeedMixedPortfolio();
        using var context = _db.CreateContext();
        var service = CreateService(context);
        string[] roles = [role];

        Assert.Equal(ManagementDashboardOutcome.Forbidden, (await service.GetAsync(roles, new ManagementDashboardRequestDto())).Outcome);
        Assert.Equal(ManagementDashboardOutcome.Forbidden, (await service.GetTicketsAsync(roles, new ManagementTicketsRequestDto("Sabeel", "Open"))).Outcome);
        Assert.Equal(ManagementDashboardOutcome.Forbidden, (await service.GetCompanyOverviewAsync(Guid.NewGuid(), roles, "Sabeel", new ManagementDashboardRequestDto())).Outcome);
    }

    [Fact]
    public async Task ARefusedCaller_WithNoRoles_IsRefused()
    {
        using var context = _db.CreateContext();
        Assert.Equal(ManagementDashboardOutcome.Forbidden, (await CreateService(context).GetAsync([], new ManagementDashboardRequestDto())).Outcome);
    }

    // ---- figures ----

    [Fact]
    public void SlaCompliance_IsTheTeamPerformanceReportsFormula_AndNullWithNoVerdict()
    {
        Assert.Equal(75.0, ManagementDashboardAppService.SlaCompliance(3, 1));
        Assert.Equal(66.7, ManagementDashboardAppService.SlaCompliance(2, 1));
        Assert.Equal(0.0, ManagementDashboardAppService.SlaCompliance(0, 2));
        Assert.Null(ManagementDashboardAppService.SlaCompliance(0, 0));
        // The very method the report uses, so the two can never drift apart.
        Assert.Equal(
            (double?)TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CompliancePercent(5, 3),
            ManagementDashboardAppService.SlaCompliance(5, 3));
    }

    [Fact]
    public async Task Assemble_TheOverallAverageReviewIsTheWeightedMean_NotAMeanOfMeans()
    {
        _ = Fm;
        _ = Lcs;
        ManagementCompanyRow Row(int? c, double sum, int count) => new(c, 0, 0, 0, 0, 0, 0, 0, 0, sum, count);
        using var context = _db.CreateContext();
        var structure = await new ManagementDashboardQueryRepository(context).GetStructureAsync();
        // Tiger Properties: one 5-star review. Tasleeh: three 1-star reviews. Weighted mean = 8 / 4 = 2.0 (a mean of means would be 3.0).
        var data = ManagementDashboardAppService.Assemble(
            structure, [Row(1, 5, 1), Row(2, 3, 3)], new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), Now, reviewsAreTest: false);

        Assert.Equal(2.0, data.Overall.AverageReviewScore);
        Assert.Equal(5.0, data.Companies.Single(c => c.CompanyKey == "TigerProperties").AverageReviewScore);
        Assert.Equal(1.0, data.Companies.Single(c => c.CompanyKey == "Tasleeh").AverageReviewScore);
        Assert.Null(data.Companies.Single(c => c.CompanyKey == "Sabeel").AverageReviewScore);   // no review: N/A, never 0
    }

    [Fact]
    public async Task AverageReviewScore_IsPerCompany_OverItsReviewedClosedTickets()
    {
        var five = Seed(TicketCompany.Sabeel, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent, departmentId: Lcs);
        var three = Seed(TicketCompany.Sabeel, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent, departmentId: Lcs);
        var hirmas = Seed(TicketCompany.Hermas, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent, departmentId: Lcs);
        var tiger = Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closureAction: TicketClosureAuditActions.ClosedByAgent);
        using (var context = _db.CreateContext())
        {
            _db.AddReview(context, context.Tickets.Single(t => t.TicketId == five.TicketId), rating: 5);
            _db.AddReview(context, context.Tickets.Single(t => t.TicketId == three.TicketId), rating: 3);
            _db.AddReview(context, context.Tickets.Single(t => t.TicketId == hirmas.TicketId), rating: 2);
            _db.AddReview(context, context.Tickets.Single(t => t.TicketId == tiger.TicketId), rating: 1);
        }

        var data = await GetAsync();

        // Sabeel holds all three Leasing reviews = (5 + 3 + 2) / 3 = 3.3; Tiger Properties = 1.0; overall = 11 / 4 = 2.8 (never a mean of the means).
        Assert.Equal(3.3, data.Companies.Single(c => c.CompanyKey == "Sabeel").AverageReviewScore);
        Assert.Null(data.Companies.Single(c => c.CompanyKey == "Hirmas").AverageReviewScore);
        Assert.Equal(1.0, data.Companies.Single(c => c.CompanyKey == "TigerProperties").AverageReviewScore);
        Assert.Equal(2.8, data.Overall.AverageReviewScore);
    }

    [Fact]
    public async Task AnEmptyCompany_ShowsZeros_AndNoInventedScoreOrCompliance()
    {
        var data = await GetAsync();

        Assert.All(data.Companies, c =>
        {
            Assert.Equal(0, c.TotalTickets);
            Assert.Null(c.SlaCompliancePercent);
            Assert.Null(c.AverageReviewScore);
        });
    }
}

/// <summary>A broad, deterministic mix of tickets (every status, every closure kind, in and out of the range, every company and none, in and out of Leasing): every number must equal its drill-down, page by page.</summary>
public sealed class ManagementDashboardReconciliationTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] Management = [Roles.CsManager];
    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private void SeedBroadPortfolio()
    {
        var random = new Random(20261201);
        TicketCompany?[] companies = [null, TicketCompany.TigerProperties, TicketCompany.Tasleeh, TicketCompany.Sabeel, TicketCompany.Hermas];
        var leasing = _db.EnsureLeasingDepartment();
        TicketStatus[] statuses = [TicketStatus.Open, TicketStatus.InProgress, TicketStatus.PendingCustomer, TicketStatus.PendingThirdParty, TicketStatus.Resolved, TicketStatus.Closed];
        string?[] closures = [TicketClosureAuditActions.ClosedByAgent, TicketClosureAuditActions.ClosedByAi, null];
        var departments = new[] { _db.CustomerServiceId, _db.CollectionsId, _db.RegistrationId, leasing, _db.EnsureFacilitiesDepartment(), _db.EnsureUnknownDepartment() };

        for (var i = 0; i < 120; i++)
        {
            using var context = _db.CreateContext();
            var status = statuses[random.Next(statuses.Length)];
            var created = Now.AddDays(-random.Next(0, 60)).AddHours(-random.Next(0, 23));   // about half fall outside the default 30-day range
            var closedAt = status == TicketStatus.Closed ? Now.AddDays(-random.Next(0, 50)) : (DateTime?)null;
            var ticket = _db.AddTicket(context, departments[random.Next(departments.Length)], createdAtUtc: created, status: status,
                slaBreached: random.Next(4) == 0, closedAtUtc: closedAt);
            if (companies[random.Next(companies.Length)] is { } company)
            {
                ticket.SetCompanyIfUnset(company);
                context.SaveChanges();
            }

            if (status == TicketStatus.Closed && closures[random.Next(closures.Length)] is { } action)
            {
                _db.AddClosureAudit(context, ticket, action, Guid.NewGuid());
                if (random.Next(2) == 0) _db.AddReview(context, ticket, rating: random.Next(1, 6));
            }
        }
    }

    [Fact]
    public async Task EveryNumber_EqualsItsDrilldown_ForEveryCompanyAndMetric_AndTheCompaniesPartitionTheOverall()
    {
        SeedBroadPortfolio();
        using var context = _db.CreateContext();
        var time = new DashboardSqliteFixture.FixedTimeProvider(Now);
        var service = new ManagementDashboardAppService(
            new ManagementDashboardQueryRepository(context), _db.CreateService(context),
            new TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService(
                new TigerCS.Infrastructure.Modules.Reporting.Repositories.TeamPerformanceQueryRepository(context), time),
            time);
        var data = (await service.GetAsync(Management, new ManagementDashboardRequestDto())).Value!;

        var everyone = data.Companies.Append(data.Unclassified).Append(data.Overall).ToList();
        Assert.True(data.Overall.TotalTickets > 20 && data.Overall.ClosedTickets > 5 && data.Overall.OpenTickets > 5);   // the seed is a real mix, not an empty pass

        foreach (var company in everyone)
        {
            foreach (var (metric, expected) in new[]
            {
                (ManagementMetric.Total, company.TotalTickets), (ManagementMetric.Open, company.OpenTickets), (ManagementMetric.Closed, company.ClosedTickets),
                (ManagementMetric.SlaBreached, company.SlaBreachedTickets), (ManagementMetric.ClosedByHuman, company.ClosedByHumanAgent),
                (ManagementMetric.ClosedByAi, company.ClosedByAiAgent),
                // Ticket Reviews: the same set the Reviewed / Not Reviewed counts and the Average Review Score are over.
                (ManagementMetric.Reviewed, company.ReviewedTickets), (ManagementMetric.NotReviewed, company.NotReviewedTickets),
                (ManagementMetric.ReviewScore, company.ReviewedTickets)
            })
            {
                // Walk every page so a count that only matched the first page would still fail.
                var ids = new List<long>();
                for (var page = 1; ; page++)
                {
                    var listed = (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(company.CompanyKey, metric.ToString(), Page: page, PageSize: 25))).Value!;
                    Assert.Equal(expected, listed.TotalCount);
                    ids.AddRange(listed.Tickets.Select(t => t.TicketId));
                    if (listed.Tickets.Count < 25) break;
                }

                Assert.Equal(expected, ids.Count);
                Assert.Equal(ids.Count, ids.Distinct().Count());   // no ticket listed twice
            }
        }

        // Reviewed + Not Reviewed is every closed ticket of the range, and the Average Review Score is the mean of exactly the Reviewed list's own scores.
        Assert.True(data.Overall.ReviewedTickets > 3 && data.Overall.NotReviewedTickets > 0);
        foreach (var company in everyone)
        {
            Assert.Equal(company.ClosedTickets, company.ReviewedTickets + company.NotReviewedTickets);
            var reviewed = (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(company.CompanyKey, "ReviewScore", PageSize: 200))).Value!;
            Assert.All(reviewed.Tickets, t => Assert.NotNull(t.Review));
            Assert.Equal(company.AverageReviewScore, reviewed.AverageReviewScore);
            if (reviewed.Tickets.Count > 0)
            {
                Assert.Equal(
                    Math.Round(reviewed.Tickets.Average(t => (double)t.Review!.Rating), 1, MidpointRounding.AwayFromZero), company.AverageReviewScore);
            }

            var notReviewed = (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(company.CompanyKey, "NotReviewed", PageSize: 200))).Value!;
            Assert.All(notReviewed.Tickets, t => Assert.Null(t.Review));
        }

        // The drill-downs of the three groups and Unclassified partition the overall's list for every metric.
        foreach (var metric in Enum.GetValues<ManagementMetric>())
        {
            var all = (await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(null, metric.ToString(), PageSize: 200))).Value!;
            var partIds = new List<long>();
            foreach (var company in data.Companies.Append(data.Unclassified))
            {
                partIds.AddRange((await service.GetTicketsAsync(Management, new ManagementTicketsRequestDto(company.CompanyKey, metric.ToString(), PageSize: 200))).Value!.Tickets.Select(t => t.TicketId));
            }

            Assert.Equal(all.Tickets.Select(t => t.TicketId).Order(), partIds.Order());
        }
    }
}
