using TigerCS.Application.Abstractions;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// Confirms the Leasing Location of a Leasing Customer Services ticket - the manual route for tickets that arrived without one (automated intake) and for
/// every historical Leasing ticket, which stay Unclassified until someone authorized decides. The company is derived from the location
/// (<see cref="TicketCompanyRules"/>), never typed in, and a department transfer never changes it.
/// </summary>
/// <remarks>
/// Authorized: the cross-department supervisory roles (CS Supervisor, CS Manager, General Manager; System Administrator through the central override) and a
/// Department Head of the ticket's current department. Only a ticket that is, or was raised in, Leasing Customer Services takes a location, and only an
/// Unclassified or Sabeel / Hermas ticket (a Tiger Properties or Tasleeh company is never rewritten here).
/// </remarks>
public sealed class TicketCompanyAppService(
    ITicketRepository ticketRepository,
    IDepartmentRepository departmentRepository,
    IUserDepartmentAssignmentRepository userDepartmentAssignmentRepository,
    ITicketingUnitOfWork unitOfWork,
    IAuditEntryWriter auditWriter)
{
    /// <summary>
    /// A Leasing Location applies to a ticket raised in, or now held by, Leasing Customer Services whose company is Unclassified or Sabeel / Hermas. A Tiger Properties or
    /// Tasleeh ticket, and a ticket that never belonged to Leasing, takes none. One rule for the action and for the page that offers it.
    /// </summary>
    public static bool IsLeasingLocationApplicable(Ticket ticket, string? originatingDepartmentCode, string? currentDepartmentCode) =>
        (TicketCompanyRules.IsLeasingDepartment(originatingDepartmentCode) || TicketCompanyRules.IsLeasingDepartment(currentDepartmentCode))
        && (ticket.Company is null || TicketCompanyRules.IsLeasingCompany(ticket.Company));

    public async Task<TicketMutationResult> SetLeasingLocationAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, long ticketId, SetLeasingLocationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        var authorized = await AuthorizationGate.EvaluateAsync(callerRoles, async () =>
            !Roles.IsReadOnlyCaller(callerRoles)
            && (callerRoles.Any(TicketRoleSets.CrossDepartmentSupervisory.Contains)
                || (callerRoles.Contains(Roles.DepartmentHead)
                    && await userDepartmentAssignmentRepository.ExistsAsync(callerEmployeeId, ticket.CurrentDepartmentId, cancellationToken))));
        if (!authorized)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        if (!TicketCompanyRules.TryParseLeasingLocation(request.LeasingLocation, out var location))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.LeasingLocationInvalid);
        }

        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        // Only a Leasing ticket: raised in, or currently held by, Leasing Customer Services; and only an Unclassified or Sabeel/Hermas company.
        var origin = await departmentRepository.GetByIdAsync(ticket.OriginatingDepartmentId, cancellationToken);
        var current = ticket.CurrentDepartmentId == ticket.OriginatingDepartmentId
            ? origin
            : await departmentRepository.GetByIdAsync(ticket.CurrentDepartmentId, cancellationToken);
        if (!IsLeasingLocationApplicable(ticket, origin?.Code, current?.Code))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.CompanyNotApplicable);
        }

        var before = ticket.Company is { } c ? TicketCompanyRules.DisplayName(c) : TicketCompanyRules.UnclassifiedLabel;
        var correlationId = Guid.NewGuid();

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
        ticketRepository.SetRowVersion(ticket, request.RowVersion);
        try
        {
            ticket.ConfirmLeasingLocation(location);
            await auditWriter.WriteAsync(
                callerEmployeeId, "SetLeasingLocation", "Ticket", ticket.TicketId.ToString(),
                beforeValue: $"Company={before}",
                afterValue: $"Company={TicketCompanyRules.DisplayName(ticket.Company!.Value)};LeasingLocation={location}",
                correlationId, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }
}
