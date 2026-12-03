using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public interface IOrderAutoApproveService
{
    /// <summary>
    /// Runs the automatic approval the order was stored with (WAS-178), then the automatic receipt after a successful
    /// approval. The same call serves a new order right after its insert and the Worker's recovery after a stop. No-op
    /// when no approval is pending, the order is not New, or the settings no longer allow it (which ends a pending one).
    /// </summary>
    Task ProcessNewlyInsertedOrderAsync(
        Guid tenantId,
        Guid orderId,
        OrderStatus insertedStatus,
        CancellationToken ct);
}
