using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// What a business asks the Wasla team for in its own order channel (WAS-410): today to publish its order page for the first
/// time. The approval publishes it, and the restaurant opens and closes it by itself from then on.
/// </summary>
public class OwnChannelRequest
{
    public const int DecisionNoteMaxLength = 500;

    public Guid Id { get; set; }

    /// <summary>Not a foreign key, as for the record of the right: a request outlives the tenant.</summary>
    public Guid TenantId { get; set; }

    public OwnChannelRequestKind Kind { get; set; }

    public OwnChannelRequestStatus Status { get; set; }

    /// <summary>The Owner who sent it.</summary>
    public Guid RequestedByUserId { get; set; }

    public DateTime RequestedAtUtc { get; set; }

    /// <summary>What the payment step answered before the request was stored. It never says that money was received.</summary>
    public OwnChannelPaymentState Payment { get; set; }

    /// <summary>When the request left <see cref="OwnChannelRequestStatus.Open"/>. For an approval the day the page was first published, which the monthly charge counts from.</summary>
    public DateTime? DecidedAtUtc { get; set; }

    public Guid? DecidedByAdminUserId { get; set; }

    /// <summary>Why it was turned down, for the restaurant.</summary>
    public string? DecisionNote { get; set; }
}
