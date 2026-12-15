using Microsoft.Extensions.Options;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.IdentityAndAccess.Services;
using TigerCS.Application.Modules.QueueingIntegration;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Domain.Modules.WorkflowConfiguration;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;
using TigerCS.Tests.CustomerVerification.Fakes;
using TigerCS.Tests.IdentityAndAccess.Fakes;
using TigerCS.Tests.Administration.Services;
using TigerCS.Tests.Ticketing.Fakes;

namespace TigerCS.Tests.Ticketing.Services;

/// <summary>
/// A service / integration account - the Queueing System's own account, the Genesys integration account, the Collections integration accounts - authenticates
/// and writes through the integration APIs but is NEVER a ticket owner. Production ticket TG-CS-20261214-0009 sat 18 hours on the "Queueing System" account
/// (no mailbox, nobody reading it). These tests pin every assignment path - automatic, round robin, rule, fallback, manual assign, reassign, transfer - and
/// every assignee list, and prove the protection is in the backend (not only the UI) and does not change how the integrations authenticate or act.
/// </summary>
public class ServiceAccountAssignmentExclusionTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Manager = [Roles.CsManager];

    // The three kinds of service account, deliberately configured the way production may be: the Queueing account is NOT listed under
    // Authorization:ServiceIdentity:EmployeeIds (only QueueingIntegration:ServiceAccountEmployeeId names it); Genesys is listed there; the Collections
    // integration account is listed under Collections:Authorization:IntegrationEmployeeIds.
    private static readonly Guid QueueingAccount = Guid.NewGuid();
    private static readonly Guid GenesysAccount = Guid.NewGuid();
    private static readonly Guid CollectionsIntegrationAccount = Guid.NewGuid();

    public static TheoryData<string> ServiceAccounts => new() { "queueing", "genesys", "collections" };

    private static Guid Account(string kind) => kind switch
    {
        "queueing" => QueueingAccount,
        "genesys" => GenesysAccount,
        _ => CollectionsIntegrationAccount
    };

    private static ServiceIdentityRegistry Registry() => new(
        Options.Create(new ServiceIdentityOptions { EmployeeIds = [GenesysAccount] }),
        Options.Create(new CollectionsOptions { Authorization = new CollectionsAuthorizationOptions { IntegrationEmployeeIds = [CollectionsIntegrationAccount] } }),
        Options.Create(new QueueingIntegrationOptions { ServiceAccountEmployeeId = QueueingAccount }));

    // ---- the registry --------------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public void Registry_ExcludesEveryConfiguredServiceAccount_AndNoPerson(string kind)
    {
        var registry = Registry();

        Assert.True(registry.IsAssignmentExcluded(Account(kind)));
        Assert.False(registry.IsAssignmentExcluded(Guid.NewGuid()));
        Assert.False(registry.IsAssignmentExcluded(Guid.Empty));
    }

    [Fact]
    public void Registry_TheQueueingAccountIsExcludedFromAssignment_WithoutBecomingAConfinedServiceIdentity()
    {
        var registry = Registry();

        // Assignment exclusion is new; everything the Queueing account already did (its confinement, visibility and audit attribution are keyed on
        // IsServiceIdentity) is untouched.
        Assert.True(registry.IsAssignmentExcluded(QueueingAccount));
        Assert.False(registry.IsServiceIdentity(QueueingAccount));
        Assert.DoesNotContain(QueueingAccount, registry.ServiceIdentityIds);
        Assert.True(registry.IsServiceIdentity(GenesysAccount));
        Assert.True(registry.IsServiceIdentity(CollectionsIntegrationAccount));
    }

    [Fact]
    public void Registry_WithoutAQueueingAccountConfigured_BehavesAsBefore()
    {
        var registry = new ServiceIdentityRegistry(
            Options.Create(new ServiceIdentityOptions { EmployeeIds = [GenesysAccount] }),
            Options.Create(new CollectionsOptions()),
            Options.Create(new QueueingIntegrationOptions()));

        Assert.True(registry.IsAssignmentExcluded(GenesysAccount));
        Assert.False(registry.IsAssignmentExcluded(QueueingAccount));
        Assert.False(registry.IsAssignmentExcluded(Guid.Empty));
    }

    // ---- manual assign / reassign / transfer (the backend, whoever calls) ----------------------------------------------------------

    private sealed record Manual(
        TicketAssignmentAppService Service,
        FakeTicketRepository Tickets,
        FakeTicketAssignmentRepository Assignments,
        FakeUserDepartmentAssignmentRepository Members,
        FakeDepartmentRepository Departments,
        FakeAuditEntryWriter Audit,
        FakeTicketingUnitOfWork UnitOfWork,
        FakeTicketWorkflowEventRepository Events);

    private static Manual CreateManual()
    {
        var tickets = new FakeTicketRepository();
        var assignments = new FakeTicketAssignmentRepository();
        var members = new FakeUserDepartmentAssignmentRepository();
        var departments = new FakeDepartmentRepository();
        var audit = new FakeAuditEntryWriter();
        var unitOfWork = new FakeTicketingUnitOfWork();
        var settings = new FakeDepartmentWorkflowSettingsRepository();
        var events = new FakeTicketWorkflowEventRepository();
        var registry = Registry();
        var auto = new TicketAutoAssignmentService(
            new FakeRequestTypeAssignmentRuleRepository(), settings, members, assignments, audit, serviceIdentities: registry);
        var service = new TicketAssignmentAppService(
            tickets, assignments, members, departments, unitOfWork, audit, TimeProvider.System, settings, auto, events, serviceIdentities: registry);
        return new Manual(service, tickets, assignments, members, departments, audit, unitOfWork, events);
    }

    private static async Task<Ticket> SeedTicketAsync(Manual f, Guid? owner, int departmentId = 2)
    {
        var ticket = Ticket.CreateVerified(
            "TG-CS-20261214-0009", departmentId, unitReferenceId: 10, contactReferenceId: 20,
            categoryId: 5, priorityId: (byte)PriorityLevel.High, "Customer waiting", DateTime.UtcNow);
        await f.Tickets.AddAsync(ticket);
        if (owner is { } o)
        {
            ticket.AssignTo(o);
        }

        return ticket;
    }

    private static void Member(Manual f, Guid employee, int departmentId) =>
        f.Members.Assignments.Add(new UserDepartmentAssignment(employee, departmentId, true, DateTime.UtcNow, null));

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task ManualAssign_ToAServiceAccount_IsRefused_EvenWhenItIsADepartmentMember_AndNothingIsWritten(string kind)
    {
        var f = CreateManual();
        var service = Account(kind);
        var ticket = await SeedTicketAsync(f, owner: null);
        Member(f, service, 2);   // a department member: before this fix the membership check alone let it through

        var result = await f.Service.AssignAsync(Guid.NewGuid(), Manager, ticket.TicketId, new AssignTicketRequestDto(service, []));

        Assert.Equal(TicketMutationOutcome.EmployeeNotAssignable, result.Outcome);
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.Empty(f.Assignments.Added);
        Assert.DoesNotContain(f.Audit.Entries, e => e.Action == "Assign");
        Assert.Equal(0, f.UnitOfWork.SaveChangesCallCount);
    }

    [Fact]
    public async Task ManualAssign_ToARealColleague_StillWorks()
    {
        var f = CreateManual();
        var colleague = Guid.NewGuid();
        var ticket = await SeedTicketAsync(f, owner: null);
        Member(f, colleague, 2);
        Member(f, QueueingAccount, 2);

        var result = await f.Service.AssignAsync(Guid.NewGuid(), Manager, ticket.TicketId, new AssignTicketRequestDto(colleague, []));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(colleague, ticket.CurrentOwnerEmployeeId);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task Reassign_ASameDepartmentTicket_ToAServiceAccount_IsRefused_AndTheOwnerStays(string kind)
    {
        var f = CreateManual();
        var me = Guid.NewGuid();
        var service = Account(kind);
        var ticket = await SeedTicketAsync(f, owner: me);
        Member(f, me, 2);
        Member(f, service, 2);

        var result = await f.Service.ReassignAsync(me, [Roles.DepartmentEmployee], ticket.TicketId, new ReassignTicketRequestDto(2, [], service, "Hand over"));

        Assert.Equal(TicketMutationOutcome.EmployeeNotAssignable, result.Outcome);
        Assert.Equal(me, ticket.CurrentOwnerEmployeeId);
        Assert.Empty(f.Assignments.Added);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task Reassign_ToAnotherDepartment_NamingAServiceAccount_IsRefused_BeforeTheTransferMovesAnything(string kind)
    {
        var f = CreateManual();
        var me = Guid.NewGuid();
        var service = Account(kind);
        var ticket = await SeedTicketAsync(f, owner: me);
        Member(f, me, 2);
        var target = f.Departments.AddDepartment("Customer Service", "CS");
        Member(f, service, target.DepartmentId);

        var result = await f.Service.ReassignAsync(
            me, [Roles.DepartmentEmployee], ticket.TicketId, new ReassignTicketRequestDto(target.DepartmentId, [], service, "Wrong department"));

        Assert.Equal(TicketMutationOutcome.EmployeeNotAssignable, result.Outcome);
        Assert.Equal(2, ticket.CurrentDepartmentId);
        Assert.Equal(me, ticket.CurrentOwnerEmployeeId);
        Assert.DoesNotContain(f.Audit.Entries, e => e.Action is "Transfer" or "Assign");
        Assert.Empty(f.Events.All);
        Assert.Equal(0, f.UnitOfWork.SaveChangesCallCount);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task Transfer_WithAnExplicitServiceAccountAssignee_IsRefused_AndTheTicketDoesNotMove(string kind)
    {
        var f = CreateManual();
        var service = Account(kind);
        var ticket = await SeedTicketAsync(f, owner: Guid.NewGuid());
        var target = f.Departments.AddDepartment("Customer Service", "CS");
        Member(f, service, target.DepartmentId);

        var result = await f.Service.TransferAsync(
            Guid.NewGuid(), Manager, ticket.TicketId,
            new TransferTicketRequestDto(target.DepartmentId, "Needs Customer Service", [], service, TicketTransferReason.Other));

        Assert.Equal(TicketMutationOutcome.EmployeeNotAssignable, result.Outcome);
        Assert.Equal(2, ticket.CurrentDepartmentId);
        Assert.Empty(f.Assignments.Added);
        Assert.DoesNotContain(f.Audit.Entries, e => e.Action == "Transfer");
    }

    [Fact]
    public async Task Transfer_WithARealColleagueAssignee_StillWorks_EvenWhenAServiceAccountSharesTheDepartment()
    {
        var f = CreateManual();
        var colleague = Guid.NewGuid();
        var ticket = await SeedTicketAsync(f, owner: Guid.NewGuid());
        var target = f.Departments.AddDepartment("Customer Service", "CS");
        Member(f, colleague, target.DepartmentId);
        Member(f, QueueingAccount, target.DepartmentId);

        var result = await f.Service.TransferAsync(
            Guid.NewGuid(), Manager, ticket.TicketId,
            new TransferTicketRequestDto(target.DepartmentId, "Needs Customer Service", [], colleague, TicketTransferReason.Other));

        Assert.Equal(TicketMutationOutcome.Success, result.Outcome);
        Assert.Equal(target.DepartmentId, ticket.CurrentDepartmentId);
        Assert.Equal(colleague, ticket.CurrentOwnerEmployeeId);
    }

    // ---- automatic assignment, round robin, rules, fallback, self-assign -----------------------------------------------------------

    private sealed record Auto(
        TicketAutoAssignmentService Service,
        FakeRequestTypeAssignmentRuleRepository Rules,
        FakeUserDepartmentAssignmentRepository Members,
        FakeTicketAssignmentRepository Assignments,
        FakeDepartmentRepository Departments,
        FakeAuditEntryWriter Audit,
        FakeUserAccountManager Accounts);

    private static Auto CreateAuto()
    {
        var rules = new FakeRequestTypeAssignmentRuleRepository();
        var members = new FakeUserDepartmentAssignmentRepository();
        var assignments = new FakeTicketAssignmentRepository();
        var audit = new FakeAuditEntryWriter();
        var departments = new FakeDepartmentRepository();
        var accounts = new FakeUserAccountManager();
        var service = new TicketAutoAssignmentService(
            rules, new FakeDepartmentWorkflowSettingsRepository(), members, assignments, audit, new FakeAssignmentRotationRepository(), departments, accounts, accounts, Registry());
        return new Auto(service, rules, members, assignments, departments, audit, accounts);
    }

    private static Guid AddMember(Auto f, int departmentId, string role, Guid? id = null)
    {
        var employee = id ?? Guid.NewGuid();
        f.Members.Assignments.Add(new UserDepartmentAssignment(employee, departmentId, isPrimary: true, Now, assignedByEmployeeId: null));
        f.Accounts.Add(employee, employee.ToString("N"), role);
        return employee;
    }

    private static Ticket NewTicket(int n, int departmentId) =>
        Ticket.CreateUnverified($"TG-CS-20261215-{n:D4}", departmentId, categoryId: 5, (byte)PriorityLevel.Medium, "Payment", Now);

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task SharedCsAgentRotation_NeverDealsATicketToAServiceAccount_AndFallbackLeavesItUnassignedWhenItIsAlone(string kind)
    {
        var f = CreateAuto();
        var callCenter = f.Departments.AddDepartment("Call Center", "CC");
        AddMember(f, callCenter.DepartmentId, Roles.CsAgent, Account(kind));   // a CS Agent by permission set, exactly like production's account

        var ticket = NewTicket(1, callCenter.DepartmentId);
        var result = await f.Service.ApplyCategoryRoutingAsync(ticket, new AutoAssignmentResult(AutoAssignmentOutcome.NoRequestType), Now, Guid.NewGuid());

        Assert.Equal(AutoAssignmentOutcome.NoEligibleEmployee, result.Outcome);
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.DoesNotContain(f.Assignments.Added, a => a.AssignedEmployeeId == Account(kind));
    }

    [Fact]
    public async Task SharedCsAgentRotation_WithAServiceAccountAndAnAgent_OnlyEverPicksTheAgent()
    {
        var f = CreateAuto();
        var callCenter = f.Departments.AddDepartment("Call Center", "CC");
        AddMember(f, callCenter.DepartmentId, Roles.CsAgent, QueueingAccount);
        AddMember(f, callCenter.DepartmentId, Roles.CsAgent, GenesysAccount);
        AddMember(f, callCenter.DepartmentId, Roles.CsAgent, CollectionsIntegrationAccount);
        var agent = AddMember(f, callCenter.DepartmentId, Roles.CsAgent);

        for (var n = 1; n <= 8; n++)
        {
            var ticket = NewTicket(n, callCenter.DepartmentId);
            var result = await f.Service.ApplyCategoryRoutingAsync(ticket, new AutoAssignmentResult(AutoAssignmentOutcome.NoRequestType), Now, Guid.NewGuid());
            Assert.Equal(AutoAssignmentOutcome.AssignedRoundRobin, result.Outcome);
            Assert.Equal(agent, ticket.CurrentOwnerEmployeeId);
        }
    }

    [Fact]
    public async Task TransferRoundRobin_IntoACustomerServiceDepartment_SkipsEveryServiceAccount()
    {
        // The production path: a ticket is transferred into Customer Service and the destination department's round robin deals it.
        var f = CreateAuto();
        f.Departments.AddDepartment("Call Center", "CC");
        var customerService = f.Departments.AddDepartment("Customer Service", "CS");
        AddMember(f, customerService.DepartmentId, Roles.CsAgent, QueueingAccount);
        var agent = AddMember(f, customerService.DepartmentId, Roles.CsAgent);

        for (var n = 1; n <= 5; n++)
        {
            var ticket = NewTicket(n, customerService.DepartmentId);
            var result = await f.Service.AssignDepartmentRoundRobinAsync(ticket, AutoAssignmentTrigger.DepartmentTransfer, Now, Guid.NewGuid());
            Assert.Equal(AutoAssignmentOutcome.AssignedRoundRobin, result.Outcome);
            Assert.Equal(agent, ticket.CurrentOwnerEmployeeId);
        }
    }

    [Fact]
    public async Task TransferRoundRobin_WhenOnlyAServiceAccountIsInTheDepartment_LeavesTheTicketInTheQueue()
    {
        var f = CreateAuto();
        f.Departments.AddDepartment("Call Center", "CC");
        var customerService = f.Departments.AddDepartment("Customer Service", "CS");
        AddMember(f, customerService.DepartmentId, Roles.CsAgent, QueueingAccount);

        var ticket = NewTicket(1, customerService.DepartmentId);
        var result = await f.Service.AssignDepartmentRoundRobinAsync(ticket, AutoAssignmentTrigger.DepartmentTransfer, Now, Guid.NewGuid());

        Assert.Equal(AutoAssignmentOutcome.NoEligibleEmployee, result.Outcome);
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.Empty(f.Assignments.Added);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task SpecificEmployeeRule_NamingAServiceAccount_DegradesToTheQueue_AndNeverAssigns(string kind)
    {
        var f = CreateAuto();
        var department = f.Departments.AddDepartment("Customer Service", "CS");
        AddMember(f, department.DepartmentId, Roles.CsAgent, Account(kind));
        f.Rules.Add(RequestTypeAssignmentRule.ForSpecificEmployee(10, Account(kind)));
        var ticket = NewTicket(1, department.DepartmentId);
        ticket.ClassifyRequestType(10);

        var result = await f.Service.ApplyAsync(ticket, Now, Guid.NewGuid());

        Assert.Equal(AutoAssignmentOutcome.ConfiguredAssigneeNotInDepartment, result.Outcome);
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.Empty(f.Assignments.Added);
    }

    [Fact]
    public async Task SpecificEmployeeRule_NamingARealEmployee_StillAssigns()
    {
        var f = CreateAuto();
        var department = f.Departments.AddDepartment("Customer Service", "CS");
        var employee = AddMember(f, department.DepartmentId, Roles.CsAgent);
        AddMember(f, department.DepartmentId, Roles.CsAgent, QueueingAccount);
        f.Rules.Add(RequestTypeAssignmentRule.ForSpecificEmployee(10, employee));
        var ticket = NewTicket(1, department.DepartmentId);
        ticket.ClassifyRequestType(10);

        var result = await f.Service.ApplyAsync(ticket, Now, Guid.NewGuid());

        Assert.Equal(AutoAssignmentOutcome.AssignedToPrimary, result.Outcome);
        Assert.Equal(employee, ticket.CurrentOwnerEmployeeId);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task SelfAssignAtCreation_IsNeverAppliedToAServiceAccountCreator(string kind)
    {
        // An integration account that creates a ticket through the API (Genesys, Queueing) never becomes its owner.
        var f = CreateAuto();
        var department = f.Departments.AddDepartment("Customer Service", "CS");
        AddMember(f, department.DepartmentId, Roles.CsAgent, Account(kind));
        var ticket = NewTicket(1, department.DepartmentId);

        var assigned = await f.Service.TrySelfAssignAsync(ticket, Account(kind), AutoAssignmentOutcome.NoRuleConfigured, Now, Guid.NewGuid());

        Assert.False(assigned);
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.Empty(f.Assignments.Added);
    }

    [Fact]
    public async Task SelfAssignAtCreation_StillWorksForAPersonWhoCreatedTheTicket()
    {
        var f = CreateAuto();
        var department = f.Departments.AddDepartment("Customer Service", "CS");
        var person = AddMember(f, department.DepartmentId, Roles.CsAgent);
        var ticket = NewTicket(1, department.DepartmentId);

        Assert.True(await f.Service.TrySelfAssignAsync(ticket, person, AutoAssignmentOutcome.NoRuleConfigured, Now, Guid.NewGuid()));
        Assert.Equal(person, ticket.CurrentOwnerEmployeeId);
    }

    [Theory]
    [MemberData(nameof(ServiceAccounts))]
    public async Task AnsweringAgentAndOriginalAgentPaths_RejectAServiceAccount(string kind)
    {
        // Restore-previous-agent, return-to-original-agent, confirmed handler, answering agent and last-offered agent all gate on this one check.
        var f = CreateAuto();
        var callCenter = f.Departments.AddDepartment("Call Center", "CC");
        AddMember(f, callCenter.DepartmentId, Roles.CsAgent, Account(kind));

        Assert.Equal(AnsweringAgentIssue.ServiceAccount, await f.Service.CheckAnsweringAgentAsync(Account(kind), callCenter.DepartmentId));
    }

    // ---- assignee lists (the UI dropdowns) -----------------------------------------------------------------------------------------

    private static UserDepartmentAssignment Membership(Guid id, string name, int departmentId, string departmentName)
    {
        var assignment = new UserDepartmentAssignment(id, departmentId, isPrimary: true, DateTime.UtcNow, null);
        typeof(UserDepartmentAssignment).GetProperty(nameof(UserDepartmentAssignment.Employee))!.SetValue(assignment, new Employee(id, name, false, DateTime.UtcNow));
        typeof(UserDepartmentAssignment).GetProperty(nameof(UserDepartmentAssignment.Department))!.SetValue(assignment, new Department(departmentName, departmentName[..2].ToUpperInvariant()));
        return assignment;
    }

    [Fact]
    public async Task AssigneeDirectory_NeverListsAServiceAccount()
    {
        var members = new FakeUserDepartmentAssignmentRepository();
        var person = Guid.NewGuid();
        members.Assignments.Add(Membership(person, "Mohammad Al Kazzaz", 1, "Customer Service"));
        members.Assignments.Add(Membership(QueueingAccount, "Queueing System", 1, "Customer Service"));
        members.Assignments.Add(Membership(GenesysAccount, "Genesys Integration", 1, "Customer Service"));
        members.Assignments.Add(Membership(CollectionsIntegrationAccount, "Collections Integration", 1, "Customer Service"));
        var service = new AssignableUserAppService(members, new FakeUserRoleReader(), Registry());

        var result = await service.ListAsync();

        Assert.Equal(person, Assert.Single(result).EmployeeId);
    }

    [Fact]
    public async Task DepartmentRoster_ForAnAssignmentDropdown_OmitsServiceAccounts_ButTheDefaultRosterStillResolvesNames()
    {
        var departments = new FakeDepartmentRepository();
        var department = departments.AddDepartment("Customer Service", "CS");
        var members = new FakeUserDepartmentAssignmentRepository();
        var person = Guid.NewGuid();
        members.Assignments.Add(Membership(person, "Mohammad Al Kazzaz", department.DepartmentId, "Customer Service"));
        members.Assignments.Add(Membership(QueueingAccount, "Queueing System", department.DepartmentId, "Customer Service"));
        var service = new DepartmentUserAppService(departments, members, new FakeUserRoleReader(), Registry());

        var dropdown = await service.ListAsync(department.DepartmentId, activeOnly: true, page: 1, pageSize: 100, assignableOnly: true);
        var roster = await service.ListAsync(department.DepartmentId, activeOnly: true, page: 1, pageSize: 100);

        Assert.Equal(person, Assert.Single(dropdown!.Items).EmployeeId);
        Assert.Equal(1, dropdown.TotalCount);
        // The full roster still includes the account, so a past owner's name (for example on ticket TG-CS-20261214-0009's history) keeps resolving.
        Assert.Contains(roster!.Items, u => u.EmployeeId == QueueingAccount);
    }
}
