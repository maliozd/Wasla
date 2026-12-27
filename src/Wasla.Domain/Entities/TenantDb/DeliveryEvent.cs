using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One line of a delivery's history (WAS-373): what happened, who did it and when. Rows are only added. Identifiers only:
/// no name, address or other customer data.
/// </summary>
public class DeliveryEvent
{
    /// <summary>Given by the database, so it orders the events of a delivery.</summary>
    public long Id { get; set; }

    public Guid DeliveryId { get; set; }
    public DeliveryEventKind Kind { get; set; }
    public DeliveryActorKind ActorKind { get; set; }

    /// <summary>
    /// The panel user or the courier, by <see cref="ActorKind"/>. Not a foreign key: users can be deleted. Null for the
    /// platform, for Wasla itself, and for a restaurant step taken with the order's own buttons, which name no user.
    /// </summary>
    public Guid? ActorId { get; set; }

    public DateTime OccurredAt { get; set; }
}
