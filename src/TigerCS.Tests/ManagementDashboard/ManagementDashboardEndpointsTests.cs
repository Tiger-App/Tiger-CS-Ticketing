using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Infrastructure.Persistence;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// The Management Dashboard through the real HTTP pipeline (policy, role claims, JSON): the four management roles read the summary, its ticket drill-downs and the
/// company detail; every other role is refused with 403 on every one of them; and the System Administrator passes through the ADR-0024 override.
/// </summary>
public class ManagementDashboardEndpointsTests(TigerCsApiFactory factory) : IClassFixture<TigerCsApiFactory>
{
    private static readonly string[] Endpoints =
    [
        "/api/management-dashboard",
        "/api/management-dashboard?dateFrom=2026-08-01&dateTo=2026-09-01",
        "/api/management-dashboard/tickets?company=Sabeel&metric=Open",
        "/api/management-dashboard/tickets?company=Unclassified&metric=Total",
        "/api/management-dashboard/companies/Sabeel",
        "/api/management-dashboard/structure",
        "/api/management-dashboard/companies/TigerProperties"
    ];

    /// <summary>The departments each company needs, and the initial configuration over them.</summary>
    private async Task ConfigureCompaniesAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        foreach (var (name, code) in new[] { ("Customer Service", "CS"), ("Facilities Management", "FM"), ("Leasing Customer Services", "LCS") })
        {
            if (!db.Departments.Any(d => d.Code == code)) db.Departments.Add(new Department(name, code));
        }

        await db.SaveChangesAsync();
        await CompanyDepartmentDefaults.ApplyAsync(db, onlyUnconfiguredCompanies: false);
    }

    private async Task<HttpClient> ClientForAsync(string role)
    {
        var (username, password, _) = await factory.SeedEmployeeAsync(role);
        await ConfigureCompaniesAsync();
        var client = factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password)))
            .Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return client;
    }

    [Theory]
    [InlineData(Roles.CsManager)]
    [InlineData(Roles.Management)]
    public async Task TheManagementRoles_ReadEveryEndpoint(string role)
    {
        var client = await ClientForAsync(role);

        foreach (var endpoint in Endpoints)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(endpoint)).StatusCode);
        }

        var summary = await client.GetFromJsonAsync<ManagementDashboardDto>("/api/management-dashboard");
        Assert.Equal(["TigerProperties", "Tasleeh", "Sabeel", "Hirmas"], summary!.Companies.Select(c => c.CompanyKey));
        var parts = summary.Companies.Append(summary.Unclassified).ToList();
        Assert.Equal(summary.Overall.TotalTickets, parts.Sum(p => p.TotalTickets));
    }

    [Theory]
    [InlineData(Roles.CsAgent)]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.DepartmentHead)]
    [InlineData(Roles.DepartmentEmployee)]
    [InlineData(Roles.ReportingUser)]
    [InlineData(Roles.GeneralManager)]
    [InlineData(Roles.ChairmanCeo)]
    public async Task EveryOtherRole_IsRefused_OnTheSummary_TheDrilldowns_AndTheCompanyDetail(string role)
    {
        var client = await ClientForAsync(role);

        foreach (var endpoint in Endpoints)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(endpoint)).StatusCode);
        }
    }

    [Fact]
    public async Task AnAnonymousCaller_IsUnauthorized()
    {
        var anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management-dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management-dashboard/tickets?company=Sabeel")).StatusCode);
    }

    [Fact]
    public async Task InvalidCompanyOrMetric_Is422_NotAServerError()
    {
        var manager = await ClientForAsync(Roles.CsManager);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.GetAsync("/api/management-dashboard/tickets?company=Contoso")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.GetAsync("/api/management-dashboard/tickets?company=Sabeel&metric=Nope")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.GetAsync("/api/management-dashboard/companies/All")).StatusCode);
    }

    [Theory]
    [InlineData(Roles.GeneralManager, true)]
    [InlineData(Roles.ChairmanCeo, true)]
    [InlineData(Roles.CsAgent, false)]
    [InlineData(Roles.DepartmentHead, false)]
    public async Task AnExplicitGrant_OpensTheDashboard_ForGeneralManagerAndChairmanOnly(string role, bool opens)
    {
        var client = await ClientForAsync(role);
        await factory.SetPermissionOverrideAsync(TigerCsApiFactory.UserIdOf(client), "ManagementDashboard.View", PermissionEffect.Grant);

        foreach (var endpoint in Endpoints)
        {
            Assert.Equal(opens ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await client.GetAsync(endpoint)).StatusCode);
        }
    }

    [Fact]
    public async Task ADeniedCsManager_IsRefused()
    {
        var client = await ClientForAsync(Roles.CsManager);
        await factory.SetPermissionOverrideAsync(TigerCsApiFactory.UserIdOf(client), "ManagementDashboard.View", PermissionEffect.Deny);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/management-dashboard")).StatusCode);
    }

    /// <summary>Referenced by ProtectedEndpointInventoryTests: the System Administrator may open the Management Dashboard for maintenance, and still authorizes Set Leasing Location.</summary>
    [Fact]
    public async Task SystemAdministrator_ReadsTheDashboard_AndStillMaySetALeasingLocation()
    {
        var admin = await ClientForAsync(Roles.SystemAdministrator);

        foreach (var endpoint in Endpoints)
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(endpoint)).StatusCode);
        }

        // Set Leasing Location: authorized (it reaches the ticket lookup), and a ticket that does not exist is a 404 - never a 403.
        var response = await admin.PostAsJsonAsync("/api/tickets/987654/leasing-location", new SetLeasingLocationRequestDto("Dubai", [1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
