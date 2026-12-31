namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Why a branch is closed (WAS-334). <see cref="Unrecognized"/> is the default value and stands for a reason Wasla has no
/// name for: it is shown as such and never offered for a close.
/// </summary>
public enum PlatformBranchCloseReason
{
    Unrecognized = 0,
    BusyKitchen,
    NoCouriers,
    MenuUpdate,
    TechnicalProblem,
    Closed,
    Other,
    Unreachable,
    TooManyRejectedOrders,
    SpecialDay
}

/// <summary>How long a close lasts (WAS-334).</summary>
public enum PlatformBranchClosingKind
{
    /// <summary>Until the restaurant opens it again.</summary>
    UntilReopened = 1,

    /// <summary>For the rest of the day; the platform opens it again.</summary>
    ForToday,

    /// <summary>For <see cref="PlatformBranchClosingOption.Minutes"/> minutes; the platform opens it again.</summary>
    ForMinutes
}

/// <summary>One duration a close may use. <see cref="Minutes"/> is set exactly for <see cref="PlatformBranchClosingKind.ForMinutes"/>.</summary>
public sealed record PlatformBranchClosingOption(PlatformBranchClosingKind Kind, int? Minutes = null)
{
    /// <summary>The largest number of minutes a request may carry; the platform's read decides which values it accepts.</summary>
    public const int MaxMinutes = 7 * 24 * 60;

    /// <summary>A defined kind, with minutes between 1 and <see cref="MaxMinutes"/> for a timed close and none otherwise.</summary>
    public bool IsWellFormed =>
        Kind == PlatformBranchClosingKind.ForMinutes
            ? Minutes is > 0 and <= MaxMinutes
            : Enum.IsDefined(Kind) && Minutes is null;
}

/// <summary>
/// The reason and duration of a close, for a platform whose close takes them (WAS-334,
/// <see cref="PlatformBranchView.ClosingTakesDetails"/>). Both must be among what the platform's read offered; the
/// platform's client checks that against a fresh read and sends nothing otherwise.
/// </summary>
public sealed record PlatformBranchClosingRequest(PlatformBranchCloseReason Reason, PlatformBranchClosingOption Closing)
{
    /// <summary>A named reason and a well-formed duration.</summary>
    public bool IsWellFormed =>
        Reason != PlatformBranchCloseReason.Unrecognized && Enum.IsDefined(Reason) && Closing is { IsWellFormed: true };
}

/// <summary>
/// What a platform whose close takes a reason and a duration reports with the branch's state (WAS-334).
/// <see cref="CloseReasons"/> and <see cref="Closings"/> are the only values a close may use, in the platform's order.
/// </summary>
/// <param name="Changeable">Whether the restaurant may change the state now; false for a closure the platform made.</param>
/// <param name="ClosedReason">The reason of the current closure; null when the platform reports none.</param>
/// <param name="ClosedUntilUtc">When a timed closure ends (UTC); null when none is reported.</param>
public sealed record PlatformBranchAvailabilityView(
    bool Changeable,
    PlatformBranchCloseReason? ClosedReason,
    DateTime? ClosedUntilUtc,
    IReadOnlyList<PlatformBranchCloseReason> CloseReasons,
    IReadOnlyList<PlatformBranchClosingOption> Closings);
