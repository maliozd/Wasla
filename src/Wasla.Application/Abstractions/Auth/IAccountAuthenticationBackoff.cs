namespace Wasla.Application.Abstractions.Auth;

/// <summary>
/// Progressive cooldown for password checks of one account (WAS-99). A check first calls <see cref="BeginAsync"/>:
/// during a cooldown the check is refused before any database read or password verification. A check that may run is
/// kept as running until it ends; only a verified wrong password (<see cref="IAccountAuthenticationCheck.RecordFailureAsync"/>)
/// counts as a failure and sets the time the failures are forgotten from. A verified password
/// (<see cref="IAccountAuthenticationCheck.RecordSuccessAsync"/>) uses no failure and remembers the client network as
/// known for the account; a check that ends without a verdict (the request was cancelled, the tenant database failed)
/// uses none either.
/// </summary>
/// <remarks>
/// The account is the scope resolved on the server (the tenant from the host, or Central Admin) plus the submitted email,
/// whether or not such an account exists, so an unknown, inactive or wrong-password account follows exactly the same
/// cooldowns and nothing about its state can be told from them. Running checks count as possible failures when a new
/// check asks to run, so concurrent checks can never pass more wrong passwords than the cooldown allows. A network on
/// which the account signed in successfully is exempt from the cooldown that failures on other networks cause, so
/// failures elsewhere cannot keep the account's users out there. The records are shared by every Web and Api process
/// and survive restarts (CentralDb).
/// </remarks>
public interface IAccountAuthenticationBackoff
{
    /// <summary>
    /// Asks whether a password check for <paramref name="account"/> from <paramref name="clientNetwork"/> may run now.
    /// The returned check must be disposed when the request ends (<c>await using</c>): a check that may run and was not
    /// recorded then ends without a verdict. When the records cannot be read or written in time, the decision is
    /// <see cref="AccountBackoffOutcome.Unavailable"/> and the check runs under the per-network limit only; this method
    /// does not throw for that.
    /// </summary>
    /// <param name="clientNetwork">The client network partition (IPv4 address or IPv6 /64), never an address from the request body.</param>
    Task<IAccountAuthenticationCheck> BeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct);
}

/// <summary>
/// One password check of <see cref="IAccountAuthenticationBackoff"/>. Record its verdict once, then dispose it; disposing
/// it without a verdict ends it as not decided. The record methods take no cancellation token: the verdict is kept even
/// when the request is cancelled after the password was checked. A store failure while recording is logged, not thrown.
/// </summary>
public interface IAccountAuthenticationCheck : IAsyncDisposable
{
    AccountBackoffDecision Decision { get; }

    /// <summary>The password was checked and was wrong, or the account is unknown or inactive: one more failure, from now.</summary>
    Task RecordFailureAsync();

    /// <summary>The password was verified: no failure, and the client network is known for the account from now on.</summary>
    Task RecordSuccessAsync();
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
    /// <summary>The password check may run; it is running until its verdict is recorded or the check is disposed.</summary>
    Allowed = 1,

    /// <summary>
    /// Refuse the check until <see cref="AccountBackoffDecision.RetryAfter"/> has passed: the account is cooling down,
    /// enough of its checks are still running that one more could start a cooldown, or so many run at once that the
    /// account is busy.
    /// </summary>
    CoolingDown = 2,

    /// <summary>
    /// The records could not be read or written in time: check the password as usual, under the per-network limit only.
    /// Nothing of this check is recorded.
    /// </summary>
    Unavailable = 3
}

/// <summary>
/// The answer of <see cref="IAccountAuthenticationBackoff.BeginAsync"/>. <see cref="AccountTag"/> is an opaque
/// value for correlating log lines about one account; it cannot be turned back into the email.
/// </summary>
public readonly record struct AccountBackoffDecision(AccountBackoffOutcome Outcome, TimeSpan RetryAfter, string AccountTag)
{
    /// <summary>The check may run and its verdict is recorded.</summary>
    public bool Allowed => Outcome == AccountBackoffOutcome.Allowed;

    /// <summary>The check must not run: the account is cooling down. Every other outcome checks the password.</summary>
    public bool Refused => Outcome == AccountBackoffOutcome.CoolingDown;

    public static AccountBackoffDecision Allow(string accountTag) => new(AccountBackoffOutcome.Allowed, TimeSpan.Zero, accountTag);

    public static AccountBackoffDecision CoolingDown(TimeSpan retryAfter, string accountTag) =>
        new(AccountBackoffOutcome.CoolingDown, retryAfter, accountTag);

    public static AccountBackoffDecision Unavailable(string accountTag) => new(AccountBackoffOutcome.Unavailable, TimeSpan.Zero, accountTag);
}
