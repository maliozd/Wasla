namespace Wasla.Domain.Enums;

/// <summary>
/// What the order customer wants when the restaurant does not have an item, stored on
/// <c>OrderItem.UnavailabilityHandling</c>. Wasla never changes an order from it by itself; on Yemeksepeti it decides
/// whether the restaurant has to call the customer before it takes the item out (WAS-375, <c>OrderItemRemovals.UnitsFor</c>).
/// Null
/// there means unknown: the platform sent none, or a value Wasla does not know. Numbers are stored and never reused.
/// </summary>
public enum OrderItemUnavailabilityHandling
{
    /// <summary>Leave the item out and prepare the rest.</summary>
    Remove = 1,

    /// <summary>Send as many as there are.</summary>
    ReduceQuantity = 2,

    /// <summary>
    /// Call the customer and agree on another item. Yemeksepeti also sends it for every item of an order whose items had
    /// different choices (seen in two test orders, 2026-12-31).
    /// </summary>
    CallCustomerAndReplace = 3,

    /// <summary>Cancel the whole order.</summary>
    CancelOrder = 4
}
