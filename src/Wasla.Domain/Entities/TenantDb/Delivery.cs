using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One order given to one courier (WAS-373), from the assignment to its end. It points to the order and holds no copy of
/// it. An order given again gets a new delivery with the next <see cref="Attempt"/>; the earlier ones stay as they ended.
/// </summary>
/// <remarks>
/// The times are what a person reported. When the platform or Wasla itself ended the delivery, the time is unknown and
/// null, so a duration is never measured from a guess.
/// </remarks>
public class Delivery : BaseEntity
{
    public Guid OrderId { get; set; }
    public Guid CourierId { get; set; }

    /// <summary>The trip the package left with. Null until it left.</summary>
    public Guid? TripId { get; set; }

    /// <summary>1 for the first time the order was given to a courier, then counting up within the order.</summary>
    public int Attempt { get; set; }

    public DeliveryStatus Status { get; set; }

    public DateTime AssignedAt { get; set; }

    /// <summary>
    /// When the platform last certainly refused this package's departure. The package is still at the restaurant: the
    /// courier may try again or leave it behind. Cleared when it leaves.
    /// </summary>
    public DateTime? PlatformRefusedAt { get; set; }

    public DateTime? DepartedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }

    /// <summary>Who took the package, when it was reported.</summary>
    public DeliveryRecipient? Recipient { get; set; }

    public DateTime? UndeliveredAt { get; set; }

    /// <summary>Set exactly when <see cref="Status"/> is <see cref="DeliveryStatus.Undelivered"/>.</summary>
    public UndeliveredReason? UndeliveredReason { get; set; }

    /// <summary>Set exactly when <see cref="Status"/> is <see cref="DeliveryStatus.Refused"/>.</summary>
    public DeliveryRefusalReason? RefusalReason { get; set; }
}
