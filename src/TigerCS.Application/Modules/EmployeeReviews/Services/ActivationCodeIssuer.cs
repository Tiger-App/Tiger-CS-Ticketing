using TigerCS.Application.Modules.EmployeeReviews.Abstractions;

namespace TigerCS.Application.Modules.EmployeeReviews.Services;

/// <summary>The one way an activation code is made, for both administrator and self-service issuance.</summary>
internal static class ActivationCodeIssuer
{
    /// <summary>A fresh code with its salt and hash. Re-draws in the (≈ 1 in 10^11) case that it equals the code of another tablet still waiting to be activated.</summary>
    public static async Task<(string Code, byte[] Salt, byte[] Hash)> NewAsync(
        IEmployeeReviewRepository repository, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var pending = await repository.ListRedeemableActivationDevicesAsync(nowUtc, cancellationToken);
        while (true)
        {
            var code = ActivationCode.Generate();
            if (pending.Any(p => ActivationCode.Matches(code, p.ActivationCodeSalt!, p.ActivationCodeHash!)))
            {
                continue;
            }

            var salt = ActivationCode.NewSalt();
            return (code, salt, ActivationCode.Hash(code, salt));
        }
    }
}
