namespace Wasla.Integrations.Platform;

/// <summary>
/// What the order customer wants when an item is not available, as a provider client reads it from the platform's payload
/// (Yemeksepeti <c>itemUnavailabilityHandling</c>). Its members, names and numeric values mirror the Orders
/// <c>OrderItemUnavailabilityHandling</c> exactly; Orders converts at its boundary, and a parity test keeps them equal. A
/// client leaves it null when the payload states none or a value it does not know.
/// </summary>
public enum ProviderItemUnavailabilityHandling
{
    /// <summary>Leave the item out and prepare the rest.</summary>
    Remove = 1,

    /// <summary>Send as many as there are.</summary>
    ReduceQuantity = 2,

    /// <summary>Call the customer and agree on another item.</summary>
    CallCustomerAndReplace = 3,

    /// <summary>Cancel the whole order.</summary>
    CancelOrder = 4
}
