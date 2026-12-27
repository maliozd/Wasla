using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One round of a courier (WAS-373): it starts when the courier leaves with the first package and ends when no package of
/// it is on the way any more. A courier has at most one open trip.
/// </summary>
public class DeliveryTrip : BaseEntity
{
    public Guid CourierId { get; set; }
    public DateTime StartedAt { get; set; }

    /// <summary>When the trip's last package was delivered, could not be delivered or was cancelled. Null while open.</summary>
    public DateTime? EndedAt { get; set; }
}
