using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.Ticketing;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Integrations.Modules.CrmIntegration;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// Customer Units over EVERY CRM lead status: the refresh stores relationships whatever the status (never remapped), refuses a CRM that has not acknowledged <c>includeAllStatuses</c>, keeps the previous
/// data on failure; the read side filters by CRM status id; the HTTP gateway adds the parameter only for the all-statuses read. Includes the reported case: Lily Tower (136), unit 2219, lead 307307.
/// </summary>
public sealed class CustomerUnitsAllStatusesTests
{
    private static CrmUnitOwnerDto Owner(int lead, int status, string statusName, int customer, string name, int unitId, string unit, int projectId = 136, string code = "TP136", string project = "Lily Tower", int type = 1, string mobile = "0501234567") =>
        new(lead, status, statusName, type, customer, name, null, mobile, null, unitId, unit, projectId, code, project);

    private static (CustomerUnitsRefreshService Refresh, CustomerUnitsAppService App, FakeCustomerUnitStore Store, FakeAllStatusesGateway Gateway) Build(params CrmUnitOwnerDto[] owners)
    {
        var options = new CustomerUnitsOptions { Enabled = true, PageSize = 10 };
        var gateway = new FakeAllStatusesGateway();
        gateway.Owners.AddRange(owners);
        var store = new FakeCustomerUnitStore();
        return (new CustomerUnitsRefreshService(options, gateway, store, NullLogger<CustomerUnitsRefreshService>.Instance), new CustomerUnitsAppService(store, options), store, gateway);
    }

    private static readonly CrmUnitOwnerDto[] Mixed =
    [
        Owner(307307, 20, "Approved with Accounting Admin", 90001, "Lily Buyer", 5001, "2219"),
        Owner(1, 8, "Sold", 11, "Sold Buyer", 6001, "101", 140, "TP140", "Al Ghaf"),
        Owner(2, 9, "Contract", 12, "Contract Buyer", 6002, "102", 140, "TP140", "Al Ghaf"),
        Owner(3, 6, "Cancelled", 13, "Cancelled Buyer", 6003, "103", 140, "TP140", "Al Ghaf"),
        Owner(4, 4, "Approved", 14, "Approved Buyer", 6004, "104", 140, "TP140", "Al Ghaf"),
        Owner(5, 8, "Sold", 15, "Co-owner", 6005, "105", 140, "TP140", "Al Ghaf", type: 2),
    ];

    [Fact]
    public async Task The_refresh_stores_every_lead_status_unmapped_and_the_reported_lead_is_found_by_project_unit_and_status()
    {
        var (refresh, app, store, gateway) = Build(Mixed);
        var result = await refresh.RefreshAsync(default);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(5, result.Stored);          // all statuses; only the non-buyer relation is not a customer unit
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, gateway.DefaultRequests); // never the Collections feed
        Assert.Equal([4, 6, 8, 9, 20], store.Rows.Select(r => r.LeadStatus).Order());

        var found = await app.ListAsync(new(ProjectId: 136, Unit: "2219", Phone: null, LeadStatus: 20));
        var row = Assert.Single(found.Items);
        Assert.Equal(307307, row.LeadId);
        Assert.Equal("Lily Tower", row.ProjectName);
        Assert.Equal("2219", row.UnitNumber);
        Assert.Equal("TP136-2219", row.UnitCode);
        Assert.Equal("Approved with Accounting Admin", row.Status);   // CRM's own name
        Assert.Equal("crm:90001", row.CustomerKey);

        var byCode = await app.ListAsync(new(null, "TP136-2219", null, null));
        Assert.Equal(307307, Assert.Single(byCode.Items).LeadId);
        Assert.Equal(5, (await app.ListAsync(new(null, null, null, null))).TotalCount);   // default = All Statuses
    }

    [Fact]
    public async Task The_status_list_is_built_from_the_snapshot_with_CRMs_names()
    {
        var (refresh, app, _, _) = Build(Mixed);
        await refresh.RefreshAsync(default);

        var statuses = (await app.ListStatusesAsync()).Statuses;
        Assert.Equal([4, 6, 8, 9, 20], statuses.Select(s => s.LeadStatus));
        Assert.Equal("Approved with Accounting Admin", statuses.Single(s => s.LeadStatus == 20).Name);
        Assert.Equal("Cancelled", statuses.Single(s => s.LeadStatus == 6).Name);
    }

    [Fact]
    public async Task A_status_filter_a_project_filter_and_a_local_format_phone_combine_and_page()
    {
        var (refresh, app, _, _) = Build(Mixed);
        await refresh.RefreshAsync(default);

        Assert.Equal(["Cancelled Buyer"], (await app.ListAsync(new(140, null, null, 6))).Items.Select(i => i.CustomerName));
        Assert.Empty((await app.ListAsync(new(136, null, null, 6))).Items);
        Assert.Equal(5, (await app.ListAsync(new(null, null, "050 123 4567", null))).TotalCount);
        Assert.Equal(5, (await app.ListAsync(new(null, null, "050123", null))).TotalCount);   // a partial local number still matches
        Assert.Equal(5, (await app.ListAsync(new(null, null, "+971501234567", null))).TotalCount);
    }

    [Fact]
    public async Task Paging_is_fifty_a_page_and_a_page_past_the_end_shows_the_last_page()
    {
        var owners = Enumerable.Range(1, 120).Select(i => Owner(i, 4, "Approved", 1000 + i, $"Buyer {i:000}", 2000 + i, $"{i}")).ToArray();
        var (refresh, app, _, _) = Build(owners);
        Assert.True((await refresh.RefreshAsync(default)).Succeeded);

        var first = await app.ListAsync(new(null, null, null, null));
        Assert.Equal(50, first.Items.Count);
        Assert.Equal(120, first.TotalCount);
        Assert.Equal(20, (await app.ListAsync(new(null, null, null, null, Page: 3))).Items.Count);
        var past = await app.ListAsync(new(null, null, null, null, Page: 99));
        Assert.Equal(3, past.Page);
    }

    [Fact]
    public async Task A_CRM_that_does_not_acknowledge_includeAllStatuses_is_refused_and_the_previous_data_is_kept()
    {
        var (refresh, app, store, gateway) = Build(Mixed);
        Assert.True((await refresh.RefreshAsync(default)).Succeeded);

        gateway.CrmSupportsAllStatuses = false;   // an old CRM ignores the parameter and sends Sold / Contract only
        var second = await refresh.RefreshAsync(default);

        Assert.False(second.Succeeded);
        Assert.Contains("did not acknowledge", second.Message);
        Assert.Equal(5, store.Rows.Count);         // nothing replaced
        Assert.NotNull(store.Failure);
        Assert.Equal("SyncFailed", (await app.ListAsync(new(null, null, null, null))).Data.Status);
    }

    [Fact]
    public async Task An_empty_feed_or_a_CRM_outage_fails_without_wiping_the_snapshot()
    {
        var (refresh, _, store, gateway) = Build(Mixed);
        await refresh.RefreshAsync(default);

        gateway.Outcome = CrmUnitOwnersOutcome.Unavailable;
        Assert.False((await refresh.RefreshAsync(default)).Succeeded);
        gateway.Outcome = CrmUnitOwnersOutcome.Success;
        gateway.Owners.Clear();
        Assert.False((await refresh.RefreshAsync(default)).Succeeded);
        Assert.Equal(5, store.Rows.Count);
    }

    [Fact]
    public async Task The_synchronisation_is_off_by_default_and_then_does_nothing()
    {
        var gateway = new FakeAllStatusesGateway();
        var store = new FakeCustomerUnitStore();
        var refresh = new CustomerUnitsRefreshService(new CustomerUnitsOptions(), gateway, store, NullLogger<CustomerUnitsRefreshService>.Instance);
        Assert.False((await refresh.RefreshAsync(default)).Succeeded);
        Assert.Equal(0, gateway.AllStatusesRequests);
        Assert.Equal("NotConfigured", (await new CustomerUnitsAppService(store, new CustomerUnitsOptions()).ListAsync(new(null, null, null, null))).Data.Status);
    }

    [Fact]
    public async Task Customer_types_can_be_widened_to_every_relation_by_configuration()
    {
        var options = new CustomerUnitsOptions { Enabled = true, BuyerCustomerType = null };
        var gateway = new FakeAllStatusesGateway();
        gateway.Owners.AddRange(Mixed);
        var store = new FakeCustomerUnitStore();
        var result = await new CustomerUnitsRefreshService(options, gateway, store, NullLogger<CustomerUnitsRefreshService>.Instance).RefreshAsync(default);
        Assert.Equal(6, result.Stored);
    }

    // ---- HTTP gateway ----

    private sealed class Handler(string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private static CrmUnitOwnersHttpGateway Gateway(Handler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://crm.example.test/") },
        Options.Create(new CrmGatewayOptions { BaseUrl = "https://crm.example.test/", SecretKey = "secret" }), NullLogger<CrmUnitOwnersHttpGateway>.Instance);

    private const string Body = """{"success":true,"total":1,"includeAllStatuses":true,"owners":[{"leadId":307307,"leadStatus":20,"leadStatusName":"Approved with Accounting Admin","customerType":1,"customerId":90001,"fullNameEnglish":"Lily Buyer","mobileNumber":"0501234567","unitId":5001,"unitNumber":"2219","projectId":136,"projectCode":"TP136","projectName":"Lily Tower"}]}""";

    [Fact]
    public async Task The_default_read_never_sends_the_parameter_so_existing_consumers_are_unchanged()
    {
        var handler = new Handler(Body);
        var page = await Gateway(handler).GetPageAsync(1, 1000, default);

        Assert.Equal("https://crm.example.test/TicketingSystem/GetUnitOwners?page=1&pageSize=1000", handler.Requests.Single().RequestUri!.OriginalString);
        Assert.False(page.AllStatusesAcknowledged);   // the default read is never an all-statuses read, even if CRM echoed the flag
    }

    [Fact]
    public async Task The_all_statuses_read_adds_the_parameter_keeps_paging_and_the_secret_header_and_reads_the_acknowledgement()
    {
        var handler = new Handler(Body);
        var page = await Gateway(handler).GetAllStatusesPageAsync(2, 500, default);

        var request = handler.Requests.Single();
        Assert.Contains("page=2&pageSize=500&includeAllStatuses=true", request.RequestUri!.OriginalString);
        Assert.Equal("secret", request.Headers.GetValues("X-SECRET-KEY").Single());
        Assert.True(page.AllStatusesAcknowledged);
        var owner = Assert.Single(page.Owners);
        Assert.Equal((307307, 20, "Approved with Accounting Admin"), (owner.LeadId, owner.LeadStatus, owner.LeadStatusName));
    }

    [Fact]
    public async Task An_old_CRM_that_ignores_the_parameter_is_not_acknowledged()
    {
        var handler = new Handler(Body.Replace("\"includeAllStatuses\":true,", ""));
        Assert.False((await Gateway(handler).GetAllStatusesPageAsync(1, 1000, default)).AllStatusesAcknowledged);
    }
}
