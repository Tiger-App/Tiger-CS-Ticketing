using System.Net;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.Collections.Review;
using TigerCS.Integrations.Modules.CampaignTracking;
using TigerCS.Integrations.Modules.CollectionsIntegration;
using TigerCS.Tests.Notifications.Fakes;

namespace TigerCS.Tests.CampaignTracking;

public sealed class GenesysCampaignReaderTests
{
    private static readonly string[] Metrics = [.. CampaignTrackingAppService.ActivityMetrics];
    private static readonly DateTime From = new(2026, 10, 31, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 11, 30, 20, 0, 0, DateTimeKind.Utc);

    private readonly FakeGenesys _genesys = new();
    private readonly FakeTimeProvider _clock = new(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
    private readonly List<TimeSpan> _delays = [];
    private readonly ListLogger _log = new();

    private GenesysCampaignReader Reader(Action<CampaignTrackingOptions>? configure = null)
    {
        var options = new CampaignTrackingOptions { Enabled = true, ClientId = "client", ClientSecret = FakeGenesys.Secret };
        configure?.Invoke(options);
        var http = new HttpClient(_genesys);
        var tokens = new GenesysTokenProvider(http,
            new GenesysOutboundOptions { ClientId = options.ClientId, ClientSecret = options.ClientSecret, LoginBaseUrl = options.LoginBaseUrl },
            _clock, new Microsoft.Extensions.Logging.Abstractions.NullLogger<GenesysTokenProvider>());
        return new GenesysCampaignReader(http, tokens, options, _clock, _log)
        {
            Delay = (delay, _) => { _delays.Add(delay); return Task.CompletedTask; }
        };
    }

    [Fact]
    public async Task NovemberFixtures_GiveTheVerifiedTotals_OverUaeBoundaries()
    {
        var result = await Reader().QueryAggregatesAsync(From, To, Metrics, default);

        Assert.Equal(3777, result.Items.Where(r => r.MediaType == "email" && r.Metric == "nOutboundConnected").Sum(r => r.Value));
        Assert.Equal(3306, result.Items.Where(r => r.MediaType == "voice" && r.Metric == "nOutboundAttempted").Sum(r => r.Value));
        var body = Assert.Single(_genesys.Bodies);
        Assert.Contains("\"2026-10-31T20:00:00.000Z/2026-11-30T20:00:00.000Z\"", body);
        Assert.Contains("outboundCampaignId", body);
        Assert.Contains("mediaType", body);
    }

    [Fact]
    public async Task ListsFollowEveryPage_AndOnlyReadOnlyEndpointsAreCalled()
    {
        _genesys.VoicePageSize = 2;
        var reader = Reader();

        var voice = await reader.ListVoiceCampaignsAsync(default);
        var messaging = await reader.ListMessagingCampaignsAsync(default);
        await reader.QueryAggregatesAsync(From, To, Metrics, default);

        Assert.Equal(6, voice.Items.Count);
        Assert.Equal(5, messaging.Items.Count);
        Assert.All(messaging.Items, c => Assert.Equal(TigerCS.Domain.Modules.CampaignTracking.CampaignChannel.Email, c.Channel));
        Assert.Equal(3, _genesys.Requests.Count(r => r.PathAndQuery.StartsWith("/api/v2/outbound/campaigns?", StringComparison.Ordinal)));
        Assert.All(_genesys.Requests, r => Assert.True(
            r.Method == "GET" && r.PathAndQuery.StartsWith("/api/v2/outbound/", StringComparison.Ordinal)
            || r.Method == "POST" && (r.PathAndQuery == "/oauth/token" || r.PathAndQuery is "/api/v2/analytics/conversations/aggregates/query" or "/api/v2/analytics/conversations/details/query"),
            $"{r.Method} {r.PathAndQuery}"));
        Assert.Equal(1, _genesys.TokensIssued);
    }

    [Fact]
    public async Task AnAddressWithoutAScheme_IsReportedAsConfiguration_AndNothingIsSent()
    {
        var result = await Reader(o => o.ApiBaseUrl = "api.mypurecloud.de").ListVoiceCampaignsAsync(default);

        Assert.Equal(GenesysReadStatus.NotConfigured, result.Status);
        Assert.Contains("https://", result.Detail);
        Assert.Empty(_genesys.Requests);
    }

    [Fact]
    public async Task Conversations_AreReadPageByPage_OnceEach_WithinTheRange()
    {
        _genesys.DetailPageSize = 100;
        _genesys.Conversations.Clear();
        _genesys.Conversations.AddRange(Enumerable.Range(0, 250).Select(i =>
            new FakeGenesys.Conversation($"c{i}", "A", "voice", From.AddDays(7).AddMinutes(i - 100), "ININ-OUTBOUND-BUSY")));
        _genesys.Conversations.Add(new("before", "A", "voice", From.AddMinutes(-1), "ININ-OUTBOUND-BUSY"));
        _genesys.Conversations.Add(new("after", "A", "voice", To, "ININ-OUTBOUND-BUSY"));

        var result = await Reader().ListCampaignConversationsAsync(From, To, default);

        Assert.Equal(GenesysReadStatus.Ok, result.Status);
        Assert.Equal(250, result.Items.Count);
        Assert.Equal("a", result.Items[0].CampaignId);
    }

    [Fact]
    public async Task OneFailedDetailPage_FailsTheWholeRead()
    {
        _genesys.Conversations.Clear();
        _genesys.Conversations.AddRange(Enumerable.Range(0, 150).Select(i =>
            new FakeGenesys.Conversation($"c{i}", "A", "voice", From.AddHours(5), "ININ-OUTBOUND-BUSY")));
        var calls = 0;
        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/details/query", StringComparison.Ordinal) && Interlocked.Increment(ref calls) == 2
            ? new(HttpStatusCode.Forbidden) : null;

        var result = await Reader().ListCampaignConversationsAsync(From, To, default);

        Assert.Equal(GenesysReadStatus.PermissionDenied, result.Status);
        Assert.Empty(result.Items);
        Assert.Contains("analytics:conversationDetail:view", result.Detail);
    }

    [Fact]
    public async Task APageThatRepeatsInsteadOfContinuing_FailsTheRead_RatherThanCountingShort()
    {
        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/details/query", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"totalHits\":2,\"conversations\":[{\"conversationId\":\"same\"},{\"conversationId\":\"same\"}]}")
            }
            : null;

        var result = await Reader().ListCampaignConversationsAsync(From, From.AddDays(7), default);

        Assert.Equal(GenesysReadStatus.Unavailable, result.Status);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("voice", "ININ-OUTBOUND-LIVE-VOICE", null, null, CampaignOutcome.Success)]
    [InlineData("voice", "ININ-OUTBOUND-MACHINE", "disposition.classification.callable.person", null, CampaignOutcome.Machine)]
    [InlineData("voice", "ININ-OUTBOUND-TRANSFERRED-TO-FLOW", "disposition.classification.callable.machine", null, CampaignOutcome.Machine)]
    [InlineData("voice", "ININ-OUTBOUND-TRANSFERRED-TO-FLOW", null, null, CampaignOutcome.Unknown)]
    [InlineData("voice", "ININ-OUTBOUND-INTERNAL-ERROR-SKIPPED", null, null, CampaignOutcome.Skipped)]
    [InlineData("voice", null, "disposition.classification.callable.busy", null, CampaignOutcome.Busy)]
    [InlineData("email", "OUTBOUND-MESSAGE-SENT", null, "DeliveryFailed", CampaignOutcome.Success)]
    [InlineData("email", "OUTBOUND-INVALID-EMAIL-ADDRESS", null, null, CampaignOutcome.SendFailed)]
    [InlineData("message", null, null, "Sent", CampaignOutcome.Success)]
    [InlineData("message", null, null, null, CampaignOutcome.Unknown)]
    public void Outcomes_FollowWhatGenesysRecorded(string media, string? code, string? disposition, string? delivery, CampaignOutcome expected) =>
        Assert.Equal(expected, CampaignOutcomeClassifier.Classify(new("id", "c", media, true, code is null ? [] : [code], disposition, delivery)));

    [Fact]
    public async Task TokenIsRenewedAfterItExpires()
    {
        var reader = Reader();
        await reader.ListVoiceCampaignsAsync(default);
        _clock.Advance(TimeSpan.FromHours(2));
        await reader.ListVoiceCampaignsAsync(default);
        Assert.Equal(2, _genesys.TokensIssued);
    }

    [Fact]
    public async Task A401_RenewsTheTokenOnce_ThenGivesUp()
    {
        var rejected = 0;
        _genesys.Override = r => r.RequestUri!.AbsolutePath != "/oauth/token" && rejected++ == 0 ? new(HttpStatusCode.Unauthorized) : null;
        Assert.True((await Reader().ListVoiceCampaignsAsync(default)).IsOk);
        Assert.Equal(2, _genesys.TokensIssued);

        _genesys.Override = r => r.RequestUri!.AbsolutePath != "/oauth/token" ? new(HttpStatusCode.Unauthorized) : null;
        Assert.Equal(GenesysReadStatus.AuthenticationFailed, (await Reader().ListVoiceCampaignsAsync(default)).Status);
    }

    [Fact]
    public async Task A403_IsAPermissionError_NamingWhatIsMissing_AndNotZeroCampaigns()
    {
        _genesys.Override = r => r.RequestUri!.AbsolutePath != "/oauth/token" ? new(HttpStatusCode.Forbidden) : null;
        var result = await Reader().ListVoiceCampaignsAsync(default);
        Assert.Equal(GenesysReadStatus.PermissionDenied, result.Status);
        Assert.Contains("outbound:campaign:view", result.Detail);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task A429_WaitsAsAsked_AndGivesUpWhenTheWaitIsTooLong()
    {
        var limited = 0;
        HttpResponseMessage Limit(int seconds)
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }

        _genesys.Override = r => r.RequestUri!.AbsolutePath != "/oauth/token" && limited++ == 0 ? Limit(3) : null;
        Assert.True((await Reader().ListVoiceCampaignsAsync(default)).IsOk);
        Assert.Equal([TimeSpan.FromSeconds(3)], _delays);

        _genesys.Override = r => r.RequestUri!.AbsolutePath != "/oauth/token" ? Limit(600) : null;
        Assert.Equal(GenesysReadStatus.RateLimited, (await Reader().ListVoiceCampaignsAsync(default)).Status);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task AnOutage_IsRetriedThenReportedUnavailable(int status)
    {
        _genesys.Override = r => r.RequestUri!.AbsolutePath == "/oauth/token" ? null
            : status == 0 ? throw new HttpRequestException("down") : new((HttpStatusCode)status);
        var result = await Reader().QueryAggregatesAsync(From, To, Metrics, default);
        Assert.Equal(GenesysReadStatus.Unavailable, result.Status);
        Assert.Equal(2, _delays.Count);
    }

    [Fact]
    public async Task ARefusedLogin_IsReported_WithoutTheSecretInTheMessageOrTheLog()
    {
        _genesys.Override = _ => FakeGenesys.Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);
        var result = await Reader().ListVoiceCampaignsAsync(default);
        Assert.Equal(GenesysReadStatus.AuthenticationFailed, result.Status);
        Assert.DoesNotContain(FakeGenesys.Secret, result.Detail);
        Assert.DoesNotContain(_log.Lines, l => l.Contains(FakeGenesys.Secret) || l.Contains("token-"));
    }

    [Fact]
    public async Task RepeatedResultEntries_AreCountedOnce()
    {
        var entry = new
        {
            group = new { outboundCampaignId = FakeGenesys.Email[0].Id, mediaType = "email" },
            data = new[] { new { interval = "x", metrics = new[] { new { metric = "nOutboundConnected", stats = new { count = 7 } } } } }
        };
        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal) ? FakeGenesys.Json(new { results = new[] { entry, entry } }) : null;
        var result = await Reader().QueryAggregatesAsync(From, To, Metrics, default);
        Assert.Equal(7, Assert.Single(result.Items).Value);
    }

    [Fact]
    public async Task DisabledOrUnconfigured_SendsNothing()
    {
        Assert.False(new CampaignTrackingOptions().Enabled);
        Assert.Equal(GenesysReadStatus.Disabled, (await Reader(o => o.Enabled = false).ListVoiceCampaignsAsync(default)).Status);
        Assert.Equal(GenesysReadStatus.NotConfigured, (await Reader(o => o.ClientSecret = "").ListVoiceCampaignsAsync(default)).Status);
        Assert.Empty(_genesys.Requests);
    }

    private sealed class ListLogger : ILogger<GenesysCampaignReader>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }
}
