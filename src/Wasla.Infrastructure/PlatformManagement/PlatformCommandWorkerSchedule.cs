namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The fixed timings of <see cref="PlatformCommandWorker"/> (WAS-272). The verification attempts' own times are
/// <c>PlatformCommandWindow</c> (Application), shared with the request. Code, not configuration, in M1, like the window.
/// </summary>
public static class PlatformCommandWorkerSchedule
{
    /// <summary>
    /// The pause between rounds. A verification attempt runs no earlier than its time and normally within a few seconds
    /// of it (decision record, "Unknown resolution window").
    /// </summary>
    public static TimeSpan RoundInterval { get; } = TimeSpan.FromSeconds(5);

    /// <summary>How often each tenant's active connections get a branch observation (decision record, "Branch observation").</summary>
    public static TimeSpan BranchObservationInterval { get; } =
        TimeSpan.FromMinutes(Wasla.Application.Abstractions.Reports.PlatformOpenTime.ReadEveryMinutes);

    /// <summary>
    /// How long a Worker's claim on a command (<c>LockedUntil</c>) keeps other Worker processes from reading it. One
    /// attempt is one read bounded by the client's 15-second request timeout, or a few for a paged branch lookup; a claim
    /// that expires before the read ends lets another Worker read the command again, and only one of the two results is
    /// recorded. A Worker that stopped during a read leaves its claim, which another round takes up once it expired.
    /// </summary>
    public static TimeSpan ClaimDuration { get; } = TimeSpan.FromMinutes(2);

    /// <summary>The most commands one tenant's round takes over or reads; the rest wait for the next round.</summary>
    public const int CommandsPerRound = 20;

    /// <summary>Tenants whose rounds run at the same time, so one slow provider does not hold up the others' attempts.</summary>
    public const int ParallelTenants = 4;
}
