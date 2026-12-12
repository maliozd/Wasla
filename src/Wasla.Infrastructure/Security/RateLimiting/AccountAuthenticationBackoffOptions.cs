using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// The account cooldown of password checks (WAS-99), bound from <c>AuthenticationBackoff</c>. The first
/// <see cref="FreeFailures"/> failures of an account cost nothing; from then on every failure starts a cooldown,
/// <see cref="FirstCooldown"/> long and doubling with each further failure up to <see cref="MaxCooldown"/>. An account's
/// failures are forgotten once it has had none for <see cref="FailureMemory"/>.
/// </summary>
public sealed class AccountAuthenticationBackoffOptions
{
    public const string SectionName = "AuthenticationBackoff";

    /// <summary>Failures an account may have before its first cooldown.</summary>
    public int FreeFailures { get; set; } = 5;

    /// <summary>The cooldown after the <see cref="FreeFailures"/>th failure.</summary>
    public TimeSpan FirstCooldown { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest cooldown one failure can cause; the doubling stops here.</summary>
    public TimeSpan MaxCooldown { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>An account's failure count starts again from zero once its last failure is this old.</summary>
    public TimeSpan FailureMemory { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long after its last successful sign-in a client network stays known for an account.</summary>
    public TimeSpan KnownNetworkLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// The most failure records kept at once (one per account and one per account and network). Every record is keyed
    /// by a keyed hash, never the email, so attacker-supplied emails cannot grow the store beyond this.
    /// </summary>
    public int MaxFailureRecords { get; set; } = 50_000;

    /// <summary>The most known networks kept at once. Only a successful sign-in adds one.</summary>
    public int MaxKnownNetworkRecords { get; set; } = 50_000;

    /// <summary>How often Web deletes expired records (<see cref="AuthenticationBackoffCleanupService"/>).</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>The cooldown arithmetic, shared by every store so that they all answer alike.</summary>
public static class AccountAuthenticationBackoffPolicy
{
    /// <summary>
    /// The cooldown that follows the last of <paramref name="failures"/> failures: none below
    /// <see cref="AccountAuthenticationBackoffOptions.FreeFailures"/>, then <see cref="AccountAuthenticationBackoffOptions.FirstCooldown"/>
    /// doubled once per further failure, never more than <see cref="AccountAuthenticationBackoffOptions.MaxCooldown"/>.
    /// </summary>
    public static TimeSpan Cooldown(int failures, AccountAuthenticationBackoffOptions options)
    {
        if (failures < options.FreeFailures)
            return TimeSpan.Zero;

        var doublings = failures - options.FreeFailures;
        // 2^20 times the shortest allowed first cooldown already exceeds the longest allowed maximum.
        if (doublings >= 20)
            return options.MaxCooldown;

        var ticks = options.FirstCooldown.Ticks * (1L << doublings);
        return ticks >= options.MaxCooldown.Ticks ? options.MaxCooldown : TimeSpan.FromTicks(ticks);
    }
}

/// <summary>
/// Refuses values that would disable the cooldown, make it unbounded, or let records outlive the cooldown they count
/// for. The host does not start with an invalid value.
/// </summary>
public sealed class AccountAuthenticationBackoffOptionsValidator : IValidateOptions<AccountAuthenticationBackoffOptions>
{
    public const int MaxFreeFailures = 1_000;
    public const int MinRecords = 100;
    public const int MaxRecords = 10_000_000;
    public static readonly TimeSpan MinCooldown = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxFirstCooldown = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxCooldownLimit = TimeSpan.FromDays(1);
    public static readonly TimeSpan MaxFailureMemory = TimeSpan.FromDays(7);
    public static readonly TimeSpan MinKnownNetworkLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxKnownNetworkLifetime = TimeSpan.FromDays(365);
    public static readonly TimeSpan MinCleanupInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxCleanupInterval = TimeSpan.FromDays(1);

    public ValidateOptionsResult Validate(string? name, AccountAuthenticationBackoffOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        const string section = AccountAuthenticationBackoffOptions.SectionName;
        var failures = new List<string>();

        if (options.FreeFailures is < 1 or > MaxFreeFailures)
            failures.Add($"{section}:FreeFailures must be between 1 and {MaxFreeFailures}.");

        if (options.FirstCooldown < MinCooldown || options.FirstCooldown > MaxFirstCooldown)
            failures.Add($"{section}:FirstCooldown must be between {MinCooldown:c} and {MaxFirstCooldown:c}.");

        if (options.MaxCooldown < options.FirstCooldown || options.MaxCooldown > MaxCooldownLimit)
            failures.Add($"{section}:MaxCooldown must be at least FirstCooldown and at most {MaxCooldownLimit:c}.");

        if (options.FailureMemory <= options.MaxCooldown || options.FailureMemory > MaxFailureMemory)
            failures.Add($"{section}:FailureMemory must be longer than MaxCooldown and at most {MaxFailureMemory:c}.");

        if (options.KnownNetworkLifetime < MinKnownNetworkLifetime || options.KnownNetworkLifetime > MaxKnownNetworkLifetime)
            failures.Add($"{section}:KnownNetworkLifetime must be between {MinKnownNetworkLifetime:c} and {MaxKnownNetworkLifetime:c}.");

        if (options.MaxFailureRecords is < MinRecords or > MaxRecords)
            failures.Add($"{section}:MaxFailureRecords must be between {MinRecords} and {MaxRecords}.");

        if (options.MaxKnownNetworkRecords is < MinRecords or > MaxRecords)
            failures.Add($"{section}:MaxKnownNetworkRecords must be between {MinRecords} and {MaxRecords}.");

        if (options.CleanupInterval < MinCleanupInterval || options.CleanupInterval > MaxCleanupInterval)
            failures.Add($"{section}:CleanupInterval must be between {MinCleanupInterval:c} and {MaxCleanupInterval:c}.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
