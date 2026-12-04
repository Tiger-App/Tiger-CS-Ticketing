using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Tests.Ticketing.Dashboard;

/// <summary>
/// The Reviewed Tickets list behind the Dashboard's "Reviewed" count (<c>DashboardAppService.GetReviewedTicketsAsync</c>), proven as SQL on the real
/// repository: the list's total is exactly the dashboard's Reviewed count in every scope / filter / mode, the closure date range is the UAE day,
/// and the caller's role, department and employee-or-manager data scope can never be widened by the request.
/// </summary>
public sealed class DashboardReviewedTicketsTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] Manager = [Roles.CsManager];
    private static readonly string[] Employee = [Roles.DepartmentEmployee];
    private static readonly CustomerNotificationModePolicy TestMode = new("true", "uat@example.test", null, null);
    private static readonly CustomerNotificationModePolicy ProductionMode = CustomerNotificationModePolicy.ProductionDefault();

    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private Task<DashboardOverviewDto> OverviewAsync(Guid caller, string[] roles, DashboardOverviewRequestDto? request = null, CustomerNotificationModePolicy? mode = null)
    {
        using var context = _db.CreateContext();
        return _db.CreateService(context, mode: mode ?? ProductionMode).GetOverviewAsync(caller, roles, request ?? new DashboardOverviewRequestDto());
    }

    private Task<DashboardReviewedTicketsDto> ReviewedAsync(
        Guid caller, string[] roles, DashboardReviewedTicketsRequestDto? request = null, CustomerNotificationModePolicy? mode = null)
    {
        using var context = _db.CreateContext();
        return _db.CreateService(context, mode: mode ?? ProductionMode).GetReviewedTicketsAsync(caller, roles, request ?? new DashboardReviewedTicketsRequestDto());
    }

    /// <summary>The ticket queue exactly as the Reviewed card's own drill-down opens it.</summary>
    private async Task<int> QueueReviewedCountAsync(Guid caller, string[] roles, DateOnly from, DateOnly to, CustomerNotificationModePolicy? mode = null)
    {
        using var context = _db.CreateContext();
        var result = await _db.CreateQueryService(context, mode: mode ?? ProductionMode).GetQueueAsync(
            caller, roles,
            new TicketListRequestDto(null, null, null, nameof(TicketStatus.Closed), null, null, null, null, null, 1, 100,
                ClosureCategory: nameof(TicketClosureCategory.Reviewed), ClosedFrom: from, ClosedTo: to));
        return result.TotalCount;
    }

    private Ticket Closed(
        int departmentId, Guid? assignee = null, DateTime? closedAtUtc = null, int? rating = null, bool testReview = false, string? customerName = null)
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(context, departmentId, owner: assignee, status: TicketStatus.Closed, closedAtUtc: closedAtUtc ?? Now.AddDays(-2), customerName: customerName);
        if (assignee is { } employee)
        {
            _db.AddAssignmentHistory(context, ticket, employee);
        }

        if (rating is { } stars)
        {
            _db.AddReview(context, ticket, isTest: testReview, rating: stars);
        }

        return ticket;
    }

    private Guid Employee_(string name)
    {
        using var context = _db.CreateContext();
        return _db.AddEmployee(context, name);
    }

    // ---------------------------------------------------------------
    // Count consistency: the list's total IS the dashboard count
    // ---------------------------------------------------------------

    [Fact]
    public async Task TotalReviewed_EqualsTheDashboardReviewedCount_TheQueueDrillDown_AndTheAverageScore()
    {
        var alice = Employee_("Alice Employee");
        var bob = Employee_("Bob Employee");
        Closed(_db.CustomerServiceId, alice, rating: 5);
        Closed(_db.CustomerServiceId, alice, rating: 4);
        Closed(_db.CustomerServiceId, alice);                                              // closed, never reviewed
        Closed(_db.CustomerServiceId, alice, closedAtUtc: Now.AddDays(-60), rating: 1);   // reviewed but closed outside the default period
        Closed(_db.CollectionsId, bob, rating: 2);
        Closed(_db.CollectionsId, bob, rating: 3, testReview: true);                      // a Test-mode review is not feedback in production

        foreach (var (caller, roles) in new[] { (Guid.NewGuid(), Manager), (alice, Employee), (bob, Employee) })
        {
            var overview = await OverviewAsync(caller, roles);
            var reviewed = await ReviewedAsync(caller, roles);

            Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.TotalReviewed);
            Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.MatchingCount);
            Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.Items.Count);
            Assert.Equal(overview.Kpis.AverageReviewRating, reviewed.AverageRating);
            Assert.Equal(overview.Kpis.ReviewedTickets, await QueueReviewedCountAsync(caller, roles, overview.Filters.DateFrom, overview.Filters.DateTo));
            Assert.Equal(overview.Filters, reviewed.Filters);
        }

        var manager = await ReviewedAsync(Guid.NewGuid(), Manager);
        Assert.Equal(3, manager.TotalReviewed);
        Assert.Equal(3.7, manager.AverageRating);   // (5 + 4 + 2) / 3
    }

    [Fact]
    public async Task TotalReviewed_FollowsEveryDashboardFilter_ExactlyAsTheCountDoes()
    {
        var alice = Employee_("Alice Employee");
        Closed(_db.CustomerServiceId, alice, rating: 5);
        Closed(_db.CollectionsId, alice, rating: 4);
        Closed(_db.CollectionsId, Employee_("Bob Employee"), rating: 3);
        var manager = Guid.NewGuid();

        foreach (var request in new[]
        {
            new DashboardOverviewRequestDto(),
            new DashboardOverviewRequestDto(DepartmentId: _db.CollectionsId),
            new DashboardOverviewRequestDto(OwnerEmployeeId: alice),
            new DashboardOverviewRequestDto(DepartmentId: _db.CollectionsId, OwnerEmployeeId: alice),
            new DashboardOverviewRequestDto(TicketStatus: nameof(TicketStatus.Open)),   // closure KPIs ignore the status filter, so must the list
        })
        {
            var overview = await OverviewAsync(manager, Manager, request);
            var reviewed = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(
                request.DateFrom, request.DateTo, request.DepartmentId, request.OwnerEmployeeId, request.ChannelId, request.RequestTypeId, request.TicketStatus, request.PriorityId));

            Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.TotalReviewed);
            Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.Items.Count);
        }
    }

    [Fact]
    public async Task TotalReviewed_InTestMode_CountsTestModeReviews_LikeTheDashboard()
    {
        var manager = Guid.NewGuid();
        Closed(_db.CustomerServiceId, rating: 5);                      // real review: not feedback in UAT
        Closed(_db.CustomerServiceId, rating: 2, testReview: true);
        Closed(_db.CustomerServiceId, rating: 4, testReview: true);

        var overview = await OverviewAsync(manager, Manager, mode: TestMode);
        var reviewed = await ReviewedAsync(manager, Manager, mode: TestMode);

        Assert.True(reviewed.ReviewsAreTestMode);
        Assert.Equal(2, overview.Kpis.ReviewedTickets);
        Assert.Equal(overview.Kpis.ReviewedTickets, reviewed.TotalReviewed);
        Assert.All(reviewed.Items, item => Assert.True(item.IsTest));
        Assert.Equal(overview.Kpis.AverageReviewRating, reviewed.AverageRating);
    }

    [Fact]
    public async Task ATicketWithSeveralReviewRecords_AppearsOnce_WithItsCurrentCycleReview()
    {
        var ticket = Closed(_db.CustomerServiceId);
        using (var write = _db.CreateContext())
        {
            _db.AddReview(write, ticket, isTest: true, rating: 1);               // other kind
            _db.AddReview(write, ticket, submit: false);                         // an unanswered invitation
            _db.AddReview(write, ticket, reopenCycle: 1, rating: 2);             // a different cycle (the ticket is on cycle 0)
            _db.AddReview(write, ticket, rating: 4);                             // the current cycle's real review
        }

        var manager = Guid.NewGuid();
        var overview = await OverviewAsync(manager, Manager);
        var reviewed = await ReviewedAsync(manager, Manager);

        Assert.Equal(1, overview.Kpis.ReviewedTickets);
        Assert.Equal(1, reviewed.TotalReviewed);
        var item = Assert.Single(reviewed.Items);
        Assert.Equal((ticket.TicketId, 4, 0), (item.TicketId, item.Rating, item.ReopenCycle));
        Assert.NotNull(item.RequestedAtUtc);
    }

    [Fact]
    public async Task Paging_ReturnsEveryReviewedTicketExactlyOnce_AndFallsBackToTheLastPage()
    {
        for (var i = 0; i < 7; i++)
        {
            Closed(_db.CustomerServiceId, rating: 1 + (i % 5));
        }

        var manager = Guid.NewGuid();
        var ids = new List<long>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Page: page, PageSize: 3));
            Assert.Equal(7, result.TotalReviewed);
            Assert.Equal(7, result.MatchingCount);
            Assert.Equal(page, result.Page);
            ids.AddRange(result.Items.Select(i => i.TicketId));
        }

        Assert.Equal(7, ids.Count);
        Assert.Equal(7, ids.Distinct().Count());

        var pastTheEnd = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Page: 99, PageSize: 3));
        Assert.Equal(3, pastTheEnd.Page);
        Assert.Single(pastTheEnd.Items);

        var oversized = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(PageSize: 100_000));
        Assert.Equal(DashboardReviewedTicketsRequestDto.MaxPageSize, oversized.PageSize);
    }

    // ---------------------------------------------------------------
    // Search and rating filters narrow the rows - never the totals
    // ---------------------------------------------------------------

    [Fact]
    public async Task RatingFilter_NarrowsTheRows_ButNotTheDashboardTotalOrAverage()
    {
        Closed(_db.CustomerServiceId, rating: 5);
        Closed(_db.CustomerServiceId, rating: 5);
        Closed(_db.CustomerServiceId, rating: 2);
        var manager = Guid.NewGuid();

        var fiveStars = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Rating: 5));
        var nonsense = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Rating: 9));   // out of range = no rating filter

        Assert.Equal(3, fiveStars.TotalReviewed);
        Assert.Equal(4.0, fiveStars.AverageRating);
        Assert.Equal(2, fiveStars.MatchingCount);
        Assert.All(fiveStars.Items, item => Assert.Equal(5, item.Rating));
        Assert.Equal(3, nonsense.MatchingCount);
    }

    [Fact]
    public async Task Search_MatchesTicketNumber_Subject_AgentAndCustomer()
    {
        var alice = Employee_("Alice Anderson");
        var bob = Employee_("Bob Brown");
        var first = Closed(_db.CustomerServiceId, alice, rating: 5, customerName: "Carol Customer");
        var second = Closed(_db.CustomerServiceId, bob, rating: 4, customerName: "Dave Buyer");
        var manager = Guid.NewGuid();

        async Task<IReadOnlyList<long>> Ids(string term) =>
            (await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Search: term))).Items.Select(i => i.TicketId).ToList();

        Assert.Equal([first.TicketId], await Ids(first.TicketNumber));
        Assert.Equal([second.TicketId], await Ids("Brown"));
        Assert.Equal([first.TicketId], await Ids("Anderson"));
        Assert.Equal([second.TicketId], await Ids("Dave"));
        Assert.Equal([first.TicketId], await Ids("  Carol  "));
        Assert.Empty(await Ids("no such text"));
        Assert.Equal(2, (await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(Search: "Seed ticket"))).MatchingCount);
    }

    [Fact]
    public async Task EachRow_CarriesTheAssignedAgent_TheSubjectAndTheFullReview()
    {
        var alice = Employee_("Alice Anderson");
        var ticket = Closed(_db.CustomerServiceId, alice, rating: 4, customerName: "Carol Customer");

        var item = Assert.Single((await ReviewedAsync(Guid.NewGuid(), Manager)).Items);

        Assert.Equal(ticket.TicketNumber, item.TicketNumber);
        Assert.Equal(ticket.RequestSummary, item.Subject);
        Assert.Equal("Alice Anderson", item.AssignedAgentName);   // closure cleared the owner; the last assignee is shown
        Assert.Equal("Carol Customer", item.CustomerName);
        Assert.Equal((4, "Great", Now.AddHours(-1)), (item.Rating, item.Comment, item.SubmittedAtUtc));
        Assert.Equal(Now.AddDays(-1), item.RequestedAtUtc);
        Assert.False(item.IsTest);
    }

    // ---------------------------------------------------------------
    // Date filtering: the closure date, as a UAE (UTC+4) calendar day
    // ---------------------------------------------------------------

    [Fact]
    public async Task DateRange_IsTheUaeClosureDay_NotTheUtcDay_NorTheCreationDate()
    {
        var day = new DateOnly(2026, 9, 5);
        // UAE Sep 5 = [Sep 4 20:00Z, Sep 5 20:00Z)
        var lastInstantOfPreviousUaeDay = Closed(_db.CustomerServiceId, closedAtUtc: new DateTime(2026, 9, 4, 19, 59, 59, DateTimeKind.Utc), rating: 5);
        var firstInstantOfUaeDay = Closed(_db.CustomerServiceId, closedAtUtc: new DateTime(2026, 9, 4, 20, 0, 0, DateTimeKind.Utc), rating: 5);
        var lastInstantOfUaeDay = Closed(_db.CustomerServiceId, closedAtUtc: new DateTime(2026, 9, 5, 19, 59, 59, DateTimeKind.Utc), rating: 5);
        var firstInstantOfNextUaeDay = Closed(_db.CustomerServiceId, closedAtUtc: new DateTime(2026, 9, 5, 20, 0, 0, DateTimeKind.Utc), rating: 5);
        var manager = Guid.NewGuid();

        var overview = await OverviewAsync(manager, Manager, new DashboardOverviewRequestDto(DateFrom: day, DateTo: day));
        var reviewed = await ReviewedAsync(manager, Manager, new DashboardReviewedTicketsRequestDto(DateFrom: day, DateTo: day));

        Assert.Equal(2, overview.Kpis.ReviewedTickets);
        Assert.Equal(2, reviewed.TotalReviewed);
        Assert.Equivalent(new[] { firstInstantOfUaeDay.TicketId, lastInstantOfUaeDay.TicketId }, reviewed.Items.Select(i => i.TicketId));
        Assert.DoesNotContain(reviewed.Items, i => i.TicketId == lastInstantOfPreviousUaeDay.TicketId || i.TicketId == firstInstantOfNextUaeDay.TicketId);
        Assert.Equal(2, await QueueReviewedCountAsync(manager, Manager, day, day));
    }

    [Fact]
    public async Task DateRange_IsInclusiveOfBothEnds_DefaultsToTheLast30Days_AndAReversedRangeIsSwapped()
    {
        var inside = Closed(_db.CustomerServiceId, closedAtUtc: Now.AddDays(-10), rating: 5);
        Closed(_db.CustomerServiceId, closedAtUtc: Now.AddDays(-45), rating: 5);
        var manager = Guid.NewGuid();

        var byDefault = await ReviewedAsync(manager, Manager);
        Assert.Equal(inside.TicketId, Assert.Single(byDefault.Items).TicketId);

        var wide = new DashboardReviewedTicketsRequestDto(DateFrom: DateOnly.FromDateTime(Now.AddDays(-60)), DateTo: DateOnly.FromDateTime(Now));
        var reversed = new DashboardReviewedTicketsRequestDto(DateFrom: wide.DateTo, DateTo: wide.DateFrom);
        Assert.Equal(2, (await ReviewedAsync(manager, Manager, wide)).TotalReviewed);
        Assert.Equal(2, (await ReviewedAsync(manager, Manager, reversed)).TotalReviewed);
    }

    // ---------------------------------------------------------------
    // Authorization and data scope
    // ---------------------------------------------------------------

    [Fact]
    public async Task AnEmployee_SeesOnlyTheirOwnTickets_AManagerSeesEveryones()
    {
        var alice = Employee_("Alice Employee");
        var bob = Employee_("Bob Employee");
        var aliceTicket = Closed(_db.CustomerServiceId, alice, rating: 5);
        var bobTicket = Closed(_db.CustomerServiceId, bob, rating: 1);

        var forAlice = await ReviewedAsync(alice, Employee);
        var forBob = await ReviewedAsync(bob, Employee);
        var forManager = await ReviewedAsync(Guid.NewGuid(), Manager);

        Assert.Equal([aliceTicket.TicketId], forAlice.Items.Select(i => i.TicketId));
        Assert.Equal([bobTicket.TicketId], forBob.Items.Select(i => i.TicketId));
        Assert.Equal(2, forManager.TotalReviewed);
        Assert.Equal(5.0, forAlice.AverageRating);   // the average is of the caller's own tickets, not everyone's
    }

    [Fact]
    public async Task ARequestCannotWidenTheScope_OwnerOrDepartmentFiltersOnlyNarrow()
    {
        var alice = Employee_("Alice Employee");
        var bob = Employee_("Bob Employee");
        Closed(_db.CustomerServiceId, alice, rating: 5);
        Closed(_db.CustomerServiceId, bob, rating: 5);
        Closed(_db.RegistrationId, rating: 5);

        var aliceAskingForBob = await ReviewedAsync(alice, Employee, new DashboardReviewedTicketsRequestDto(OwnerEmployeeId: bob));
        Assert.Equal(0, aliceAskingForBob.TotalReviewed);
        Assert.Empty(aliceAskingForBob.Items);

        // A Department Head sees their own department only; naming another department yields nothing, never that department's tickets.
        Closed(_db.CollectionsId, rating: 4);
        var head = await ReviewedAsync(_db.CollectionsHeadId, [Roles.DepartmentHead]);
        var headAskingForRegistration = await ReviewedAsync(
            _db.CollectionsHeadId, [Roles.DepartmentHead], new DashboardReviewedTicketsRequestDto(DepartmentId: _db.RegistrationId));

        Assert.Equal(1, head.TotalReviewed);
        Assert.Equal(0, headAskingForRegistration.TotalReviewed);
        Assert.Empty(headAskingForRegistration.Items);
        Assert.Null(headAskingForRegistration.AverageRating);
    }

    [Fact]
    public async Task ACallerWithNoTicketScope_GetsAnEmptyList_NotAnError()
    {
        Closed(_db.CustomerServiceId, rating: 5);

        var stranger = await ReviewedAsync(Guid.NewGuid(), Employee);

        Assert.Equal(0, stranger.TotalReviewed);
        Assert.Empty(stranger.Items);
        Assert.Null(stranger.AverageRating);
    }
}
