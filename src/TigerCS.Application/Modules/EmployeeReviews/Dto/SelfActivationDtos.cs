namespace TigerCS.Application.Modules.EmployeeReviews.Dto;

/// <summary>One of the caller's own review tablets. Never carries a code, a hash or a token: a code is returned only by the request that creates it.</summary>
/// <param name="DeviceId">The tablet.</param>
/// <param name="DeviceName">Its name.</param>
/// <param name="HasCredential">The tablet is activated; a new code switches that activation off, so the request must confirm it.</param>
/// <param name="IsSwitchedOff">An administrator deactivated or revoked it; only an administrator can bring it back.</param>
/// <param name="ActivationPending">A code is waiting to be entered on it.</param>
/// <param name="ActivationCodeExpiresAtUtc">When that code stops working.</param>
/// <param name="LastSeenAtUtc">When the tablet last called in.</param>
public sealed record MyReviewTabletDto(
    Guid DeviceId,
    string DeviceName,
    bool HasCredential,
    bool IsSwitchedOff,
    bool ActivationPending,
    DateTime? ActivationCodeExpiresAtUtc,
    DateTime? LastSeenAtUtc);

public sealed record MyReviewTabletsDto(IReadOnlyList<MyReviewTabletDto> Tablets);

/// <summary>Deliberately has no employee field: the employee is always the signed-in caller.</summary>
/// <param name="DeviceId">Which of the caller's own tablets; needed only when they have more than one in use.</param>
/// <param name="ConfirmReplaceActiveCredential">Required when the tablet is already activated.</param>
public sealed record GenerateMyActivationCodeRequestDto(Guid? DeviceId = null, bool ConfirmReplaceActiveCredential = false);

public sealed record MyActivationCodeDto(Guid DeviceId, string DeviceName, string ActivationCode, DateTime ExpiresAtUtc);

public enum SelfActivationOutcome
{
    Success,
    NotCustomerService,
    NotFound,
    ConfirmationRequired,
    Conflict,
    TooManyRequests
}

public sealed record SelfActivationResult<T>(SelfActivationOutcome Outcome, T? Value = default, string? Error = null)
{
    public bool IsSuccess => Outcome == SelfActivationOutcome.Success;
}
