using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// Awaiting Human Agent work and CS Agents. The former exception (a CS Agent sees and claims <b>waiting, unclaimed</b> work of their own
/// departments) is RETIRED, as self-claim of tickets was in PR #306: a restricted CS Agent works only what is assigned to them. Unassigned
/// work is assigned by a CS Manager / Supervisor, or accepted by one; the exclusive-claim mechanics are unchanged for them.
/// </summary>
public class AwaitingHumanAgentClaimTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private static readonly string[] Agent = [Roles.CsAgent];

    private static void Member(GenesysServiceFixture f, Guid employee, int departmentId) =>
        f.DepartmentAssignments.Assignments.Add(new UserDepartmentAssignment(employee, departmentId, true, DateTime.UtcNow, null));

    /// <summary>A website chat in <paramref name="departmentId"/> that ended with nobody having taken it.</summary>
    private static async Task<(long TicketId, long HandoffId)> WaitingAsync(GenesysServiceFixture f, int departmentId, string conversation)
    {
        var created = await f.Ingestion.IngestAsync(
            ServiceAccount,
            new GenesysInquiryDto(conversation, GenesysChannel.WebsiteChat, CustomerPhone: "+971500000001", CustomerName: "Ahmed Ali", DepartmentId: departmentId));
        await f.TicketUpdate.UpdateAsync(
            ServiceAccount, created.Ticket!.TicketId,
            new GenesysTicketUpdateDto(conversation, Handoff: new GenesysHandoffUpdateDto(Required: true, Trigger: "AiEscalated", Reason: "Needs a person")));
        var handoff = f.Handoffs.All.Single(h => h.TicketId == created.Ticket.TicketId);
        return (created.Ticket.TicketId, handoff.TicketAgentHandoffId);
    }

    private static async Task<long[]> ListedAsync(GenesysServiceFixture f, Guid caller, params string[] roles) =>
        [.. (await f.StrictPendingWork.ListAsync(caller, roles, new AgentHandoffListRequestDto())).Items.Select(i => i.TicketAgentHandoffId).Order()];

    [Fact]
    public async Task AnAgent_DoesNotSeeUnassignedWaitingWork_OfAnyDepartment_ASupervisorStillDoes()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var (fm, _) = f.SeedGenesysDepartment("Facilities", "FM");
        var agent = Guid.NewGuid();
        Member(f, agent, cs.DepartmentId);
        var (_, inMine) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");
        var (_, elsewhere) = await WaitingAsync(f, fm.DepartmentId, "conv-fm");

        Assert.Empty(await ListedAsync(f, agent, Roles.CsAgent));
        Assert.Equal([inMine, elsewhere], await ListedAsync(f, Guid.NewGuid(), Roles.CsSupervisor)); // a supervisor still sees all
    }

    [Fact]
    public async Task AnAgentWithNoDepartment_SeesNoWaitingWork()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        Assert.Empty(await ListedAsync(f, Guid.NewGuid(), Roles.CsAgent));
    }

    [Fact]
    public async Task AnAgent_CannotSeeTheWorkItem_OrTheTicketBehindIt()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var agent = Guid.NewGuid();
        Member(f, agent, cs.DepartmentId);
        var (ticketId, _) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        Assert.Empty(await ListedAsync(f, agent, Roles.CsAgent));
        Assert.Equal(TicketQueryOutcome.Forbidden, (await f.StrictTicketQuery.GetDetailAsync(agent, Agent, ticketId)).Outcome);
        Assert.Equal(TicketQueryOutcome.Forbidden, (await f.StrictTicketQuery.GetLifecycleHistoryAsync(agent, Agent, ticketId)).Outcome);
        Assert.Empty((await f.StrictTicketQuery.GetQueueAsync(
            agent, Agent, new TicketListRequestDto(null, null, null, null, null, null, null, null, null, 1, 50))).Items);
    }

    [Fact]
    public async Task AnAgentCannotClaimUnassignedWork_ButAcceptsWorkAssignedToThem_AndThenTheTicketIsTheirs()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var agent = Guid.NewGuid();
        Member(f, agent, cs.DepartmentId);
        var (ticketId, handoffId) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        Assert.Equal(AgentHandoffOutcome.Forbidden, (await f.StrictPendingWork.AcceptAsync(agent, Agent, handoffId)).Outcome);
        Assert.Null(f.Tickets.All.Single(t => t.TicketId == ticketId).CurrentOwnerEmployeeId);

        f.Handoffs.All.Single().AssignTo(agent, null, DateTime.UtcNow);   // the work is assigned to them
        var accepted = await f.StrictPendingWork.AcceptAsync(agent, Agent, handoffId);

        Assert.Equal(AgentHandoffOutcome.Success, accepted.Outcome);
        Assert.Equal("InProgress", accepted.Handoff!.Status);
        Assert.Equal(agent, accepted.Handoff.AssignedEmployeeId);
        var ticket = f.Tickets.All.Single(t => t.TicketId == ticketId);
        Assert.Equal(agent, ticket.CurrentOwnerEmployeeId);
        Assert.Equal(TicketStatus.InProgress, ticket.TicketStatus);
        Assert.Equal(TicketQueryOutcome.Success, (await f.StrictTicketQuery.GetDetailAsync(agent, Agent, ticketId)).Outcome);
        Assert.Equal([handoffId], await ListedAsync(f, agent, Roles.CsAgent));
        var colleague = Guid.NewGuid();
        Member(f, colleague, cs.DepartmentId);
        Assert.Empty(await ListedAsync(f, colleague, Roles.CsAgent));
    }

    [Fact]
    public async Task AnAgentCannotClaimWork_InADepartmentTheyDoNotBelongTo()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var (fm, _) = f.SeedGenesysDepartment("Facilities", "FM");
        var outsider = Guid.NewGuid();
        Member(f, outsider, fm.DepartmentId);
        var (ticketId, handoffId) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        var result = await f.StrictPendingWork.AcceptAsync(outsider, Agent, handoffId);

        Assert.Equal(AgentHandoffOutcome.Forbidden, result.Outcome);
        var handoff = Assert.Single(f.Handoffs.All);
        Assert.Equal(AgentHandoffStatus.WaitingForAgent, handoff.Status);
        Assert.Null(handoff.AssignedEmployeeId);
        Assert.Null(f.Tickets.All.Single(t => t.TicketId == ticketId).CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task ASecondAgent_IsRefusedAnotherEmployeesWork_WithoutBeingToldWho_AndTheFirstClaimIsUnchanged()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Member(f, first, cs.DepartmentId);
        Member(f, second, cs.DepartmentId);
        var (ticketId, handoffId) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");
        f.Handoffs.All.Single().AssignTo(first, null, DateTime.UtcNow);
        Assert.Equal(AgentHandoffOutcome.Success, (await f.StrictPendingWork.AcceptAsync(first, Agent, handoffId)).Outcome);

        var loser = await f.StrictPendingWork.AcceptAsync(second, Agent, handoffId);

        Assert.Equal(AgentHandoffOutcome.Forbidden, loser.Outcome);
        Assert.Null(loser.HolderEmployeeId);
        Assert.Equal(first, f.Tickets.All.Single(t => t.TicketId == ticketId).CurrentOwnerEmployeeId);
        Assert.Equal(first, Assert.Single(f.Handoffs.All).AssignedEmployeeId);

        // A supervisor who may act on the department's work still gets the exclusive-claim answer.
        var supervisor = Guid.NewGuid();
        Member(f, supervisor, cs.DepartmentId);
        var contested = await f.StrictPendingWork.AcceptAsync(supervisor, [Roles.CsSupervisor], handoffId);
        Assert.Equal(AgentHandoffOutcome.AlreadyClaimed, contested.Outcome);
        Assert.Equal(first, contested.HolderEmployeeId);
    }

    [Fact]
    public async Task TheExceptionIsOnlyForClaiming_AnAgentCannotCompleteOrCancelWorkTheyHaveNotClaimed()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var agent = Guid.NewGuid();
        Member(f, agent, cs.DepartmentId);
        var (_, handoffId) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        var cancel = await f.StrictPendingWork.CancelAsync(agent, Agent, handoffId, new CancelAgentHandoffRequestDto("not needed"));
        var complete = await f.StrictPendingWork.CompleteAsync(agent, Agent, handoffId, new CompleteAgentHandoffRequestDto("done"));

        Assert.Equal(AgentHandoffOutcome.Forbidden, cancel.Outcome);
        Assert.Equal(AgentHandoffOutcome.Forbidden, complete.Outcome);
        Assert.Equal(AgentHandoffStatus.WaitingForAgent, Assert.Single(f.Handoffs.All).Status);
    }

    [Fact]
    public async Task ReadOnlyRoles_StillCannotClaim_EvenInTheirDepartment()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var viewer = Guid.NewGuid();
        Member(f, viewer, cs.DepartmentId);
        var (_, handoffId) = await WaitingAsync(f, cs.DepartmentId, "conv-cs");

        Assert.Equal(AgentHandoffOutcome.Forbidden, (await f.StrictPendingWork.AcceptAsync(viewer, [Roles.ReportingUser], handoffId)).Outcome);
    }

    [Fact]
    public async Task AnAgentWithWaitingWorkInTwoDepartments_SeesNeither_AndCannotOpenEitherTicket()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var (fm, _) = f.SeedGenesysDepartment("Facilities", "FM");
        var agent = Guid.NewGuid();
        Member(f, agent, cs.DepartmentId);
        Member(f, agent, fm.DepartmentId);
        var (t1, _) = await WaitingAsync(f, cs.DepartmentId, "conv-1");
        var (t2, _) = await WaitingAsync(f, fm.DepartmentId, "conv-2");

        Assert.Empty(await ListedAsync(f, agent, Roles.CsAgent));
        Assert.Equal(TicketQueryOutcome.Forbidden, (await f.StrictTicketQuery.GetDetailAsync(agent, Agent, t1)).Outcome);
        Assert.Equal(TicketQueryOutcome.Forbidden, (await f.StrictTicketQuery.GetDetailAsync(agent, Agent, t2)).Outcome);
    }

    [Fact]
    public async Task ACreatorOfATicketInAnotherDepartment_CannotClaimCompleteOrCancelItsWork_AndDoesNotSeeItListed()
    {
        var f = new GenesysServiceFixture();
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var (fm, category) = f.SeedGenesysDepartment("Facilities", "FM");
        var creator = Guid.NewGuid();
        Member(f, creator, cs.DepartmentId);   // belongs to Customer Service; the ticket lives in Facilities
        var intake = new IntakeRecord(WellKnownChannels.Phone, "+971500000077", fm.DepartmentId, false, null, null, creator, DateTime.UtcNow);
        await f.IntakeRecords.AddAsync(intake);
        var created = await f.ManualTicketCreation.CreateAsync(
            creator, new CreateTicketRequestDto(intake.IntakeRecordId, null, null, category.CategoryId, (byte)PriorityLevel.High, "Lift out of service"),
            callerRoles: Agent);
        var ticketId = created.Response!.TicketId;
        var interaction = Assert.Single(f.Interactions.All, i => i.TicketId == ticketId);
        var handoff = new TicketAgentHandoff(
            ticketId, interaction.TicketInteractionId, fm.DepartmentId, WellKnownChannels.Phone, DateTime.UtcNow, DateTime.UtcNow);
        await f.Handoffs.AddAsync(handoff);

        Assert.Equal(creator, f.Tickets.All.Single(t => t.TicketId == ticketId).CreatedByEmployeeId);
        // Creating a ticket grants a CS Agent nothing (it used to leave them read-only access): not the ticket, and not its work.
        Assert.Equal(TicketQueryOutcome.Forbidden, (await f.StrictTicketQuery.GetDetailAsync(creator, Agent, ticketId)).Outcome);
        Assert.Empty(await ListedAsync(f, creator, Roles.CsAgent));
        Assert.Equal(AgentHandoffOutcome.Forbidden, (await f.StrictPendingWork.AcceptAsync(creator, Agent, handoff.TicketAgentHandoffId)).Outcome);
        Assert.Equal(AgentHandoffOutcome.Forbidden, (await f.StrictPendingWork.CompleteAsync(
            creator, Agent, handoff.TicketAgentHandoffId, new CompleteAgentHandoffRequestDto("done"))).Outcome);
        Assert.Equal(AgentHandoffOutcome.Forbidden, (await f.StrictPendingWork.CancelAsync(
            creator, Agent, handoff.TicketAgentHandoffId, new CancelAgentHandoffRequestDto("not needed"))).Outcome);
        Assert.Equal(AgentHandoffStatus.WaitingForAgent, handoff.Status);
        Assert.Null(handoff.AssignedEmployeeId);
    }
}
