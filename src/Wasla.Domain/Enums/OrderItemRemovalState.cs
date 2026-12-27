namespace Wasla.Domain.Enums;

/// <summary>
/// What is known about the restaurant's request to take sold-out products out of an order (WAS-375), stored on
/// <c>Order.ItemRemovalState</c>. Null there means that no request is open. Numbers are stored and never reused.
/// </summary>
public enum OrderItemRemovalState
{
    /// <summary>The provider is being asked. Written before the call; left behind only by a process that stopped during it.</summary>
    Calling = 1,

    /// <summary>The provider accepted. The order changes with its next observation, which ends the request.</summary>
    Accepted = 2,

    /// <summary>The provider refused: the order is unchanged, and the restaurant may ask again.</summary>
    Refused = 3,

    /// <summary>No usable answer. The request is never sent again; only a provider observation settles it.</summary>
    Unconfirmed = 4
}
