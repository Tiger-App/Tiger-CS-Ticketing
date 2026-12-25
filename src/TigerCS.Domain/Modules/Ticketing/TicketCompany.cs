namespace TigerCS.Domain.Modules.Ticketing;

/// <summary>
/// The group company a ticket belongs to (Management Dashboard). Persisted on the ticket as <c>Tickets.Company</c> (tinyint, null = Unclassified) at the
/// moment the ticket is created or classified, and never changed by a department transfer. The numeric values are stored: never renumber.
/// </summary>
public enum TicketCompany : byte
{
    TigerProperties = 1,
    Tasleeh = 2,
    Sabeel = 3,
    Hermas = 4
}

/// <summary>The Leasing Customer Services (LCS) location an agent confirms for a leasing ticket. It, not any CRM project name, decides the Leasing company.</summary>
public enum LeasingLocation : byte
{
    Sharjah = 1,
    Dubai = 2
}

/// <summary>
/// The single source of the company rules - no CRM, project name, customer residence or property mapping is ever consulted.
/// <list type="bullet">
/// <item><description>Customer Services (<c>CS</c>) and Collections (<c>COL</c>) → Tiger Properties.</description></item>
/// <item><description>Facilities Management (<c>FM</c>, the Maintenance business) → Tasleeh.</description></item>
/// <item><description>Leasing Customer Services (<c>LCS</c>): Sharjah → Sabeel, Dubai → Hirmas, by the Leasing Location chosen on the ticket.</description></item>
/// <item><description>Hirmas Customer Services (<c>HCS</c>) → Hirmas; Sabeel Customer Services (<c>SCS</c>) → Sabeel.</description></item>
/// <item><description>Any other department has no company: the ticket stays Unclassified rather than being given a wrong one.</description></item>
/// </list>
/// </summary>
public static class TicketCompanyRules
{
    public const string LeasingDepartmentCode = "LCS";

    /// <summary>
    /// Management Dashboard reporting only, for now: every Leasing ticket, whatever its emirate, is reported under this company. Nothing stored changes.
    /// Null restores the Sharjah (Sabeel) / Dubai (Hirmas) split.
    /// </summary>
    public static readonly TicketCompany? LeasingReportingCompany = TicketCompany.Sabeel;

    public static readonly IReadOnlyList<TicketCompany> All =
        [TicketCompany.TigerProperties, TicketCompany.Tasleeh, TicketCompany.Sabeel, TicketCompany.Hermas];

    public static bool IsLeasingDepartment(string? departmentCode) =>
        string.Equals(departmentCode?.Trim(), LeasingDepartmentCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>The company a department decides on its own; null for Leasing (needs a location) and for every unmapped department.</summary>
    public static TicketCompany? FromDepartmentCode(string? departmentCode) =>
        departmentCode?.Trim().ToUpperInvariant() switch
        {
            "CS" => TicketCompany.TigerProperties,
            "COL" => TicketCompany.TigerProperties,
            "FM" => TicketCompany.Tasleeh,
            _ => CustomerServicesCompany(departmentCode)
        };

    public const string HirmasCustomerServicesCode = "HCS";
    public const string SabeelCustomerServicesCode = "SCS";

    /// <summary>The company that owns a Customer Services department of its own (<c>HCS</c>, <c>SCS</c>); null for every other department.</summary>
    public static TicketCompany? CustomerServicesCompany(string? departmentCode) =>
        departmentCode?.Trim().ToUpperInvariant() switch
        {
            HirmasCustomerServicesCode => TicketCompany.Hermas,
            SabeelCustomerServicesCode => TicketCompany.Sabeel,
            _ => null
        };

    public static TicketCompany FromLeasingLocation(LeasingLocation location) =>
        location == LeasingLocation.Sharjah ? TicketCompany.Sabeel : TicketCompany.Hermas;

    /// <summary>The Leasing Location a Leasing company implies; null for the other companies.</summary>
    public static LeasingLocation? ToLeasingLocation(TicketCompany? company) => company switch
    {
        TicketCompany.Sabeel => LeasingLocation.Sharjah,
        TicketCompany.Hermas => LeasingLocation.Dubai,
        _ => null
    };

    public static bool IsLeasingCompany(TicketCompany? company) => company is TicketCompany.Sabeel or TicketCompany.Hermas;

    /// <summary>Parses "Sharjah" / "Dubai" (case-insensitive, trimmed). Anything else - including numbers - is not a location.</summary>
    public static bool TryParseLeasingLocation(string? value, out LeasingLocation location)
    {
        location = default;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || char.IsDigit(text[0]))
        {
            return false;
        }

        return Enum.TryParse(text, ignoreCase: true, out location) && Enum.IsDefined(location);
    }

    public static string DisplayName(TicketCompany company) => company switch
    {
        TicketCompany.TigerProperties => "Tiger Properties",
        TicketCompany.Tasleeh => "Tasleeh",
        TicketCompany.Sabeel => "Sabeel",
        TicketCompany.Hermas => "Hirmas",
        _ => company.ToString()
    };

    public const string UnclassifiedLabel = "Unclassified";

    /// <summary>What a creation request resolves to for the department the ticket is created in.</summary>
    public enum CreationDecision
    {
        /// <summary>The company is known (department-decided, or Leasing with a valid location).</summary>
        Assigned,

        /// <summary>A department with no company: Unclassified, nothing to do.</summary>
        NoCompany,

        /// <summary>Leasing with no location from an automated intake: created without a company, to be confirmed later.</summary>
        AwaitingLocation,

        /// <summary>Leasing, a person or API caller gave no location: refused.</summary>
        LocationRequired,

        /// <summary>A location was given but is not Sharjah or Dubai.</summary>
        LocationInvalid,

        /// <summary>A location was given for a department that is not Leasing (manual / API callers only).</summary>
        LocationNotApplicable
    }

    /// <param name="departmentCode">The department the ticket is created in.</param>
    /// <param name="leasingLocation">The raw requested location, or null.</param>
    /// <param name="automatedIntake">True for AI / Genesys / integration intake, which may legitimately not know the location yet.</param>
    public static (CreationDecision Decision, TicketCompany? Company) DecideForCreation(
        string? departmentCode, string? leasingLocation, bool automatedIntake)
    {
        var hasLocation = !string.IsNullOrWhiteSpace(leasingLocation);
        if (!IsLeasingDepartment(departmentCode))
        {
            if (hasLocation && !automatedIntake)
            {
                return (CreationDecision.LocationNotApplicable, null);
            }

            return FromDepartmentCode(departmentCode) is { } company
                ? (CreationDecision.Assigned, company)
                : (CreationDecision.NoCompany, null);
        }

        if (!hasLocation)
        {
            return automatedIntake ? (CreationDecision.AwaitingLocation, null) : (CreationDecision.LocationRequired, null);
        }

        if (!TryParseLeasingLocation(leasingLocation, out var location))
        {
            // An AI that sends garbage is treated like one that sent nothing: the ticket must not be lost, and no company is guessed.
            return automatedIntake ? (CreationDecision.AwaitingLocation, null) : (CreationDecision.LocationInvalid, null);
        }

        return (CreationDecision.Assigned, FromLeasingLocation(location));
    }
}
