using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using TigerCS.Api.Controllers;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.GenesysIntegration.Integration;

/// <summary>The explicit AI closure over the real HTTP pipeline, DI registrations and repositories.</summary>
public sealed class AiClosureEndpointsTests(TigerCsApiFactory factory) : IClassFixture<TigerCsApiFactory>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedByAi_ClosesAnAiOnlyTicket_ButNotOneAPersonAnswered(bool humanAnswered)
    {
        await factory.SeedPrioritiesAsync();
        var departmentId = await factory.CreateDepartmentAsync("AI Closure " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        var (username, password, _) = await factory.SeedEmployeeAsync(Roles.CsAgent);
        var client = factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password)))
            .Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        var conversationId = "conv-" + Guid.NewGuid().ToString("N");
        var created = await client.PostAsJsonAsync(
            "/api/genesys/tickets",
            new GenesysInquiryRequest(conversationId, "WebsiteChat", CustomerPhone: "+971500000001", DepartmentId: departmentId));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = $"/api/genesys/tickets/{(await created.Content.ReadFromJsonAsync<GenesysInquiryAcceptedResponse>())!.TicketId}";

        if (humanAnswered)
        {
            var line = await client.PatchAsJsonAsync(url, new
            {
                conversationId,
                transcript = new[] { new { sender = "HumanAgent", sentAtUtc = DateTime.UtcNow, body = "Hello", externalMessageId = "h1" } }
            });
            Assert.Equal(HttpStatusCode.OK, line.StatusCode);
        }

        var response = await client.PatchAsJsonAsync(url, new { conversationId, closedByAi = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<GenesysTicketUpdateResponse>();
        Assert.Equal(!humanAnswered, body!.ClosedByAi);
        Assert.Equal(!humanAnswered, body.TicketStatus == "Closed");
    }
}
