namespace Wasla.Domain.Enums;

/// <summary>
/// Where one <c>Delivery</c> stands: one order given to one of the restaurant's own couriers (WAS-373). It is not the
/// order's status, which stays <see cref="OrderStatus"/>. <see cref="Assigned"/> and <see cref="OnTheWay"/> are the open
/// states, and an order has at most one open delivery. Numbers are stored and never reused.
/// </summary>
public enum DeliveryStatus
{
    /// <summary>Given to the courier; the package is still at the restaurant.</summary>
    Assigned = 1,

    /// <summary>The courier left with the package.</summary>
    OnTheWay = 2,

    /// <summary>The package was handed over, or the order ended as delivered while the courier had it.</summary>
    Delivered = 3,

    /// <summary>
    /// The courier could not hand the package over. The order stays <see cref="OrderStatus.OnTheWay"/> until the
    /// restaurant gives it to a courier again or closes it.
    /// </summary>
    Undelivered = 4,

    /// <summary>The courier refused the package, or left it behind, before leaving.</summary>
    Refused = 5,

    /// <summary>The restaurant took the assignment back before the courier left.</summary>
    Withdrawn = 6,

    /// <summary>The order was cancelled.</summary>
    Cancelled = 7
}
