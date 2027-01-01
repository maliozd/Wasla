using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Printing;

/// <summary>An order that is over: delivered, cancelled or failed.</summary>
internal sealed class EndedOrder
{
    public required Guid OrderId { get; init; }

    public required OrderStatus Status { get; init; }

    /// <summary>
    /// When its end was recorded. Unknown for a delivery or a cancellation that was seen late, for a delivery the Worker
    /// closed by itself (WAS-319) and for every failed order: the order's last change, which is never earlier, counts then.
    /// </summary>
    public required DateTime EndedAt { get; init; }
}

/// <summary>
/// The one rule for the receipts of orders that are over (WAS-341): a receipt made no later than its order's end and still
/// waiting then is not printed any more. Only an operator asks for a receipt after the end, and that one prints.
/// </summary>
internal static class EndedOrders
{
    /// <summary>Composed into the statements that claim, cancel, count and name receipts, so all of them use the same end.</summary>
    internal static IQueryable<EndedOrder> In(TenantDbContext db) =>
        db.Orders
            .Where(o => o.InternalStatus == OrderStatus.Delivered
                || o.InternalStatus == OrderStatus.Cancelled
                || o.InternalStatus == OrderStatus.Failed)
            .Select(o => new EndedOrder
            {
                OrderId = o.Id,
                Status = o.InternalStatus,
                EndedAt = o.InternalStatus == OrderStatus.Delivered ? o.DeliveredAt ?? o.UpdatedAt
                    : o.InternalStatus == OrderStatus.Cancelled ? o.CancelledAt ?? o.UpdatedAt
                    : o.UpdatedAt
            });
}
