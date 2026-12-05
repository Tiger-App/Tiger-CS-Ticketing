// TigerCS.Web is referenced under an alias - see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.IO.Compression;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using Workbook = TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.ManagementDashboardWorkbook;
using Policy = TigerCsWeb::TigerCS.Web.Services.Auth.ManagementDashboardPolicy;
using WebUser = TigerCsWeb::TigerCS.Web.Services.Auth.CurrentUser;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The Web half: the role gate that shows the page and its navigation item, and the Excel export of exactly the figures the page shows.</summary>
public class ManagementDashboardWebTests
{
    private static ManagementDashboardDto Data()
    {
        ManagementCompanyRow Row(ManagementGroup? c, int total) => new(c, total, total - 1, 1, 1, 3, 1, 1, 0, 4, 1);
        return ManagementDashboardAppService.Assemble(
            [Row(ManagementGroup.TigerProperties, 3), Row(ManagementGroup.Tasleeh, 2), Row(ManagementGroup.Leasing, 9), Row(null, 6)],
            new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), new DateTime(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc), reviewsAreTest: false);
    }

    private static string Sheet(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void Export_IsAValidWorkbook_WithOneRowPerGroupUnclassifiedAndOverall()
    {
        var data = Data();

        var xml = Sheet(Workbook.Write(data));

        foreach (var header in Workbook.Headers) Assert.Contains(header, xml);
        foreach (var name in new[] { "Tiger Properties", "Tasleeh", "Leasing (Sabeel &amp; Hirmas)", "Unclassified", "All Companies" }) Assert.Contains(name, xml);
        // Sabeel and Hirmas are never exported as rows of their own.
        Assert.DoesNotContain(">Sabeel<", xml);
        Assert.DoesNotContain(">Hirmas<", xml);
        Assert.Equal(5, Workbook.Rows(data).Count);
        Assert.Contains("2026-09-01 to 2026-09-10", xml);
        Assert.Equal(20, data.Overall.TotalTickets);
        Assert.Equal(data.Overall.TotalTickets, Workbook.Rows(data).Where(r => r.CompanyKey != "All").Sum(r => r.TotalTickets));
    }

    [Fact]
    public void Export_LeavesANullFigureEmpty_NeverAZero()
    {
        var empty = ManagementDashboardAppService.Assemble([], new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), DateTime.UtcNow, false);

        var xml = Sheet(Workbook.Write(empty));

        Assert.DoesNotContain("<v>0.0</v>", xml);
    }

    [Fact]
    public void Export_FileNameCarriesTheUaeRange() =>
        Assert.Equal("management-dashboard_2026-09-01_2026-09-10.xlsx", Workbook.FileName(Data()));

    [Theory]
    [InlineData("CS Manager", true)]
    [InlineData("General Manager", true)]
    [InlineData("Chairman/CEO", true)]
    [InlineData("System Administrator", true)]
    [InlineData("CS Agent", false)]
    [InlineData("CS Supervisor", false)]
    [InlineData("Department Head", false)]
    [InlineData("Department Employee", false)]
    [InlineData("Reporting User", false)]
    public void PageAndNavigation_AreShownOnlyToTheManagementRoles(string role, bool expected) =>
        Assert.Equal(expected, Policy.AppliesTo(new WebUser(Guid.NewGuid(), "Someone", [role], null)));

    [Fact]
    public void NobodySignedIn_SeesNothing() => Assert.False(Policy.AppliesTo(null));

    [Fact]
    public void TheRoleListUsesTheExistingRoleNames() =>
        Assert.Equal([Roles.CsManager, Roles.GeneralManager, Roles.ChairmanCeo, Roles.SystemAdministrator], ManagementDashboardAccess.AllowedRoles);
}
