using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.QueueingIntegration;
using TigerCS.Application.Modules.QueueingIntegration.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.QueueingIntegration;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;
using static TigerCS.Tests.QueueingIntegration.QueueingFixture;

namespace TigerCS.Tests.QueueingIntegration;

/// <summary>
/// Production ticket TG-CS-20261214-0009 ended up on the Queueing System's own account. These tests drive the REAL Queueing receiving API with that account
/// made as assignable as it can be (an active, department-member CS Agent - the exact shape that made it eligible), and prove that it never becomes an owner,
/// that a queue user mapped to ANY service account is refused (not assigned, kept for retry), and that the integration itself - API-key authentication, ticket
/// creation, assignment to real mapped employees, audit attribution to the integration account - behaves exactly as before.
/// </summary>
public sealed class QueueingServiceAccountAssignmentTests(QueueingFixture f) : IClassFixture<QueueingFixture>
{
    private async Task<Guid> MapQueueUserToNewServiceAccountAsync(string queueUser, bool genesys)
    {
        var employee = await f.SeedDepartmentEmployeeAsync();   // an active member of the queue department: assignable but for being a service account
        if (genesys)
        {
            f.Factory.Services.GetRequiredService<IOptions<ServiceIdentityOptions>>().Value.EmployeeIds.Add(employee);
        }

        using var scope = f.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        db.QueueingUserMappings.Add(new QueueingUserMapping(queueUser, genesys ? employee : f.ServiceAccountId, DateTime.UtcNow));
        await db.SaveChangesAsync();
        return employee;
    }

    [Fact]
    public async Task TheIntegrationAccountAsADepartmentMember_NeverOwnsAQueueTicket_AndRealAssignmentStillWorks()
    {
        await f.Factory.AssignPrimaryDepartmentAsync(f.ServiceAccountId, f.DepartmentId);   // eligible on every count except being the integration account
        var id = NewTicketId();

        var (created, createdBody) = await f.PostAsync(Created(id));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(QueueingResultStatus.Processed, createdBody!.Status);
        Assert.Null((await f.FindTicketAsync(id))!.CurrentOwnerEmployeeId);

        // The integration is unchanged: the mapped real employee still receives the ticket and starts work; the account stays the audit actor.
        var (assigned, assignedBody) = await f.PostAsync(f.Assigned(id, 2));
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        Assert.Equal(QueueingResultStatus.Processed, assignedBody!.Status);
        var ticket = (await f.FindTicketAsync(id))!;
        Assert.Equal(f.EmployeeA, ticket.CurrentOwnerEmployeeId);
        Assert.Equal(TicketStatus.InProgress, ticket.TicketStatus);
        Assert.Equal(TicketIntegrationSources.QueueingSystem, ticket.IntegrationSource);
        Assert.Equal(f.ServiceAccountId, ticket.CreatedByEmployeeId);                       // audit attribution of the creation is unchanged

        // Authentication is unchanged too: no key is still refused, the rotated key still works.
        var (unauthorized, _) = await f.PostAsync(Created(NewTicketId()), f.CreateClient(apiKey: null));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        var (rotated, _) = await f.PostAsync(Created(NewTicketId()), f.CreateClient(ApiKey + "-next"));
        Assert.Equal(HttpStatusCode.Created, rotated.StatusCode);
    }

    [Fact]
    public async Task AQueueUserMappedToTheIntegrationAccount_IsNeverAssigned_TheEventIsKeptForRetry()
    {
        await f.Factory.AssignPrimaryDepartmentAsync(f.ServiceAccountId, f.DepartmentId);
        using (var scope = f.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
            db.QueueingUserMappings.Add(new QueueingUserMapping("queue-user-is-the-account", f.ServiceAccountId, DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        var id = NewTicketId();
        await f.PostAsync(Created(id));
        var (http, body) = await f.PostAsync(f.Assigned(id, 2, user: "queue-user-is-the-account"));

        Assert.Equal(HttpStatusCode.Accepted, http.StatusCode);
        Assert.Equal(QueueingResultStatus.Pending, body!.Status);
        Assert.Equal(QueueingOutcomeCodes.UserNotMapped, body.Outcome);
        Assert.True(body.Retryable);
        Assert.Null((await f.FindTicketAsync(id))!.CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task AQueueUserMappedToAGenesysServiceAccount_IsNeverAssigned_AndIsReportedAsNotMapped()
    {
        await MapQueueUserToNewServiceAccountAsync("queue-user-genesys-account", genesys: true);
        var id = NewTicketId();
        await f.PostAsync(Created(id));

        var (http, body) = await f.PostAsync(f.Assigned(id, 2, user: "queue-user-genesys-account"));

        Assert.Equal(HttpStatusCode.Accepted, http.StatusCode);
        Assert.Equal(QueueingResultStatus.Pending, body!.Status);
        Assert.Equal(QueueingOutcomeCodes.UserNotMapped, body.Outcome);          // not the generic "NotEligible"; the operator is told to map a team member
        var ticket = (await f.FindTicketAsync(id))!;
        Assert.Null(ticket.CurrentOwnerEmployeeId);
        Assert.Equal(TicketStatus.Open, ticket.TicketStatus);
    }

    [Fact]
    public async Task AReopenedClosedQueueTicket_IsNeverHandedToAServiceAccount()
    {
        await MapQueueUserToNewServiceAccountAsync("queue-user-genesys-reopen", genesys: true);
        var id = NewTicketId();
        await f.PostAsync(Created(id));
        await f.PostAsync(f.Assigned(id, 2));
        await f.PostAsync(Simple("TicketClosed", id, 3));

        var (_, body) = await f.PostAsync(f.Assigned(id, 4, user: "queue-user-genesys-reopen", type: "TicketReassigned"));

        Assert.Equal(QueueingResultStatus.Pending, body!.Status);
        Assert.Equal(QueueingOutcomeCodes.UserNotMapped, body.Outcome);
        var ticket = (await f.FindTicketAsync(id))!;
        Assert.Null(ticket.CurrentOwnerEmployeeId);                      // closed tickets carry no owner, and the refused reopen did not give it one
        Assert.NotEqual(TicketStatus.InProgress, ticket.TicketStatus);     // the employee is resolved FIRST: no reopened-but-unowned ticket is left behind
    }
}
