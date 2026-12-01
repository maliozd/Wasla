namespace Wasla.Domain.Enums;

/// <summary>
/// How a target's desired state compares with its observed state (WAS-261, M1). Stored on
/// <c>PlatformTargetState.Reconciliation</c>. Numbers are stored and never reused.
/// </summary>
public enum PlatformTargetReconciliation
{
    /// <summary>The observed state matches the desired state, or there is no desired state to compare.</summary>
    InSync = 1,

    /// <summary>A command for the target is recorded or being sent, and no read has confirmed it yet.</summary>
    Pending = 2,

    /// <summary>The latest command's result is uncertain: its write may have been applied, but no read confirmed it.</summary>
    Unknown = 3,

    /// <summary>The provider did not apply the latest command.</summary>
    Failed = 4,

    /// <summary>
    /// The provider shows a state other than the desired one while no command for the target is open: a change made
    /// outside Wasla. Wasla records it and never re-applies its earlier request.
    /// </summary>
    Drifted = 5
}
