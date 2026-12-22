namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// A branch's open or closed state as a platform reports it. <see cref="Unknown"/> is the default value and stands for a
/// value the client does not recognize: it is never mapped to open or closed.
/// </summary>
public enum PlatformBranchStatus
{
    Unknown = 0,
    Open,
    Closed
}

/// <summary>
/// One branch (store) as the platform reports it in a read: its state and, when reported, its weekly working hours.
/// Product-neutral: it names no platform field.
/// </summary>
/// <param name="StoreId">The provider's store id, which the client matched to the connection's store.</param>
/// <param name="Name">The branch name the platform shows, or null when it reports none.</param>
/// <param name="Status">The reported state; <see cref="PlatformBranchStatus.Unknown"/> for a value the client does not recognize.</param>
/// <param name="WorkingHours">The weekly working hours, read only; null when the platform reports none or their format is not recognized.</param>
/// <param name="Availability">
/// What a platform whose closure takes a reason and a duration reports with the state (WAS-334): the closure's reason and
/// end, whether the restaurant may change the state, and the reasons and durations a close may use. Null for a platform
/// that reports none (Trendyol GO).
/// </param>
public sealed record PlatformBranch(
    string StoreId,
    string? Name,
    PlatformBranchStatus Status,
    PlatformWeeklyHours? WorkingHours,
    PlatformBranchAvailability? Availability = null);

/// <summary>
/// The availability details of one read (WAS-334). <see cref="CloseReasons"/> and <see cref="Closings"/> are the only
/// values a following close may use; they hold only values Wasla recognizes, in the platform's order.
/// </summary>
/// <param name="Changeable">
/// Whether the restaurant may change the current state. False, for example, for a closure the platform made: then no
/// write is sent.
/// </param>
/// <param name="ClosedReason">The reason of the current closure; null when the platform reports none.</param>
/// <param name="ClosedUntil">When a timed closure ends; null when none is reported.</param>
public sealed record PlatformBranchAvailability(
    bool Changeable,
    PlatformBranchCloseReason? ClosedReason,
    DateTimeOffset? ClosedUntil,
    IReadOnlyList<PlatformBranchCloseReason> CloseReasons,
    IReadOnlyList<PlatformBranchClosing> Closings);

/// <summary>
/// Why a branch is closed. <see cref="Unrecognized"/> is the default value and stands for a reason Wasla has no name for:
/// it is shown as such and never offered for a close.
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

/// <summary>How long a close lasts.</summary>
public enum PlatformBranchClosingKind
{
    /// <summary>Until the restaurant opens it again.</summary>
    UntilReopened = 1,

    /// <summary>For the rest of the day; the platform opens it again.</summary>
    ForToday,

    /// <summary>For <see cref="PlatformBranchClosing.Minutes"/> minutes; the platform opens it again.</summary>
    ForMinutes
}

/// <summary>One duration a close may use. <see cref="Minutes"/> is set exactly for <see cref="PlatformBranchClosingKind.ForMinutes"/>.</summary>
public sealed record PlatformBranchClosing(PlatformBranchClosingKind Kind, int? Minutes = null)
{
    /// <summary>A defined kind, with positive minutes for a timed close and none otherwise.</summary>
    public bool IsWellFormed =>
        Kind == PlatformBranchClosingKind.ForMinutes
            ? Minutes is > 0
            : Enum.IsDefined(Kind) && Minutes is null;
}

/// <summary>A close with its reason and duration, both from the platform's read (WAS-334).</summary>
public sealed record PlatformBranchClose(PlatformBranchCloseReason Reason, PlatformBranchClosing Closing)
{
    /// <summary>A recognized reason and a well-formed duration.</summary>
    public bool IsWellFormed =>
        Reason != PlatformBranchCloseReason.Unrecognized && Enum.IsDefined(Reason) && Closing is { IsWellFormed: true };
}

/// <summary>
/// A branch's weekly working hours, read only (writing them is not part of M1). A day with no period is a day the branch
/// does not open.
/// </summary>
public sealed record PlatformWeeklyHours(IReadOnlyList<PlatformWorkingPeriod> Periods);

/// <summary>
/// One opening period on one day of the week, in the branch's local time as the platform reports it.
/// <paramref name="Closes"/> at or before <paramref name="Opens"/> means the period ends on the next day.
/// </summary>
public sealed record PlatformWorkingPeriod(DayOfWeek Day, TimeOnly Opens, TimeOnly Closes);
