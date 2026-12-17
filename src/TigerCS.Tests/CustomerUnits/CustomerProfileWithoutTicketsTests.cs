using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Repositories;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Tests.Ticketing.Dashboard;
using TigerCS.Tests.Ticketing.Fakes;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// The existing Customer Details read (<c>crm:{id}</c>) for a Customer Units customer. A CRM customer with no ticket opens from the same CRM snapshot under the SAME key - no second
/// customer record, never matched by phone - while a customer with tickets is unchanged and an unknown CRM id is still NotFound.
/// </summary>
public sealed class CustomerProfileWithoutTicketsTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] CrossDepartment = [Roles.CsSupervisor];
    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private static CustomerUnitRow Row(int customer, string project, string unit, int unitId, int status = 8, string name = "Sara Ahmed", string phone = "+971501234567", string statusName = "Sold") =>
        new(customer * 10 + unitId, status, statusName, customer, name, "0501234567", phone, 7, $"TP{project}", "Al Ghaf", unitId, unit, $"TP{project}-{unit}");

    private async Task<CustomerDirectoryProfileResult> ProfileAsync(string key, ICustomerUnitsStore? store)
    {
        using var context = _db.CreateContext();
        var queries = new TicketQueryAppService(
            new TicketRepository(context), new UserDepartmentAssignmentRepository(context), new FakeTicketResolutionRepository(), new FakeTicketStatusHistoryRepository(),
            ReopenPolicy.Default, new DashboardSqliteFixture.FixedTimeProvider(Now));
        return await new CustomerDirectoryAppService(new CustomerDirectoryRepository(context), queries, store).GetProfileAsync(Guid.NewGuid(), CrossDepartment, key);
    }

    private static async Task<FakeCustomerUnitStore> StoreAsync(params CustomerUnitRow[] rows)
    {
        var store = new FakeCustomerUnitStore();
        await store.ReplaceAsync(rows, null, default);
        return store;
    }

    [Fact]
    public async Task A_customer_of_any_status_with_no_ticket_opens_with_every_unit_and_the_contact_from_the_snapshot()
    {
        var store = await StoreAsync(Row(435021, "140", "101", 1), Row(435021, "124", "202", 2, status: 4, statusName: "Approved with Accounting Admin"), Row(7, "140", "103", 3, name: "Someone Else"));
        var result = await ProfileAsync("crm:435021", store);

        Assert.Equal(CustomerDirectoryProfileOutcome.Success, result.Outcome);
        var profile = result.Response!;
        Assert.Equal("crm:435021", profile.CustomerKey);
        Assert.Equal("Crm", profile.IdentityKind);
        Assert.Equal(435021, profile.CrmBuyerCustomerId);
        Assert.Equal("Sara Ahmed", profile.DisplayName);
        Assert.Equal(["+971501234567"], profile.PhoneNumbers);
        Assert.Equal(["101", "202"], profile.Units.Select(u => u.UnitNumber).Order());
        Assert.Empty(profile.Tickets);
        Assert.Empty(profile.Interactions);
        Assert.Equal(0, profile.TotalTickets);
        Assert.Equal(0, profile.LastTicketId);
    }

    [Fact]
    public async Task A_CRM_id_the_snapshot_does_not_hold_is_still_NotFound()
    {
        var store = await StoreAsync(Row(1, "140", "101", 1));
        Assert.Equal(CustomerDirectoryProfileOutcome.NotFound, (await ProfileAsync("crm:999", store)).Outcome);
    }

    [Fact]
    public async Task A_cancelled_customer_opens_too_because_Customer_Units_lists_every_status()
    {
        var store = await StoreAsync(Row(1, "140", "101", 1, status: 6, statusName: "Cancelled"));
        var result = await ProfileAsync("crm:1", store);
        Assert.Equal(CustomerDirectoryProfileOutcome.Success, result.Outcome);
        Assert.Equal("101", Assert.Single(result.Response!.Units).UnitNumber);
    }

    [Fact]
    public async Task Without_a_snapshot_or_when_it_is_unreadable_the_behaviour_is_exactly_what_it_was_NotFound()
    {
        Assert.Equal(CustomerDirectoryProfileOutcome.NotFound, (await ProfileAsync("crm:1", null)).Outcome);
        var broken = await StoreAsync(Row(1, "140", "101", 1));
        broken.ThrowOnState = true;
        Assert.Equal(CustomerDirectoryProfileOutcome.NotFound, (await ProfileAsync("crm:1", broken)).Outcome);
    }

    [Fact]
    public async Task Only_a_CRM_key_uses_the_snapshot_a_phone_key_is_never_matched_to_a_CRM_customer()
    {
        var store = await StoreAsync(Row(1, "140", "101", 1, phone: "+971501234567"));
        Assert.Equal(CustomerDirectoryProfileOutcome.NotFound, (await ProfileAsync("phone:971501234567", store)).Outcome);
        Assert.Equal(0, store.ProfileReads);
    }

    [Fact]
    public async Task A_customer_with_tickets_is_served_by_the_ticket_read_and_never_the_snapshot()
    {
        using (var context = _db.CreateContext())
        {
            var ticket = Ticket.CreateVerifiedFromCrmBuyer(
                "TG-CRM-90001", _db.CustomerServiceId, 435021, 4350210, 5, 7, "Ticket Name", "Tiger Tower", "0304", _db.CsCategoryId, (byte)PriorityLevel.Medium, "Leaking tap", Now.AddHours(-2));
            context.Tickets.Add(ticket);
            context.SaveChanges();
        }
        var store = await StoreAsync(Row(435021, "140", "101", 1));
        var profile = (await ProfileAsync("crm:435021", store)).Response!;

        Assert.Single(profile.Tickets);
        Assert.Equal("Ticket Name", profile.DisplayName);
        Assert.Equal(0, store.ProfileReads);
    }
}
