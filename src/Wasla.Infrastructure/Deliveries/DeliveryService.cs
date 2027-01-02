using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// <see cref="IDeliveryService"/> (WAS-373). Each step is one short transaction that first raises the order's
/// <c>ChangeVersion</c>, which locks the order's row, then reads the order and its delivery again and writes
/// (<see cref="DeliveryRecords"/>). A step on an existing delivery also takes the order's action claim
/// (<see cref="OrderActionLock"/>), so it never crosses a provider call for the same order. Leaving and completing call the
/// order's own steps (<see cref="IDeliveryOrderSteps"/>); nothing here calls a platform.
/// </summary>
internal sealed class DeliveryService(
    ICourierModuleGate module,
    ITenantProductReader products,
    ITenantDbContextFactory dbFactory,
    IDeliveryOrderSteps orderSteps,
    ITenantChangeNotifier notifier,
    TimeProvider time,
    ILogger<DeliveryService> logger) : IDeliveryService
{
    public async Task<IReadOnlyList<OrderAssignment>> AssignAsync(
        Guid tenantId, Guid courierId, IReadOnlyCollection<Guid> orderIds, Guid userId, CancellationToken ct)
    {
        var open = await IsOpenAsync(tenantId, ct).ConfigureAwait(false);
        var results = new List<OrderAssignment>();
        foreach (var orderId in orderIds.Distinct())
        {
            results.Add(open
                ? await AssignOneAsync(tenantId, courierId, orderId, DeliveryActor.Restaurant(userId), ct).ConfigureAwait(false)
                : new OrderAssignment(orderId, DeliveryOutcome.ModuleClosed));
        }

        return results;
    }

    /// <summary>
    /// Of several simultaneous assignments of one order, the first one's row lock makes the others wait and then find the
    /// order taken. The unique index on open deliveries refuses a second one even if that ever failed.
    /// </summary>
    private async Task<OrderAssignment> AssignOneAsync(Guid tenantId, Guid courierId, Guid orderId, DeliveryActor actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await DeliveryRecords.LockOrderAsync(db, orderId, ct).ConfigureAwait(false) is not { } order)
            return new OrderAssignment(orderId, DeliveryOutcome.NotFound);

        if (await DeliveryRecords.OpenAsync(db, orderId, ct).ConfigureAwait(false) is not null)
            return new OrderAssignment(orderId, DeliveryOutcome.AlreadyWithCourier);

        if (!OrderDeliveryPolicy.RestaurantReportsCourierSteps(order.Platform, order.FulfillmentMode))
            return new OrderAssignment(orderId, DeliveryOutcome.NotDeliveredByRestaurant);

        // A ready order whose departure is unanswered has already left with somebody, so it is not ready to be given.
        var canBeGiven = DeliveryRecords.HasLeft(order)
            ? await DeliveryRecords.CameBackAsync(db, orderId, ct).ConfigureAwait(false) is not null
            : order.InternalStatus == OrderStatus.ReadyForPickup;
        if (!canBeGiven)
            return new OrderAssignment(orderId, DeliveryOutcome.OrderNotReady);

        var nowUtc = Now();
        if (!await DeliveryRecords.LockWorkingCourierAsync(db, courierId, nowUtc, ct).ConfigureAwait(false))
            return new OrderAssignment(orderId, DeliveryOutcome.CourierNotFound);

        var attempts = await db.Deliveries.CountAsync(d => d.OrderId == orderId, ct).ConfigureAwait(false);
        var delivery = new Delivery
        {
            OrderId = orderId,
            CourierId = courierId,
            Attempt = attempts + 1,
            Status = DeliveryStatus.Assigned,
            AssignedAt = nowUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        };
        await DeliveryRecords.InsertAsync(db, delivery, ct).ConfigureAwait(false);
        await DeliveryRecords.AddEventAsync(db, delivery.Id, DeliveryEventKind.Assigned, actor, nowUtc, ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await PublishAsync(tenantId, order).ConfigureAwait(false);
        return new OrderAssignment(orderId, DeliveryOutcome.Done, delivery.Id);
    }

    public Task<DeliveryOutcome> WithdrawAsync(Guid tenantId, Guid deliveryId, Guid userId, CancellationToken ct) =>
        GiveUpAssignmentAsync(tenantId, deliveryId, refusal: null, DeliveryActor.Restaurant(userId), record: null, ct);

    public Task<DeliveryOutcome> RefuseAsync(Guid tenantId, Guid deliveryId, Guid courierId, DeliveryRefusalReason reason, CancellationToken ct) =>
        RefuseAsync(tenantId, deliveryId, courierId, reason, record: null, ct);

    /// <summary>What a caller writes together with a step, in its transaction: both are stored or neither.</summary>
    internal delegate Task StepRecord(TenantDbContext db, DateTime nowUtc);

    /// <summary><see cref="RefuseAsync(Guid, Guid, Guid, DeliveryRefusalReason, CancellationToken)"/> with the operation of the courier's phone (WAS-428).</summary>
    internal Task<DeliveryOutcome> RefuseAsync(
        Guid tenantId, Guid deliveryId, Guid courierId, DeliveryRefusalReason reason, StepRecord? record, CancellationToken ct) =>
        Enum.IsDefined(reason)
            ? GiveUpAssignmentAsync(tenantId, deliveryId, reason, DeliveryActor.Courier(courierId), record, ct)
            : Task.FromResult(DeliveryOutcome.InvalidReason);

    private Task<DeliveryOutcome> GiveUpAssignmentAsync(
        Guid tenantId, Guid deliveryId, DeliveryRefusalReason? refusal, DeliveryActor actor, StepRecord? record, CancellationToken ct) =>
        ChangeAsync(tenantId, deliveryId, DeliveryStatus.Assigned, actor, async (db, order, delivery, nowUtc) =>
        {
            if (refusal == DeliveryRefusalReason.PlatformRefused && delivery.PlatformRefusedAt is null)
                return DeliveryOutcome.InvalidReason;

            // The departure was sent and its result was never recorded: the platform may have it. The courier says that
            // they left, and only then can the package come back.
            if (DeliveryRecords.LeftUnanswered(order) && await DeliveryRecords.CameBackAsync(db, order.Id, ct).ConfigureAwait(false) is null)
                return DeliveryOutcome.InvalidStatus;

            await DeliveryRecords.GiveUpAssignmentAsync(db, delivery, refusal, actor, nowUtc, ct).ConfigureAwait(false);
            if (record is not null)
                await record(db, nowUtc).ConfigureAwait(false);
            return DeliveryOutcome.Done;
        }, ct);

    public async Task<IReadOnlyList<PackageDeparture>> StartTripAsync(
        Guid tenantId, Guid courierId, IReadOnlyCollection<Guid> deliveryIds, DeliveryActor actor, CancellationToken ct)
    {
        var refusal = !await IsOpenAsync(tenantId, ct).ConfigureAwait(false) ? DeliveryOutcome.ModuleClosed
            : actor.Kind == DeliveryActorKind.Courier && actor.Id != courierId ? DeliveryOutcome.NotFound
            : (DeliveryOutcome?)null;

        var results = new List<PackageDeparture>();
        foreach (var deliveryId in deliveryIds.Distinct())
        {
            results.Add(new PackageDeparture(
                deliveryId,
                refusal ?? await DepartAsync(tenantId, courierId, deliveryId, actor, ct).ConfigureAwait(false)));
        }

        return results;
    }

    private async Task<DeliveryOutcome> DepartAsync(Guid tenantId, Guid courierId, Guid deliveryId, DeliveryActor actor, CancellationToken ct)
    {
        if (await ReadAsync(tenantId, deliveryId, actor, ct).ConfigureAwait(false) is not { } before || before.Delivery.CourierId != courierId)
            return DeliveryOutcome.NotFound;

        if (before.Delivery.Status == DeliveryStatus.OnTheWay)
            return OnTheWayOutcome(before.Order);
        if (before.Delivery.Status != DeliveryStatus.Assigned)
            return DeliveryOutcome.InvalidStatus;

        // The package came back once: the platform already knows that the order left, or was asked and did not answer.
        // Either way nothing is sent again, and the order keeps its status.
        if (before.CameBack)
        {
            var again = await ChangeAsync(tenantId, deliveryId, DeliveryStatus.Assigned, actor, async (db, order, delivery, nowUtc) =>
            {
                if (!DeliveryRecords.HasLeft(order))
                    return DeliveryOutcome.InvalidStatus;

                await DeliveryRecords.DepartAsync(db, delivery, actor, nowUtc, ct).ConfigureAwait(false);
                return DeliveryOutcome.Done;
            }, ct).ConfigureAwait(false);
            return again == DeliveryOutcome.Done ? OnTheWayOutcome(before.Order) : again;
        }

        var step = await orderSteps.DepartAsync(tenantId, before.Order.Id, deliveryId, actor, ct).ConfigureAwait(false);

        // What is stored decides the answer: a status from the platform may have moved the order during the call.
        if (await ReadAsync(tenantId, deliveryId, actor, CancellationToken.None).ConfigureAwait(false) is not { } after)
            return DeliveryOutcome.NotFound;
        return after.Delivery.Status switch
        {
            DeliveryStatus.OnTheWay => OnTheWayOutcome(after.Order),
            DeliveryStatus.Assigned when after.Delivery.PlatformRefusedAt != before.Delivery.PlatformRefusedAt => DeliveryOutcome.PlatformRefused,
            DeliveryStatus.Assigned when step.MessageKey == OrderActionResult.AnotherStepRunningKey => DeliveryOutcome.Busy,
            DeliveryStatus.Assigned => DeliveryOutcome.OrderStepRefused,
            _ => DeliveryOutcome.InvalidStatus
        };
    }

    private static DeliveryOutcome OnTheWayOutcome(Order order) =>
        DeliveryRecords.LeftUnanswered(order) ? DeliveryOutcome.DoneWithoutPlatformAnswer : DeliveryOutcome.Done;

    public async Task<DeliveryOutcome> CompleteAsync(
        Guid tenantId, Guid deliveryId, DeliveryRecipient? recipient, DeliveryActor actor, CancellationToken ct)
    {
        if (recipient is { } given && !Enum.IsDefined(given))
            return DeliveryOutcome.InvalidReason;

        var recorded = await ChangeAsync(tenantId, deliveryId, DeliveryStatus.OnTheWay, actor, async (db, _, delivery, nowUtc) =>
        {
            await DeliveryRecords.DeliverAsync(db, delivery, recipient, actor, nowUtc, nowUtc, ct).ConfigureAwait(false);
            return DeliveryOutcome.Done;
        }, ct).ConfigureAwait(false);

        // A repeated report of a package somebody handed over goes on to the order's step, which may never have run.
        if (recorded is not (DeliveryOutcome.Done or DeliveryOutcome.InvalidStatus))
            return recorded;

        // Nobody looks again for this caller, so an order that was busy is one that was not completed.
        var completed = await CompleteOrderAsync(tenantId, deliveryId, actor).ConfigureAwait(false);
        return completed == DeliveryOutcome.Busy ? DeliveryOutcome.DoneButOrderNotCompleted : completed;
    }

    /// <summary>
    /// The order's "delivered" step for a package somebody handed over, unless it ran before. The delivery is recorded, so
    /// the step no longer follows a request. <see cref="DeliveryOutcome.Busy"/> when another step of the order was running
    /// and the platform was therefore not asked.
    /// </summary>
    internal async Task<DeliveryOutcome> CompleteOrderAsync(Guid tenantId, Guid deliveryId, DeliveryActor actor)
    {
        if (await ReadAsync(tenantId, deliveryId, actor, CancellationToken.None).ConfigureAwait(false) is not { } current)
            return DeliveryOutcome.NotFound;
        if (current.Delivery is not { Status: DeliveryStatus.Delivered, DeliveredAt: { } deliveredAt })
            return DeliveryOutcome.InvalidStatus;

        var busy = false;
        if (current.Order.InternalStatus == OrderStatus.OnTheWay)
        {
            var step = await orderSteps.CompleteAsync(tenantId, current.Order.Id, deliveredAt, CancellationToken.None).ConfigureAwait(false);
            busy = step is { Succeeded: false, MessageKey: OrderActionResult.AnotherStepRunningKey };
            if (await ReadAsync(tenantId, deliveryId, actor, CancellationToken.None).ConfigureAwait(false) is not { } completed)
                return DeliveryOutcome.NotFound;
            current = completed;
        }

        return current.Order switch
        {
            { InternalStatus: OrderStatus.Delivered } => DeliveryOutcome.Done,
            { InternalStatus: OrderStatus.OnTheWay, ProviderCallTarget: OrderStatus.Delivered } => DeliveryOutcome.DoneWithoutPlatformAnswer,
            { InternalStatus: OrderStatus.ReadyForPickup } => DeliveryOutcome.DoneWithoutPlatformAnswer,
            _ => busy ? DeliveryOutcome.Busy : DeliveryOutcome.DoneButOrderNotCompleted
        };
    }

    public Task<DeliveryOutcome> ReportUndeliveredAsync(
        Guid tenantId, Guid deliveryId, UndeliveredReason reason, DeliveryActor actor, CancellationToken ct) =>
        !Enum.IsDefined(reason) || reason == UndeliveredReason.CourierRemoved
            ? Task.FromResult(DeliveryOutcome.InvalidReason)
            : ChangeAsync(tenantId, deliveryId, DeliveryStatus.OnTheWay, actor, async (db, _, delivery, nowUtc) =>
            {
                await DeliveryRecords.BringBackAsync(db, delivery, reason, actor, nowUtc, nowUtc, ct).ConfigureAwait(false);
                return DeliveryOutcome.Done;
            }, ct);

    /// <summary>
    /// A courier's report at the door that can still be taken back (WAS-428): the package is on the way and theirs, and
    /// <paramref name="record"/> stores the report. The delivery does not change yet. A record that answers false refuses it.
    /// </summary>
    internal Task<DeliveryOutcome> AcceptReportAsync(
        Guid tenantId, Guid deliveryId, Guid courierId, Func<TenantDbContext, Delivery, DateTime, Task<bool>> record, CancellationToken ct) =>
        ChangeAsync(tenantId, deliveryId, DeliveryStatus.OnTheWay, DeliveryActor.Courier(courierId), async (db, _, delivery, nowUtc) =>
            await record(db, delivery, nowUtc).ConfigureAwait(false) ? DeliveryOutcome.Done : DeliveryOutcome.InvalidStatus, ct);

    /// <summary>
    /// Writes a report that was accepted earlier into the delivery, with the time it was made. The courier package may have
    /// been closed since: the package is at the customer's door all the same. <paramref name="take"/> takes the report
    /// first, in the same transaction, and answers false when somebody else has it or it was undone.
    /// </summary>
    internal Task<DeliveryOutcome> RecordReportAsync(
        Guid tenantId, Guid deliveryId, CourierOperation report, Func<TenantDbContext, DateTime, Task<bool>> take, CancellationToken ct)
    {
        var courier = DeliveryActor.Courier(report.CourierId);
        return ChangeAsync(tenantId, deliveryId, DeliveryStatus.OnTheWay, courier, async (db, _, delivery, nowUtc) =>
        {
            if (!await take(db, nowUtc).ConfigureAwait(false))
                return DeliveryOutcome.Busy;

            if (report.UndeliveredReason is { } reason)
                await DeliveryRecords.BringBackAsync(db, delivery, reason, courier, report.ReportedAt, nowUtc, ct).ConfigureAwait(false);
            else
                await DeliveryRecords.DeliverAsync(db, delivery, report.Recipient, courier, report.ReportedAt, nowUtc, ct).ConfigureAwait(false);
            return DeliveryOutcome.Done;
        }, ct, acceptedEarlier: true);
    }

    public async Task<DeliveryOutcome> CloseUndeliveredAsync(Guid tenantId, Guid orderId, Guid userId, CancellationToken ct)
    {
        // Not the module: without it nobody else could end an order whose package came back (owner, 2026-12-28).
        if (!await products.IsActiveOrdersTenantAsync(tenantId, ct).ConfigureAwait(false))
            return DeliveryOutcome.ModuleClosed;

        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct).ConfigureAwait(false);
        if (claim is null)
            return DeliveryOutcome.Busy;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await DeliveryRecords.LockOrderAsync(db, orderId, ct).ConfigureAwait(false) is not { } order)
            return DeliveryOutcome.NotFound;
        if (await DeliveryRecords.OpenAsync(db, orderId, ct).ConfigureAwait(false) is not null)
            return DeliveryOutcome.AlreadyWithCourier;
        if (!DeliveryRecords.HasLeft(order) || await DeliveryRecords.CameBackAsync(db, orderId, ct).ConfigureAwait(false) is not { } delivery)
            return DeliveryOutcome.InvalidStatus;

        var nowUtc = Now();
        await db.Orders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, OrderStatus.Failed)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        await DeliveryRecords.AddEventAsync(db, delivery.Id, DeliveryEventKind.Closed, DeliveryActor.Restaurant(userId), nowUtc, ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await PublishAsync(tenantId, order).ConfigureAwait(false);
        logger.LogInformation("Order closed after its package came back undelivered. OrderId={OrderId} DeliveryId={DeliveryId}", orderId, delivery.Id);
        return DeliveryOutcome.Done;
    }

    private delegate Task<DeliveryOutcome> DeliveryChange(TenantDbContext db, Order order, Delivery delivery, DateTime nowUtc);

    /// <summary>
    /// One step on an existing delivery: refused when it is not in <paramref name="required"/>, committed and announced
    /// only when <paramref name="change"/> answers <see cref="DeliveryOutcome.Done"/>.
    /// </summary>
    /// <param name="acceptedEarlier">The step was accepted while the module was open, so only the tenant's product is asked.</param>
    private async Task<DeliveryOutcome> ChangeAsync(
        Guid tenantId, Guid deliveryId, DeliveryStatus required, DeliveryActor actor, DeliveryChange change, CancellationToken ct,
        bool acceptedEarlier = false)
    {
        var open = acceptedEarlier
            ? await products.IsActiveOrdersTenantAsync(tenantId, ct).ConfigureAwait(false)
            : await IsOpenAsync(tenantId, ct).ConfigureAwait(false);
        if (!open)
            return DeliveryOutcome.ModuleClosed;

        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (await FindAsync(db, deliveryId, actor, ct).ConfigureAwait(false) is not { } found)
            return DeliveryOutcome.NotFound;

        await using var claim = await OrderActionLock.TryAcquireAsync(db, found.OrderId, ct).ConfigureAwait(false);
        if (claim is null)
            return DeliveryOutcome.Busy;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await DeliveryRecords.LockOrderAsync(db, found.OrderId, ct).ConfigureAwait(false) is not { } order)
            return DeliveryOutcome.NotFound;

        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId, ct).ConfigureAwait(false);
        if (delivery.Status != required)
            return DeliveryOutcome.InvalidStatus;

        var outcome = await change(db, order, delivery, Now()).ConfigureAwait(false);
        if (outcome != DeliveryOutcome.Done)
            return outcome;

        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await PublishAsync(tenantId, order).ConfigureAwait(false);
        return DeliveryOutcome.Done;
    }

    /// <summary>
    /// The delivery, unless it is not the asking courier's, or that courier was removed. Two reads on purpose: one query
    /// over both tables would hold the delivery while it waits for the courier's row, against the writers' order.
    /// </summary>
    private static async Task<Delivery?> FindAsync(TenantDbContext db, Guid deliveryId, DeliveryActor actor, CancellationToken ct)
    {
        var delivery = await db.Deliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId, ct).ConfigureAwait(false);
        if (delivery is null || actor.Kind != DeliveryActorKind.Courier)
            return delivery;

        return delivery.CourierId == actor.Id
               && await db.Couriers.AnyAsync(c => c.Id == delivery.CourierId && c.RemovedAt == null, ct).ConfigureAwait(false)
            ? delivery
            : null;
    }

    private sealed record DeliveryState(Delivery Delivery, Order Order, bool CameBack);

    /// <summary>The delivery and its order at one moment, read under the order's row lock; nothing is written.</summary>
    private async Task<DeliveryState?> ReadAsync(Guid tenantId, Guid deliveryId, DeliveryActor actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (await FindAsync(db, deliveryId, actor, ct).ConfigureAwait(false) is not { } found)
            return null;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Orders
            .Where(o => o.Id == found.OrderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangeVersion, o => o.ChangeVersion), ct)
            .ConfigureAwait(false);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == found.OrderId, ct).ConfigureAwait(false);
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId, ct).ConfigureAwait(false);
        var cameBack = await DeliveryRecords.CameBackAsync(db, found.OrderId, ct).ConfigureAwait(false) is not null;
        await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        return new DeliveryState(delivery, order, cameBack);
    }

    /// <summary>The module, and the tenant's product (AGENTS.md 5.5), read again for every step.</summary>
    internal async Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) =>
        await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false)
        && await products.IsActiveOrdersTenantAsync(tenantId, ct).ConfigureAwait(false);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private Task PublishAsync(Guid tenantId, Order order) =>
        TenantChangePublisher.PublishAsync(notifier, tenantId, new OrderChanged(order.Id, order.ChangeVersion), logger);
}
