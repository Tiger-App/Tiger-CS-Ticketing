using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.EmployeeReviews.Abstractions;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Domain.Modules.EmployeeReviews;

namespace TigerCS.Application.Modules.EmployeeReviews.Services;

/// <summary>
/// A Customer Service employee generating the activation code for a rating tablet an administrator has <b>assigned to them</b>. The code is the same 8-character, 24-hour,
/// single-use code the administrator issues, stored only as a salted hash and returned exactly once.
/// <list type="bullet">
/// <item><b>Ownership.</b> No method takes an employee from the request: <c>employeeId</c> is the authenticated caller. A tablet id that is not
/// the caller's own answers <see cref="SelfActivationOutcome.NotFound"/>, exactly like one that does not exist.</item>
/// <item><b>Eligibility.</b> Only members of the Customer Service department (see <see cref="IEmployeeReviewRepository.IsCustomerServiceEmployeeAsync"/>).</item>
/// <item><b>No registration.</b> Only the administrator registers and assigns tablets; with none assigned nothing is created.</item>
/// <item><b>Administrator control stands.</b> A tablet an administrator deactivated or revoked cannot be brought back from here.</item>
/// <item><b>Traceable.</b> Every issuance is audited under the employee's own id with a <c>SelfService…</c> action, and is rate limited.</item>
/// </list>
/// </summary>
public sealed class EmployeeReviewSelfActivationService(
    IEmployeeReviewRepository repository,
    IAuditEntryWriter auditWriter,
    TimeProvider timeProvider)
{
    private const string EntityType = "EmployeeReviewDevice";
    public const int MaxCodesPerWindow = 10;
    public static readonly TimeSpan CodeWindow = TimeSpan.FromHours(1);

    public const string NoDeviceMessage = "No rating device assigned. Please contact your administrator.";
    private const string NotEligibleMessage = "Rating Activation is for Customer Service department employees.";
    private const string SwitchedOffMessage = "An administrator has switched your tablet off. Ask a System Administrator to restore it.";
    private const string RacedMessage = "Your tablet was changed at the same moment. Reload the page and try again.";

    public async Task<SelfActivationResult<MyReviewTabletsDto>> GetAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        if (!await repository.IsCustomerServiceEmployeeAsync(employeeId, cancellationToken))
        {
            return new(SelfActivationOutcome.NotCustomerService);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var devices = await repository.ListDevicesForEmployeeAsync(employeeId, cancellationToken);
        return new(SelfActivationOutcome.Success, new MyReviewTabletsDto([.. devices.Select(d => new MyReviewTabletDto(
            d.Id, d.DeviceName, d.TokenHash is not null, !d.IsActive, d.HasRedeemableActivationCode(now), d.ActivationCodeExpiresAtUtc, d.LastSeenAtUtc))]));
    }

    public async Task<SelfActivationResult<MyActivationCodeDto>> GenerateAsync(
        Guid employeeId, GenerateMyActivationCodeRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!await repository.IsCustomerServiceEmployeeAsync(employeeId, cancellationToken))
        {
            return new(SelfActivationOutcome.NotCustomerService, Error: NotEligibleMessage);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var devices = await repository.ListDevicesForEmployeeAsync(employeeId, cancellationToken);

        EmployeeReviewDevice device;
        if (request.DeviceId is { } requested)
        {
            var mine = devices.FirstOrDefault(d => d.Id == requested);
            if (mine is null)
            {
                return new(SelfActivationOutcome.NotFound, Error: "That tablet was not found.");
            }

            device = mine;
        }
        else if (devices.Count == 0)
        {
            return new(SelfActivationOutcome.NotFound, Error: NoDeviceMessage);
        }
        else
        {
            var on = devices.Where(d => d.IsActive).ToList();
            if (on.Count > 1)
            {
                return new(SelfActivationOutcome.Conflict, Error: "You have more than one tablet. Choose which one needs the code.");
            }

            device = on.Count == 1 ? on[0] : devices[0];
        }

        if (!device.IsActive)
        {
            return new(SelfActivationOutcome.Conflict, Error: SwitchedOffMessage);
        }

        var replacesActiveCredential = device.TokenHash is not null;
        if (replacesActiveCredential && !request.ConfirmReplaceActiveCredential)
        {
            return new(SelfActivationOutcome.ConfirmationRequired,
                Error: "Your tablet is already activated. It keeps working until the new code is entered on a device, which then takes over. Confirm to continue.");
        }

        // Counted only for a request that would issue a code, with the same database-backed counter the activation limits use.
        if (await repository.RegisterActivationAttemptAsync("self:" + employeeId.ToString("N"), CodeWindow, now, cancellationToken) > MaxCodesPerWindow)
        {
            return new(SelfActivationOutcome.TooManyRequests, Error: "Too many codes generated. Try again later.");
        }

        var expiresAt = now + ActivationCode.Lifetime;
        var (code, salt, hash) = await ActivationCodeIssuer.NewAsync(repository, now, cancellationToken);

        device.IssueActivationCode(hash, salt, expiresAt, replacesActiveCredential, now);
        var action = replacesActiveCredential ? "SelfServiceReactivateReviewDevice" : "SelfServiceIssueReviewDeviceActivationCode";

        await auditWriter.WriteAsync(
            employeeId, action, EntityType, device.Id.ToString(), replacesActiveCredential ? "credential active" : null,
            $"employee={employeeId};activationExpires={expiresAt:O}", Guid.NewGuid(), cancellationToken);

        return await repository.TrySaveChangesAsync(cancellationToken)
            ? new(SelfActivationOutcome.Success, new MyActivationCodeDto(device.Id, device.DeviceName, code, expiresAt))
            : new(SelfActivationOutcome.Conflict, Error: RacedMessage);
    }
}
