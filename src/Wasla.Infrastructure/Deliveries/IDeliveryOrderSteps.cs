using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// The order's own lifecycle steps for a courier's delivery (WAS-373). They are the steps of
/// <see cref="IOrderActionService"/>, with the same claim, policy and recorded provider call; there is no second path to a
/// platform.
/// </summary>
internal interface IDeliveryOrderSteps
{
    /// <summary>
    /// "On the way" for the package of <paramref name="deliveryId"/>, only while that delivery is still assigned, which is
    /// checked inside the order's claim. The delivery is written with the order. When the platform's answer is missing, the
    /// order stays ready and the delivery leaves; when the platform certainly refused, the delivery stays assigned with the
    /// time of the refusal.
    /// </summary>
    Task<OrderActionResult> DepartAsync(Guid tenantId, Guid orderId, Guid deliveryId, DeliveryActor actor, CancellationToken ct);

    /// <summary>"Delivered" for an order whose delivery is already recorded as delivered.</summary>
    /// <param name="deliveredAtUtc">
    /// When it was handed over, which the order keeps, but never earlier than its departure. The platform is told the time
    /// of the call.
    /// </param>
    Task<OrderActionResult> CompleteAsync(Guid tenantId, Guid orderId, DateTime deliveredAtUtc, CancellationToken ct);
}
