using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Infrastructure.Sync;

/// <summary>
/// Ends the orders whose delivery no platform reports (WAS-319, <see cref="OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla"/>):
/// one that left at least <see cref="OrderDeliveryPolicy.ClosesOnItsOwnAfter"/> ago and that nobody completed becomes
/// Delivered. Nothing is sent to the platform, and no connection is needed.
/// <para>
/// An order left when it became OnTheWay; its <c>UpdatedAt</c> is that time or a later change's, so it can close late but
/// never early. A restaurant's "on the way" step whose provider answer was lost leaves the order ReadyForPickup with the
/// step recorded (WAS-320); the restaurant said the courier left, so the hour counts from that call.
/// </para>
/// <para>
/// An order whose package a courier brought back undelivered never closes on its own (WAS-373): the restaurant decides.
/// Sent out again, its hour counts from that departure.
/// </para>
/// <para>
/// <c>DeliveredAt</c> stays null, because the delivery time is unknown (docs/orders/lifecycle.md, Milestone times).
/// </para>
/// </summary>
internal static class UnreportedDeliveryCloser
{
    /// <summary>Orders closed in one pass of a restaurant; the rest follow in its next passes.</summary>
    internal const int BatchSize = 50;

    /// <summary>
    /// Closes the restaurant's due orders and returns how many. A failure is logged and left for the next pass, so it never
    /// stops the restaurant's synchronization; a stop requested by the host ends it.
    /// </summary>
    internal static async Task<int> CloseDueAsync(
        Guid tenantId,
        TenantDbContext db,
        DateTime nowUtc,
        ITenantChangeNotifier notifier,
        ILogger logger,
        CancellationToken ct)
    {
        var closed = 0;
        try
        {
            var leftBeforeUtc = nowUtc - OrderDeliveryPolicy.ClosesOnItsOwnAfter;
            var dueIds = await Due(db.Orders.AsNoTracking(), leftBeforeUtc)
                .ExceptHeldByCourier(db, leftBeforeUtc)
                .OrderBy(o => o.UpdatedAt)
                .ThenBy(o => o.Id)
                .Select(o => o.Id)
                .Take(BatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var orderId in dueIds)
            {
                if (await CloseAsync(db, orderId, leftBeforeUtc, nowUtc, ct).ConfigureAwait(false) is not { } version)
                    continue;

                closed++;
                await TenantChangePublisher.PublishAsync(notifier, tenantId, new OrderChanged(orderId, version), logger).ConfigureAwait(false);
            }

            if (closed > 0)
            {
                logger.LogInformation(
                    "Orders closed as delivered because the platform reports no delivery. TenantId={TenantId}, Count={Count}",
                    tenantId,
                    closed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Orders whose delivery the platform does not report could not be closed; the next pass tries again. TenantId={TenantId}, Closed={Closed}",
                tenantId,
                closed);
        }

        return closed;
    }

    /// <summary>
    /// One order's end, written only while it is still due, so an operator's step, a cancellation or another Worker that
    /// came first stands. Returns the order's new <c>ChangeVersion</c>, or null when it was no longer due.
    /// </summary>
    private static async Task<long?> CloseAsync(TenantDbContext db, Guid orderId, DateTime leftBeforeUtc, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await Due(db.Orders.Where(o => o.Id == orderId), leftBeforeUtc)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, OrderStatus.Delivered)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        // Read after the write, under the order's row lock: a courier who reported the package undelivered meanwhile has
        // committed by now, and the order stays open.
        if (rows <= 0 || !await db.Orders.Where(o => o.Id == orderId).ExceptHeldByCourier(db, leftBeforeUtc).AnyAsync(ct).ConfigureAwait(false))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return null;
        }

        await DeliveryRecords.FollowOrderAsync(db, orderId, OrderStatus.Delivered, DeliveryActor.System, nowUtc, ct).ConfigureAwait(false);
        var version = await OrderChangeVersions.NextAsync(db, orderId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return version;
    }

    /// <summary>The query form of <see cref="OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla"/> for orders that left before the given time.</summary>
    private static IQueryable<Order> Due(IQueryable<Order> orders, DateTime leftBeforeUtc) =>
        orders.Where(o => o.Platform == FoodPlatform.Yemeksepeti
                          && (o.FulfillmentMode == null || o.FulfillmentMode != OrderFulfillmentMode.CustomerPickup)
                          && ((o.InternalStatus == OrderStatus.OnTheWay && o.UpdatedAt <= leftBeforeUtc)
                              || (o.InternalStatus == OrderStatus.ReadyForPickup
                                  && o.ProviderCallTarget == OrderStatus.OnTheWay
                                  && o.ProviderCallStartedAt <= leftBeforeUtc)));
}
