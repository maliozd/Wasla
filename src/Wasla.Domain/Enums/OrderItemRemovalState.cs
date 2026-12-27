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

    /// <summary>No usable answer, and the order could not be read either. The next complete poll settles it.</summary>
    Unconfirmed = 4,

    /// <summary>No usable answer: Wasla reads the order, and sends the same request once more when nothing has changed.</summary>
    Checking = 5,

    /// <summary>The order was read after the last request and still has every unit. The restaurant may try again.</summary>
    NotDone = 6
}
