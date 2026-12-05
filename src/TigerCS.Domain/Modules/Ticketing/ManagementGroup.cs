namespace TigerCS.Domain.Modules.Ticketing;

/// <summary>
/// The group a ticket is reported under on the Management Dashboard. A <b>reporting-only</b> grouping derived at read time - never persisted, so it needs no
/// migration - because Sabeel and Hermas cannot yet be separated reliably: every Leasing Customer Services ticket is one <see cref="Leasing"/> group.
/// The persisted <c>Tickets.Company</c> and the Leasing Location are untouched and stay available for a future split.
/// </summary>
public enum ManagementGroup : byte
{
    TigerProperties = 1,
    Tasleeh = 2,
    Leasing = 3
}

/// <summary>
/// The single source of the Management Dashboard grouping (the SQL in the query repositories mirrors it, and a test proves they agree):
/// <list type="bullet">
/// <item><description><b>Leasing (Sabeel &amp; Hermas)</b>: every Leasing Customer Services (<c>LCS</c>) ticket - one that originated in LCS, one currently in LCS that has no company,
/// or one whose saved company is Sabeel or Hermas - whatever its saved company or Leasing Location (a missing location, a historical ticket, a "Pending Location" ticket).</description></item>
/// <item><description><b>Tiger Properties</b>: the other tickets saved as Tiger Properties (Customer Services and Collections).</description></item>
/// <item><description><b>Tasleeh</b>: the other tickets saved as Tasleeh (Facilities Management).</description></item>
/// <item><description>Anything else (a department with no company) has no group: <c>null</c>, shown as Unclassified. An LCS ticket is never in it.</description></item>
/// </list>
/// A department transfer still never moves a ticket between companies: a Customer Services ticket later transferred to LCS stays Tiger Properties.
/// </summary>
public static class ManagementGroupRules
{
    public static readonly IReadOnlyList<ManagementGroup> All = [ManagementGroup.TigerProperties, ManagementGroup.Tasleeh, ManagementGroup.Leasing];

    /// <param name="company">The persisted company, or null.</param>
    /// <param name="originatedInLeasing">The ticket's originating department is Leasing Customer Services.</param>
    /// <param name="currentlyInLeasing">The ticket's current department is Leasing Customer Services.</param>
    public static ManagementGroup? Of(TicketCompany? company, bool originatedInLeasing, bool currentlyInLeasing)
    {
        if (TicketCompanyRules.IsLeasingCompany(company) || originatedInLeasing || (company is null && currentlyInLeasing))
        {
            return ManagementGroup.Leasing;
        }

        return company switch
        {
            TicketCompany.TigerProperties => ManagementGroup.TigerProperties,
            TicketCompany.Tasleeh => ManagementGroup.Tasleeh,
            _ => null
        };
    }

    public static string DisplayName(ManagementGroup group) => group switch
    {
        ManagementGroup.TigerProperties => "Tiger Properties",
        ManagementGroup.Tasleeh => "Tasleeh",
        ManagementGroup.Leasing => "Leasing (Sabeel & Hermas)",
        _ => group.ToString()
    };
}
