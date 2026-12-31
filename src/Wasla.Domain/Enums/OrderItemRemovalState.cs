namespace Wasla.Domain.Enums;

/// <summary>
/// What is known about the restaurant's request to take sold-out products out of an order (WAS-375), stored on
/// <c>Order.ItemRemovalState</c>. Null there means that no request is open. Numbers are stored and never reused.
/// </summary>
public enum OrderItemRemovalState
{
    /// <summary>
    /// The provider is being asked. Written before the call; left behind only by a process that stopped during it. A
    /// provider that reports the result in a notice of its own (Yemeksepeti) keeps it until the notice, whatever the call
    /// was answered: the request was sent once.
    /// </summary>
    Calling = 1,

    /// <summary>The provider accepted. The order changes with its next observation, which ends the request.</summary>
    Accepted = 2,

    /// <summary>The provider refused: the order is unchanged, and the restaurant may ask again.</summary>
    Refused = 3,

    /// <summary>
    /// No usable answer, and the order could not be read either. The next complete poll settles it. On Yemeksepeti: the
    /// request was sent again and no notice came either; a late one still counts, and the restaurant may try again.
    /// </summary>
    Unconfirmed = 4,

    /// <summary>
    /// No usable answer: Wasla reads the order, and sends the same request once more when nothing has changed. On
    /// Yemeksepeti: the request was sent more than once, and Wasla never sends it again by itself.
    /// </summary>
    Checking = 5,

    /// <summary>The order was read after the last request and still has every unit. The restaurant may try again.</summary>
    NotDone = 6,

    /// <summary>
    /// The provider reported that the products are out, but not an order that can be read: they are taken out in Wasla, and
    /// what the order costs now is not known (Yemeksepeti). The total and the fees stored on the order are the earlier ones.
    /// </summary>
    AmountsUnknown = 7
}
