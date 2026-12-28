using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One of the restaurant's own couriers (WAS-373). A courier is not a panel user: they have no <see cref="AppUser"/>, no
/// role and no access to the panel. A removed courier keeps their row, because past deliveries name them.
/// </summary>
/// <remarks>
/// The row is also the lock for everything that opens or ends the courier's trip. A write that changes a delivery locks,
/// in this order, the order row, then the courier row, then the trip and the delivery.
/// </remarks>
public class Courier : BaseEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// For calling the courier, optional, never used to sign in (WAS-381): a Turkish number as ten digits without the
    /// country code. Deleted when the courier is removed.
    /// </summary>
    public string? PhoneNumber { get; set; }

    /// <summary>When the restaurant removed the courier. Null while they work; a removed courier gets no package.</summary>
    public DateTime? RemovedAt { get; set; }
}
