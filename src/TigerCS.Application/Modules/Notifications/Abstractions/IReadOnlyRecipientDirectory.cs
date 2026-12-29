namespace TigerCS.Application.Modules.Notifications.Abstractions;

/// <summary>
/// The accounts that must never receive an operational message: holders of the read-only Management role. Asked explicitly before sending, so
/// giving such an account an e-mail address or phone number does not start messages to it.
/// </summary>
public interface IReadOnlyRecipientDirectory
{
    Task<bool> IsReadOnlyEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default);

    Task<bool> IsReadOnlyEmailAsync(string address, CancellationToken cancellationToken = default);

    Task<bool> IsReadOnlyPhoneAsync(string phone, CancellationToken cancellationToken = default);
}
