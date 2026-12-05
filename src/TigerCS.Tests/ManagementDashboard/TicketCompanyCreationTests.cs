using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.CustomerVerification.Fakes;
using TigerCS.Tests.IdentityAndAccess.Fakes;
using TigerCS.Tests.Notifications.Fakes;
using TigerCS.Tests.SlaAndEscalation.Fakes;
using TigerCS.Tests.Ticketing.Fakes;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// Company assignment at ticket creation - manual, API and AI/Genesys intake all go through <c>TicketCreationAppService.CreateAsync</c>, so one service is proven for all
/// three: the department decides the company, Leasing needs a Sharjah/Dubai location (mandatory for people and the API, optional for automation), and nothing is guessed.
/// </summary>
public class TicketCompanyCreationTests
{
    private sealed record Fixture(
        TicketCreationAppService Service, FakeIntakeRecordRepository Intakes, FakeCategoryRepository Categories,
        FakeDepartmentRepository Departments, FakeTicketRepository Tickets);

    private static Fixture CreateService()
    {
        var intakeRecords = new FakeIntakeRecordRepository();
        var categories = new FakeCategoryRepository();
        var departments = new FakeDepartmentRepository();
        var tickets = new FakeTicketRepository();
        var statusHistory = new FakeTicketStatusHistoryRepository();
        var audit = new FakeAuditEntryWriter();
        var unitOfWork = new FakeTicketingUnitOfWork();
        var outbox = new FakeOutboxWriter();
        unitOfWork.OutboxWriter = outbox;
        var sla = new SlaServiceFixture(tickets, statusHistory: statusHistory, audit: audit, unitOfWork: unitOfWork);
        var autoAssignment = new TicketAutoAssignmentService(
            new FakeRequestTypeAssignmentRuleRepository(), new FakeDepartmentWorkflowSettingsRepository(),
            new FakeUserDepartmentAssignmentRepository(), new FakeTicketAssignmentRepository(), audit);

        var service = new TicketCreationAppService(
            intakeRecords, new FakeUnitReferenceRepository(), new FakeContactReferenceRepository(), categories, new FakePriorityRepository(), departments,
            tickets, new FakeTicketRequesterSnapshotRepository(), statusHistory, unitOfWork, audit, outbox, sla.DueDates, TimeProvider.System,
            new FakeRequestTypeRepository(), new FakeTicketInteractionRepository(), autoAssignment, new FakeWorkflowTemplateRepository());
        return new Fixture(service, intakeRecords, categories, departments, tickets);
    }

    private static async Task<(long IntakeId, Guid Agent)> IntakeAsync(Fixture f)
    {
        var agent = Guid.NewGuid();
        var record = new IntakeRecord(WellKnownChannels.Phone, "+971500000001", null, false, null, priorityHint: null, agent, DateTime.UtcNow);
        await f.Intakes.AddAsync(record);
        return (record.IntakeRecordId, agent);
    }

    private static CreateTicketRequestDto Request(long intakeId, int categoryId, string? location = null, GenesysInteractionContextDto? genesys = null) =>
        new(intakeId, null, null, categoryId, (byte)PriorityLevel.Medium, "request", LeasingLocation: location, GenesysContext: genesys);

    private static async Task<(Fixture F, int CategoryId, long IntakeId, Guid Agent)> ArrangeAsync(string code)
    {
        var f = CreateService();
        var department = f.Departments.AddDepartment(code + " department", code);
        var category = f.Categories.Seed(department.DepartmentId);
        var (intake, agent) = await IntakeAsync(f);
        return (f, category.CategoryId, intake, agent);
    }

    [Theory]
    [InlineData("CS", "Tiger Properties")]
    [InlineData("COL", "Tiger Properties")]
    [InlineData("FM", "Tasleeh")]
    public async Task ManualTicket_InAMappedDepartment_GetsItsCompany(string code, string company)
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync(code);

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId), callerRoles: [Roles.CsAgent]);

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Equal(company, result.Response!.Company);
        Assert.Null(result.Response.LeasingLocation);
        Assert.Equal(Enum.Parse<TicketCompany>(company.Replace(" ", "")), Assert.Single(f.Tickets.All).Company);
    }

    [Theory]
    [InlineData("Sharjah", "Sabeel")]
    [InlineData("Dubai", "Hirmas")]
    public async Task ManualTicket_ForLeasing_GetsSabeelOrHirmas_AndPersistsIt(string location, string company)
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, location), callerRoles: [Roles.CsAgent]);

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Equal(company, result.Response!.Company);
        Assert.Equal(location, result.Response.LeasingLocation);
        Assert.Equal(location == "Sharjah" ? TicketCompany.Sabeel : TicketCompany.Hermas, Assert.Single(f.Tickets.All).Company);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ManualTicket_ForLeasing_WithoutALocation_IsRefused_AndNothingIsCreated(string? location)
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, location), callerRoles: [Roles.CsAgent]);

        Assert.Equal(TicketCreationOutcome.LeasingLocationRequired, result.Outcome);
        Assert.Empty(f.Tickets.All);
        Assert.Null((await f.Intakes.GetByIdAsync(intake))!.LinkedTicketId);
    }

    [Fact]
    public async Task ApiTicket_ForLeasing_WithAnInvalidLocation_IsRefused()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, "Abu Dhabi"));

        Assert.Equal(TicketCreationOutcome.LeasingLocationInvalid, result.Outcome);
        Assert.Empty(f.Tickets.All);
    }

    [Fact]
    public async Task LeasingLocation_ForANonLeasingDepartment_IsRefusedForPeople()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("CS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, "Dubai"), callerRoles: [Roles.CsAgent]);

        Assert.Equal(TicketCreationOutcome.LeasingLocationNotApplicable, result.Outcome);
        Assert.Empty(f.Tickets.All);
    }

    [Fact]
    public async Task GenesysTicket_ForLeasing_WithALocation_GetsTheCompany()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, "Sharjah", new GenesysInteractionContextDto("conv-1")));

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Equal("Sabeel", result.Response!.Company);
    }

    [Fact]
    public async Task GenesysTicket_ForLeasing_WithoutALocation_IsStillCreated_Unclassified_UntilConfirmed()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, null, new GenesysInteractionContextDto("conv-2")));

        // Automated intake never loses a ticket for a missing location: it is created with no company and waits for an authorized person.
        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Null(result.Response!.Company);
        Assert.Null(Assert.Single(f.Tickets.All).Company);
    }

    [Fact]
    public async Task GenesysTicket_ForLeasing_WithAnUnknownLocation_IsCreatedWithoutACompany_NotAWrongOne()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId, "Ajman", new GenesysInteractionContextDto("conv-3")));

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Null(result.Response!.Company);
    }

    [Fact]
    public async Task QueueingIntegrationTicket_ForLeasing_WithoutALocation_IsCreatedWithoutACompany()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("LCS");
        var request = Request(intake, categoryId) with { ExternalOrigin = new ExternalTicketOriginDto("QueueingSystem", "ext-1", "A001") };

        var result = await f.Service.CreateAsync(agent, request);

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Null(result.Response!.Company);
    }

    [Fact]
    public async Task Ticket_FromADepartmentWithNoCompany_StaysUnclassified()
    {
        var (f, categoryId, intake, agent) = await ArrangeAsync("REG");

        var result = await f.Service.CreateAsync(agent, Request(intake, categoryId), callerRoles: [Roles.CsAgent]);

        Assert.Equal(TicketCreationOutcome.Success, result.Outcome);
        Assert.Null(result.Response!.Company);
    }
}
