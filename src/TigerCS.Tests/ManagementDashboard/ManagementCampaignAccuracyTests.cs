extern alias TigerCsWeb;

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.CampaignTracking;
using TigerCS.Tests.IdentityAndAccess.Integration;
using TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard;
using TigerCsWeb::TigerCS.Web.Services.Api;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The dashboard's campaign list, totals and Excel sheet against the Campaign Tracking report they are read from.</summary>
public sealed class ManagementCampaignAccuracyTests
{
    private readonly FakeGenesys _genesys = new();

    private TigerCsApiFactory Factory() => new()
    {
        ExtraConfiguration = new()
        {
            ["CampaignTracking:Enabled"] = "true",
            ["CampaignTracking:ClientId"] = "client",
            ["CampaignTracking:ClientSecret"] = FakeGenesys.Secret,
            ["CampaignTracking:MaxRetries"] = "0"
        },
        ExtraServices = services =>
        {
            services.AddHttpClient("CampaignTrackingLogin").ConfigurePrimaryHttpMessageHandler(() => _genesys);
            services.AddHttpClient("CampaignTrackingApi").ConfigurePrimaryHttpMessageHandler(() => _genesys);
        }
    };

    private static async Task<CampaignTrackingReportDto> ReadAsync(TigerCsApiFactory factory, string query = "")
    {
        var (username, password, _) = await factory.SeedEmployeeAsync(Roles.Management);
        var client = factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password))).Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return (await client.GetFromJsonAsync<CampaignTrackingReportDto>("/api/campaign-tracking" + query))!;
    }

    [Fact]
    public async Task WithoutDates_ThePeriodIsTheCurrentUaeMonthToToday()
    {
        using var factory = Factory();
        var today = UaeCalendar.Today(DateTime.UtcNow);

        var report = await ReadAsync(factory);

        Assert.Equal((new DateOnly(today.Year, today.Month, 1), today), (report.From, report.To));
    }

    [Fact]
    public async Task EveryCampaignWithActivity_ItsFigures_TheTotals_AndTheExcelSheet_MatchCampaignTracking()
    {
        using var factory = Factory();
        var report = await ReadAsync(factory, "?from=2026-11-01&to=2026-11-30");

        var view = ManagementCampaignsView.From(ApiResult<CampaignTrackingReportDto>.Success(report), null, [], null, null);

        // What Campaign Tracking shows by default: every campaign that is not a reported zero.
        var expected = report.Rows.Where(r => r.Outcome.Total.Value != 0).ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Select(r => r.CampaignId).Order(), view.Campaigns.Select(c => c.CampaignId).Order());
        Assert.All(view.Campaigns, c => Assert.Equal(expected.Single(r => r.CampaignId == c.CampaignId).Outcome, c.Outcome));
        Assert.Equal(report.Totals, view.Totals);

        var today = new DateOnly(2026, 11, 30);
        var data = ManagementDashboardAppService.Assemble(new ManagementStructure([]), [], today, today, DateTime.UtcNow, reviewsAreTest: false);
        using var zip = new ZipArchive(new MemoryStream(ManagementDashboardWorkbook.Write(data, campaigns: view)));
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = Enumerable.Range(1, 9).Select(n => zip.GetEntry($"xl/worksheets/sheet{n}.xml")).Where(e => e is not null)
            .Select(e => { using var stream = e!.Open(); return XDocument.Load(stream).Descendants(ns + "row").Select(r => r.Elements(ns + "c").Select(c => c.Value).ToList()).ToList(); })
            .Single(sheet => sheet[0].Contains("Last sending date (UAE)"));

        foreach (var total in report.Totals)
        {
            var row = rows.Single(r => r[0] == $"Total {total.Channel}");
            Assert.Contains(total.Outcome.Total.Value!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), row);
        }

        foreach (var campaign in view.Campaigns)
        {
            Assert.Contains(rows, r => r.Contains(campaign.CampaignName));
        }
    }

    [Fact]
    public async Task ACampaignGenesysReportsActivityFor_ButReturnsNoConversationOf_IsStillListed()
    {
        using var factory = Factory();
        _genesys.Conversations.RemoveAll(c => c.CampaignId == FakeGenesys.Email[1].Id);

        var report = await ReadAsync(factory, "?from=2026-11-01&to=2026-11-30");

        var listed = Assert.Single(PeriodCampaigns.From(report), c => c.CampaignName == "Email - Follow Up");
        Assert.Null(listed.LastSendingDate);
        Assert.Null(listed.Outcome.Total.Value);
    }
}
