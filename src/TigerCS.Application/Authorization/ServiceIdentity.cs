namespace TigerCS.Application.Authorization;

/// <summary>
/// Configuration of the non-human <b>service identities</b> (the Genesys
/// integration account that TigerGroupWeb signs in as). A service identity is
/// still a "CS Agent" employee in Identity, because the agreed model gives the
/// AI / Genesys agent the CS Agent permission set; what distinguishes it from
/// a human is this list. Listed accounts are confined to the integration
/// surface (see <c>ServiceIdentityRestrictionHandler</c>) and are never shown
/// as people (Team Performance).
///
/// <para>
/// The ids in <c>Collections:Authorization:IntegrationEmployeeIds</c> are
/// service identities too, so an account granted the Collections integration
/// grant is automatically confined; <see cref="EmployeeIds"/> lets an
/// environment without Collections name the Genesys account on its own.
/// </para>
/// </summary>
public sealed class ServiceIdentityOptions
{
    public const string SectionName = "Authorization:ServiceIdentity";

    /// <summary>TigerCS employee ids of integration service accounts.</summary>
    public List<Guid> EmployeeIds { get; set; } = [];
}

/// <summary>Answers whether an employee is a configured non-human service identity.</summary>
public interface IServiceIdentityRegistry
{
    bool IsServiceIdentity(Guid employeeId);

    IReadOnlyCollection<Guid> ServiceIdentityIds { get; }

    /// <summary>
    /// True when the employee must NEVER be given a ticket: every configured service identity (the Genesys integration account, the Collections
    /// integration accounts, <c>Authorization:ServiceIdentity:EmployeeIds</c>) plus the Queueing System's own integration account
    /// (<c>QueueingIntegration:ServiceAccountEmployeeId</c>), whether or not it was also listed as a service identity. These accounts authenticate and
    /// create / update tickets through the integration APIs; they are not people and never an owner. This is the single question every assignment
    /// path (automatic, round robin, rule, fallback, manual assign, transfer, reassign, claim, hand-off) and every assignee list asks. It deliberately
    /// does not widen <see cref="IsServiceIdentity"/>, which also confines an account to the integration surface and shapes its visibility.
    /// </summary>
    bool IsAssignmentExcluded(Guid employeeId) => IsServiceIdentity(employeeId);
}
