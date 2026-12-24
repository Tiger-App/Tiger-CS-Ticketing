using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Domain.Modules.Collections.Review;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.CampaignTracking;

/// <summary>A CRM owner snapshot held in memory, matched exactly as the SQL one is: on the normalised phone or e-mail.</summary>
internal sealed class FakeCrmOwners : ICollectionsCrmOwnerStore
{
    public List<CrmContactUnit> Units { get; } = [];
    public bool Loaded { get; set; } = true;
    public bool Fails { get; set; }

    public Task<CrmOwnerState> GetStateAsync(CancellationToken cancellationToken) => Fails
        ? throw new InvalidOperationException("server=secret")
        : Task.FromResult(new CrmOwnerState(Loaded, null, null, null, null, Units.Count, 0));

    public Task<IReadOnlyList<CrmContactUnit>> FindUnitsByContactAsync(IReadOnlyList<string> phones, IReadOnlyList<string> emails, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CrmContactUnit>>(
            Units.Where(u => phones.Contains(u.PhoneNorm) || emails.Contains(u.EmailNorm, StringComparer.OrdinalIgnoreCase)).ToList());

    public Task<int> ReplaceAsync(IReadOnlyList<CrmOwnerRow> rows, CancellationToken cancellationToken, string? note = null) => throw new NotSupportedException();
    public Task RecordFailureAsync(string message, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<(int CompanyId, string UnitKey), CrmUnitLink>> GetLinksAsync(IReadOnlyList<(int CompanyId, string UnitKey)> units,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}

public sealed class CampaignOutcomeClassificationTests
{
    private static GenesysConversation Call(string? wrapUp = null, string? disposition = null, bool ended = true, int? talk = null, int? sip = null,
        bool stale = false, string media = "voice") =>
        new("c", "g", media, ended, wrapUp is null ? [] : [wrapUp], disposition, null, DurationSeconds: talk, SipCode: sip, Stale: stale);

    [Theory]
    [InlineData(486, CampaignOutcome.Busy)]
    [InlineData(480, CampaignOutcome.NoAnswer)]
    [InlineData(603, CampaignOutcome.NoAnswer)]
    [InlineData(404, CampaignOutcome.TechnicalFailure)]
    [InlineData(503, CampaignOutcome.TechnicalFailure)]
    [InlineData(403, CampaignOutcome.Unknown)]
    public void ACallThatNeverConnected_IsExplainedByItsSipAnswer(int sip, CampaignOutcome expected) =>
        Assert.Equal(expected, CampaignOutcomeClassifier.Classify(Call(sip: sip)));

    [Fact]
    public void SipNeverOverrides_AConnectedCall_OrARecordedResult()
    {
        Assert.Equal(CampaignOutcome.Unknown, CampaignOutcomeClassifier.Classify(Call(talk: 12, sip: 486)));
        Assert.Equal(CampaignOutcome.Machine, CampaignOutcomeClassifier.Classify(Call("ININ-OUTBOUND-MACHINE", sip: 486)));
    }

    [Theory]
    [InlineData(null, "disposition.classification.callable.lineconnected")]
    [InlineData("ININ-OUTBOUND-TRANSFERRED-TO-FLOW", null)]
    [InlineData(null, null)]
    [InlineData("7f1c1c1e-0000-0000-0000-000000000000", null)]
    public void AConnectedCall_WithNoPersonDetection_IsUnknown_NeverAnswered(string? wrapUp, string? disposition)
    {
        var call = Call(wrapUp, disposition, talk: 40);
        Assert.Equal(CampaignOutcome.Unknown, CampaignOutcomeClassifier.Classify(call));
        Assert.DoesNotContain("person answered", CampaignOutcomeClassifier.Reason(call));
    }

    [Fact]
    public void PendingIsOnlyARecentOpenConversation()
    {
        Assert.Equal(CampaignOutcome.Pending, CampaignOutcomeClassifier.Classify(Call(ended: false)));
        Assert.Equal(CampaignOutcome.Unknown, CampaignOutcomeClassifier.Classify(Call(ended: false, stale: true)));
        Assert.Equal(CampaignOutcome.Unknown, CampaignOutcomeClassifier.Classify(Call()));
    }

    [Fact]
    public void EveryAttempt_IsInExactlyOneOutcome()
    {
        var calls = new[]
        {
            Call("ININ-OUTBOUND-LIVE-VOICE"), Call("ININ-OUTBOUND-MACHINE"), Call("ININ-OUTBOUND-BUSY"), Call("ININ-OUTBOUND-NO-ANSWER"),
            Call(sip: 404), Call(talk: 5), Call(ended: false), Call("ININ-OUTBOUND-RULE-SKIPPED")
        };
        var counts = CampaignOutcomeClassifier.Count(calls)["g"];
        Assert.Equal(7, counts.Total);
        Assert.Equal(counts.Total, counts.Success + counts.Machine + counts.Busy + counts.NoAnswer + counts.TechnicalFailure + counts.SendFailed + counts.Pending + counts.Unknown);
        Assert.Contains(counts.Codes, c => c.Kind == "Unknown calls" && c.Code.Contains("connected", StringComparison.Ordinal));
    }
}

public sealed class CampaignRecordUnitTests
{
    private const string Report = "/api/campaign-tracking";
    private const string Range = "from=2026-11-01&to=2026-11-30";
    private readonly FakeGenesys _genesys = new();
    private readonly FakeCrmOwners _crm = new();

    private TigerCsApiFactory Factory() => new()
    {
        ExtraConfiguration = new()
        {
            ["CampaignTracking:Enabled"] = "true", ["CampaignTracking:ClientId"] = "client", ["CampaignTracking:ClientSecret"] = FakeGenesys.Secret,
            ["CampaignTracking:MaxRetries"] = "0"
        },
        ExtraServices = services =>
        {
            services.AddHttpClient("CampaignTrackingLogin").ConfigurePrimaryHttpMessageHandler(() => _genesys);
            services.AddHttpClient("CampaignTrackingApi").ConfigurePrimaryHttpMessageHandler(() => _genesys);
            services.AddScoped<ICollectionsCrmOwnerStore>(_ => _crm);
        }
    };

    // Busy conversations v0..vN of one campaign, each to its own contact "kN" with number +97150000000N.
    private void Calls(int count)
    {
        _genesys.Conversations.Clear();
        _genesys.Conversations.AddRange(Enumerable.Range(0, count).Select(i => new FakeGenesys.Conversation($"k{i}", FakeGenesys.Voice[0].Id, "voice",
            new DateTime(2026, 11, 3, 6, 0, 0, DateTimeKind.Utc).AddMinutes(-i), "ININ-OUTBOUND-BUSY")));
    }

    private static string Phone(int i) => $"+97150123000{i}";

    private void Contacts(params Dictionary<string, string>[] data) => _genesys.Override = r =>
        r.RequestUri!.AbsolutePath.EndsWith("/contacts/bulk", StringComparison.Ordinal)
            ? FakeGenesys.Json(data.Select((d, i) => new { id = $"k{i}", data = d }))
            : null;

    private static Dictionary<string, string> Person(int i, params (string Key, string Value)[] more)
    {
        var data = new Dictionary<string, string> { ["CustomerName"] = $"Customer {i}", ["Phone"] = Phone(i) };
        foreach (var (key, value) in more) data[key] = value;
        return data;
    }

    private static CrmContactUnit Owned(int i, int customer, int unit, string project, string code) => new(Phone(i), "", customer, unit, project, project, code);

    private async Task<(HttpClient Client, int Campaign)> OpenAsync(TigerCsApiFactory factory)
    {
        var (username, password, _) = await factory.SeedEmployeeAsync(Roles.CsManager);
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await login.Content.ReadFromJsonAsync<LoginResponseDto>())!.AccessToken);
        var report = (await client.GetFromJsonAsync<CampaignTrackingReportDto>($"{Report}?{Range}"))!;
        return (client, report.Rows.Single(r => r.CampaignName == "Voice - Current Month").CampaignId);
    }

    private static async Task<CampaignConversationsDto> ReadAsync(HttpClient client, int campaign, string more = "") =>
        (await client.GetFromJsonAsync<CampaignConversationsDto>($"{Report}/{campaign}/conversations?{Range}{more}"))!;

    [Fact]
    public async Task Units_ComeFromCampaignDataFirst_ThenUpload_ThenCrm_AndSeveralAreNeverNarrowed()
    {
        Calls(6);
        Contacts(Person(0, ("UnitNumber", "A-101"), ("ProjectName", "Tower A")), Person(1), Person(2), Person(3), Person(4), Person(5));
        // 0 also has a different CRM unit: the campaign's own data wins.
        _crm.Units.AddRange([Owned(0, 1, 10, "Tower Z", "Z-1"), Owned(2, 2, 20, "Tower B", "B-202"),
            Owned(3, 3, 30, "Tower C", "C-1"), Owned(3, 3, 31, "Tower C", "C-2"),
            Owned(4, 4, 40, "Tower D", "D-1"), Owned(4, 5, 41, "Tower E", "E-1")]);
        using var factory = Factory();
        var (client, campaign) = await OpenAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
            db.CollectionsDispatchItems.Add(new CollectionsDispatchItem
            {
                CollectionsDispatchId = 1, RecordKey = "r1", GenesysContactId = "k1", ProjectName = "Tower U", UnitCode = "U-7", TenantId = "t"
            });
            await db.SaveChangesAsync();
        }

        var units = (await ReadAsync(client, campaign)).Records.ToDictionary(r => r.CustomerName!, r => r.Unit!);

        Assert.Equal(("Tower A", "A-101", CampaignUnitResolver.FromContact), (units["Customer 0"].Project!, units["Customer 0"].UnitCode!, units["Customer 0"].Source!));
        Assert.Equal(("Tower U", "U-7", CampaignUnitResolver.FromUpload), (units["Customer 1"].Project!, units["Customer 1"].UnitCode!, units["Customer 1"].Source!));
        Assert.Equal(("Tower B", "B-202", CampaignUnitResolver.FromCrm), (units["Customer 2"].Project!, units["Customer 2"].UnitCode!, units["Customer 2"].Source!));
        var several = units["Customer 3"];
        Assert.Null(several.UnitCode);
        Assert.Equal(("Tower C", 2), (several.Project!, several.RelatedUnits!.Count));
        var shared = units["Customer 4"];
        Assert.Equal((null, null, null), (shared.UnitCode, shared.Project, shared.RelatedUnits));
        Assert.Contains("Several CRM customers", shared.Note);
        Assert.Null(units["Customer 5"].UnitCode);
    }

    [Fact]
    public async Task Search_FindsByUnitProjectNameOrPhone_AcrossPages_AndCountsFollow()
    {
        Calls(60);
        Contacts([.. Enumerable.Range(0, 60).Select(i => Person(i % 10, ("Unit Number", $"U-{i:000}"), ("Project", i == 57 ? "Marina Heights" : "Other")))]);
        using var factory = Factory();
        var (client, campaign) = await OpenAsync(factory);

        foreach (var term in new[] { "U-057", "marina", "u-057" })
        {
            var found = await ReadAsync(client, campaign, $"&search={term}");
            Assert.Equal("k57", Assert.Single(found.Records).ConversationId);
            Assert.Equal(1, found.Counts!.Single(c => c.Filter == "busy").Count);
            Assert.Equal(1, found.Counts!.Single(c => c.Filter == "all").Count);
        }

        Assert.Equal(6, (await ReadAsync(client, campaign, "&search=050%20123%200007")).Total);
        Assert.Equal(0, (await ReadAsync(client, campaign, "&search=U-057&outcome=success")).Total);
        var everything = await ReadAsync(client, campaign, "&all=true");
        Assert.Equal((60, 60), (everything.Total, everything.Records.Count));
        // Contacts were read once, 50 at a time, however often they were searched.
        Assert.Equal(2, _genesys.Requests.Count(r => r.PathAndQuery.EndsWith("/contacts/bulk", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Report}/{campaign}/conversations?search={new string('a', 101)}")).StatusCode);
    }

    [Theory]
    [InlineData(true, false, "not been loaded")]
    [InlineData(false, true, "could not be read")]
    public async Task WithoutCrm_RecordsStillShow_AndSayWhyUnitsAreMissing(bool notLoaded, bool fails, string expected)
    {
        Calls(2);
        _crm.Loaded = !notLoaded;
        _crm.Fails = fails;
        using var factory = Factory();
        var (client, campaign) = await OpenAsync(factory);

        var page = await ReadAsync(client, campaign);

        Assert.Equal(2, page.Records.Count);
        Assert.All(page.Records, r => Assert.Null(r.Unit!.UnitCode));
        Assert.Contains(expected, page.UnitDataNote);
        Assert.DoesNotContain("secret", page.UnitDataNote);
    }

    [Fact]
    public async Task BulkAssignment_CanSetEmirateAndDepartment_AndTheyPersist()
    {
        using var factory = Factory();
        var (client, _) = await OpenAsync(factory);
        var department = await factory.CreateDepartmentAsync("Leasing", "LEAS");
        var mappings = (await client.GetFromJsonAsync<CampaignMappingPageDto>($"{Report}/mappings"))!;
        var ids = mappings.Campaigns.Take(3).Select(c => c.CampaignId).ToArray();

        var response = await client.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto(ids, 1, "sharjah", department));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // Assigning the company again without them keeps both.
        Assert.True((await client.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto(ids, 1))).IsSuccessStatusCode);

        var after = (await client.GetFromJsonAsync<CampaignMappingPageDto>($"{Report}/mappings?discover=true"))!;
        Assert.All(after.Campaigns.Where(c => ids.Contains(c.CampaignId)),
            c => Assert.Equal((1, "Sharjah", department), (c.CompanyId!.Value, c.Emirate!, c.DepartmentId!.Value)));
        var report = (await client.GetFromJsonAsync<CampaignTrackingReportDto>($"{Report}?{Range}&emirate=Sharjah&departmentId={department}&companyId=1"))!;
        Assert.Equal(3, report.Rows.Count);
        Assert.All(report.Rows, r => Assert.Equal(("Tiger Properties", "Sharjah", "Leasing"), (r.Company, r.Emirate!, r.Department!)));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync($"{Report}/mappings/company", new BulkCampaignCompanyDto(ids, 1, "Nowhere"))).StatusCode);
    }
}
