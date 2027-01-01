namespace Wasla.Application.Abstractions.Orders;

/// <summary>What the operator chose: <paramref name="Quantity"/> units of the order's line at this zero-based position.</summary>
public sealed record OrderItemRemovalChoice(int Line, int Quantity);

public interface IOrderItemRemovalService
{
    /// <summary>
    /// Asks the order's platform to take sold-out products out of a New or Preparing order (WAS-375) and reads the order
    /// again, so the change is usually stored when this returns. Without a usable answer the order is read first and, when
    /// nothing has changed, the same request is sent once more; all of it under the order's claim. It takes
    /// a few seconds, and up to about a minute and a half when neither the request nor the readings are answered.
    /// On a platform that reports the result in a notice of its own (Yemeksepeti) it waits a few seconds for the notice instead,
    /// succeeds with "asked, no answer yet" without it, and repeats nothing.
    /// Refused before any provider call: a choice that leaves nothing in the order, a choice made on lines that have changed
    /// since (<paramref name="itemsToken"/>, <c>OrderItemRemovals.TokenFor</c>), a platform that does not take the request,
    /// and an order whose earlier request has no known end, and a product the platform or the customer does not let go
    /// (<c>OrderItemRemovals.UnitsFor</c>).
    /// </summary>
    /// <param name="customerAgreed">Somebody has said that they spoke to the customer, which some products need.</param>
    Task<OrderActionResult> TryRemoveItemsAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, CancellationToken ct, bool customerAgreed = false);

    /// <summary>
    /// The same for the products of a request that did not work, or on Yemeksepeti got no answer ("Yeniden dene"), while the
    /// order still has them.
    /// </summary>
    Task<OrderActionResult> TryRemoveItemsAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// Takes everything out of an order the restaurant has accepted: Preparing or ReadyForPickup → Cancelled, on the platform
    /// and then in Wasla (WAS-302, <c>OrderCancellations</c>). <paramref name="reasonId"/> is one of the reasons of a rejection
    /// (<c>OrderRejectReasons</c>). Without a usable answer the order is read, as above, but the request is not sent again:
    /// cancelled, not cancelled and "not known" are answered apart. Refused before any provider call: another platform or
    /// status, a missing or unsupported reason, and an order whose package or last step has no known state.
    /// </summary>
    Task<OrderActionResult> TryCancelAcceptedAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct);

    /// <summary>
    /// Tells the platform once more what the restaurant has already done with an order whose package was replaced
    /// (<c>Order.PackageStepDue</c>), after reading what the platform has.
    /// </summary>
    Task<OrderActionResult> TellPlatformAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct);
}
