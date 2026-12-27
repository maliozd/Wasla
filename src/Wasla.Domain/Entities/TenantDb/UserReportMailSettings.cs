using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One user's own choice to get the order report by email (WAS-215). No row means never switched on. The email goes only to
/// this user's account address, and only while the user may see reports; no other address is stored anywhere.
/// </summary>
public class UserReportMailSettings : BaseEntity
{
    public Guid UserId { get; set; }

    public AppUser? User { get; set; }

    public bool IsEnabled { get; set; }

    public ReportMailFrequency Frequency { get; set; }

    public ReportMailFormat Format { get; set; }

    /// <summary>
    /// Since when these settings have been on with this frequency (UTC). A report whose sending time was before it is not
    /// sent, so switching on in the afternoon brings the first email the next time it is due.
    /// </summary>
    public DateTime ActiveSinceUtc { get; set; }
}
