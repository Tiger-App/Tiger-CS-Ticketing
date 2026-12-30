using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.CustomerVerification.Dto;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Notifications.Abstractions;
using TigerCS.Application.Modules.SlaAndEscalation.Abstractions;
using TigerCS.Application.Modules.SlaAndEscalation.Dto;
using TigerCS.Application.Modules.SlaAndEscalation.Services;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Notifications;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.SlaAndEscalation.Repositories;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.Ticketing.Integration;

/// <summary>
/// An explicit Resolve closes the ticket in the same transaction: the real Api over a REAL SQL Server (transactions, row versions,
/// unique indexes). Without <c>TIGERCS_TEST_SQL_SERVER</c> these are reported SKIPPED.
/// </summary>
public sealed partial class ResolveClosesTicketSqlServerTests : IDisposable
{
    private readonly string? _master = Environment.GetEnvironmentVariable(VisibilitySqlServerFactAttribute.Variable);
    private readonly string _database = $"TigerCsResolveClose_{Guid.NewGuid():N}";
    private TigerCsApiFactory? _factory;
    private readonly Interleave _interleave = new();

    private sealed record Scenario(long TicketId, int DepartmentId, HttpClient Worker, Guid WorkerId, HttpClient Head, string RowVersion);

    private TigerCsApiFactory Factory => _factory!;

    private async Task StartAsync()
    {
        await using (var master = new SqlConnection(_master))
        {
            await master.OpenAsync();
            await using var command = master.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{_database}]";
            await command.ExecuteNonQueryAsync();
        }

        var connectionString = new SqlConnectionStringBuilder(_master!) { InitialCatalog = _database }.ConnectionString;
        await using (var context = new TigerCsDbContext(new DbContextOptionsBuilder<TigerCsDbContext>().UseSqlServer(connectionString).Options))
        {
            await context.Database.MigrateAsync();
        }

        _factory = new TigerCsApiFactory
        {
            SqlServerConnectionString = connectionString,
            ExtraServices = services => services.AddScoped<IIdempotencyRecordStore>(sp =>
                new InterleavingStore(new IdempotencyRecordStore(sp.GetRequiredService<TigerCsDbContext>()), _interleave))
        };
    }

    public void Dispose()
    {
        _factory?.Dispose();
        if (string.IsNullOrWhiteSpace(_master))
        {
            return;
        }

        SqlConnection.ClearAllPools();
        using var master = new SqlConnection(_master);
        master.Open();
        using var command = master.CreateCommand();
        command.CommandText = $"IF DB_ID(N'{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END";
        command.ExecuteNonQuery();
    }

    private async Task<(HttpClient Client, Guid Id)> SignInAsync(string role, int? departmentId = null)
    {
        var (username, password, id) = await Factory.SeedEmployeeAsync(role);
        if (departmentId is { } department)
        {
            await Factory.AssignPrimaryDepartmentAsync(id, department);
        }

        var client = Factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password)))
            .Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return (client, id);
    }

    /// <summary>A ticket assigned to a department employee and In Progress, through the Api.</summary>
    private async Task<Scenario> WorkingTicketAsync()
    {
        await Factory.SeedPrioritiesAsync();
        var departmentId = await Factory.CreateDepartmentAsync("Facilities " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        var categoryId = await Factory.CreateCategoryAsync("Corrective Maintenance " + Guid.NewGuid().ToString("N")[..6], departmentId);
        var (agent, _) = await SignInAsync(Roles.CsAgent);

        var intake = await (await agent.PostAsJsonAsync("/api/intake-records",
            new CreateIntakeRecordRequestDto("Phone", "+971500000001", null, true, "1204", null))).Content.ReadFromJsonAsync<IntakeRecordResponseDto>();
        // The CRM fixture's contact with an email address, so the customer notification is really sent.
        var unit = await (await agent.GetAsync("/api/crm/units/CRM-UNIT-1001")).Content.ReadFromJsonAsync<UnitVerificationResponseDto>();
        var contacts = await (await agent.GetAsync("/api/crm/units/CRM-UNIT-1001/contacts")).Content.ReadFromJsonAsync<List<ContactVerificationResponseDto>>();
        var created = await agent.PostAsJsonAsync("/api/tickets", new CreateTicketRequestDto(
            intake!.IntakeRecordId, unit!.UnitReferenceId, contacts![0].ContactReferenceId, categoryId, (byte)PriorityLevel.High, "AC unit not cooling"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = await created.Content.ReadFromJsonAsync<TicketResponseDto>();

        var (worker, workerId) = await SignInAsync(Roles.DepartmentEmployee, departmentId);
        var (head, _) = await SignInAsync(Roles.DepartmentHead, departmentId);
        var assigned = await head.PostAsJsonAsync($"/api/tickets/{ticket!.TicketId}/assignment",
            new AssignTicketRequestDto(workerId, Convert.FromBase64String(ticket.RowVersion)));
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        var version = (await assigned.Content.ReadFromJsonAsync<TicketDetailDto>())!.RowVersion;
        var working = await ChangeStatusAsync(worker, ticket.TicketId, "InProgress", version);
        return new Scenario(ticket.TicketId, departmentId, worker, workerId, head, working);
    }

    private static async Task<string> ChangeStatusAsync(HttpClient client, long ticketId, string status, string rowVersion)
    {
        var response = await client.PostAsJsonAsync($"/api/tickets/{ticketId}/status",
            new ChangeStatusRequestDto(status, Convert.FromBase64String(rowVersion), status == "PendingCustomer" ? "Waiting for photos" : null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TicketDetailDto>())!.RowVersion;
    }

    private static Task<HttpResponseMessage> ResolveAsync(HttpClient client, long ticketId, string rowVersion) =>
        client.PostAsJsonAsync($"/api/tickets/{ticketId}/resolution",
            new ResolveTicketRequestDto("Resolved", "Fixed the AC unit.", null, null, Convert.FromBase64String(rowVersion)));

    private async Task<T> ReadAsync<T>(Func<TigerCsDbContext, Task<T>> read)
    {
        using var scope = Factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<TigerCsDbContext>());
    }

    private async Task AssertClosedExactlyOnceAsync(long ticketId, Guid resolverId)
    {
        var ticket = (await Factory.GetTicketAsync(ticketId))!;
        Assert.Equal(TicketStatus.Closed, ticket.TicketStatus);
        Assert.Null(ticket.CurrentOwnerEmployeeId);

        var resolutions = await ReadAsync(db => db.TicketResolutions.Where(r => r.TicketId == ticketId).ToListAsync());
        var resolution = Assert.Single(resolutions);
        Assert.Equal(resolverId, resolution.ResolvingEmployeeId);
        Assert.Equal("Fixed the AC unit.", resolution.ResolutionNote);

        var history = await ReadAsync(db => db.TicketStatusHistoryEntries
            .Where(h => h.TicketId == ticketId && h.Dimension == TicketStatusDimension.TicketStatus)
            .ToListAsync());
        var closed = Assert.Single(history, h => h.NewValue == (byte)TicketStatus.Closed);
        Assert.Equal((byte)TicketStatus.Resolved, closed.OldValue);
        Assert.Equal(resolverId, closed.ActorEmployeeId);
        Assert.False(closed.ActorIsSystem);
        var resolved = Assert.Single(history, h => h.NewValue == (byte)TicketStatus.Resolved);
        Assert.Equal(resolution.ResolvedAtUtc, resolved.OccurredAtUtc);
        Assert.Equal(resolution.ResolvedAtUtc, closed.OccurredAtUtc);

        var audits = (await Factory.GetAuditEntriesAsync(ticketId.ToString())).ToList();
        foreach (var action in new[] { "Resolve", "Close", "ClearAssignmentOnClosure", SlaBreachProcessor.FinalSlaAuditAction })
        {
            Assert.Single(audits, a => a.Action == action && a.EntityType is "Ticket" or "TicketSlaInstance");
        }

        Assert.Equal(resolverId, audits.Single(a => a.Action == "Close").ActorEmployeeId);
        Assert.False(await ReadAsync(db => db.TicketAssignments.AnyAsync(a => a.TicketId == ticketId && a.IsCurrent)));

        var outbox = await Factory.GetOutboxMessagesAsync();
        var mine = outbox.Where(m => m.Payload.Contains($"\"ticketId\":{ticketId},", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(mine, m => m.EventType == "TicketClosed");
        Assert.DoesNotContain(mine, m => m.EventType == "TicketResolved");
    }

    [VisibilitySqlServerFact]
    public async Task Resolve_ClosesInTheSameOperation_RecordsEverythingOnce_AndSendsOneCustomerNotification()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();

        var response = await ResolveAsync(s.Worker, s.TicketId, s.RowVersion);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Closed", (await response.Content.ReadFromJsonAsync<TicketDetailDto>())!.TicketStatus);
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);

        await Factory.RunOutboxDispatchAsync();
        var notifications = await Factory.GetNotificationsAsync(s.TicketId);
        Assert.Single(notifications, n => n.NotificationType is NotificationType.Closed
            or NotificationType.Resolved);
        var number = (await Factory.GetTicketAsync(s.TicketId))!.TicketNumber;
        var email = Assert.Single(Factory.EmailSender.Recorded, m => m.Audience == EmailAudience.Customer && m.Subject.Contains(number)
            && (m.Subject.Contains("Closed", StringComparison.Ordinal) || m.Subject.Contains("Resolved", StringComparison.Ordinal)));
        Assert.Contains("Closed", email.Subject);

        // The resolver, who is no longer the owner, can still open the ticket they closed.
        Assert.Equal(HttpStatusCode.OK, (await s.Worker.GetAsync($"/api/tickets/{s.TicketId}")).StatusCode);

        // Final SLA figures are fixed: met, and no breach appears later.
        var sla = await (await s.Worker.GetAsync($"/api/tickets/{s.TicketId}/sla")).Content.ReadFromJsonAsync<TicketSlaSummaryResponseDto>();
        Assert.Equal("Met", sla!.SlaState);
        Assert.NotNull(sla.ResolutionStoppedAtUtc);
        Assert.NotNull(sla.FinalResolutionElapsedMinutes);

        // Reported as closed by an employee.
        var (manager, _) = await SignInAsync(Roles.CsManager);
        var byAgent = await manager.GetStringAsync("/api/tickets?closureCategory=ClosedByAgent");
        Assert.Contains($"\"ticketId\":{s.TicketId},", byAgent);
    }

    [VisibilitySqlServerFact]
    public async Task ASecondResolveOrClose_IsRefused_AndWritesNothing()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        var first = await (await ResolveAsync(s.Worker, s.TicketId, s.RowVersion)).Content.ReadFromJsonAsync<TicketDetailDto>();
        var auditCount = (await Factory.GetAuditEntriesAsync(s.TicketId.ToString())).Count;
        var (manager, _) = await SignInAsync(Roles.CsManager);

        Assert.False((await ResolveAsync(s.Head, s.TicketId, first!.RowVersion)).IsSuccessStatusCode);
        Assert.False((await ResolveAsync(s.Head, s.TicketId, s.RowVersion)).IsSuccessStatusCode);
        Assert.False((await manager.PostAsJsonAsync($"/api/tickets/{s.TicketId}/close",
            new CloseTicketRequestDto(Convert.FromBase64String(first.RowVersion)))).IsSuccessStatusCode);

        Assert.Equal(auditCount, (await Factory.GetAuditEntriesAsync(s.TicketId.ToString())).Count);
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);
    }

    [VisibilitySqlServerFact]
    public async Task ConcurrentResolves_CommitExactlyOneClosure()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ResolveAsync(s.Worker, s.TicketId, s.RowVersion)));

        Assert.Single(responses, r => r.IsSuccessStatusCode);
        Assert.All(responses, r => Assert.True((int)r.StatusCode < 500, r.StatusCode.ToString()));
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);
    }

    [VisibilitySqlServerFact]
    public async Task ResolvingFromPendingCustomer_EndsThePause_AndSettlesTheResolutionSla()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        var pending = await ChangeStatusAsync(s.Worker, s.TicketId, "PendingCustomer", s.RowVersion);

        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(s.Worker, s.TicketId, pending)).StatusCode);

        Assert.Equal(SlaState.Met, (await Factory.GetTicketAsync(s.TicketId))!.SlaState);
        Assert.False(await ReadAsync(db => db.TicketSlaPausePeriods.AnyAsync(p => p.TicketId == s.TicketId && p.ResumedAtUtc == null)));
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);
    }

    [VisibilitySqlServerFact]
    public async Task ResolvingLateOnBothClocks_RecordsBothBreaches_AndRaisesNoEscalation()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddMinutes(-10));

        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(s.Worker, s.TicketId, s.RowVersion)).StatusCode);

        var instance = (await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!;
        Assert.True(instance.FirstResponseBreached);
        Assert.True(instance.ResolutionBreached);
        Assert.Empty(await Factory.GetEscalationsAsync(s.TicketId));
        var ticket = (await Factory.GetTicketAsync(s.TicketId))!;
        Assert.Equal(SlaState.Breached, ticket.SlaState);
        Assert.Equal(EscalationLevel.None, ticket.EscalationLevel);
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);
    }

    [VisibilitySqlServerFact]
    public async Task AfterClosure_SweepsAndDeadlineJobs_RecordNoBreachAndNoEscalation()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(s.Worker, s.TicketId, s.RowVersion)).StatusCode);
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddMinutes(-10));

        var sweep = await Factory.RunSlaSweepAsync();
        var firstResponse = await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.FirstResponse);
        var resolution = await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.Resolution);

        Assert.Equal(0, sweep.DeadlinesExamined);
        Assert.Equal(SlaBreachProcessingOutcome.TicketClosed, firstResponse);
        Assert.Equal(SlaBreachProcessingOutcome.TicketClosed, resolution);
        var instance = (await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!;
        Assert.False(instance.FirstResponseBreached);
        Assert.False(instance.ResolutionBreached);
        Assert.Empty(await Factory.GetEscalationsAsync(s.TicketId));
    }

    [VisibilitySqlServerFact]
    public async Task AHistoricalResolvedTicket_IsLeftAsItIs_BySweepsAndJobs()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        // The shape left by the previous behaviour: Resolved, not Closed, First Response never recorded.
        await ReadAsync(async db =>
        {
            var ticket = await db.Tickets.SingleAsync(t => t.TicketId == s.TicketId);
            ticket.Resolve(ResolutionOutcome.Resolved, null);
            return await db.SaveChangesAsync();
        });
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddMinutes(-10));

        var sweep = await Factory.RunSlaSweepAsync();
        var outcome = await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.FirstResponse);

        Assert.Equal(0, sweep.DeadlinesExamined);
        Assert.Equal(SlaBreachProcessingOutcome.TicketResolved, outcome);
        Assert.Equal(TicketStatus.Resolved, (await Factory.GetTicketAsync(s.TicketId))!.TicketStatus);
        Assert.False((await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!.FirstResponseBreached);
        Assert.Empty(await Factory.GetEscalationsAsync(s.TicketId));
    }

    // ---- breach detection racing a resolution: the check has read the ticket, the resolution commits, then the check saves ----

    private async Task ResolveOnTimeWhileTheCheckIsRunningAsync(Scenario s)
    {
        // The resolution is timed before the deadline the check saw as passed: from its side the ticket was resolved on time.
        var instance = (await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!;
        await Factory.ForceSlaDueDatesAsync(s.TicketId, instance.FirstResponseDueAtUtc, DateTime.UtcNow.AddHours(1));
        var version = Convert.ToBase64String((await Factory.GetTicketAsync(s.TicketId))!.RowVersion);
        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(s.Worker, s.TicketId, version)).StatusCode);
    }

    private async Task<int> BreachAuditCountAsync(long ticketId) =>
        (await Factory.GetAuditEntriesAsync(ticketId.ToString())).Count(a => a.Action is "DetectSlaBreach" or "AutoEscalateOnBreach");

    [VisibilitySqlServerFact]
    public async Task ACheckOvertakenByAResolution_RecordsNothing()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddMinutes(-10));
        _interleave.Next = () => ResolveOnTimeWhileTheCheckIsRunningAsync(s);

        var outcome = await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.Resolution);

        Assert.NotEqual(SlaBreachProcessingOutcome.BreachRecorded, outcome);
        Assert.False((await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!.ResolutionBreached);
        Assert.Empty(await Factory.GetEscalationsAsync(s.TicketId));
        Assert.Equal(0, await BreachAuditCountAsync(s.TicketId));
        await AssertClosedExactlyOnceAsync(s.TicketId, s.WorkerId);
    }

    [VisibilitySqlServerFact]
    public async Task OnAnAlreadyBreachedTicket_ACheckOvertakenByAResolution_RecordsNoSecondBreach()
    {
        await StartAsync();
        var s = await WorkingTicketAsync();
        // First Response already breached and escalated: a second breach changes nothing on the ticket row itself.
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddHours(1));
        Assert.Equal(SlaBreachProcessingOutcome.BreachRecorded, await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.FirstResponse));
        await Factory.ForceSlaDueDatesAsync(s.TicketId, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddMinutes(-10));
        var auditsBefore = await BreachAuditCountAsync(s.TicketId);
        _interleave.Next = () => ResolveOnTimeWhileTheCheckIsRunningAsync(s);

        var outcome = await Factory.RunDeadlineCheckAsync(s.TicketId, SlaDeadlineType.Resolution);

        Assert.NotEqual(SlaBreachProcessingOutcome.BreachRecorded, outcome);
        Assert.False((await Factory.GetCurrentSlaInstanceAsync(s.TicketId))!.ResolutionBreached);
        Assert.Equal(auditsBefore, await BreachAuditCountAsync(s.TicketId));
        Assert.Single(await Factory.GetEscalationsAsync(s.TicketId));
    }

    [VisibilitySqlServerFact]
    public async Task ASweepOvertakenOnOneTicket_DiscardsItsChanges_AndStillRecordsTheNext()
    {
        await StartAsync();
        var first = await WorkingTicketAsync();
        var second = await WorkingTicketAsync();
        foreach (var ticket in new[] { first, second })
        {
            await Factory.ForceSlaDueDatesAsync(ticket.TicketId, DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddMinutes(-10));
        }

        // Whichever ticket the sweep reaches first is resolved under it.
        Scenario? resolved = null;
        _interleave.NextFor = async ticketId =>
        {
            resolved = ticketId == first.TicketId ? first : second;
            await ResolveOnTimeWhileTheCheckIsRunningAsync(resolved);
        };

        var sweep = await Factory.RunSlaSweepAsync();

        Assert.Equal(1, sweep.BreachesRecorded);
        var other = resolved == first ? second : first;
        Assert.False((await Factory.GetCurrentSlaInstanceAsync(resolved!.TicketId))!.ResolutionBreached);
        Assert.Empty(await Factory.GetEscalationsAsync(resolved.TicketId));
        Assert.Equal(0, await BreachAuditCountAsync(resolved.TicketId));
        Assert.True((await Factory.GetCurrentSlaInstanceAsync(other.TicketId))!.ResolutionBreached);
        Assert.Single(await Factory.GetEscalationsAsync(other.TicketId));
    }

    /// <summary>Runs one action between a breach check's reads and its save: at the moment it claims the breach's idempotency key.</summary>
    private sealed class Interleave
    {
        public Func<Task>? Next { get; set; }

        public Func<long, Task>? NextFor { get; set; }
    }

    private sealed class InterleavingStore(IIdempotencyRecordStore inner, Interleave interleave) : IIdempotencyRecordStore
    {
        public async Task<bool> TryReserveAsync(string idempotencyKey, string scope, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var reserved = await inner.TryReserveAsync(idempotencyKey, scope, nowUtc, cancellationToken);
            var (next, nextFor) = (interleave.Next, interleave.NextFor);
            if (scope == TigerCS.Domain.Infrastructure.IdempotencyScopes.SlaBreachCheck && (next is not null || nextFor is not null))
            {
                (interleave.Next, interleave.NextFor) = (null, null); // once: the resolution claims keys of its own
                await (next is not null ? next() : nextFor!(long.Parse(Regex.Match(idempotencyKey, @"\d+").Value)));
            }

            return reserved;
        }
    }
}
