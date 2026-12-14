using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Takes over a platform command whose request may have stopped (WAS-269; decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Taking over a stopped request"). The Worker
/// (<c>PlatformCommandWorker</c>, WAS-272) calls it for a command still <c>Pending</c> or <c>Sending</c> more than
/// <see cref="PlatformCommandWindow.StoppedRequestAge"/> after it was created. The age is only a trigger, not proof that
/// the request stopped.
/// </summary>
/// <remarks>
/// It tries the same connection lock that requests use, without waiting. Only with the lock, and only if the command
/// read again under it is still <c>Pending</c> or <c>Sending</c> and still older than
/// <see cref="PlatformCommandWindow.StoppedRequestAge"/>, does it change it: <c>Pending</c> becomes <c>Cancelled</c>,
/// <c>Sending</c> becomes <c>Unknown</c> and its verification window starts then. It releases the lock at once and never
/// calls a provider. The caller checks the rollout gate and the tenant's Orders assignment for its round, as every
/// Worker round does.
/// </remarks>
public interface IPlatformCommandTakeover
{
    Task<PlatformCommandTakeoverResult> TryTakeOverAsync(Guid tenantId, Guid commandId, CancellationToken ct);
}

/// <summary>What a takeover attempt did.</summary>
public enum PlatformCommandTakeoverResult
{
    /// <summary>No such command in the tenant's database.</summary>
    NotFound = 0,

    /// <summary>A request holds the connection lock: the command was not touched. Look again in a later round.</summary>
    LockBusy = 1,

    /// <summary>Under the lock the command was no longer Pending or Sending, or not old enough: nothing changed.</summary>
    NotEligible = 2,

    /// <summary>A Pending command became Cancelled: nothing had been sent.</summary>
    Cancelled = 3,

    /// <summary>A Sending command became Unknown: its write may have left. Its verification window starts now.</summary>
    MarkedUnknown = 4
}

/// <summary>
/// The fixed timings of platform commands (decision record, "Unknown resolution window" and "Taking over a stopped
/// request"). They are code, not configuration, in M1. The request (WAS-269) and the Worker (WAS-272) both use them.
/// </summary>
public static class PlatformCommandWindow
{
    /// <summary>A command gets this many verification reads, the request's read-back included, and no more.</summary>
    public const int MaxVerificationAttempts = 5;

    /// <summary>When attempt n+1 is due, counted from the moment the command became Unknown (<c>UnknownAt</c>).</summary>
    private static readonly TimeSpan[] AttemptOffsets =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5)
    ];

    /// <summary>
    /// A price command (WAS-295) gets this many verification reads, all by the Worker: its request makes none, because
    /// the provider queues the write and Stage S-P1 took about 11 seconds to show it.
    /// </summary>
    public const int MaxPriceVerificationAttempts = 4;

    /// <summary>
    /// When price read n+1 is due, from <c>UnknownAt</c>: 15 s (the request timeout, and Stage S-P1's queue finished
    /// within 10.9 s and its menu showed the price at 11.6 s), then the status commands' later times, 45 s, 2 min and
    /// 5 min, so the window ends as theirs does.
    /// </summary>
    private static readonly TimeSpan[] PriceAttemptOffsets =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5)
    ];

    /// <summary>How long after its creation a Pending or Sending command may belong to a stopped request.</summary>
    public static TimeSpan StoppedRequestAge { get; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When the next verification read of an Unknown command is due, after <paramref name="attemptsMade"/> reads: null
    /// once all <see cref="MaxVerificationAttempts"/> were made. After the request's read-back (one attempt) the next is
    /// 15 seconds after <paramref name="unknownAt"/>; a command the takeover made Unknown has made none, so its first
    /// read is due at once.
    /// </summary>
    public static DateTime? NextReadAt(DateTime unknownAt, int attemptsMade)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attemptsMade);
        return attemptsMade < MaxVerificationAttempts ? unknownAt + AttemptOffsets[attemptsMade] : null;
    }

    /// <summary>
    /// <see cref="NextReadAt(DateTime, int)"/> for a command of <paramref name="kind"/>: a price command
    /// (<see cref="PlatformTargetKind.ProductPrice"/>) follows <see cref="PriceAttemptOffsets"/> and
    /// <see cref="MaxPriceVerificationAttempts"/>, every other command the status window.
    /// </summary>
    public static DateTime? NextReadAt(PlatformTargetKind kind, DateTime unknownAt, int attemptsMade)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attemptsMade);
        if (kind != PlatformTargetKind.ProductPrice)
            return NextReadAt(unknownAt, attemptsMade);

        return attemptsMade < MaxPriceVerificationAttempts ? unknownAt + PriceAttemptOffsets[attemptsMade] : null;
    }

    /// <summary>
    /// How long a due verification read, or a request still being sent, may be overdue before the screens stop waiting
    /// for it (WAS-280). It covers the Worker's round interval and one read; past it no Worker is reading the command.
    /// </summary>
    public static TimeSpan ScreenWaitGrace { get; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether an Unknown command still awaits verification at <paramref name="nowUtc"/> ("Doğrulama bekleniyor", WAS-280):
    /// a read is scheduled (<paramref name="nextReadAt"/>) and not overdue by more than <see cref="ScreenWaitGrace"/>.
    /// Otherwise an Unknown command reads "result uncertain". Only what the screens show depends on it; the command does
    /// not change.
    /// </summary>
    public static bool AwaitsVerification(PlatformCommandStatus status, DateTime? nextReadAt, DateTime nowUtc) =>
        status == PlatformCommandStatus.Unknown
        && nextReadAt is { } next
        && nowUtc <= next + ScreenWaitGrace;

    /// <summary>
    /// Whether a command is still under way at <paramref name="nowUtc"/>, as the screens follow it (WAS-280): its request
    /// is still being sent (Pending or Sending, until the Worker may take it over plus <see cref="ScreenWaitGrace"/>), or
    /// it <see cref="AwaitsVerification"/>. While it is, the screens keep the target's actions disabled and check the
    /// stored state again.
    /// </summary>
    public static bool IsInProgress(PlatformCommandStatus status, DateTime createdAt, DateTime? nextReadAt, DateTime nowUtc) =>
        status is PlatformCommandStatus.Pending or PlatformCommandStatus.Sending
            ? nowUtc <= createdAt + StoppedRequestAge + ScreenWaitGrace
            : AwaitsVerification(status, nextReadAt, nowUtc);
}
