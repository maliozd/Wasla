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
public sealed record PlatformBranch(
    string StoreId,
    string? Name,
    PlatformBranchStatus Status,
    PlatformWeeklyHours? WorkingHours);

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
