using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.CustomerVerification.CrmIntegration;
using TigerCS.Application.Modules.CustomerVerification.Dto;
using TigerCS.Application.Modules.CustomerVerification.Services;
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
/// Customer Details -> Contact Info for a CRM customer: the e-mail and the Arabic name travel from GetUnitOwners through the stored snapshot to the profile, the live CRM
/// read (GetBuyerByPhone with the snapshot's mobile, accepted only for this exact customer) wins field by field, and none of it depends on ticket history.
/// </summary>
public sealed class CustomerCrmContactTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] CrossDepartment = [Roles.CsSupervisor];
    private const int CrmId = 345702;
    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class FakeLookup : ICrmBuyerLookupGateway
    {
        public CrmBuyerLookupResult Result { get; set; } = CrmBuyerLookupResult.NotFound();
        public List<string> Calls { get; } = [];
        public Task<CrmBuyerLookupResult> GetBuyerByPhoneAsync(string phoneNumber, CancellationToken cancellationToken = default) { Calls.Add(phoneNumber); return Task.FromResult(Result); }
    }

    private static CrmOwnerRow Owner(string email = "sara@example.com", string arabic = "سارة أحمد", string english = "Sara Ahmed") =>
        new("TP140-101", "TP140", "101", CrmId * 10, 8, CrmId, 1, 7, english, "0501234567", email, "+971501234567", email.ToLowerInvariant(), "Al Ghaf", arabic);

    private static CrmBuyerLookupResult Live(int customerId, string? english, string? arabic, string? email, string? mobile = "+971501234567") =>
        CrmBuyerLookupResult.Success([new CrmBuyerMatchDto(new CrmCustomerDto(customerId, english, arabic, mobile, email),
            [new CrmBuyerUnitDto(1, 8, "Sold", 1, "101", 1, 1, 1, 7, "Al Ghaf", null, 1, "Buyer")])]);

    private async Task<(CustomerDirectoryProfileDto Profile, FakeLookup Crm)> ProfileAsync(
        CrmBuyerLookupResult? live, bool include = true, params CrmOwnerRow[] rows)
    {
        var store = new FakeCustomerUnitStore();
        await store.ReplaceAsync(rows.Length == 0 ? [Owner()] : rows, default);
        var gateway = new FakeLookup();
        if (live is not null) gateway.Result = live;
        using var context = _db.CreateContext();
        var queries = new TicketQueryAppService(
            new TicketRepository(context), new UserDepartmentAssignmentRepository(context), new FakeTicketResolutionRepository(), new FakeTicketStatusHistoryRepository(),
            ReopenPolicy.Default, new DashboardSqliteFixture.FixedTimeProvider(Now));
        var service = new CustomerDirectoryAppService(
            new CustomerDirectoryRepository(context), queries, store, new CrmBuyerLookupAppService(gateway, NullLogger<CrmBuyerLookupAppService>.Instance),
            NullLogger<CustomerDirectoryAppService>.Instance);
        var result = await service.GetProfileAsync(Guid.NewGuid(), CrossDepartment, $"crm:{CrmId}", default, includeCrmContact: include);
        return (result.Response!, gateway);
    }

    [Fact]
    public async Task The_profile_of_a_customer_without_tickets_carries_the_snapshot_email_in_Emails_and_Contact()
    {
        var (profile, _) = await ProfileAsync(CrmBuyerLookupResult.Unauthorized());

        Assert.Equal(["sara@example.com"], profile.Emails);
        Assert.Equal(0, profile.TotalTickets);
        Assert.NotNull(profile.CrmContact);
        Assert.Equal("Snapshot", profile.CrmContact!.Source);
        Assert.Equal("CrmUnavailable", profile.CrmContact.LiveStatus);
        Assert.Equal("Sara Ahmed", profile.CrmContact.FullNameEnglish);
        Assert.Equal("سارة أحمد", profile.CrmContact.FullNameArabic);
        Assert.Equal("sara@example.com", profile.CrmContact.Email);
        Assert.Equal("0501234567", profile.CrmContact.Phone);
    }

    [Fact]
    public async Task A_live_CRM_record_for_this_exact_customer_wins_and_a_blank_live_value_is_filled_from_the_snapshot()
    {
        var (profile, crm) = await ProfileAsync(Live(CrmId, "Sara A. Live", "سارة الحية", email: " "));

        var contact = profile.CrmContact!;
        Assert.Equal("Live", contact.Source);
        Assert.Equal("Found", contact.LiveStatus);
        Assert.Equal("Sara A. Live", contact.FullNameEnglish);
        Assert.Equal("سارة الحية", contact.FullNameArabic);
        Assert.Equal("sara@example.com", contact.Email);   // CRM sent a blank e-mail: the stored one fills it
        Assert.Equal(["0501234567"], crm.Calls);           // asked with the snapshot's mobile, never a ticket's phone
    }

    [Fact]
    public async Task A_live_record_of_another_customer_is_never_shown()
    {
        var (profile, _) = await ProfileAsync(Live(999, "Other Person", "آخر", "other@example.com"));

        var contact = profile.CrmContact!;
        Assert.Equal("Snapshot", contact.Source);
        Assert.Equal("NotFoundInCrm", contact.LiveStatus);
        Assert.Equal("sara@example.com", contact.Email);
        Assert.Equal("سارة أحمد", contact.FullNameArabic);
    }

    [Fact]
    public async Task A_snapshot_name_that_is_only_the_Arabic_one_is_not_shown_as_the_English_name()
    {
        var (profile, _) = await ProfileAsync(CrmBuyerLookupResult.NotFound(), include: true, Owner(english: "سارة أحمد"));

        Assert.Null(profile.CrmContact!.FullNameEnglish);
        Assert.Equal("سارة أحمد", profile.CrmContact.FullNameArabic);
    }

    [Fact]
    public async Task Without_includeCrmContact_no_live_call_is_made_and_no_contact_is_attached()
    {
        var (profile, crm) = await ProfileAsync(Live(CrmId, "x", "y", "z@example.com"), include: false);

        Assert.Null(profile.CrmContact);
        Assert.Empty(crm.Calls);
    }

    [Fact]
    public async Task A_customer_with_tickets_gets_the_same_contact_without_the_ticket_phone()
    {
        using (var context = _db.CreateContext())
        {
            context.Tickets.Add(Ticket.CreateVerifiedFromCrmBuyer(
                "TG-CRM-90002", _db.CustomerServiceId, CrmId, CrmId * 10, 5, 7, "Ticket Name", "Tiger Tower", "0304", _db.CsCategoryId, (byte)PriorityLevel.Medium, "Leaking tap", Now.AddHours(-2)));
            context.SaveChanges();
        }
        var (profile, crm) = await ProfileAsync(Live(CrmId, "Sara Live", "سارة", "live@example.com"));

        Assert.Equal(1, profile.TotalTickets);
        Assert.Equal("live@example.com", profile.CrmContact!.Email);
        Assert.Equal("سارة", profile.CrmContact.FullNameArabic);
        Assert.Equal(["0501234567"], crm.Calls);
    }
}
