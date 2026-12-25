using System.Net;
using System.Text;
using System.Text.Json;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.Collections.Review;
using TigerCS.Integrations.Modules.CampaignTracking;
using TigerCS.Integrations.Modules.CollectionsIntegration;
using TigerCS.Tests.Notifications.Fakes;

namespace TigerCS.Tests.CampaignTracking;

/// <summary>
/// Voice success as a connection to the AI outbound flow. The conversations are SYNTHETIC, written in the shape of the analytics
/// conversation-details answer; they are not a captured Genesys response and hold no customer data.
/// </summary>
public sealed class VoiceFlowSuccessTests
{
    private const string Flow = "ININ-OUTBOUND-TRANSFERRED-TO-FLOW";
    private const string LineConnected = "disposition.classification.callable.lineconnected";
    private static readonly DateTime From = new(2026, 10, 31, 20, 0, 0, DateTimeKind.Utc);

    private static object Conversation(string id, string? wrapUp, string? disposition, int? connected) => new
    {
        conversationId = id,
        conversationStart = "2026-11-05T08:00:00.000Z",
        conversationEnd = "2026-11-05T08:01:00.000Z",
        participants = new[]
        {
            new
            {
                purpose = "customer",
                sessions = new[]
                {
                    new
                    {
                        mediaType = "voice", outboundCampaignId = "campaign-1", dispositionName = disposition,
                        metrics = Enumerable.Repeat(new { name = "nConnected", value = connected ?? 0 }, connected is null ? 0 : 1).ToArray(),
                        segments = new[] { new { segmentStart = "2026-11-05T08:00:00.000Z", segmentEnd = "2026-11-05T08:01:00.000Z", segmentType = "interact", wrapUpCode = wrapUp } }
                    }
                }
            }
        }
    };

    private static async Task<IReadOnlyList<GenesysConversation>> ReadAsync(params object[] conversations)
    {
        var genesys = new FakeGenesys();
        var body = JsonSerializer.Serialize(new { conversations, totalHits = conversations.Select(c => JsonSerializer.Serialize(c)).Distinct().Count() });
        genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/details/query", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") } : null;
        var clock = new FakeTimeProvider(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        var options = new CampaignTrackingOptions { Enabled = true, ClientId = "client", ClientSecret = FakeGenesys.Secret };
        var http = new HttpClient(genesys);
        var tokens = new GenesysTokenProvider(http,
            new GenesysOutboundOptions { ClientId = options.ClientId, ClientSecret = options.ClientSecret, LoginBaseUrl = options.LoginBaseUrl },
            clock, new Microsoft.Extensions.Logging.Abstractions.NullLogger<GenesysTokenProvider>());
        var reader = new GenesysCampaignReader(http, tokens, options, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<GenesysCampaignReader>.Instance) { Delay = (_, _) => Task.CompletedTask };
        var result = await reader.ListCampaignConversationsAsync(From, From.AddDays(7), default);
        Assert.Equal(GenesysReadStatus.Ok, result.Status);
        return result.Items;
    }

    [Theory]
    [InlineData(Flow, LineConnected, 1, CampaignOutcome.Success)]
    [InlineData(Flow, LineConnected, 0, CampaignOutcome.Unknown)]
    [InlineData(Flow, LineConnected, null, CampaignOutcome.Unknown)]
    [InlineData(Flow, null, 1, CampaignOutcome.Unknown)]
    [InlineData(null, LineConnected, 1, CampaignOutcome.Unknown)]
    [InlineData(Flow, "disposition.classification.callable.machine", 1, CampaignOutcome.Machine)]
    [InlineData("ININ-OUTBOUND-MACHINE", LineConnected, 1, CampaignOutcome.Machine)]
    [InlineData("ININ-OUTBOUND-BUSY", LineConnected, 1, CampaignOutcome.Busy)]
    [InlineData("ININ-OUTBOUND-NO-ANSWER", LineConnected, 1, CampaignOutcome.NoAnswer)]
    public async Task TheThreeSignals_AreNeededTogether_AndAFailureAlwaysWins(string? wrapUp, string? disposition, int? connected, CampaignOutcome expected) =>
        Assert.Equal(expected, CampaignOutcomeClassifier.Classify(Assert.Single(await ReadAsync(Conversation("a", wrapUp, disposition, connected)))));

    [Fact]
    public async Task ConnectionsAndConfirmedPeople_AreCountedOnce_AndToldApart()
    {
        var calls = await ReadAsync(
            Conversation("flow", Flow, LineConnected, 1), Conversation("flow", Flow, LineConnected, 1),
            Conversation("person", "ININ-OUTBOUND-LIVE-VOICE", null, 1),
            Conversation("machine", "ININ-OUTBOUND-MACHINE", null, 1),
            Conversation("open", Flow, null, 1));

        var counts = CampaignOutcomeClassifier.Count(calls)["campaign-1"];

        Assert.Equal((4, 2, 1, 1, 1), (counts.Total, counts.Success, counts.HumanConfirmed, counts.Failed, counts.Unknown));
        Assert.Equal(["Connected to AI flow", "Human answered"],
            calls.Where(c => c.Id is "flow" or "person").OrderBy(c => c.Id, StringComparer.Ordinal).Select(CampaignOutcomeClassifier.Label));
        Assert.Contains("human contact not confirmed", CampaignOutcomeClassifier.Reason(calls.Single(c => c.Id == "flow")));
    }
}
