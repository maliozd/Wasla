using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// What Wasla has stored about the requests for one target (the branch or one product) of the connection's current store:
/// the last desired state, how it compares with the provider, and the latest command. Read for display only, from
/// <c>PlatformTargetStates</c> and <c>PlatformCommands</c> (decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Desired and observed state"). A row or command of an earlier
/// store is never part of it. The desired state is the user's request, never the provider's state.
/// </summary>
/// <param name="Reconciliation">The target row's reconciliation, or null when the current store has no row for the target.</param>
/// <param name="DesiredStatus">What a user last asked for, or null when nobody has asked yet.</param>
/// <param name="DesiredAt">When that request was recorded (UTC).</param>
/// <param name="LatestCommand">The newest command of the target, or null when there is none.</param>
public sealed record PlatformTargetRequestView(
    PlatformTargetReconciliation? Reconciliation,
    PlatformTargetStatus? DesiredStatus,
    DateTime? DesiredAt,
    PlatformLatestCommandView? LatestCommand)
{
    /// <summary>No row and no command: nothing was ever requested or recorded for the target.</summary>
    public static PlatformTargetRequestView None { get; } = new(null, null, null, null);
}

/// <summary>
/// The newest command of a target, as the screen shows it. <see cref="Outcome"/> is a dotted key
/// (<see cref="PlatformCommandOutcomes"/>), never provider text.
/// </summary>
/// <param name="CreatedAt">When the command was requested (UTC).</param>
/// <param name="ReadBackAt">When the provider was last read for it with a status (UTC), or null.</param>
/// <param name="NextReadAt">When its next verification read is due (UTC), or null when none remains (WAS-280).</param>
public sealed record PlatformLatestCommandView(
    Guid Id,
    PlatformTargetStatus TargetStatus,
    PlatformCommandStatus Status,
    string? Outcome,
    DateTime CreatedAt,
    DateTime? ReadBackAt,
    DateTime? NextReadAt = null)
{
    /// <summary>See <see cref="PlatformCommandWindow.AwaitsVerification"/>.</summary>
    public bool AwaitsVerification(DateTime nowUtc) => PlatformCommandWindow.AwaitsVerification(Status, NextReadAt, nowUtc);

    /// <summary>See <see cref="PlatformCommandWindow.IsInProgress"/>.</summary>
    public bool IsInProgress(DateTime nowUtc) => PlatformCommandWindow.IsInProgress(Status, CreatedAt, NextReadAt, nowUtc);
}
