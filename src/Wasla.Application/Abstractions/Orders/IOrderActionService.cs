using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public sealed record OrderActionResult(bool Succeeded, string MessageKey)
{
    /// <summary>
    /// Refused only because another step of the same order holds its claim at this moment: the order may still take the step
    /// a little later (WAS-383). Never used for an order whose status does not allow it.
    /// </summary>
    public const string AnotherStepRunningKey = "Orders.AnotherStepRunning";
}

public interface IOrderActionService
{
    /// <summary>
    /// MVP: update the internal order status locally (no provider API call yet).
    /// Returns false if order not found for this tenant or not actionable.
    /// </summary>
    Task<bool> TryUpdateStatusAsync(Guid tenantId, Guid orderId, OrderStatus newStatus, CancellationToken ct);

    /// <summary>New → Preparing via IFoodPlatformClient.AcceptOrderAsync: accepting an order starts its preparation.</summary>
    Task<OrderActionResult> TryApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// The automatic approval of an order whose automatic approval is pending (WAS-178), with the same checks as
    /// <see cref="TryApproveAsync"/>. The provider call is recorded as started before it is made, so a process that stops
    /// during the call never leads to a second call: the order's result is then unknown, and so is the result of any
    /// failure that may have reached the provider. An unknown result is never retried; only a provider status observed
    /// by synchronization settles it.
    /// </summary>
    Task<OrderActionResult> TryAutoApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// New → Cancelled on the provider, then locally. <paramref name="reasonId"/> is the operator's choice from
    /// <see cref="Wasla.Application.Orders.OrderRejectReasons.For"/> for the stored order's platform, or null for a
    /// platform without reasons. A missing or unsupported reason is refused before the provider is called.
    /// </summary>
    Task<OrderActionResult> TryRejectAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct);

    /// <summary>Preparing → ReadyForPickup via IFoodPlatformClient.MarkInvoicedAsync.</summary>
    Task<OrderActionResult> MarkReadyForPickupAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// User command ReadyForPickup → OnTheWay for an order the restaurant's own courier takes (WAS-319), reported to the
    /// platform. Every other order is refused with <see cref="Wasla.Application.Orders.OrderDeliveryPolicy.UserPickupNotAllowedKey"/>:
    /// the platform's courier reports its pickup, and provider sync applies OnTheWay instead.
    /// </summary>
    Task<OrderActionResult> MarkOnTheWayAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// User command → Delivered, decided per order by <see cref="Wasla.Application.Orders.OrderDeliveryPolicy.RestaurantCompletesFrom"/>
    /// (WAS-318): a customer pickup on a platform whose completion Wasla sends goes from ReadyForPickup; an order the
    /// restaurant's own courier carries, and every Yemeksepeti delivery, goes from OnTheWay (WAS-319). A Yemeksepeti
    /// delivery is completed in Wasla alone, without a provider call or a connection. An order whose delivery the platform
    /// reports is refused with <see cref="Wasla.Application.Orders.OrderDeliveryPolicy.UserDeliveryNotAllowedKey"/>, and
    /// provider sync applies Delivered instead.
    /// </summary>
    Task<OrderActionResult> MarkDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct);
}

