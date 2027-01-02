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
/// Cancels the orders of the restaurant's own channel that nobody answered in time (WAS-417): still New
/// <see cref="OrderAcceptDeadline.TimeToAccept"/> after they were placed. A platform does this for its own orders; here the
/// customer waits for nobody but Wasla. No connection is needed.
/// <para>
/// The time runs from the same moment as <see cref="OrderAcceptDeadline.For"/>, so an order ends when its warning says, or
/// at the Worker's next pass after that.
/// </para>
/// </summary>
internal static class UnansweredOrderCanceller
{
    /// <summary>Orders cancelled in one pass of a restaurant; the rest follow in its next passes.</summary>
    internal const int BatchSize = 50;

    /// <summary>
    /// Cancels the restaurant's due orders and returns how many. A failure is logged and left for the next pass, so it never
    /// stops the restaurant's synchronization; a stop requested by the host ends it.
    /// </summary>
    internal static async Task<int> CancelDueAsync(
        Guid tenantId,
        TenantDbContext db,
        DateTime nowUtc,
        ITenantChangeNotifier notifier,
        ILogger logger,
        CancellationToken ct)
    {
        if (OrderAcceptDeadline.TimeToAccept(FoodPlatform.OwnChannel) is not { } timeToAccept)
            return 0;

        var cancelled = 0;
        try
        {
            var placedBeforeUtc = nowUtc - timeToAccept;
            var dueIds = await Due(db.Orders.AsNoTracking(), placedBeforeUtc)
                .OrderBy(o => o.ReceivedAt)
                .ThenBy(o => o.Id)
                .Select(o => o.Id)
                .Take(BatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var orderId in dueIds)
            {
                if (await CancelAsync(db, orderId, placedBeforeUtc, nowUtc, ct).ConfigureAwait(false) is not { } version)
                    continue;

                cancelled++;
                await TenantChangePublisher.PublishAsync(notifier, tenantId, new OrderChanged(orderId, version), logger).ConfigureAwait(false);
            }

            if (cancelled > 0)
            {
                logger.LogInformation(
                    "Own-channel orders cancelled because nobody answered them in time. TenantId={TenantId}, Count={Count}",
                    tenantId,
                    cancelled);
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
                "Unanswered own-channel orders could not be cancelled; the next pass tries again. TenantId={TenantId}, Cancelled={Cancelled}",
                tenantId,
                cancelled);
        }

        return cancelled;
    }

    /// <summary>
    /// One order's end, written only while it is still New, so an approval or a rejection that came first stands and one that
    /// comes later finds the order cancelled. Its automatic receipt is no longer owed. Returns the order's new
    /// <c>ChangeVersion</c>, or null when it was no longer due.
    /// </summary>
    private static async Task<long?> CancelAsync(TenantDbContext db, Guid orderId, DateTime placedBeforeUtc, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await Due(db.Orders.Where(o => o.Id == orderId), placedBeforeUtc)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, OrderStatus.Cancelled)
                .SetProperty(o => o.CancelledAt, nowUtc)
                .SetProperty(o => o.CancelledAtSource, OrderMilestoneSource.AutomaticCancellation)
                .SetProperty(o => o.CancellationOrigin, OrderCancellationOrigin.NotAnswered)
                .SetProperty(o => o.FirstReceiptDue, false)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (rows <= 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return null;
        }

        await DeliveryRecords.FollowOrderAsync(db, orderId, OrderStatus.Cancelled, DeliveryActor.System, nowUtc, ct).ConfigureAwait(false);
        var version = await OrderChangeVersions.NextAsync(db, orderId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return version;
    }

    /// <summary>The query form of <see cref="OrderAcceptDeadline.For"/> for own-channel orders whose time began by the given moment.</summary>
    private static IQueryable<Order> Due(IQueryable<Order> orders, DateTime placedBeforeUtc) =>
        orders.Where(o => o.Platform == FoodPlatform.OwnChannel
                          && o.InternalStatus == OrderStatus.New
                          && (o.IsPreOrder ? o.ReceivedAt : o.CreatedAtPlatform ?? o.ReceivedAt) <= placedBeforeUtc);
}
