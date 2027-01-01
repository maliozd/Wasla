using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Services;

// Cancelling an accepted order (WAS-302): the provider's reject call with every unit of the package, under the order's claim
// and with the connection and store checks of the other order actions. An order without a provider (WAS-417) is cancelled by
// the write alone.
public sealed partial class OrderActionService
{
    /// <param name="read">Null for a client whose orders cannot be read back (the mock).</param>
    internal async Task<OrderActionResult> CancelAcceptedAsync(
        Guid tenantId, Guid orderId, int? reasonId, ReadPackages? read, Func<TimeSpan, Task> wait, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return Contested(orderId, OrderStatus.Cancelled);

        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
            return new OrderActionResult(false, "Orders.ActionFailed");

        if (OrderCancellations.Refusal(order.Platform, order.InternalStatus, order.ItemRemovalState, order.PackageClosedAt, order.ProviderCallTarget) is { } refusal)
            return new OrderActionResult(false, refusal);
        if (OrderRejectReasons.Refusal(order.Platform, reasonId) is { } reasonRefusal)
            return new OrderActionResult(false, reasonRefusal == OrderRejectReasons.ReasonRequiredKey ? OrderCancellations.ReasonRequiredKey : reasonRefusal);

        var cancellation = new RecordedCancellation(OrderCancellationOrigin.OperatorCancelled, order.Platform, reasonId);
        if (!FoodPlatforms.HasProvider(order.Platform))
        {
            var open = db.Orders.Where(o => o.Id == orderId
                && (o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup));
            if (await CommitTransitionAsync(db, orderId, open, OrderStatus.Cancelled, CancellationToken.None, cancellation) is not { } recorded)
                return new OrderActionResult(false, "Orders.InvalidStatusForAction");

            await PublishChangedAsync(tenantId, orderId, recorded);
            return new OrderActionResult(true, OrderCancellations.SuccessKey);
        }

        var (providerRefusal, connection, client) = await ResolveProviderAsync(db, order, OrderStatus.Cancelled, ct);
        if (providerRefusal is not null)
            return providerRefusal;

        var package = new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson);
        // The order while it can still be cancelled with this package. A poll may make it ready meanwhile, or move it to a new
        // package, which this request does not name.
        var cancellable = db.Orders.Where(o => o.Id == orderId
            && (o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup)
            && o.ExternalOrderId == package.ExternalOrderId);

        // From here the press owns the call and the write of its result, as every order action does.
        try
        {
            await client!.RejectOrderAsync(connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin), package, reasonId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var isUnanswered = ItemRemovalAnswer(ex) == OrderItemRemovalState.Unconfirmed;
            _logger.LogWarning(
                ex, "Cancelling an accepted order failed. OrderId={OrderId} Platform={Platform} Unanswered={Unanswered}", orderId, order.Platform, isUnanswered);
            if (!isUnanswered)
                return new OrderActionResult(false, OrderCancellations.FailedKey);

            // It may have been cancelled: only the order itself says so. The request is not sent again; the person may.
            var changed = db.Orders.Where(o => o.Id == orderId && !cancellable.Any());
            var seen = await LookAsync(db, orderId, changed, read, wait);
            if (seen != Seen.Changed)
                return new OrderActionResult(false, seen == Seen.Unchanged ? OrderCancellations.FailedKey : OrderCancellations.UnconfirmedKey);
        }

        if (await CommitTransitionAsync(db, orderId, cancellable, OrderStatus.Cancelled, CancellationToken.None, cancellation) is { } version)
        {
            await PublishChangedAsync(tenantId, orderId, version);
            return new OrderActionResult(true, OrderCancellations.SuccessKey);
        }

        // A poll stored the platform's report of this cancellation first.
        return await RecordOverItsEchoAsync(tenantId, db, orderId, cancellation)
            ? new OrderActionResult(true, OrderCancellations.SuccessKey)
            : StatusChangedAfterProviderCall(orderId, order.Platform, order.InternalStatus, OrderStatus.Cancelled);
    }
}
