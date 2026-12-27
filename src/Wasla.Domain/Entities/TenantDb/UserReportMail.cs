using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One report email of one user for one period (WAS-215): that it was due, and what became of it. At most one row per user
/// and period, which is what keeps a period from being sent twice. It holds no figure, no file and no address.
/// </summary>
public class UserReportMail : BaseEntity
{
    public Guid UserId { get; set; }

    public AppUser? User { get; set; }

    public ReportMailFrequency Frequency { get; set; }

    /// <summary>The first and last local day of the report.</summary>
    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    /// <summary>When it was to be sent (UTC).</summary>
    public DateTime DueAtUtc { get; set; }

    public ReportMailStatus Status { get; set; }

    public int AttemptCount { get; set; }

    /// <summary>When a waiting email is tried next (UTC); null once it is settled.</summary>
    public DateTime? NextAttemptAtUtc { get; set; }

    /// <summary>One process works on the row until then (UTC).</summary>
    public DateTime? LockedUntilUtc { get; set; }

    public DateTime? SentAtUtc { get; set; }

    /// <summary>The kind of the last failure, a fixed name such as <c>ConnectionFailed</c>; never a server's text.</summary>
    public string? LastFailure { get; set; }
}
