using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The approved department-to-company mapping of the Management Dashboard: the current department code alone decides the group.</summary>
public sealed class ManagementGroupRulesTests
{
    [Theory]
    [InlineData("CS", ManagementGroup.TigerProperties)]
    [InlineData("COL", ManagementGroup.TigerProperties)]
    [InlineData("REG", ManagementGroup.TigerProperties)]
    [InlineData("HO", ManagementGroup.TigerProperties)]
    [InlineData("CC", ManagementGroup.TigerProperties)]
    [InlineData("ACC", ManagementGroup.TigerProperties)]
    [InlineData("FM", ManagementGroup.Tasleeh)]
    [InlineData("LCS", ManagementGroup.Leasing)]
    [InlineData("lcs", ManagementGroup.Leasing)]
    [InlineData(" acc ", ManagementGroup.TigerProperties)]
    public void EveryExistingDepartment_MapsToItsApprovedGroup(string code, ManagementGroup expected) =>
        Assert.Equal(expected, ManagementGroupRules.Of(code));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("ZZ")]
    [InlineData("LEASING")]
    public void AMissingOrUnknownDepartment_IsUnclassified(string? code) =>
        Assert.Null(ManagementGroupRules.Of(code));

    [Fact]
    public void ListedCodes_AreTheApprovedMapping()
    {
        Assert.Equal(["CS", "COL", "REG", "HO", "CC", "ACC"], ManagementGroupRules.TigerPropertiesDepartmentCodes);
        Assert.Equal(["FM"], ManagementGroupRules.TasleehDepartmentCodes);
        Assert.Equal(["LCS"], ManagementGroupRules.LeasingDepartmentCodes);
    }

    [Fact]
    public void LeasingIsNamedSabeelAndHirmas() =>
        Assert.Equal("Leasing (Sabeel & Hirmas)", ManagementGroupRules.DisplayName(ManagementGroup.Leasing));
}
