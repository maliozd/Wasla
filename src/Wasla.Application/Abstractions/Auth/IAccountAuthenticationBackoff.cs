namespace Wasla.Application.Abstractions.Auth;

/// <summary>
/// Progressive cooldown for password checks of one account (WAS-99). A check first asks <see cref="TryBeginAsync"/>:
/// during a cooldown the check is refused before any database read or password verification. An allowed check is
/// counted as a failure straight away, so concurrent checks see each other; <see cref="RecordSuccessAsync"/> takes a
/// successful check back out and remembers the client network as known for the account.
/// </summary>
/// <remarks>
/// The account is the scope resolved on the server (the tenant from the host, or Central Admin) plus the submitted email,
/// whether or not such an account exists, so an unknown, inactive or wrong-password account follows exactly the same
/// cooldowns and nothing about its state can be told from them. A network on which the account signed in successfully
/// is exempt from the cooldown that failures on other networks cause, so failures elsewhere cannot keep the account's
/// users out there. The records are shared by every Web and Api process and survive restarts (CentralDb).
/// </remarks>
public interface IAccountAuthenticationBackoff
{
    /// <summary>
    /// Whether a password check for <paramref name="account"/> from <paramref name="clientNetwork"/> may run now. When it
    /// may, it is already counted as a failure. When the records cannot be read or written in time, the answer is
    /// <see cref="AccountBackoffOutcome.Unavailable"/> and the check must not run (fail closed); this method does not
    /// throw for that.
    /// </summary>
    /// <param name="clientNetwork">The client network partition (IPv4 address or IPv6 /64), never an address from the request body.</param>
    Task<AccountBackoffDecision> TryBeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct);

    /// <summary>
    /// The check that <see cref="TryBeginAsync"/> allowed verified the password: it no longer counts as a failure, and
    /// <paramref name="clientNetwork"/> is known for the account from now on. A store failure here is logged and not
    /// thrown: the sign-in goes on, and the failure stays counted.
    /// </summary>
    Task RecordSuccessAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct);
}

/// <summary>Where an account signs in: a tenant's users, or Central Admin.</summary>
public enum AuthenticationAudience
{
    Tenant = 1,
    CentralAdmin = 2
}

/// <summary>
/// The account a password check is for. <see cref="TenantId"/> is the tenant resolved from the host, never a value from
/// the request body; it is empty for Central Admin. <see cref="Email"/> is the submitted email as typed.
/// </summary>
public readonly record struct AuthenticationAccount(AuthenticationAudience Audience, Guid TenantId, string Email)
{
    public static AuthenticationAccount Tenant(Guid tenantId, string email)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant account needs the resolved tenant.", nameof(tenantId));
        return new AuthenticationAccount(AuthenticationAudience.Tenant, tenantId, email ?? string.Empty);
    }

    public static AuthenticationAccount CentralAdmin(string email) =>
        new(AuthenticationAudience.CentralAdmin, Guid.Empty, email ?? string.Empty);

    /// <summary>Never the email: accounts must not reach logs through a formatted value.</summary>
    public override string ToString() => Audience.ToString();
}

public enum AccountBackoffOutcome
{
    /// <summary>The password check may run; it is counted as a failure until <see cref="IAccountAuthenticationBackoff.RecordSuccessAsync"/>.</summary>
    Allowed = 1,

    /// <summary>The account is cooling down; refuse the check until <see cref="AccountBackoffDecision.RetryAfter"/> has passed.</summary>
    CoolingDown = 2,

    /// <summary>The records could not be read or written in time; refuse the check without verifying the password.</summary>
    Unavailable = 3
}

/// <summary>
/// The answer of <see cref="IAccountAuthenticationBackoff.TryBeginAsync"/>. <see cref="AccountTag"/> is an opaque
/// value for correlating log lines about one account; it cannot be turned back into the email.
/// </summary>
public readonly record struct AccountBackoffDecision(AccountBackoffOutcome Outcome, TimeSpan RetryAfter, string AccountTag)
{
    public bool Allowed => Outcome == AccountBackoffOutcome.Allowed;

    public static AccountBackoffDecision Allow(string accountTag) => new(AccountBackoffOutcome.Allowed, TimeSpan.Zero, accountTag);

    public static AccountBackoffDecision CoolingDown(TimeSpan retryAfter, string accountTag) =>
        new(AccountBackoffOutcome.CoolingDown, retryAfter, accountTag);

    public static AccountBackoffDecision Unavailable(string accountTag) => new(AccountBackoffOutcome.Unavailable, TimeSpan.Zero, accountTag);
}
