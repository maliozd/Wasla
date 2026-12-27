namespace Wasla.Application.Abstractions.Orders;

/// <summary>What the operator chose: <paramref name="Quantity"/> units of the order's line at this zero-based position.</summary>
public sealed record OrderItemRemovalChoice(int Line, int Quantity);

public interface IOrderItemRemovalService
{
    /// <summary>
    /// Asks the order's platform to take sold-out products out of a New or Preparing order (WAS-375). The order's lines and
    /// total are not changed here: synchronization writes what the platform reports next. A request whose answer was lost
    /// is never sent again. Refused before any provider call: a choice that leaves nothing in the order, a choice made on
    /// lines that have changed since (<paramref name="itemsToken"/>, <c>OrderItemRemovals.TokenFor</c>), a platform that
    /// does not take the request, and an order whose earlier request has no known end.
    /// </summary>
    Task<OrderActionResult> TryRemoveItemsAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, CancellationToken ct);
}
