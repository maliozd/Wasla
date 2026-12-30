using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// A stretch of time in which every read of a platform branch showed the same state and working hours (WAS-282). The
/// history behind the report's open share: <see cref="PlatformTargetState"/> keeps only the last observation. The state is
/// known from <see cref="StartedAt"/> until <see cref="Until"/>; time between two stretches was not measured, and nothing
/// says whether the branch was open or closed then.
/// </summary>
/// <remarks>
/// <see cref="ConnectionId"/> has no foreign key, like <see cref="PlatformTargetState"/>: a removed connection leaves its
/// history, which is why the platform and the store stand on the row.
/// </remarks>
public class PlatformBranchStatusPeriod : BaseEntity
{
    public Guid ConnectionId { get; set; }

    public FoodPlatform Platform { get; set; }

    /// <summary>The connection's store when it was read.</summary>
    public string StoreId { get; set; } = string.Empty;

    /// <summary><see cref="PlatformTargetStatus.Open"/>, <c>Closed</c> or <c>Unrecognized</c>, which counts as not measured.</summary>
    public PlatformTargetStatus Status { get; set; }

    /// <summary>
    /// The weekly working hours the same reads showed, in the text form of <c>BranchWorkingHours</c>, local time. Null when
    /// the platform reports none. A change of the hours starts a new stretch, so past days keep the hours they had.
    /// </summary>
    public string? WorkingHours { get; set; }

    /// <summary>The first read of the stretch (UTC).</summary>
    public DateTime StartedAt { get; set; }

    /// <summary>The last read that showed the state, or the read that soon after showed another one (UTC).</summary>
    public DateTime Until { get; set; }

    /// <summary>The connection's latest stretch, the only one that can still grow. At most one per connection.</summary>
    public bool IsCurrent { get; set; }
}
