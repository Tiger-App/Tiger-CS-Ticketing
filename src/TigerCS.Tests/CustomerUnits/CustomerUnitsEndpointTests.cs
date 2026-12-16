using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using P = TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>The real Api pipeline for Customer Units: <c>Customers.View</c> gates the list, the project and status options and the existing profile route, and a no-ticket customer opens through that route.</summary>
public sealed class CustomerUnitsEndpointTests
{
    private static CustomerUnitRow Row(int customer, string unit, int status, string statusName, string name) =>
        new(customer * 10, status, statusName, customer, name, "0501234567", "+971501234567", 140, "TP140", "Al Ghaf", customer * 100, unit, $"TP140-{unit}");

    private static async Task<TigerCsApiFactory> FactoryAsync()
    {
        var store = new FakeCustomerUnitStore();
        await store.ReplaceAsync([Row(435021, "101", 8, "Sold", "Sara Ahmed"), Row(435022, "102", 4, "Approved with Accounting Admin", "Omar Khan"), Row(435023, "103", 6, "Cancelled", "Cancelled One")], null, default);
        return new TigerCsApiFactory
        {
            ExtraConfiguration = new() { ["CustomerUnits:CrmSync:Enabled"] = "true", ["CustomerUnits:CrmSync:RefreshOnStartup"] = "false" },
            ExtraServices = services => services.AddSingleton<ICustomerUnitsStore>(store),
        };
    }

    private static async Task<(HttpClient Client, Guid Id)> SignInAsync(TigerCsApiFactory factory, string role)
    {
        var (username, password, id) = await factory.SeedEmployeeAsync(role);
        var client = factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password))).Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return (client, id);
    }

    [Fact]
    public async Task The_list_is_authenticated_and_returns_every_status_with_CRMs_own_name_and_the_directory_key()
    {
        using var factory = await FactoryAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/customer-units")).StatusCode);

        var (agent, _) = await SignInAsync(factory, Roles.CsAgent);
        var list = (await (await agent.GetAsync("/api/customer-units?page=1")).Content.ReadFromJsonAsync<CustomerUnitsListResultDto>())!;

        Assert.Equal(["crm:435021", "crm:435022", "crm:435023"], list.Items.Select(i => i.CustomerKey).Order());
        Assert.Equal(3, list.TotalCount);
        Assert.Equal(50, list.PageSize);
        Assert.Equal("Ready", list.Data.Status);
        Assert.Equal("Approved with Accounting Admin", list.Items.Single(i => i.LeadStatus == 4).Status);

        var approved = (await (await agent.GetAsync("/api/customer-units?leadStatus=4")).Content.ReadFromJsonAsync<CustomerUnitsListResultDto>())!;
        Assert.Equal("Omar Khan", Assert.Single(approved.Items).CustomerName);
        var statuses = (await (await agent.GetAsync("/api/customer-units/statuses")).Content.ReadFromJsonAsync<CustomerUnitStatusesResultDto>())!;
        Assert.Equal([4, 6, 8], statuses.Statuses.Select(s => s.LeadStatus));
        var projects = (await (await agent.GetAsync("/api/customer-units/projects")).Content.ReadFromJsonAsync<CustomerUnitProjectsResultDto>())!;
        Assert.Equal("Al Ghaf", Assert.Single(projects.Projects).Name);
    }

    [Fact]
    public async Task An_explicit_denial_of_Customers_View_refuses_the_list_and_the_project_options()
    {
        using var factory = await FactoryAsync();
        var (agent, id) = await SignInAsync(factory, Roles.CsAgent);
        await factory.SetPermissionOverrideAsync(id, P.CustomersView, PermissionEffect.Deny);

        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/customer-units")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/customer-units/projects")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/customer-units/statuses")).StatusCode);
    }

    [Fact]
    public async Task A_Customer_Units_customer_with_no_ticket_opens_through_the_existing_profile_route_and_an_unknown_one_is_404()
    {
        using var factory = await FactoryAsync();
        var (agent, _) = await SignInAsync(factory, Roles.CsAgent);

        var open = await agent.GetAsync("/api/customers/profile/crm%3A435021");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        var profile = (await open.Content.ReadFromJsonAsync<CustomerDirectoryProfileDto>())!;
        Assert.Equal("crm:435021", profile.CustomerKey);
        Assert.Equal("Sara Ahmed", profile.DisplayName);
        Assert.Empty(profile.Tickets);
        Assert.Equal("101", Assert.Single(profile.Units).UnitNumber);

        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/customers/profile/crm%3A435023")).StatusCode);   // a Cancelled lead is listed, so it opens too
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/api/customers/profile/crm%3A1")).StatusCode);         // unknown

        var (denied, id) = await SignInAsync(factory, Roles.CsAgent);
        await factory.SetPermissionOverrideAsync(id, P.CustomersView, PermissionEffect.Deny);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync("/api/customers/profile/crm%3A435021")).StatusCode);
    }
}
