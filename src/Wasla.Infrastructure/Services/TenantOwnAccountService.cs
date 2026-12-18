using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Each change is a single conditional <c>UPDATE</c> of the session's own row, applied only while the user is active with
/// the session's security stamp; a password change also requires the password hash that was verified to still be the
/// stored one. So a session that was ended, or a password that was changed by another request, between the check and the
/// write changes nothing, without a transaction held across the bcrypt work.
/// </summary>
public sealed class TenantOwnAccountService : ITenantOwnAccountService
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IPasswordPolicy _passwordPolicy;
    private readonly TimeProvider _time;

    public TenantOwnAccountService(ITenantDbContextFactory dbFactory, IPasswordPolicy passwordPolicy, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _passwordPolicy = passwordPolicy;
        _time = time;
    }

    public async Task<TenantOwnAccountResult> ChangeNameAsync(
        Guid tenantId,
        TenantUserActor self,
        string fullName,
        CancellationToken ct)
    {
        var name = fullName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > TenantOwnAccount.MaxFullNameLength)
            return TenantOwnAccountResult.InvalidName();

        if (!IsSession(self))
            return TenantOwnAccountResult.SessionNotCurrent();

        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var updated = await db.AppUsers
            .Where(u => u.Id == self.UserId && u.IsActive && u.SecurityStamp == self.SecurityStamp)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.FullName, name)
                .SetProperty(u => u.UpdatedAt, now), ct)
            .ConfigureAwait(false);

        return updated == 1 ? TenantOwnAccountResult.Updated() : TenantOwnAccountResult.SessionNotCurrent();
    }

    public async Task<TenantOwnAccountResult> ChangePasswordAsync(
        Guid tenantId,
        TenantUserActor self,
        string currentPassword,
        string newPassword,
        CancellationToken ct)
    {
        var policy = _passwordPolicy.Validate(newPassword);
        if (!policy.IsValid)
            return TenantOwnAccountResult.InvalidPassword(policy.Errors);

        if (!IsSession(self))
            return TenantOwnAccountResult.SessionNotCurrent();

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var user = await db.AppUsers
            .AsNoTracking()
            .Where(u => u.Id == self.UserId && u.IsActive && u.SecurityStamp == self.SecurityStamp)
            .Select(u => new { u.PasswordHash })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (user is null)
            return TenantOwnAccountResult.SessionNotCurrent();

        if (string.IsNullOrEmpty(currentPassword) || !Verifies(currentPassword, user.PasswordHash))
            return TenantOwnAccountResult.WrongCurrentPassword();

        // BCrypt is slow on purpose; it runs before the write, which holds no lock while it does.
        var newHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        var newStamp = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        var oldHash = user.PasswordHash;
        var updated = await db.AppUsers
            .Where(u => u.Id == self.UserId
                        && u.IsActive
                        && u.SecurityStamp == self.SecurityStamp
                        && u.PasswordHash == oldHash)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, newHash)
                // Ends every existing session of this user, the calling one included (see TenantSessionValidator).
                .SetProperty(u => u.SecurityStamp, newStamp)
                .SetProperty(u => u.UpdatedAt, now), ct)
            .ConfigureAwait(false);

        return updated == 1 ? TenantOwnAccountResult.Updated() : TenantOwnAccountResult.SessionNotCurrent();
    }

    /// <summary>A stored hash that cannot be read verifies no password, as a wrong one.</summary>
    private static bool Verifies(string password, string hash)
    {
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (BCrypt.Net.SaltParseException)
        {
            return false;
        }
    }

    private static bool IsSession(TenantUserActor self) =>
        self.UserId != Guid.Empty && self.SecurityStamp != Guid.Empty;
}
