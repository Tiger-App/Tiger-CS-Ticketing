using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.Notifications.Abstractions;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.IdentityAndAccess;

/// <summary>Reads the Management role's accounts from Identity. A singleton with its own scope, so the singleton e-mail sender can ask it.</summary>
public sealed class ReadOnlyRecipientDirectory(IServiceScopeFactory scopes) : IReadOnlyRecipientDirectory
{
    public async Task<bool> IsReadOnlyEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default) =>
        (await AccountsAsync(cancellationToken)).Any(a => a.Id == employeeId);

    public async Task<bool> IsReadOnlyEmailAsync(string address, CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(address)
        && (await AccountsAsync(cancellationToken)).Any(a => string.Equals(a.Email, address.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<bool> IsReadOnlyPhoneAsync(string phone, CancellationToken cancellationToken = default)
    {
        var digits = Digits(phone);
        return digits.Length > 0 && (await AccountsAsync(cancellationToken)).Any(a => Digits(a.Phone) == digits);
    }

    // The last nine digits: the same number with or without its country code or leading zero.
    private static string Digits(string? phone)
    {
        var digits = new string((phone ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length > 9 ? digits[^9..] : digits.TrimStart('0');
    }

    private async Task<List<(Guid Id, string? Email, string? Phone)>> AccountsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        var rows = await (
            from membership in db.UserRoles.AsNoTracking()
            join role in db.Roles.AsNoTracking() on membership.RoleId equals role.Id
            join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
            where role.Name == Roles.Management
            select new { user.Id, user.Email, user.PhoneNumber }).ToListAsync(cancellationToken);
        return [.. rows.Select(r => (r.Id, r.Email, r.PhoneNumber))];
    }
}
