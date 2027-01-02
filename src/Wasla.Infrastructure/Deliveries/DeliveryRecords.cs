using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// The writes of courier deliveries (WAS-373), shared by <see cref="DeliveryService"/> and by everything that changes an
/// order's status, so a delivery follows its order in the order's own transaction.
/// </summary>
/// <remarks>
/// Every write runs in a transaction that has already updated the order's row. That row lock serializes everything about
/// the order's deliveries, in every process. The courier's row is locked next, which serializes everything about the
/// courier's trip. Always in this order, so two writers never wait for each other.
/// </remarks>
internal static class DeliveryRecords
{
    /// <summary>
    /// Whether the order's package is out, as far as Wasla knows: the order is on the way, or its departure was sent to the
    /// platform and the answer is missing (WAS-320), which leaves the order ready.
    /// </summary>
    internal static bool HasLeft(Order order) => order.InternalStatus == OrderStatus.OnTheWay || LeftUnanswered(order);

    /// <inheritdoc cref="HasLeft"/>
    internal static bool LeftUnanswered(Order order) =>
        order.InternalStatus == OrderStatus.ReadyForPickup && order.ProviderCallTarget == OrderStatus.OnTheWay;

    /// <summary>
    /// Raises the order's <c>ChangeVersion</c>, which locks its row until the transaction ends, and reads the row as it
    /// then stands. Null when there is no such order. A transaction that is not committed gives the version back.
    /// <c>UpdatedAt</c> is left alone: an order's hour until it closes on its own counts from it (WAS-319).
    /// </summary>
    internal static async Task<Order?> LockOrderAsync(TenantDbContext db, Guid orderId, CancellationToken ct)
    {
        var rows = await db.Orders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct)
            .ConfigureAwait(false);
        return rows <= 0
            ? null
            : await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct).ConfigureAwait(false);
    }

    /// <summary>The order's open delivery (Assigned or OnTheWay), of which there is at most one, or null.</summary>
    internal static Task<Delivery?> OpenAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Deliveries
            .AsNoTracking()
            .Where(d => d.OrderId == orderId && (d.Status == DeliveryStatus.Assigned || d.Status == DeliveryStatus.OnTheWay))
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// The delivery that brought the order's package back, or null when the package did not come back or left again since.
    /// An assignment made after it that did not leave (refused, taken back or still waiting) changes nothing.
    /// </summary>
    internal static async Task<Delivery?> CameBackAsync(TenantDbContext db, Guid orderId, CancellationToken ct)
    {
        var last = await db.Deliveries
            .AsNoTracking()
            .Where(d => d.OrderId == orderId
                        && (d.Status == DeliveryStatus.OnTheWay || d.Status == DeliveryStatus.Delivered || d.Status == DeliveryStatus.Undelivered))
            .OrderByDescending(d => d.Attempt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return last?.Status == DeliveryStatus.Undelivered ? last : null;
    }

    /// <summary>
    /// Orders Wasla must not close on its own now: the package came back and has not left again, or it left with a courier
    /// after <paramref name="leftBeforeUtc"/>. The second part matters for a package sent out again, whose order keeps the
    /// time of its first departure.
    /// </summary>
    internal static IQueryable<Order> ExceptHeldByCourier(this IQueryable<Order> orders, TenantDbContext db, DateTime leftBeforeUtc) =>
        orders.Where(o => !db.Deliveries.Any(d =>
            d.OrderId == o.Id
            && ((d.Status == DeliveryStatus.OnTheWay && d.DepartedAt > leftBeforeUtc)
                || (d.Status == DeliveryStatus.Undelivered
                    && !db.Deliveries.Any(later =>
                        later.OrderId == o.Id
                        && later.Attempt > d.Attempt
                        && (later.Status == DeliveryStatus.OnTheWay || later.Status == DeliveryStatus.Delivered))))));

    /// <summary>
    /// Makes the order's delivery follow a status the order has just taken, whoever set it. An order without a delivery,
    /// which is every order of a restaurant without the courier module, costs one read and changes nothing. A package that
    /// came back stays recorded as it is.
    /// </summary>
    internal static async Task FollowOrderAsync(
        TenantDbContext db,
        Guid orderId,
        OrderStatus status,
        DeliveryActor actor,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (status is not (OrderStatus.OnTheWay or OrderStatus.Delivered or OrderStatus.Cancelled or OrderStatus.Failed))
            return;

        var delivery = await OpenAsync(db, orderId, ct).ConfigureAwait(false);
        switch (status)
        {
            case OrderStatus.OnTheWay when delivery?.Status == DeliveryStatus.Assigned:
                await DepartAsync(db, delivery, actor, nowUtc, ct).ConfigureAwait(false);
                break;

            case OrderStatus.Delivered when delivery is not null:
                await DeliverAsync(db, delivery, recipient: null, actor, nowUtc, nowUtc, ct).ConfigureAwait(false);
                break;

            case OrderStatus.Cancelled or OrderStatus.Failed:
                // A cancellation wins over a delivery that was already recorded, as it does on the order (WAS-319).
                delivery ??= await db.Deliveries
                    .AsNoTracking()
                    .FirstOrDefaultAsync(d => d.OrderId == orderId && d.Status == DeliveryStatus.Delivered, ct)
                    .ConfigureAwait(false);
                if (delivery is not null)
                    await CancelAsync(db, delivery, actor, nowUtc, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Assigned → OnTheWay, in the courier's open trip or a new one.</summary>
    internal static async Task DepartAsync(TenantDbContext db, Delivery delivery, DeliveryActor actor, DateTime nowUtc, CancellationToken ct)
    {
        await LockCourierAsync(db, delivery.CourierId, nowUtc, ct).ConfigureAwait(false);

        var tripId = await db.DeliveryTrips
            .Where(t => t.CourierId == delivery.CourierId && t.EndedAt == null)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (tripId is null)
        {
            var trip = new DeliveryTrip { CourierId = delivery.CourierId, StartedAt = nowUtc, CreatedAt = nowUtc, UpdatedAt = nowUtc };
            await InsertAsync(db, trip, ct).ConfigureAwait(false);
            tripId = trip.Id;
        }

        DateTime? departedAt = ReportedAt(actor, nowUtc);
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DeliveryStatus.OnTheWay)
                .SetProperty(d => d.TripId, tripId)
                .SetProperty(d => d.DepartedAt, departedAt)
                .SetProperty(d => d.PlatformRefusedAt, (DateTime?)null)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, DeliveryEventKind.Departed, actor, nowUtc, ct).ConfigureAwait(false);
    }

    /// <summary>Assigned or OnTheWay → Delivered.</summary>
    /// <param name="atUtc">When it happened: earlier than <paramref name="nowUtc"/> for what a courier's phone reported (WAS-428).</param>
    internal static async Task DeliverAsync(
        TenantDbContext db, Delivery delivery, DeliveryRecipient? recipient, DeliveryActor actor, DateTime atUtc, DateTime nowUtc, CancellationToken ct)
    {
        await LockCourierAsync(db, delivery.CourierId, nowUtc, ct).ConfigureAwait(false);
        DateTime? deliveredAt = ReportedAt(actor, atUtc);
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DeliveryStatus.Delivered)
                .SetProperty(d => d.DeliveredAt, deliveredAt)
                .SetProperty(d => d.Recipient, recipient)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, DeliveryEventKind.Delivered, actor, atUtc, ct).ConfigureAwait(false);
        await EndTripWithoutPackagesAsync(db, delivery.TripId, nowUtc, ct).ConfigureAwait(false);
    }

    /// <summary>OnTheWay → Undelivered.</summary>
    /// <inheritdoc cref="DeliverAsync" path="/param"/>
    internal static async Task BringBackAsync(
        TenantDbContext db, Delivery delivery, UndeliveredReason reason, DeliveryActor actor, DateTime atUtc, DateTime nowUtc, CancellationToken ct)
    {
        await LockCourierAsync(db, delivery.CourierId, nowUtc, ct).ConfigureAwait(false);
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DeliveryStatus.Undelivered)
                .SetProperty(d => d.UndeliveredAt, (DateTime?)atUtc)
                .SetProperty(d => d.UndeliveredReason, (UndeliveredReason?)reason)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, DeliveryEventKind.Undelivered, actor, atUtc, ct).ConfigureAwait(false);
        await EndTripWithoutPackagesAsync(db, delivery.TripId, nowUtc, ct).ConfigureAwait(false);
    }

    /// <summary>Assigned → Withdrawn, or Refused when there is a <paramref name="refusal"/>.</summary>
    internal static async Task GiveUpAssignmentAsync(
        TenantDbContext db, Delivery delivery, DeliveryRefusalReason? refusal, DeliveryActor actor, DateTime nowUtc, CancellationToken ct)
    {
        var status = refusal is null ? DeliveryStatus.Withdrawn : DeliveryStatus.Refused;
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.RefusalReason, refusal)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, refusal is null ? DeliveryEventKind.Withdrawn : DeliveryEventKind.Refused, actor, nowUtc, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The platform certainly refused the departure of an assigned package; it stays assigned.</summary>
    internal static async Task RecordRefusedDepartureAsync(TenantDbContext db, Delivery delivery, DateTime nowUtc, CancellationToken ct)
    {
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.PlatformRefusedAt, (DateTime?)nowUtc)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, DeliveryEventKind.DepartureRefusedByPlatform, DeliveryActor.Platform, nowUtc, ct).ConfigureAwait(false);
    }

    private static async Task CancelAsync(TenantDbContext db, Delivery delivery, DeliveryActor actor, DateTime nowUtc, CancellationToken ct)
    {
        await LockCourierAsync(db, delivery.CourierId, nowUtc, ct).ConfigureAwait(false);
        Changed(await Still(db, delivery)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DeliveryStatus.Cancelled)
                .SetProperty(d => d.DeliveredAt, (DateTime?)null)
                .SetProperty(d => d.Recipient, (DeliveryRecipient?)null)
                .SetProperty(d => d.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false));
        await AddEventAsync(db, delivery.Id, DeliveryEventKind.Cancelled, actor, nowUtc, ct).ConfigureAwait(false);
        await EndTripWithoutPackagesAsync(db, delivery.TripId, nowUtc, ct).ConfigureAwait(false);
    }

    /// <summary>Adds a delivery event in the caller's transaction.</summary>
    internal static Task AddEventAsync(
        TenantDbContext db, Guid deliveryId, DeliveryEventKind kind, DeliveryActor actor, DateTime atUtc, CancellationToken ct) =>
        InsertAsync(
            db,
            new DeliveryEvent { DeliveryId = deliveryId, Kind = kind, ActorKind = actor.Kind, ActorId = actor.Id, OccurredAt = atUtc },
            ct);

    /// <summary>
    /// Inserts one row and leaves the context as it was: order synchronization uses one context for many orders, so a row
    /// whose transaction rolls back must not stay tracked and be written with the next order.
    /// </summary>
    internal static async Task InsertAsync(TenantDbContext db, object entity, CancellationToken ct)
    {
        RequireTransaction(db);
        var entry = db.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>Locks the courier's row until the transaction ends. False when there is no such courier, or a removed one.</summary>
    internal static async Task<bool> LockWorkingCourierAsync(TenantDbContext db, Guid courierId, DateTime nowUtc, CancellationToken ct)
    {
        RequireTransaction(db);
        return await db.Couriers
            .Where(c => c.Id == courierId && c.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false) > 0;
    }

    private static async Task LockCourierAsync(TenantDbContext db, Guid courierId, DateTime nowUtc, CancellationToken ct)
    {
        RequireTransaction(db);
        await db.Couriers
            .Where(c => c.Id == courierId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Under the courier's lock, so of two packages that end together the later one sees that none is left. The trip ends
    /// with the package that ended last, which is not always the one recorded last: a phone without internet reports late.
    /// </summary>
    private static async Task EndTripWithoutPackagesAsync(TenantDbContext db, Guid? tripId, DateTime nowUtc, CancellationToken ct)
    {
        if (tripId is not { } id)
            return;

        // A package that the platform or Wasla ended has no time of its own; its last change is when that was recorded.
        var packages = await OfTrip(db, id)
            .Select(d => new { d.Status, EndedAt = d.DeliveredAt ?? d.UndeliveredAt ?? d.UpdatedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (packages.Any(p => p.Status == DeliveryStatus.OnTheWay))
            return;

        DateTime? endedAt = packages.Max(p => p.EndedAt);
        await db.DeliveryTrips
            .Where(t => t.Id == id && t.EndedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.EndedAt, endedAt)
                .SetProperty(t => t.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The trip's deliveries, read through the trip's own index keys and nothing else. The transaction holds this courier's
    /// lock, and with it every row of the trip, so the read waits for nobody. Left to choose, SQL Server scans a small table,
    /// which waits for the delivery another courier is just finishing; without row versioning two couriers who finished at the
    /// same moment waited for each other (WAS-428).
    /// </summary>
    private static IQueryable<Delivery> OfTrip(TenantDbContext db, Guid tripId) =>
        db.Database.IsSqlServer()
            ? db.Deliveries.FromSql(
                $"SELECT * FROM [Deliveries] WITH (FORCESEEK([IX_Deliveries_TripId]([TripId]))) WHERE [TripId] = {tripId}")
            : db.Deliveries.Where(d => d.TripId == tripId);

    private static IQueryable<Delivery> Still(TenantDbContext db, Delivery delivery)
    {
        RequireTransaction(db);
        return db.Deliveries.Where(d => d.Id == delivery.Id && d.Status == delivery.Status);
    }

    /// <summary>A step a person reported has a time; the platform's and Wasla's own do not say when it happened.</summary>
    private static DateTime? ReportedAt(DeliveryActor actor, DateTime atUtc) =>
        actor.Kind is DeliveryActorKind.Restaurant or DeliveryActorKind.Courier ? atUtc : null;

    private static void Changed(int rows)
    {
        if (rows != 1)
            throw new InvalidOperationException("A delivery changed although its order's row was locked.");
    }

    private static void RequireTransaction(TenantDbContext db)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Delivery records are written only inside the transaction that locked the order's row.");
    }
}
