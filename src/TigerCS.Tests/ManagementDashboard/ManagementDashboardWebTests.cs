// TigerCS.Web is referenced under an alias - see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.IO.Compression;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using Workbook = TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.ManagementDashboardWorkbook;
using Policy = TigerCsWeb::TigerCS.Web.Services.Auth.ManagementDashboardPolicy;
using WebUser = TigerCsWeb::TigerCS.Web.Services.Auth.CurrentUser;

using ViewerPermissions = TigerCsWeb::TigerCS.Web.Services.Auth.ViewerPermissions;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The Web half: the role gate that shows the page and its navigation item, and the Excel export of exactly the figures the page shows.</summary>
public class ManagementDashboardWebTests
{
    private static readonly ManagementStructure Structure = new(
    [
        new(1, "TigerProperties", "Tiger Properties", TicketCompany.TigerProperties, [new(1, "Customer Service", false)]),
        new(2, "Tasleeh", "Tasleeh", TicketCompany.Tasleeh, [new(2, "Facilities Management", false)]),
        new(3, "Sabeel", "Sabeel", TicketCompany.Sabeel, [new(3, "Leasing Customer Services", true)]),
        new(4, "Hirmas", "Hirmas", TicketCompany.Hermas, [new(3, "Leasing Customer Services", true)])
    ]);

    private static ManagementDashboardDto Data()
    {
        ManagementCompanyRow Row(int? c, int total, int? department) => new(c, total, total - 1, 1, 1, 3, 1, 1, 0, 4, 1, DepartmentId: department);
        return ManagementDashboardAppService.Assemble(
            Structure, [Row(1, 3, 1), Row(2, 2, 2), Row(3, 5, 3), Row(4, 4, 3), Row(null, 6, null)],
            new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), new DateTime(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc), reviewsAreTest: false);
    }

    private static string Sheet(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void Export_IsAValidWorkbook_WithOneRowPerCompanyUnclassifiedAndOverall()
    {
        var data = Data();

        var xml = Sheet(Workbook.Write(data));

        foreach (var header in Workbook.Headers) Assert.Contains(header, xml);
        foreach (var name in new[] { "Tiger Properties", "Tasleeh", "Sabeel", "Hirmas", "Unclassified", "All Companies" }) Assert.Contains(name, xml);
        Assert.Equal(6, Workbook.Rows(data).Count);
        Assert.Contains("2026-09-01 to 2026-09-10", xml);
        Assert.Equal(20, data.Overall.TotalTickets);
        Assert.Equal(data.Overall.TotalTickets, Workbook.Rows(data).Where(r => r.CompanyKey != "All").Sum(r => r.TotalTickets));
    }

    [Fact]
    public void Export_LeavesANullFigureEmpty_NeverAZero()
    {
        var empty = ManagementDashboardAppService.Assemble(Structure, [], new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), DateTime.UtcNow, false);

        var xml = Sheet(Workbook.Write(empty));

        Assert.DoesNotContain("<v>0.0</v>", xml);
    }

    [Fact]
    public void Export_CarriesTheDepartmentSourceAndClosureSheets_AndTheFilters()
    {
        var data = Data() with
        {
            Sources = [new(1, "Phone", 7)],
            ClosedBy = [new("Human", 3), new("Customer", 0)],
            Employees = [new(Guid.NewGuid(), "Sara Closer", 3)]
        };

        var bytes = Workbook.Write(data, new("Hirmas", "Leasing Customer Services", "Dubai"));

        using var zip = new ZipArchive(new MemoryStream(bytes));
        string Part(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }

        var book = Part("xl/workbook.xml");
        foreach (var sheet in new[] { "Departments", "Tickets by Source", "Closed By", "Employee Closures" }) Assert.Contains($"name=\"{sheet}\"", book);
        Assert.Contains("Company: Hirmas · Department: Leasing Customer Services · Emirate (campaigns only): Dubai", Part("xl/worksheets/sheet1.xml"));
        Assert.Contains("Leasing Customer Services", Part("xl/worksheets/sheet2.xml"));
        Assert.Contains("Phone", Part("xl/worksheets/sheet3.xml"));
        Assert.Contains("Not recorded", Part("xl/worksheets/sheet4.xml"));
        Assert.Contains("Sara Closer", Part("xl/worksheets/sheet5.xml"));
    }

    [Fact]
    public void Export_FileNameCarriesTheUaeRange() =>
        Assert.Equal("management-dashboard_2026-09-01_2026-09-10.xlsx", Workbook.FileName(Data()));

    [Theory]
    [InlineData("CS Manager", true)]
    [InlineData("Management", true)]
    [InlineData("General Manager", false)]
    [InlineData("Chairman/CEO", false)]
    [InlineData("System Administrator", true)]
    [InlineData("CS Agent", false)]
    [InlineData("CS Supervisor", false)]
    [InlineData("Department Head", false)]
    [InlineData("Department Employee", false)]
    [InlineData("Reporting User", false)]
    public void TheNavigationItem_IsForManagementCsManagerAndSystemAdministratorOnly(string role, bool expected) =>
        Assert.Equal(expected, Policy.ShowsInNavigation(new WebUser(Guid.NewGuid(), "Someone", [role], null), ViewerPermissions.None));

    [Theory]
    [InlineData("CS Manager", null, true)]
    [InlineData("Management", null, true)]
    [InlineData("System Administrator", null, true)]
    [InlineData("General Manager", null, false)]
    [InlineData("General Manager", PermissionEffect.Grant, true)]
    [InlineData("Chairman/CEO", null, false)]
    [InlineData("Chairman/CEO", PermissionEffect.Grant, true)]
    [InlineData("CS Agent", PermissionEffect.Grant, false)]
    [InlineData("Department Head", PermissionEffect.Grant, false)]
    [InlineData("Reporting User", PermissionEffect.Grant, false)]
    [InlineData("CS Manager", PermissionEffect.Deny, false)]
    public void Access_IsByRole_OrByExplicitGrantForGeneralManagerAndChairman(string role, PermissionEffect? effect, bool expected) =>
        Assert.Equal(expected, ManagementDashboardAccess.IsAllowed([role], effect));

    [Fact]
    public void NobodySignedIn_SeesNothing() => Assert.False(Policy.ShowsInNavigation(null, ViewerPermissions.None));
}
