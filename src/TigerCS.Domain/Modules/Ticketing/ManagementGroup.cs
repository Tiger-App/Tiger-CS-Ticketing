namespace TigerCS.Domain.Modules.Ticketing;

/// <summary>
/// The group a ticket is reported under on the Management Dashboard. A <b>reporting-only</b> grouping derived at read time - never persisted, so it needs no
/// migration - because Sabeel and Hirmas cannot yet be separated reliably: every Leasing Customer Services ticket is one <see cref="Leasing"/> group.
/// The persisted <c>Tickets.Company</c> and the Leasing Location are untouched and stay available for a future split.
/// </summary>
public enum ManagementGroup : byte
{
    TigerProperties = 1,
    Tasleeh = 2,
    Leasing = 3
}

/// <summary>
/// The single source of the Management Dashboard grouping, by the ticket's <b>current department only</b> - never <c>Tickets.Company</c> or the Leasing Location, so
/// historical and new tickets group identically and nothing is persisted or backfilled (the SQL in <c>ManagementGrouping</c> mirrors it, and a test proves they agree):
/// <list type="bullet">
/// <item><description><b>Tiger Properties</b>: <c>CS</c>, <c>COL</c>, <c>REG</c>, <c>HO</c>, <c>CC</c> and <c>ACC</c>.</description></item>
/// <item><description><b>Tasleeh</b>: <c>FM</c>.</description></item>
/// <item><description><b>Leasing (Sabeel &amp; Hirmas)</b>: <c>LCS</c>.</description></item>
/// <item><description>A missing or unknown department has no group: <c>null</c>, shown as Unclassified. All eight existing departments are covered.</description></item>
/// </list>
/// </summary>
public static class ManagementGroupRules
{
    public static readonly IReadOnlyList<ManagementGroup> All = [ManagementGroup.TigerProperties, ManagementGroup.Tasleeh, ManagementGroup.Leasing];

    public static readonly IReadOnlyList<string> TigerPropertiesDepartmentCodes = ["CS", "COL", "REG", "HO", "CC", "ACC"];
    public static readonly IReadOnlyList<string> TasleehDepartmentCodes = ["FM"];
    public static readonly IReadOnlyList<string> LeasingDepartmentCodes = ["LCS"];

    /// <param name="currentDepartmentCode">The code of the ticket's current department.</param>
    public static ManagementGroup? Of(string? currentDepartmentCode) =>
        currentDepartmentCode?.Trim().ToUpperInvariant() switch
        {
            "CS" or "COL" or "REG" or "HO" or "CC" or "ACC" => ManagementGroup.TigerProperties,
            "FM" => ManagementGroup.Tasleeh,
            "LCS" => ManagementGroup.Leasing,
            _ => null
        };

    public static string DisplayName(ManagementGroup group) => group switch
    {
        ManagementGroup.TigerProperties => "Tiger Properties",
        ManagementGroup.Tasleeh => "Tasleeh",
        ManagementGroup.Leasing => "Leasing (Sabeel & Hirmas)",
        _ => group.ToString()
    };
}
