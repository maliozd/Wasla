namespace Wasla.Application.Abstractions.Auth;

public enum TenantOwnAccountOutcome
{
    Updated,

    /// <summary>The name is empty after trimming, or longer than <see cref="TenantOwnAccount.MaxFullNameLength"/>.</summary>
    InvalidName,

    /// <summary>The new password does not meet the password policy; see <see cref="TenantOwnAccountResult.PasswordErrors"/>.</summary>
    InvalidPassword,

    /// <summary>The current password was checked and is wrong. Nothing was changed.</summary>
    WrongCurrentPassword,

    /// <summary>
    /// The session's user no longer exists, is inactive, or has another security stamp than the session (their password,
    /// role or active state changed since the request's session check). Nothing was changed, and no password was checked.
    /// </summary>
    SessionNotCurrent
}

public sealed record TenantOwnAccountResult(TenantOwnAccountOutcome Outcome)
{
    public bool Succeeded => Outcome == TenantOwnAccountOutcome.Updated;

    /// <summary>The password policy's resource keys, for <see cref="TenantOwnAccountOutcome.InvalidPassword"/>.</summary>
    public IReadOnlyList<string> PasswordErrors { get; init; } = Array.Empty<string>();

    public static TenantOwnAccountResult Updated() => new(TenantOwnAccountOutcome.Updated);

    public static TenantOwnAccountResult InvalidName() => new(TenantOwnAccountOutcome.InvalidName);

    public static TenantOwnAccountResult InvalidPassword(IReadOnlyList<string> errors) =>
        new(TenantOwnAccountOutcome.InvalidPassword) { PasswordErrors = errors };

    public static TenantOwnAccountResult WrongCurrentPassword() => new(TenantOwnAccountOutcome.WrongCurrentPassword);

    public static TenantOwnAccountResult SessionNotCurrent() => new(TenantOwnAccountOutcome.SessionNotCurrent);
}

public static class TenantOwnAccount
{
    /// <summary>The longest full name a tenant user can have (the <c>AppUsers.FullName</c> column).</summary>
    public const int MaxFullNameLength = 200;
}

/// <summary>
/// The signed-in tenant user's changes to their own account (WAS-301): their full name and their password. Every role may
/// make them; the account is always the session's own user (<see cref="TenantUserActor"/>), never one named by the
/// request, and the role and active state are never changed here. Each change is one conditional update that applies only
/// while the user is still active with the session's security stamp, so a session that was ended in the meantime changes
/// nothing. User management by the Owner stays in <see cref="ITenantUserRoleService"/>.
/// </summary>
public interface ITenantOwnAccountService
{
    /// <summary>
    /// Saves the user's full name, trimmed. The security stamp is kept, so no session ends.
    /// </summary>
    Task<TenantOwnAccountResult> ChangeNameAsync(
        Guid tenantId,
        TenantUserActor self,
        string fullName,
        CancellationToken ct);

    /// <summary>
    /// Checks <paramref name="currentPassword"/> against the user's own password and, when it is right, saves
    /// <paramref name="newPassword"/> and a new security stamp, which ends every session of the user, the calling one
    /// included. The new password is checked against the password policy before the current one is verified, so a
    /// refused new password reveals nothing about the current one.
    /// </summary>
    Task<TenantOwnAccountResult> ChangePasswordAsync(
        Guid tenantId,
        TenantUserActor self,
        string currentPassword,
        string newPassword,
        CancellationToken ct);
}
