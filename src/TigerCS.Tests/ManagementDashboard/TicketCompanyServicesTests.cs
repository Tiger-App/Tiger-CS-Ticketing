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
/// The two places a ticket without a company is given one after creation: the authorized "Set Leasing Location" action (which is also how a historical Leasing
/// ticket is classified) and Classify (which must not complete a Leasing classification without a location). A company already assigned never moves.
/// </summary>
public class TicketCompanyServicesTests
{
    private static readonly DateTime Now = new(2026, 9, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] RowVersion = [1, 2, 3, 4, 5, 6, 7, 8];

    private sealed record Fixture(
        TicketCompanyAppService Company, TicketClassificationAppService Classification, FakeTicketRepository Tickets, FakeDepartmentRepository Departments,
        FakeCategoryRepository Categories, FakeUserDepartmentAssignmentRepository Assignments, FakeAuditEntryWriter Audit);

    private static Fixture Create()
    {
        var tickets = new FakeTicketRepository();
        var departments = new FakeDepartmentRepository();
        var categories = new FakeCategoryRepository();
        var assignments = new FakeUserDepartmentAssignmentRepository { EveryUserIsResponsible = true };
        var statusHistory = new FakeTicketStatusHistoryRepository();
        var audit = new FakeAuditEntryWriter();
        var unitOfWork = new FakeTicketingUnitOfWork();
        var sla = new SlaServiceFixture(tickets, statusHistory: statusHistory, audit: audit, unitOfWork: unitOfWork);

        var company = new TicketCompanyAppService(tickets, departments, assignments, unitOfWork, audit);
        var classification = new TicketClassificationAppService(
            tickets, categories, new FakePriorityRepository(), new FakeRequestTypeRepository(), new FakeWorkflowTemplateRepository(), assignments,
            statusHistory, unitOfWork, audit, sla.DueDates, new FakeTimeProvider(Now), handlerRepository: FakeTicketInteractionHandlerRepository.Permissive(),
            departmentRepository: departments);
        return new Fixture(company, classification, tickets, departments, categories, assignments, audit);
    }

    private static async Task<Ticket> SeedAsync(Fixture f, int departmentId, TicketCompany? company = null, bool unclassified = false)
    {
        var ticket = unclassified
            ? Ticket.CreateUnclassified("TG-X-1", departmentId, "request", Now.AddHours(-1))
            : Ticket.CreateUnverified("TG-X-1", departmentId, 1, (byte)PriorityLevel.Medium, "request", Now.AddHours(-1));
        if (company is { } c)
        {
            ticket.SetCompanyIfUnset(c);
        }

        await f.Tickets.AddAsync(ticket);
        ticket.AssignTo(Guid.NewGuid());
        return ticket;
    }

    // ---- Set Leasing Location (the manual option, and the route for historical Leasing tickets) ----

    [Theory]
    [InlineData("Sharjah", TicketCompany.Sabeel)]
    [InlineData("Dubai", TicketCompany.Hermas)]
    public async Task HistoricalLeasingTicket_StaysUnclassified_UntilAnAuthorizedPersonConfirmsTheLocation(string location, TicketCompany expected)
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var ticket = await SeedAsync(f, lcs.DepartmentId);
        Assert.Null(ticket.Company);

        var result = await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], ticket.TicketId, new SetLeasingLocationRequestDto(location, RowVersion));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(expected, ticket.Company);
        Assert.Contains(f.Audit.Written, w => w.Action == "SetLeasingLocation" && w.EntityId == ticket.TicketId.ToString());
    }

    [Theory]
    [InlineData("CS Supervisor")]
    [InlineData("General Manager")]
    [InlineData("System Administrator")]
    public async Task SetLeasingLocation_IsAllowedForTheSupervisoryRoles(string role)
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var ticket = await SeedAsync(f, lcs.DepartmentId);

        var result = await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [role], ticket.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
    }

    [Theory]
    [InlineData("CS Agent")]
    [InlineData("Department Employee")]
    [InlineData("Chairman/CEO")]
    [InlineData("Reporting User")]
    public async Task SetLeasingLocation_IsForbiddenForEveryoneElse(string role)
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var ticket = await SeedAsync(f, lcs.DepartmentId);

        var result = await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [role], ticket.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion));

        Assert.Equal(TicketMutationOutcome.Forbidden, result.Outcome);
        Assert.Null(ticket.Company);
    }

    [Fact]
    public async Task SetLeasingLocation_ADepartmentHead_NeedsToBelongToTheTicketsDepartment()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var ticket = await SeedAsync(f, lcs.DepartmentId);
        var head = Guid.NewGuid();

        var outsider = await f.Company.SetLeasingLocationAsync(head, [Roles.DepartmentHead], ticket.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion));
        Assert.Equal(TicketMutationOutcome.Forbidden, outsider.Outcome);

        f.Assignments.Assignments.Add(new UserDepartmentAssignment(head, lcs.DepartmentId, true, Now.AddDays(-30), null));
        var member = await f.Company.SetLeasingLocationAsync(head, [Roles.DepartmentHead], ticket.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion));
        Assert.Equal(TicketMutationOutcome.Success, member.Outcome);
    }

    [Fact]
    public async Task SetLeasingLocation_RefusesAnInvalidLocation_AClosedTicket_AndANonLeasingTicket()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var cs = f.Departments.AddDepartment("Customer Service", "CS");
        var leasing = await SeedAsync(f, lcs.DepartmentId);
        var tigerProperties = await SeedAsync(f, cs.DepartmentId, TicketCompany.TigerProperties);
        var unmapped = await SeedAsync(f, cs.DepartmentId);

        Assert.Equal(TicketMutationOutcome.LeasingLocationInvalid,
            (await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], leasing.TicketId, new SetLeasingLocationRequestDto("Abu Dhabi", RowVersion))).Outcome);

        // A Tiger Properties ticket is never turned into a Leasing company.
        Assert.Equal(TicketMutationOutcome.CompanyNotApplicable,
            (await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], tigerProperties.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion))).Outcome);
        Assert.Equal(TicketCompany.TigerProperties, tigerProperties.Company);

        // Nor is a ticket that never belonged to Leasing.
        Assert.Equal(TicketMutationOutcome.CompanyNotApplicable,
            (await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], unmapped.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion))).Outcome);
        Assert.Null(unmapped.Company);
    }

    [Fact]
    public async Task SetLeasingLocation_ACorrectionBetweenSabeelAndHirmas_IsAllowed_AndAudited()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var ticket = await SeedAsync(f, lcs.DepartmentId, TicketCompany.Sabeel);

        var result = await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], ticket.TicketId, new SetLeasingLocationRequestDto("Dubai", RowVersion));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(TicketCompany.Hermas, ticket.Company);
        Assert.Contains(f.Audit.Written, w => w.Action == "SetLeasingLocation" && w.EntityId == ticket.TicketId.ToString());
    }

    [Fact]
    public async Task SetLeasingLocation_ALeasingTicketTransferredElsewhere_CanStillBeConfirmed()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var cs = f.Departments.AddDepartment("Customer Service", "CS");
        var ticket = await SeedAsync(f, lcs.DepartmentId);
        ticket.TransferToDepartment(cs.DepartmentId, preserveOwner: true);

        var result = await f.Company.SetLeasingLocationAsync(Guid.NewGuid(), [Roles.CsManager], ticket.TicketId, new SetLeasingLocationRequestDto("Sharjah", RowVersion));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(TicketCompany.Sabeel, ticket.Company);
    }

    // ---- Classify ----

    private static ClassifyTicketRequestDto Classify(int categoryId, string? location = null) =>
        new(categoryId, (byte)PriorityLevel.High, null, RowVersion, LeasingLocation: location);

    [Fact]
    public async Task Classify_ALeasingTicketWithoutACompany_RequiresTheLocation_AndChangesNothing()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var category = f.Categories.Seed(lcs.DepartmentId, "Leasing Inquiry");
        var ticket = await SeedAsync(f, lcs.DepartmentId, unclassified: true);

        var result = await f.Classification.ClassifyAsync(ticket.CurrentOwnerEmployeeId!.Value, [Roles.CsAgent], ticket.TicketId, Classify(category.CategoryId));

        Assert.Equal(TicketMutationOutcome.LeasingLocationRequired, result.Outcome);
        Assert.False(ticket.IsClassified);
        Assert.Null(ticket.Company);
    }

    [Fact]
    public async Task Classify_ALeasingTicketWithALocation_GetsItsCompany()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var category = f.Categories.Seed(lcs.DepartmentId, "Leasing Inquiry");
        var ticket = await SeedAsync(f, lcs.DepartmentId, unclassified: true);

        var result = await f.Classification.ClassifyAsync(ticket.CurrentOwnerEmployeeId!.Value, [Roles.CsAgent], ticket.TicketId, Classify(category.CategoryId, "Dubai"));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(TicketCompany.Hermas, ticket.Company);
    }

    [Fact]
    public async Task Classify_AnInvalidLocation_IsRefused()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var category = f.Categories.Seed(lcs.DepartmentId, "Leasing Inquiry");
        var ticket = await SeedAsync(f, lcs.DepartmentId, unclassified: true);

        var result = await f.Classification.ClassifyAsync(ticket.CurrentOwnerEmployeeId!.Value, [Roles.CsAgent], ticket.TicketId, Classify(category.CategoryId, "Ajman"));

        Assert.Equal(TicketMutationOutcome.LeasingLocationInvalid, result.Outcome);
        Assert.Null(ticket.Company);
    }

    [Fact]
    public async Task Classify_ACustomerServicesTicket_GetsTigerProperties_WithoutALocation()
    {
        var f = Create();
        var cs = f.Departments.AddDepartment("Customer Service", "CS");
        var category = f.Categories.Seed(cs.DepartmentId, "General");
        var ticket = await SeedAsync(f, cs.DepartmentId, unclassified: true);

        var result = await f.Classification.ClassifyAsync(ticket.CurrentOwnerEmployeeId!.Value, [Roles.CsAgent], ticket.TicketId, Classify(category.CategoryId));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(TicketCompany.TigerProperties, ticket.Company);
    }

    [Fact]
    public async Task Classify_NeverChangesACompanyTheTicketAlreadyHas()
    {
        var f = Create();
        var lcs = f.Departments.AddDepartment("Leasing Customer Services", "LCS");
        var category = f.Categories.Seed(lcs.DepartmentId, "Leasing Inquiry");
        var ticket = await SeedAsync(f, lcs.DepartmentId, TicketCompany.Sabeel, unclassified: true);

        // The location sent on classification is ignored once the ticket has a company: only "Set Leasing Location" can correct it.
        var result = await f.Classification.ClassifyAsync(ticket.CurrentOwnerEmployeeId!.Value, [Roles.CsAgent], ticket.TicketId, Classify(category.CategoryId, "Dubai"));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(TicketCompany.Sabeel, ticket.Company);
    }
}
