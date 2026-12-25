namespace TigerCS.Domain.Modules.Ticketing;

/// <summary>
/// The Customer Service departments of every company: <c>CS</c> (Tiger Properties), <c>LCS</c> (Leasing, shared by Sabeel and Hirmas),
/// <c>HCS</c> (Hirmas) and <c>SCS</c> (Sabeel). Tasleeh has none (Facilities Management only). A new Customer Service department is added here.
/// </summary>
public static class CustomerServiceDepartments
{
    public const string TigerPropertiesCode = "CS";

    public static IReadOnlyList<string> Codes { get; } =
    [
        TigerPropertiesCode,
        TicketCompanyRules.LeasingDepartmentCode,
        TicketCompanyRules.HirmasCustomerServicesCode,
        TicketCompanyRules.SabeelCustomerServicesCode
    ];
}
