using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using P = TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>The real Api pipeline for Customer Units: <c>Customers.View</c> gates the list, the project options and the existing profile route, and a no-ticket customer opens through that route.</summary>
public sealed class CustomerUnitsEndpointTests
{
    private static CrmOwnerRow Row(int customer, string unit, int status, string name) =>
        new($"TP140-{unit}", "TP140", unit, customer * 10, status, customer, customer * 100, 7, name, "0501234567", "", "+971501234567", "", "Al Ghaf");

    private static async Task<TigerCsApiFactory> FactoryAsync()
    {
        var store = new FakeCustomerUnitStore { LastSuccessUtc = DateTime.UtcNow };   // the endpoint runs on the real clock: a fixed date would go Stale
        await store.ReplaceAsync([Row(435021, "101", 8, "Sara Ahmed"), Row(435022, "102", 9, "Omar Khan"), Row(435023, "103", 6, "Cancelled One")], default);
        return new TigerCsApiFactory
        {
            ExtraConfiguration = new() { ["CollectionsSource:CrmOwners:Enabled"] = "true" },
            ExtraServices = services => services.AddSingleton<ICollectionsCrmOwnerStore>(store),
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
    public async Task The_list_is_authenticated_and_returns_the_Sold_and_Contract_rows_with_the_directory_key()
    {
        using var factory = await FactoryAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/customer-units")).StatusCode);

        var (agent, _) = await SignInAsync(factory, Roles.CsAgent);
        var response = await agent.GetAsync("/api/customer-units?status=All&page=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = (await response.Content.ReadFromJsonAsync<CustomerUnitsListResultDto>())!;

        Assert.Equal(["crm:435021", "crm:435022"], list.Items.Select(i => i.CustomerKey).Order());
        Assert.Equal(2, list.TotalCount);
        Assert.Equal(50, list.PageSize);
        Assert.Equal("Ready", list.Data.Status);

        var booked = (await (await agent.GetAsync("/api/customer-units?status=Contract")).Content.ReadFromJsonAsync<CustomerUnitsListResultDto>())!;
        Assert.Equal("Omar Khan", Assert.Single(booked.Items).CustomerName);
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

        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/api/customers/profile/crm%3A435023")).StatusCode);   // cancelled
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/api/customers/profile/crm%3A1")).StatusCode);         // unknown

        var (denied, id) = await SignInAsync(factory, Roles.CsAgent);
        await factory.SetPermissionOverrideAsync(id, P.CustomersView, PermissionEffect.Deny);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync("/api/customers/profile/crm%3A435021")).StatusCode);
    }
}
