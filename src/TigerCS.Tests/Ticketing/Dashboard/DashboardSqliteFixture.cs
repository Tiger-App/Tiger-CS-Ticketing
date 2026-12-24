using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Audit;
using TigerCS.Domain.Modules.ClassificationAndRouting;
using TigerCS.Domain.Modules.CustomerReviews;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Domain.Modules.WorkflowConfiguration;
using TigerCS.Infrastructure.Identity;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Repositories;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Infrastructure.Modules.Ticketing.Seed;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.Ticketing.Fakes;

namespace TigerCS.Tests.Ticketing.Dashboard;

/// <summary>
/// A real relational database (SQLite in-memory, the real EF Core-mapped
/// schema) behind the real <see cref="DashboardQueryRepository"/> and
/// <see cref="TicketRepository"/>, so every dashboard aggregate and every
/// drill-down filter is proven as SQL — grouped and counted by the engine,
/// never by an in-memory fake that could hide a translation failure.
/// </summary>
public sealed class DashboardSqliteFixture : IDisposable
{
    /// <summary>Tickets.RowVersion and TicketAgentHandoffs.RowVersion are SQL Server rowversions, which SQLite cannot generate — the SQLite schema gives them a default. Nothing under test changes.</summary>
    private sealed class SqliteTigerCsDbContext(DbContextOptions<TigerCsDbContext> options) : TigerCsDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Ticket>().Property(t => t.RowVersion).HasDefaultValueSql("X'0000000000000000'");
            builder.Entity<TicketAgentHandoff>().Property(h => h.RowVersion).HasDefaultValueSql("X'0000000000000000'");
            builder.Entity<CustomerContactDetail>().Property(c => c.RowVersion).HasDefaultValueSql("X'0000000000000000'");
            builder.Entity<CustomerPropertyAssociation>().Property(c => c.RowVersion).HasDefaultValueSql("X'0000000000000000'");
            builder.Entity<CustomerProfileOverride>().Property(c => c.RowVersion).HasDefaultValueSql("X'0000000000000000'");
            builder.Entity<TigerCS.Domain.Modules.QueueingIntegration.QueueingTicketLink>().Property(l => l.RowVersion).HasDefaultValueSql("X'0000000000000000'");
        }
    }

    public sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private int _ticketSequence;

    /// <summary>The evaluation instant every query runs at — mid-day so "today" has room on both sides.</summary>
    public static readonly DateTime Now = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);

    public int CustomerServiceId { get; private set; }
    public int CollectionsId { get; private set; }
    public int RegistrationId { get; private set; }

    /// <summary>The Leasing Customer Services (<c>LCS</c>) department, created on first use so suites that never need it keep the same reference data. 0 until <see cref="EnsureLeasingDepartment"/> runs.</summary>
    public int LeasingId { get; private set; }
    private int _leasingCategoryId;

    public int EnsureLeasingDepartment()
    {
        if (LeasingId != 0)
        {
            return LeasingId;
        }

        using var context = CreateContext();
        var leasing = new Department("Leasing Customer Services", "LCS");
        context.Departments.Add(leasing);
        context.SaveChanges();
        var category = new Category("Leasing Inquiry", leasing.DepartmentId);
        context.Categories.Add(category);
        context.SaveChanges();
        ConfigureCompanies(context);
        LeasingId = leasing.DepartmentId;
        _leasingCategoryId = category.CategoryId;
        return LeasingId;
    }

    /// <summary>A department whose code the Management Dashboard does not know (<c>ZZ</c>), created on first use - the only kind of ticket that is Unclassified. 0 until <see cref="EnsureUnknownDepartment"/> runs.</summary>
    public int UnknownId { get; private set; }
    private int _unknownCategoryId;

    public int EnsureUnknownDepartment()
    {
        if (UnknownId != 0)
        {
            return UnknownId;
        }

        using var context = CreateContext();
        var unknown = new Department("Unmapped Department", "ZZ");
        context.Departments.Add(unknown);
        context.SaveChanges();
        var category = new Category("Other", unknown.DepartmentId);
        context.Categories.Add(category);
        context.SaveChanges();
        UnknownId = unknown.DepartmentId;
        _unknownCategoryId = category.CategoryId;
        return UnknownId;
    }

    /// <summary>The Facilities Management (<c>FM</c>) department, created on first use. 0 until <see cref="EnsureFacilitiesDepartment"/> runs.</summary>
    public int FacilitiesId { get; private set; }
    private int _facilitiesCategoryId;

    public int EnsureFacilitiesDepartment()
    {
        if (FacilitiesId != 0)
        {
            return FacilitiesId;
        }

        using var context = CreateContext();
        var facilities = new Department("Facilities Management", "FM");
        context.Departments.Add(facilities);
        context.SaveChanges();
        var category = new Category("Maintenance", facilities.DepartmentId);
        context.Categories.Add(category);
        context.SaveChanges();
        ConfigureCompanies(context);
        FacilitiesId = facilities.DepartmentId;
        _facilitiesCategoryId = category.CategoryId;
        return FacilitiesId;
    }
    public int CsCategoryId { get; private set; }
    public int CollectionsCategoryId { get; private set; }
    public int RegistrationCategoryId { get; private set; }
    public int CsRequestTypeId { get; private set; }
    public int CollectionsRequestTypeId { get; private set; }
    public Guid CsAgentId { get; } = Guid.NewGuid();
    public Guid CollectionsHeadId { get; } = Guid.NewGuid();
    public Guid RegistrationEmployeeId { get; } = Guid.NewGuid();

    /// <summary>The owner a non-Open seed ticket gets when a test names none: the lifecycle requires an owner before work starts, and this employee is never a KPI subject.</summary>
    public Guid LifecycleWorkerId { get; } = Guid.NewGuid();

    /// <param name="enforceForeignKeys">
    /// False lets a test record Genesys handlers for employees that only exist as ids (the fixture seeds no identity users), exactly as the
    /// fixture already treats ticket owners. Nothing under test depends on those foreign keys.
    /// </param>
    public DashboardSqliteFixture(bool enforceForeignKeys = true)
    {
        _connection.Open();
        if (!enforceForeignKeys)
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            pragma.ExecuteNonQuery();
        }

        using var context = CreateContext();
        context.Database.EnsureCreated();
        SeedReferenceData(context);
        ConfigureCompanies(context);
    }

    /// <summary>The initial company-department configuration for whatever departments exist now.</summary>
    public static void ConfigureCompanies(TigerCsDbContext context) =>
        TigerCS.Infrastructure.Modules.ManagementDashboard.CompanyDepartmentDefaults
            .ApplyAsync(context, onlyUnconfiguredCompanies: false).GetAwaiter().GetResult();

    /// <summary>
    /// A context over this fixture's database. Optional EF Core interceptors
    /// let a test observe or interrupt the real commands a repository issues
    /// — counting round trips, or making one command fail the way a database
    /// would.
    /// </summary>
    public TigerCsDbContext CreateContext(params IInterceptor[] interceptors) => new SqliteTigerCsDbContext(
        new DbContextOptionsBuilder<TigerCsDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.AmbientTransactionWarning))
            .AddInterceptors(interceptors)
            .Options);

    /// <summary>The real application service over the real repositories — scope resolved from the real membership table.</summary>
    public DashboardAppService CreateService(TigerCsDbContext context, DateTime? nowUtc = null, CustomerNotificationModePolicy? mode = null)
    {
        var time = new FixedTimeProvider(nowUtc ?? Now);
        var assignments = new UserDepartmentAssignmentRepository(context);
        var tickets = new TicketRepository(context, ReopenPolicy.Default, time);
        var queries = new TicketQueryAppService(
            tickets, assignments, new FakeTicketResolutionRepository(), new FakeTicketStatusHistoryRepository(), ReopenPolicy.Default, time,
            handlerRepository: new TicketInteractionHandlerRepository(context));
        return new DashboardAppService(tickets, queries, time, new DashboardQueryRepository(context, ReopenPolicy.Default, time), assignments, notificationMode: mode,
            customerDirectoryAppService: new CustomerDirectoryAppService(new CustomerDirectoryRepository(context, ReopenPolicy.Default, time), queries));
    }

    public TicketQueryAppService CreateQueryService(
        TigerCsDbContext context, DateTime? nowUtc = null, CustomerNotificationModePolicy? mode = null,
        TigerCS.Application.Authorization.IServiceIdentityRegistry? serviceIdentities = null)
    {
        var time = new FixedTimeProvider(nowUtc ?? Now);
        var assignments = new UserDepartmentAssignmentRepository(context);
        return new TicketQueryAppService(
            new TicketRepository(context, ReopenPolicy.Default, time), assignments, new FakeTicketResolutionRepository(), new FakeTicketStatusHistoryRepository(),
            ReopenPolicy.Default, time, notificationMode: mode, handlerRepository: new TicketInteractionHandlerRepository(context),
            serviceIdentities: serviceIdentities);
    }

    /// <summary>
    /// Records <paramref name="userId"/> as having handled a Genesys interaction on the ticket, on the ticket's own interaction (created
    /// here as a Phone interaction when the ticket has none) or on <paramref name="interactionNumber"/>-th additional one.
    /// </summary>
    /// <summary>An UNOWNED, Closed ticket whose current resolution is the chatbot inactivity closure, closed at <paramref name="closedAtUtc"/>.</summary>
    public Ticket AddInactivityClosedTicket(TigerCsDbContext context, int departmentId, DateTime closedAtUtc, Guid? creator = null, Guid? owner = null)
    {
        var ticket = AddTicket(context, departmentId, status: TicketStatus.Closed, closedAtUtc: closedAtUtc, owner: owner);
        if (owner is null)
        {
            // The chatbot closes only ownerless tickets; a Closed ticket cannot be un-assigned through the domain, so clear the seed's worker in SQL.
            context.Database.ExecuteSqlInterpolated($"UPDATE Tickets SET CurrentOwnerEmployeeId = NULL WHERE TicketId = {ticket.TicketId}");
        }

        if (creator is { } c)
        {
            ticket.RecordCreator(c);
        }

        foreach (var current in context.TicketResolutions.Where(r => r.TicketId == ticket.TicketId && r.IsCurrent).ToList())
        {
            current.Archive();
        }

        context.TicketResolutions.Add(TicketResolution.ForCustomerInactivity(ticket.TicketId, "No reply from the customer.", Guid.NewGuid(), closedAtUtc));
        context.SaveChanges();
        return ticket;
    }

    /// <summary>Gives the (bare-id) employee the CS Agent Identity role, so the visibility rule recognises them as a CS Agent.</summary>
    public void MakeCsAgent(TigerCsDbContext context, Guid employeeId)
    {
        var role = context.Roles.FirstOrDefault(r => r.Name == Roles.CsAgent);
        if (role is null)
        {
            role = new ApplicationRole(Roles.CsAgent, "CS Agent") { Id = Guid.NewGuid(), NormalizedName = Roles.CsAgent.ToUpperInvariant() };
            context.Roles.Add(role);
            context.SaveChanges();
        }

        if (!context.UserRoles.Any(ur => ur.UserId == employeeId && ur.RoleId == role.Id))
        {
            context.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = employeeId, RoleId = role.Id });
            context.SaveChanges();
        }
    }

    /// <summary>An earlier (superseded) assignment of the ticket to <paramref name="employeeId"/> - the history that makes a CS Agent its responsible agent.</summary>
    public void AddAssignmentHistory(TigerCsDbContext context, Ticket ticket, Guid employeeId)
    {
        var row = new TicketAssignment(ticket.TicketId, employeeId, ticket.CurrentDepartmentId, Now.AddHours(-2), assigningActorEmployeeId: null);
        row.MarkSuperseded();
        context.TicketAssignments.Add(row);
        context.SaveChanges();
    }

    public TicketInteractionHandler AddHandler(TigerCsDbContext context, Ticket ticket, Guid userId, bool additionalInteraction = false)
    {
        var interaction = additionalInteraction
            ? null
            : context.TicketInteractions.FirstOrDefault(i => i.TicketId == ticket.TicketId);
        if (interaction is null)
        {
            interaction = TicketInteraction.CreateFromGenesys(
                ticket.TicketId, WellKnownChannels.Phone, "+971500000000", "conv-" + Guid.NewGuid().ToString("N")[..12],
                calledNumber: null, genesysQueueId: null, genesysQueueName: null, genesysAgentId: null, genesysAgentName: null,
                interactionStartedAtUtc: Now.AddHours(-1), direction: "Inbound", createdAtUtc: Now.AddHours(-1),
                isOriginatingInteraction: !context.TicketInteractions.Any(i => i.TicketId == ticket.TicketId && i.IsOriginatingInteraction),
                genesysServiceRequestId: Guid.NewGuid().ToString("N")[..8]);
            context.TicketInteractions.Add(interaction);
            context.SaveChanges();
        }

        var handler = TicketInteractionHandler.Create(
            interaction.TicketInteractionId, ticket.TicketId, userId, $"genesys-{userId:N}",
            InteractionHandlerSource.Routing, connectedAtUtc: null, Now.AddMinutes(-30));
        context.TicketInteractionHandlers.Add(handler);
        context.SaveChanges();
        return handler;
    }

    private void SeedReferenceData(TigerCsDbContext context)
    {
        var customerService = new Department("Customer Service", "CS");
        var collections = new Department("Collections", "COL");
        var registration = new Department("Registration", "REG");
        context.Departments.AddRange(customerService, collections, registration);

        foreach (var priority in new[]
        {
            new Priority((byte)PriorityLevel.Critical, "Critical", 1),
            new Priority((byte)PriorityLevel.High, "High", 2),
            new Priority((byte)PriorityLevel.Medium, "Medium", 3),
            new Priority((byte)PriorityLevel.Low, "Low", 4)
        })
        {
            context.Priorities.Add(priority);
        }

        context.Channels.AddRange(ChannelReferenceData.Channels());
        context.SaveChanges();

        CustomerServiceId = customerService.DepartmentId;
        CollectionsId = collections.DepartmentId;
        RegistrationId = registration.DepartmentId;

        var csCategory = new Category("General Inquiry", CustomerServiceId);
        var collectionsCategory = new Category("Payment Plan", CollectionsId);
        var registrationCategory = new Category("Title Deed", RegistrationId);
        context.Categories.AddRange(csCategory, collectionsCategory, registrationCategory);

        var workflow = new Workflow("STD", "Standard", null, Now.AddDays(-100));
        context.Workflows.Add(workflow);
        context.SaveChanges();

        var csRequestType = new RequestType(CustomerServiceId, "Complaint", workflow.WorkflowId, (byte)PriorityLevel.Medium, true, true, true, true);
        var collectionsRequestType = new RequestType(CollectionsId, "Payment Reminder", workflow.WorkflowId, (byte)PriorityLevel.Medium, true, true, true, true);
        context.RequestTypes.AddRange(csRequestType, collectionsRequestType);

        AddEmployee(context, CsAgentId, "Amal Agent");
        AddEmployee(context, CollectionsHeadId, "Hadi Head");
        AddEmployee(context, RegistrationEmployeeId, "Rana Registrar");
        AddEmployee(context, LifecycleWorkerId, "Walid Worker");
        context.SaveChanges();

        CsCategoryId = csCategory.CategoryId;
        CollectionsCategoryId = collectionsCategory.CategoryId;
        RegistrationCategoryId = registrationCategory.CategoryId;
        CsRequestTypeId = csRequestType.RequestTypeId;
        CollectionsRequestTypeId = collectionsRequestType.RequestTypeId;

        context.UserDepartmentAssignments.AddRange(
            new UserDepartmentAssignment(CsAgentId, CustomerServiceId, true, Now.AddDays(-50), null),
            new UserDepartmentAssignment(CollectionsHeadId, CollectionsId, true, Now.AddDays(-50), null),
            new UserDepartmentAssignment(RegistrationEmployeeId, RegistrationId, true, Now.AddDays(-50), null));
        context.SaveChanges();
    }

    /// <summary>Seeds a bare employee (identity user + employee row), so assignment history can reference them under enforced foreign keys.</summary>
    public Guid AddEmployee(TigerCsDbContext context, string displayName)
    {
        var employeeId = Guid.NewGuid();
        AddEmployee(context, employeeId, displayName);
        context.SaveChanges();
        return employeeId;
    }

    public Guid AddNamedEmployee(TigerCsDbContext context, string displayName)
    {
        var employeeId = Guid.NewGuid();
        AddEmployee(context, employeeId, displayName);
        context.SaveChanges();
        return employeeId;
    }

    private static void AddEmployee(TigerCsDbContext context, Guid employeeId, string displayName)
    {
        context.Users.Add(new ApplicationUser
        {
            Id = employeeId,
            UserName = $"user-{employeeId:N}",
            NormalizedUserName = $"USER-{employeeId:N}",
            Email = $"user-{employeeId:N}@example.test",
            SecurityStamp = Guid.NewGuid().ToString()
        });
        context.Employees.Add(new Employee(employeeId, displayName, isGeynessStaff: false, Now.AddDays(-60)));
    }

    /// <summary>
    /// One ticket with exactly the facts a test names. Status transitions
    /// follow the real lifecycle methods (never a direct status write):
    /// Resolved goes Open → InProgress → Resolved; Closed adds Close().
    /// </summary>
    public Ticket AddTicket(
        TigerCsDbContext context,
        int departmentId,
        DateTime? createdAtUtc = null,
        byte? priorityId = (byte)PriorityLevel.Medium,
        TicketStatus status = TicketStatus.Open,
        Guid? owner = null,
        byte? channelId = null,
        int? requestTypeId = null,
        bool slaBreached = false,
        DateTime? resolutionDueAtUtc = null,
        int? transferToDepartmentId = null,
        string? customerName = null,
        DateTime? closedAtUtc = null)
    {
        var sequence = Interlocked.Increment(ref _ticketSequence);
        var created = createdAtUtc ?? Now.AddHours(-1);
        var categoryId = departmentId == CustomerServiceId ? CsCategoryId
            : departmentId == CollectionsId ? CollectionsCategoryId
            : departmentId == LeasingId && LeasingId != 0 ? _leasingCategoryId
            : departmentId == FacilitiesId && FacilitiesId != 0 ? _facilitiesCategoryId
            : departmentId == UnknownId && UnknownId != 0 ? _unknownCategoryId
            : RegistrationCategoryId;

        var ticketNumber = $"TG-TST-20260910-{sequence:D5}";
        var summary = $"Seed ticket {sequence}";
        var ticket = customerName is not null
            // The CRM Buyer snapshot path is the only one that carries a
            // customer name on the ticket; created through the real factory.
            ? Ticket.CreateVerifiedFromCrmBuyer(
                ticketNumber, departmentId,
                crmBuyerCustomerId: sequence, crmBuyerLeadId: sequence, crmBuyerUnitId: sequence, crmBuyerProjectId: sequence,
                crmBuyerCustomerName: customerName, crmBuyerProjectName: "Tiger Tower", crmBuyerUnitNumber: $"U-{sequence}",
                categoryId: categoryId, priorityId: priorityId ?? (byte)PriorityLevel.Medium, requestSummary: summary, createdAtUtc: created)
            : priorityId is { } priority
                ? Ticket.CreateUnverified(ticketNumber, departmentId, categoryId, priority, summary, created)
                : Ticket.CreateUnclassified(ticketNumber, departmentId, summary, created);

        if (requestTypeId is { } requestType)
        {
            ticket.ClassifyRequestType(requestType);
        }

        if (transferToDepartmentId is { } target)
        {
            ticket.TransferToDepartment(target);
        }

        // The real lifecycle refuses to start work on an ownerless ticket,
        // so any status past Open needs an owner — the named one, or the
        // fixture's neutral worker.
        if (owner is { } ownerId)
        {
            ticket.AssignTo(ownerId);
        }
        else if (status != TicketStatus.Open)
        {
            ticket.AssignTo(LifecycleWorkerId);
        }

        switch (status)
        {
            case TicketStatus.Open:
                break;
            case TicketStatus.InProgress:
                ticket.ChangeStatus(TicketStatus.InProgress);
                break;
            case TicketStatus.PendingCustomer:
                ticket.ChangeStatus(TicketStatus.InProgress);
                ticket.ChangeStatus(status);
                break;
            case TicketStatus.PendingThirdParty:
                // The retired status: reachable only as a stored historical
                // row, which is exactly what this fixture needs to prove such
                // rows still read back through the real EF mapping.
                ticket.ChangeStatus(TicketStatus.InProgress);
                ticket.AsLegacyPendingThirdParty();
                break;
            case TicketStatus.Resolved:
                ticket.ChangeStatus(TicketStatus.InProgress);
                ticket.Resolve(ResolutionOutcome.Resolved, null);
                break;
            case TicketStatus.Closed:
                ticket.ChangeStatus(TicketStatus.InProgress);
                ticket.Resolve(ResolutionOutcome.Resolved, null);
                ticket.Close();
                break;
        }

        if (slaBreached)
        {
            ticket.MarkSlaBreached();
        }

        context.Tickets.Add(ticket);
        context.SaveChanges();

        if (status == TicketStatus.Closed)
        {
            // Every real closure path appends this row; it is what dates the closure.
            AddClosedHistory(context, ticket, closedAtUtc ?? created.AddMinutes(30));
        }

        if (channelId is { } channel)
        {
            context.TicketInteractions.Add(TicketInteraction.CreateLocal(ticket.TicketId, channel, "+971500000000", created, isOriginatingInteraction: true));
        }

        if (resolutionDueAtUtc is { } dueAt)
        {
            // A deadline in the past is a legitimate seed (an overdue
            // ticket); the period's clock simply started before it.
            var clockStart = dueAt < created ? dueAt.AddHours(-1) : created;
            var period = TicketSlaInstance.OpenInitialPeriod(ticket.TicketId, priorityId ?? (byte)PriorityLevel.Medium, clockStart, dueAt, dueAt);
            if (slaBreached)
            {
                period.MarkBreached(SlaDeadlineType.Resolution);
            }

            context.TicketSlaInstances.Add(period);
        }

        context.SaveChanges();
        return ticket;
    }

    /// <summary>A Pending approval cycle on a ticket, targeted exactly as a configured requirement would target it.</summary>
    public TicketApproval AddPendingApproval(TigerCsDbContext context, Ticket ticket, RequestTypeApprovalRequirement requirement, Guid requestedBy)
    {
        var approval = TicketApproval.Request(ticket.TicketId, requirement, requestedBy, Now.AddHours(-2), null, Guid.NewGuid());
        context.TicketApprovals.Add(approval);
        context.SaveChanges();
        return approval;
    }

    /// <summary>The append-only status-history row written when a ticket enters Closed — the ticket's closure date.</summary>
    public void AddClosedHistory(TigerCsDbContext context, Ticket ticket, DateTime closedAtUtc)
    {
        context.TicketStatusHistoryEntries.Add(new TicketStatusHistory(
            ticket.TicketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Resolved, (byte)TicketStatus.Closed,
            actorEmployeeId: null, actorIsSystem: true, note: null, Guid.NewGuid(), closedAtUtc));
        context.SaveChanges();
    }

    /// <summary>The closing audit row the lifecycle writes (<c>EntityType</c> Ticket, <c>EntityId</c> the ticket id) — same shape as <c>AuditEntryWriter</c>'s.</summary>
    public void AddClosureAudit(TigerCsDbContext context, Ticket ticket, string action, Guid? actor = null, string afterValue = "Closed")
    {
        context.AuditEntries.Add(new AuditEntry(
            actor, action, "Ticket", ticket.TicketId.ToString(), "Resolved", afterValue, Guid.NewGuid(), Now.AddMinutes(-30)));
        context.SaveChanges();
    }

    /// <summary>A customer review for a ticket cycle (defaults to the ticket's current one), through the real invitation → review path.</summary>
    public TicketReview AddReview(TigerCsDbContext context, Ticket ticket, bool isTest = false, int? reopenCycle = null, bool submit = true, int rating = 5)
    {
        var invitation = new TicketReviewInvitation(
            ticket.TicketId, reopenCycle ?? ticket.ReopenCount, RandomNumberGenerator.GetBytes(TicketReviewInvitation.TokenHashLength),
            isTest, Now.AddDays(-1), Now.AddDays(13));
        context.TicketReviewInvitations.Add(invitation);
        context.SaveChanges();

        var review = new TicketReview(invitation, rating, "Great", Now.AddHours(-1));
        if (submit)
        {
            context.TicketReviews.Add(review);
            context.SaveChanges();
        }

        return review;
    }

    public void Dispose() => _connection.Dispose();
}
