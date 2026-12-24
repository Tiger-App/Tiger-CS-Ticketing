using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.CampaignTracking;

public sealed class CampaignTrackingEndpointsTests
{
    private const string Report = "/api/campaign-tracking";
    private const string November = Report + "?from=2026-11-01&to=2026-11-30";

    private readonly FakeGenesys _genesys = new();

    private TigerCsApiFactory Factory(bool enabled = true) => new()
    {
        ExtraConfiguration = new()
        {
            ["CampaignTracking:Enabled"] = enabled ? "true" : "false",
            ["CampaignTracking:ClientId"] = "client",
            ["CampaignTracking:ClientSecret"] = FakeGenesys.Secret,
            ["CampaignTracking:MaxRetries"] = "0",
            ["CampaignTracking:MinRefreshSeconds"] = "0"
        },
        ExtraServices = services =>
        {
            services.AddHttpClient("CampaignTrackingLogin").ConfigurePrimaryHttpMessageHandler(() => _genesys);
            services.AddHttpClient("CampaignTrackingApi").ConfigurePrimaryHttpMessageHandler(() => _genesys);
        }
    };

    private static async Task<(HttpClient Client, Guid Id)> SignInAsync(TigerCsApiFactory factory, string role)
    {
        var (username, password, id) = await factory.SeedEmployeeAsync(role);
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password));
        var token = (await login.Content.ReadFromJsonAsync<LoginResponseDto>())!.AccessToken;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, id);
    }

    private static async Task<CampaignTrackingReportDto> ReadAsync(HttpClient client, string url = November)
    {
        var response = await client.GetAsync(url);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CampaignTrackingReportDto>())!;
    }

    private static async Task<CampaignMappingPageDto> MappingsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<CampaignMappingPageDto>(Report + "/mappings?discover=true"))!;

    private static async Task MapAsync(HttpClient client, int campaignId, int? companyId, string? emirate = null, int? departmentId = null)
    {
        var response = await client.PutAsJsonAsync($"{Report}/mappings/{campaignId}", new UpdateCampaignMappingDto(companyId, emirate, departmentId));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task November2026_MatchesTheVerifiedFigures_AndEverythingStartsUnassigned()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);

        var report = await ReadAsync(manager);

        Assert.Equal(3777, report.Rows.Where(r => r.Channel == "Email").Sum(r => r.Connected.Value));
        Assert.Equal(3306, report.Rows.Where(r => r.Channel == "Voice").Sum(r => r.Attempted.Value));
        Assert.Equal(11, report.Summary.TotalCampaigns);
        Assert.Equal(6, report.Rows.Count(r => r.Channel == "Voice"));
        Assert.Equal(5, report.Rows.Count(r => r.Channel == "Email"));
        Assert.All(report.Rows, r => { Assert.Equal("Unassigned", r.Company); Assert.Null(r.CompanyId); Assert.Null(r.Emirate); });
        Assert.Equal(11, report.Rows.Select(r => r.GenesysCampaignId).Distinct().Count());
        Assert.Equal(new DateTime(2026, 10, 31, 20, 0, 0), report.FromUtc);
        Assert.Equal(new DateTime(2026, 11, 30, 20, 0, 0), report.ToUtc);
    }

    [Fact]
    public async Task Outcomes_CountAPersonAnsweringAsVoiceSuccess_AndSentAsMessageSuccess()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);

        var report = await ReadAsync(manager);

        var voice = report.Rows.Single(r => r.CampaignName == "Voice - Current Month");
        // 9 conversations, one skipped by a rule: 8 attempts = 3 answered by a person, 4 failed, 1 with no recorded outcome.
        Assert.Equal((8L, 3L, 4L, 1), (voice.Outcome.Total.Value!.Value, voice.Outcome.Success.Value!.Value, voice.Outcome.Failed.Value!.Value, voice.Outcome.Unclassified));
        Assert.Equal(37.5m, voice.Outcome.SuccessRate);
        Assert.Equal((1, 1, 1, 1, 1), (voice.Breakdown!.Machine, voice.Breakdown.Busy, voice.Breakdown.NoAnswer, voice.Breakdown.TechnicalFailure, voice.Breakdown.Skipped));
        var email = report.Rows.Single(r => r.CampaignName == "Email - Current Month");
        Assert.Equal((4L, 3L, 1L, 1), (email.Outcome.Total.Value!.Value, email.Outcome.Success.Value!.Value, email.Outcome.Failed.Value!.Value, email.Breakdown!.Delivered));
        var idle = report.Rows.Single(r => r.CampaignName == "Voice - Legal Case");
        Assert.Equal((0L, 0L), (idle.Outcome.Total.Value!.Value, idle.Outcome.Success.Value!.Value));
        Assert.Null(idle.Outcome.SuccessRate);
        // A metric Genesys did not return is not a zero.
        Assert.Equal(MetricStates.NotReported, idle.Connected.State);
        Assert.Equal(7, report.Summary.Email.Success.Value);
        Assert.Equal(5, report.Summary.Voice.Success.Value);
        Assert.Equal(MetricStates.NotActivated, report.Summary.WhatsApp.Success.State);
    }

    [Fact]
    public async Task AttemptsWithNoRecognisedOutcome_AreNotCountedAsFailures()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        _genesys.Conversations.RemoveAll(c => c.Media == "email");
        _genesys.Conversations.Add(new("x", FakeGenesys.Email[1].Id, "email", new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc), "SOME-NEW-CODE"));

        var row = (await ReadAsync(manager)).Rows.Single(r => r.CampaignName == "Email - Follow Up");

        Assert.Equal(1, row.Outcome.Total.Value);
        Assert.Equal(MetricStates.NotDetermined, row.Outcome.Success.State);
        Assert.Equal(MetricStates.NotDetermined, row.Outcome.Failed.State);
        Assert.Null(row.Outcome.SuccessRate);
    }

    private static async Task<CampaignConversationsDto> RecordsAsync(HttpClient client, int campaignId, string outcome, string more = "") =>
        (await client.GetFromJsonAsync<CampaignConversationsDto>($"{Report}/{campaignId}/conversations?from=2026-11-01&to=2026-11-30&outcome={outcome}{more}"))!;

    [Fact]
    public async Task EveryNumber_OpensTheRecordsBehindIt_WithCustomerDetails()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var report = await ReadAsync(manager);
        var voice = report.Rows.Single(r => r.CampaignName == "Voice - Current Month");

        foreach (var (outcome, expected) in new (string, long)[]
            { ("all", voice.Outcome.Total.Value!.Value), ("success", voice.Outcome.Success.Value!.Value), ("failed", voice.Outcome.Failed.Value!.Value), ("open", voice.Outcome.Unclassified) })
        {
            var page = await RecordsAsync(manager, voice.CampaignId, outcome, $"&snapshotId={report.SnapshotId}");
            Assert.Equal((expected, expected), (page.Total, page.Records.Count));
            Assert.Equal(expected, page.Reasons.Sum(r => r.Count));
        }

        var busy = Assert.Single((await RecordsAsync(manager, voice.CampaignId, "busy")).Records);
        Assert.Equal(("Busy", "ININ-OUTBOUND-BUSY", "Customer v3", "+97150v3", 65), (busy.Outcome, busy.WrapUpCode, busy.CustomerName, busy.Phone, busy.DurationSeconds!.Value));
        var email = report.Rows.Single(r => r.CampaignName == "Email - Current Month");
        var delivered = Assert.Single((await RecordsAsync(manager, email.CampaignId, "delivered")).Records);
        Assert.Equal(("Sent", "DeliverySuccess", "e0@example.test"), (delivered.Outcome, delivered.DeliveryStatus, delivered.Email));
        Assert.Null(delivered.DurationSeconds);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.GetAsync($"{Report}/{voice.CampaignId}/conversations?outcome=nonsense")).StatusCode);
    }

    [Fact]
    public async Task Records_ArePaged_AndMissingNamesDoNotHideThem()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var start = new DateTime(2026, 11, 3, 6, 0, 0, DateTimeKind.Utc);
        _genesys.Conversations.AddRange(Enumerable.Range(0, 60).Select(i =>
            new FakeGenesys.Conversation($"p{i}", FakeGenesys.Voice[0].Id, "voice", start.AddMinutes(i), "ININ-OUTBOUND-BUSY")));
        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/contacts/bulk", StringComparison.Ordinal) ? new(HttpStatusCode.Forbidden) : null;
        var campaign = (await ReadAsync(manager)).Rows.Single(r => r.CampaignName == "Voice - Current Month").CampaignId;

        var second = await RecordsAsync(manager, campaign, "busy", "&page=2");

        Assert.Equal((61, 2, 11), (second.Total, second.Page, second.Records.Count));
        Assert.All(second.Records, r => { Assert.Null(r.CustomerName); Assert.Equal("+971500000000", r.Phone); });
        Assert.Contains("outbound:contact:view", second.ContactNote);
    }

    [Fact]
    public async Task SendingDate_IsTheLatestConversationInTheRange_WithAHistoryPerUaeDay()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var id = FakeGenesys.Email[1].Id;
        _genesys.Conversations.RemoveAll(c => c.CampaignId == id);
        // 21:00 UTC on 4 November is 5 November in the UAE; the last one is after the period.
        foreach (var (name, at) in new[] { ("a", new DateTime(2026, 11, 2, 6, 0, 0)), ("b", new DateTime(2026, 11, 4, 21, 0, 0)),
            ("c", new DateTime(2026, 11, 5, 9, 30, 0)), ("d", new DateTime(2026, 12, 1, 6, 0, 0)) })
            _genesys.Conversations.Add(new(name, id, "email", DateTime.SpecifyKind(at, DateTimeKind.Utc), "OUTBOUND-MESSAGE-SENT"));

        var report = await ReadAsync(manager);

        var row = report.Rows.Single(r => r.CampaignName == "Email - Follow Up");
        Assert.Equal(new DateTime(2026, 11, 5, 9, 30, 0), row.LastSentUtc);
        Assert.Equal([new DateOnly(2026, 11, 5), new DateOnly(2026, 11, 2)], row.Executions!.Select(e => e.Date));
        Assert.Equal(2, row.Executions![0].Attempts);
        Assert.Null(report.Rows.Single(r => r.CampaignName == "Voice - Legal Case").LastSentUtc);
    }

    [Fact]
    public async Task WithUnclassifiedCalls_AndNoRecordedSuccess_SuccessIsNotZero()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        _genesys.Conversations.RemoveAll(c => c.CampaignId == FakeGenesys.Voice[1].Id);
        foreach (var (name, code) in new[] { ("t1", "ININ-OUTBOUND-TRANSFERRED-TO-FLOW"), ("t2", "ININ-OUTBOUND-BUSY") })
            _genesys.Conversations.Add(new(name, FakeGenesys.Voice[1].Id, "voice", new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc), code));

        var row = (await ReadAsync(manager)).Rows.Single(r => r.CampaignName == "Voice - Follow Up");

        Assert.Equal(MetricStates.NotDetermined, row.Outcome.Success.State);
        Assert.Equal((1L, 1, (decimal?)null), (row.Outcome.Failed.Value!.Value, row.Outcome.Unclassified, row.Outcome.SuccessRate));
    }

    [Fact]
    public async Task Records_FollowCompanyIsolation_AndUnreadIsNotEmpty()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var (admin, _) = await SignInAsync(factory, Roles.SystemAdministrator);
        var campaigns = (await MappingsAsync(manager)).Campaigns;
        var mine = campaigns.First(c => c.CampaignName == "Email - Current Month").CampaignId;
        var other = campaigns.First(c => c.CampaignName == "Voice - Current Month").CampaignId;
        await MapAsync(manager, mine, 1);
        await MapAsync(manager, other, 2);
        var (user, userId) = await SignInAsync(factory, Roles.CsAgent);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync($"{Report}/{mine}/conversations")).StatusCode);
        await factory.SetPermissionOverrideAsync(userId, Domain.Modules.IdentityAndAccess.Permissions.Permissions.CampaignTrackingView, PermissionEffect.Grant);
        Assert.True((await admin.PostAsJsonAsync($"{Report}/company-access", new CompanyAccessChangeDto(userId, 1))).IsSuccessStatusCode);

        Assert.Equal(4, (await RecordsAsync(user, mine, "all")).Total);
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"{Report}/{other}/conversations?from=2026-11-01&to=2026-11-30")).StatusCode);

        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/details/query", StringComparison.Ordinal) ? new(HttpStatusCode.Forbidden) : null;
        var unread = (await user.GetFromJsonAsync<CampaignConversationsDto>($"{Report}/{mine}/conversations?from=2026-10-01&to=2026-10-31"))!;
        Assert.False(unread.Available);
    }

    [Fact]
    public async Task ActivityWithNoConversations_IsNotDetermined_NotZero()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        _genesys.Conversations.RemoveAll(c => c.CampaignId == FakeGenesys.Voice[1].Id);

        var report = await ReadAsync(manager);

        var row = report.Rows.Single(r => r.CampaignName == "Voice - Follow Up");
        Assert.Equal(MetricStates.NotDetermined, row.Outcome.Total.State);
        Assert.Equal(MetricStates.NotDetermined, report.Summary.Voice.Success.State);
        Assert.Equal(7, report.Summary.Email.Success.Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, MetricStates.PermissionDenied)]
    [InlineData(HttpStatusCode.ServiceUnavailable, MetricStates.Unavailable)]
    public async Task AFailedOutcomeRead_ShowsWhy_NotZero(HttpStatusCode status, string state)
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        _genesys.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/details/query", StringComparison.Ordinal) ? new(status) : null;

        var report = await ReadAsync(manager);

        Assert.Equal(11, report.Summary.TotalCampaigns);
        Assert.Equal(state, report.Summary.Voice.Success.State);
        Assert.All(report.Rows, r => { Assert.Null(r.Outcome.Total.Value); Assert.Null(r.Outcome.Failed.Value); Assert.Null(r.Breakdown); });
        Assert.All(report.Totals, t => Assert.Null(t.Outcome.Success.Value));
        Assert.Contains(report.Sources, s => s.Source == "Campaign outcomes" && s.Status != "Ok");
    }

    [Fact]
    public async Task DisabledIntegration_CallsNothing()
    {
        using var factory = Factory(enabled: false);
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);

        var report = await ReadAsync(manager);

        Assert.False(report.IntegrationEnabled);
        Assert.Null(report.Summary.Voice.Success.Value);
        Assert.Empty(_genesys.Requests);
    }

    [Fact]
    public async Task Mapping_DrivesTheFilters_AndSurvivesRediscovery()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var department = await factory.CreateDepartmentAsync("Leasing", "LEAS");
        var campaign = (await MappingsAsync(manager)).Campaigns.First(c => c.CampaignName == "Email - Current Month");

        await MapAsync(manager, campaign.CampaignId, companyId: 1, emirate: "Dubai", departmentId: department);
        var page = await MappingsAsync(manager);

        Assert.Equal(11, page.Campaigns.Count);
        var mapped = page.Campaigns.Single(c => c.CampaignId == campaign.CampaignId);
        Assert.Equal((1, "Dubai", department), (mapped.CompanyId!.Value, mapped.Emirate!, mapped.DepartmentId!.Value));
        var filtered = await ReadAsync(manager, November + $"&companyId=1&emirate=Dubai&departmentId={department}&channel=Email");
        Assert.Equal("Email - Current Month", Assert.Single(filtered.Rows).CampaignName);
        Assert.Equal(3, filtered.Summary.Email.Success.Value);
        Assert.Equal(MetricStates.FilteredOut, filtered.Summary.Voice.Success.State);
        Assert.Equal(10, (await ReadAsync(manager, November + "&companyId=0")).Rows.Count);
    }

    [Fact]
    public async Task ACampaign_IsNeverMappedToAnotherCompanysCustomerServices()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var hirmasDepartment = await factory.CreateDepartmentAsync("Hirmas Customer Services", "HCS");
        var page = await MappingsAsync(manager);
        var campaigns = page.Campaigns.Select(c => c.CampaignId).ToArray();
        var hirmas = page.Companies.Single(c => c.Name == "Hirmas").CompanyId;
        var sabeel = page.Companies.Single(c => c.Name == "Sabeel").CompanyId;

        var wrong = await manager.PutAsJsonAsync($"{Report}/mappings/{campaigns[0]}", new UpdateCampaignMappingDto(sabeel, null, hirmasDepartment));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        await MapAsync(manager, campaigns[0], hirmas, departmentId: hirmasDepartment);
        var bulk = await manager.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto([campaigns[0]], sabeel));
        Assert.Equal(HttpStatusCode.BadRequest, bulk.StatusCode);
        Assert.Equal(hirmas, (await MappingsAsync(manager)).Campaigns.Single(c => c.CampaignId == campaigns[0]).CompanyId);
    }

    [Fact]
    public async Task ACompanyUser_SeesOnlyTheirCompanies_InRowsTotalsAndFilterLists()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var (admin, _) = await SignInAsync(factory, Roles.SystemAdministrator);
        var campaigns = (await MappingsAsync(manager)).Campaigns;
        await MapAsync(manager, campaigns.First(c => c.CampaignName == "Email - Current Month").CampaignId, 1);
        var other = campaigns.First(c => c.CampaignName == "Voice - Current Month");
        await MapAsync(manager, other.CampaignId, 2);

        var (user, userId) = await SignInAsync(factory, Roles.CsAgent);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(November)).StatusCode);

        await factory.SetPermissionOverrideAsync(userId, Domain.Modules.IdentityAndAccess.Permissions.Permissions.CampaignTrackingView, PermissionEffect.Grant);
        var none = await ReadAsync(user);
        Assert.True(none.NoCompanyAccess);
        Assert.Empty(none.Rows);
        Assert.Empty(none.Options.Campaigns);

        var grant = await admin.PostAsJsonAsync($"{Report}/company-access", new CompanyAccessChangeDto(userId, 1));
        Assert.True(grant.IsSuccessStatusCode, await grant.Content.ReadAsStringAsync());
        var mine = await ReadAsync(user);
        Assert.Equal("Email - Current Month", Assert.Single(mine.Rows).CampaignName);
        Assert.Equal(3, mine.Summary.Email.Success.Value);
        Assert.Equal(0, mine.Summary.Voice.Success.Value);
        Assert.Equal([1], mine.Options.Companies.Select(c => c.Id));
        Assert.Single(mine.Options.Campaigns);
        Assert.False(mine.Options.CanSeeUnassigned);

        // Asking for another company's data by id, or for Unassigned, returns nothing.
        Assert.Empty((await ReadAsync(user, November + "&companyId=2")).Rows);
        Assert.Empty((await ReadAsync(user, November + $"&campaignId={other.CampaignId}")).Rows);
        Assert.Empty((await ReadAsync(user, November + "&companyId=0")).Rows);

        // And an export of a snapshot someone else produced is filtered the same way.
        var all = await ReadAsync(manager);
        Assert.Single((await ReadAsync(user, November + $"&snapshotId={all.SnapshotId}")).Rows);
    }

    [Fact]
    public async Task BulkAssignment_SetsOnlyTheCompany_AndIsAllOrNothing()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var page = await MappingsAsync(manager);
        var ids = page.Campaigns.Select(c => c.CampaignId).ToArray();
        Assert.Equal(11, ids.Length);
        var tiger = page.Companies.Single(c => c.Name == "Tiger Properties").CompanyId;
        var other = page.Companies.Single(c => c.Name == "Samaya").CompanyId;
        await MapAsync(manager, ids[0], other, "Dubai");

        var bad = await manager.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto([.. ids, int.MaxValue], tiger));
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Equal(10, (await MappingsAsync(manager)).Campaigns.Count(c => c.CompanyId is null));

        var response = await manager.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto(ids[1..], tiger));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var after = (await MappingsAsync(manager)).Campaigns;
        Assert.Equal(10, after.Count(c => c.CompanyId == tiger && c.Emirate is null && c.DepartmentId is null));
        Assert.Equal((other, "Dubai"), after.Where(c => c.CampaignId == ids[0]).Select(c => (c.CompanyId!.Value, c.Emirate)).Single());

        var (agent, _) = await SignInAsync(factory, Roles.CsAgent);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await agent.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto(ids, tiger))).StatusCode);
    }

    [Fact]
    public async Task ManagingNeedsItsPermission_AndCompanyAccessNeedsAnAdministrator()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        var (general, _) = await SignInAsync(factory, Roles.GeneralManager);

        Assert.Equal(HttpStatusCode.Forbidden, (await general.GetAsync(Report + "/mappings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await general.PutAsJsonAsync(Report + "/mappings/1", new UpdateCampaignMappingDto(1, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await general.PostAsJsonAsync(Report + "/companies", new SaveCampaignCompanyDto("X"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(Report + "/company-access")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync(Report)).StatusCode);
    }

    [Fact]
    public async Task ADeniedPermission_BeatsTheRole()
    {
        using var factory = Factory();
        var (manager, id) = await SignInAsync(factory, Roles.CsManager);
        await factory.SetPermissionOverrideAsync(id, Domain.Modules.IdentityAndAccess.Permissions.Permissions.CampaignTrackingView, PermissionEffect.Deny);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(November)).StatusCode);
    }

    [Fact]
    public async Task CompaniesCanBeAdded_AndDuplicatesAreRefused()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);

        var added = await manager.PostAsJsonAsync(Report + "/companies", new SaveCampaignCompanyDto("Future Company"));
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        var duplicate = await manager.PostAsJsonAsync(Report + "/companies", new SaveCampaignCompanyDto("future company"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var names = (await MappingsAsync(manager)).Companies.Select(c => c.Name).ToList();
        Assert.Contains("Holiday Homes", names);
        Assert.Contains("Samaya", names);
        Assert.Contains("Future Company", names);
    }

    [Theory]
    [InlineData("?from=2026-11-30&to=2026-11-01")]
    [InlineData("?from=2025-01-01&to=2026-11-30")]
    [InlineData("?channel=Sms")]
    public async Task InvalidRequests_AreRefused(string query)
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.GetAsync(Report + query)).StatusCode);
    }

    [Fact]
    public async Task AnUnknownSnapshot_IsAConflict_NotFreshFigures()
    {
        using var factory = Factory();
        var (manager, _) = await SignInAsync(factory, Roles.CsManager);
        Assert.Equal(HttpStatusCode.Conflict, (await manager.GetAsync(November + $"&snapshotId={Guid.NewGuid()}")).StatusCode);
    }
}
