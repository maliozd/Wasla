using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary><see cref="IDeliveryReader"/>, from the tenant's own database and a fixed number of statements a read.</summary>
internal sealed class DeliveryReader(ICourierModuleGate module, ITenantDbContextFactory dbFactory, ILogger<DeliveryReader> logger) : IDeliveryReader
{
    /// <summary>More than a restaurant has open at once. Orders a courier has had come first, then the newest.</summary>
    internal const int MaxOrders = 200;

    /// <summary>The notice above the Orders list never grows without end.</summary>
    internal const int MaxUndelivered = 20;

    private static readonly OrderStatus[] OpenStatuses = [OrderStatus.Preparing, OrderStatus.ReadyForPickup, OrderStatus.OnTheWay];

    public async Task<DeliveryBoard?> GetBoardAsync(Guid tenantId, CancellationToken ct)
    {
        return await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false)
            ? await ReadAsync(tenantId, ReadBoardAsync, ct).ConfigureAwait(false)
            : null;
    }

    private static async Task<DeliveryBoard> ReadBoardAsync(TenantDbContext db, CancellationToken ct)
    {
        var facts = await db.Orders.AsNoTracking()
            .Where(o => o.FulfillmentMode == OrderFulfillmentMode.RestaurantCourier
                        && OpenStatuses.Contains(o.InternalStatus)
                        && (o.InternalStatus != OrderStatus.OnTheWay || db.Deliveries.Any(d => d.OrderId == o.Id)))
            .OrderByDescending(o => db.Deliveries.Any(d => d.OrderId == o.Id))
            .ThenByDescending(o => o.OrderedAt)
            .Take(MaxOrders)
            .Select(OrderFacts.From)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The rounds that are open, with the packages already handed over: their orders have left the list above.
        var stops = await (
                from delivery in db.Deliveries.AsNoTracking()
                where delivery.Status == DeliveryStatus.Assigned
                      || delivery.Status == DeliveryStatus.OnTheWay
                      || (delivery.Status == DeliveryStatus.Delivered && db.DeliveryTrips.Any(t => t.Id == delivery.TripId && t.EndedAt == null))
                join order in db.Orders.AsNoTracking() on delivery.OrderId equals order.Id
                orderby delivery.DepartedAt, delivery.AssignedAt, delivery.Id
                select new
                {
                    delivery.Id,
                    delivery.CourierId,
                    delivery.Status,
                    delivery.PlatformRefusedAt,
                    order.InternalStatus,
                    order.ProviderCallTarget,
                    OrderId = order.Id,
                    order.WaslaOrderNumber,
                    order.ExternalOrderCode,
                    order.Platform,
                    order.CustomerAddress,
                    order.CustomerAddressStreet,
                    order.CustomerAddressHouseNumber,
                    order.CustomerAddressArea,
                    // Decides whether an unanswered departure is this delivery's or an earlier one's.
                    LeftBefore = db.Deliveries.Any(d => d.OrderId == order.Id && d.Status == DeliveryStatus.Undelivered)
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var couriers = await db.Couriers.AsNoTracking()
            .Where(c => c.RemovedAt == null)
            .OrderBy(c => c.Name).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var orderIds = facts.Select(o => o.Id).ToList();
        var deliveries = (await RecordsAsync(db, d => orderIds.Contains(d.OrderId), ct).ConfigureAwait(false)).ToLookup(d => d.OrderId);
        var orders = await WithoutReportsInTheQueueAsync(
            db,
            facts
                .Where(o => OrderDeliveryPolicy.RestaurantReportsCourierSteps(o.Platform, OrderFulfillmentMode.RestaurantCourier))
                .OrderBy(o => o.OrderedAt).ThenBy(o => o.Id)
                .Select(o => ToOrder(o, deliveries[o.Id].OrderBy(d => d.Attempt).ToList()))
                .ToList(),
            ct).ConfigureAwait(false);
        // Left with nobody Wasla knows, and the platform did not answer: not ready any more, as for DeliveryService.
        var gone = facts.Where(o => HasLeft(o.InternalStatus, o.ProviderCallTarget)).Select(o => o.Id).ToHashSet();
        var stopsOf = stops.ToLookup(s => s.CourierId, s => new DeliveryStop(
            s.Id,
            s.OrderId,
            Code(s.WaslaOrderNumber, s.ExternalOrderCode),
            s.Platform,
            AddressLine(s.CustomerAddress, s.CustomerAddressStreet, s.CustomerAddressHouseNumber, s.CustomerAddressArea),
            Trimmed(s.CustomerAddressHouseNumber),
            s.Status,
            s.PlatformRefusedAt is not null,
            CanWithdraw(s.Status, s.InternalStatus, s.ProviderCallTarget, s.LeftBefore)));

        return new DeliveryBoard(
            orders.Where(o => o.Status == OrderStatus.ReadyForPickup && !IsOpen(o.Last) && !gone.Contains(o.Id)).ToList(),
            orders.Where(o => o.Status == OrderStatus.Preparing).ToList(),
            orders.Where(o => o.Undelivered is not null && !IsOpen(o.Last)).ToList(),
            orders.Where(o => o.Gap != PlatformGap.None).ToList(),
            couriers.Select(c =>
            {
                var all = stopsOf[c.Id].ToList();
                var waiting = all.Where(s => s.Status == DeliveryStatus.Assigned).ToList();
                var round = all.Where(s => s.Status != DeliveryStatus.Assigned).ToList();
                var isOut = round.Any(s => s.Status == DeliveryStatus.OnTheWay);
                return new DeliveryCourier(c.Id, c.Name, isOut, isOut ? [.. round, .. waiting] : waiting, waiting);
            }).ToList());
    }

    public Task<OrderDeliveries?> GetForOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        ReadAsync(tenantId, (db, token) => ReadForOrderAsync(db, tenantId, orderId, token), ct);

    private async Task<OrderDeliveries?> ReadForOrderAsync(TenantDbContext db, Guid tenantId, Guid orderId, CancellationToken ct)
    {
        // For a restaurant that never had couriers this is the only read, and it finds nothing.
        var deliveries = (await RecordsAsync(db, d => d.OrderId == orderId, ct).ConfigureAwait(false)).OrderBy(d => d.Attempt).ToList();
        if (deliveries.Count == 0)
            return null;

        var facts = await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(OrderFacts.From).SingleAsync(ct).ConfigureAwait(false);
        var order = (await WithoutReportsInTheQueueAsync(db, [ToOrder(facts, deliveries)], ct).ConfigureAwait(false))[0];
        var current = deliveries[^1];
        var waitsForDecision = order.Undelivered is not null && !IsOpen(current);
        var open = await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false);
        if (!open && !waitsForDecision)
            return null;

        var history = await (
                from change in db.DeliveryEvents.AsNoTracking()
                join delivery in db.Deliveries.AsNoTracking() on change.DeliveryId equals delivery.Id
                join courier in db.Couriers.AsNoTracking() on delivery.CourierId equals courier.Id
                where delivery.OrderId == orderId
                orderby change.Id
                select new DeliveryHistoryEntry(change.Kind, change.OccurredAt, courier.Name))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new OrderDeliveries(
            open,
            current,
            order.Undelivered,
            order.Gap,
            history,
            CanGive: open && waitsForDecision,
            CanClose: waitsForDecision,
            CanWithdraw: open && CanWithdraw(current.Status, facts.InternalStatus, facts.ProviderCallTarget, order.Undelivered is not null),
            CanLeaveAgain: open && current.Status == DeliveryStatus.Assigned && HasLeft(facts.InternalStatus, facts.ProviderCallTarget),
            CanReportUndelivered: open && current.Status == DeliveryStatus.OnTheWay);
    }

    public async Task<IReadOnlyList<UndeliveredOrder>> GetUndeliveredAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            return await ReadAsync(tenantId, ReadUndeliveredAsync, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning("Undelivered orders could not be read ({ExceptionType}). TenantId={TenantId}", ex.GetType().Name, tenantId);
            return [];
        }
    }

    private static async Task<IReadOnlyList<UndeliveredOrder>> ReadUndeliveredAsync(TenantDbContext db, CancellationToken ct)
    {
        var rows = await (
                from delivery in db.Deliveries.AsNoTracking()
                join order in db.Orders.AsNoTracking() on delivery.OrderId equals order.Id
                where delivery.Status == DeliveryStatus.Undelivered
                      && (order.InternalStatus == OrderStatus.OnTheWay
                          || (order.InternalStatus == OrderStatus.ReadyForPickup && order.ProviderCallTarget == OrderStatus.OnTheWay))
                      // Refused and withdrawn assignments since then change nothing (DeliveryRecords.CameBackAsync).
                      && !db.Deliveries.Any(later =>
                          later.OrderId == delivery.OrderId
                          && later.Attempt > delivery.Attempt
                          && later.Status != DeliveryStatus.Refused
                          && later.Status != DeliveryStatus.Withdrawn)
                orderby delivery.UndeliveredAt, delivery.Id
                select new { order.Id, order.WaslaOrderNumber, order.ExternalOrderCode, order.Platform, delivery.UndeliveredAt, delivery.UpdatedAt })
            .Take(MaxUndelivered)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.Select(r => new UndeliveredOrder(r.Id, Code(r.WaslaOrderNumber, r.ExternalOrderCode), r.Platform, r.UndeliveredAt ?? r.UpdatedAt)).ToList();
    }

    private Task<T> ReadAsync<T>(Guid tenantId, Func<TenantDbContext, CancellationToken, Task<T>> read, CancellationToken ct) =>
        DeliveryReads.RunAsync(dbFactory, tenantId, read, ct);

    public async Task<IReadOnlyDictionary<Guid, string>> GetOrderCodesAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return (await db.Orders.AsNoTracking()
                .Where(o => orderIds.Contains(o.Id))
                .Select(o => new { o.Id, o.WaslaOrderNumber, o.ExternalOrderCode })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(o => o.Id, o => Code(o.WaslaOrderNumber, o.ExternalOrderCode));
    }

    private static Task<List<DeliveryRecord>> RecordsAsync(TenantDbContext db, Expression<Func<Delivery, bool>> which, CancellationToken ct) =>
        (from delivery in db.Deliveries.AsNoTracking().Where(which)
         join courier in db.Couriers.AsNoTracking() on delivery.CourierId equals courier.Id
         select new DeliveryRecord(
             delivery.Id, delivery.OrderId, delivery.CourierId, courier.Name, delivery.Attempt, delivery.Status, delivery.PlatformRefusedAt,
             delivery.DepartedAt, delivery.DeliveredAt, delivery.Recipient, delivery.UndeliveredAt, delivery.UndeliveredReason, delivery.RefusalReason))
        .ToListAsync(ct);

    /// <param name="deliveries">All of the order's, the latest last.</param>
    private static DeliveryOrder ToOrder(OrderFacts order, IReadOnlyList<DeliveryRecord> deliveries)
    {
        var last = deliveries.Count == 0 ? null : deliveries[^1];
        var left = HasLeft(order.InternalStatus, order.ProviderCallTarget);
        // The rule of DeliveryRecords.CameBackAsync, which decides the steps.
        var lastThatLeft = deliveries.LastOrDefault(d => d.Status is DeliveryStatus.OnTheWay or DeliveryStatus.Delivered or DeliveryStatus.Undelivered);
        var undelivered = left && lastThatLeft?.Status == DeliveryStatus.Undelivered ? lastThatLeft : null;
        var gap = lastThatLeft?.Status switch
        {
            DeliveryStatus.OnTheWay when order.InternalStatus == OrderStatus.ReadyForPickup && left => PlatformGap.DepartureUnanswered,
            DeliveryStatus.Delivered when order.InternalStatus == OrderStatus.ReadyForPickup && left => PlatformGap.DeliveryUnanswered,
            DeliveryStatus.Delivered when order.InternalStatus == OrderStatus.OnTheWay =>
                order.ProviderCallTarget == OrderStatus.Delivered ? PlatformGap.DeliveryUnanswered : PlatformGap.DeliveryNotTaken,
            _ => PlatformGap.None
        };
        return new DeliveryOrder(
            order.Id,
            Code(order.WaslaOrderNumber, order.ExternalOrderCode),
            order.Platform,
            order.InternalStatus,
            order.OrderedAt,
            AddressLine(order.CustomerAddress, order.Street, order.HouseNumber, order.Area),
            Trimmed(order.CustomerPhone),
            Trimmed(order.CustomerCallCode),
            order.PaymentMethod,
            order.PaymentStatus,
            order.MealCardBrand,
            order.MealCardForm,
            CashHandover.For(order.PaymentMethod, order.PaymentStatus, order.CashGiven, order.TotalIsUnknown ? null : order.TotalAmount),
            last,
            undelivered,
            gap);
    }

    /// <summary>
    /// A courier's report is in the delivery before its platform is asked (WAS-428), and on a slow platform it waits behind
    /// others. Until a first try has failed nobody refused it, so the order shows no <see cref="PlatformGap.DeliveryNotTaken"/>.
    /// </summary>
    private static async Task<IReadOnlyList<DeliveryOrder>> WithoutReportsInTheQueueAsync(
        TenantDbContext db, IReadOnlyList<DeliveryOrder> orders, CancellationToken ct)
    {
        var notTaken = orders.Where(o => o.Gap == PlatformGap.DeliveryNotTaken).Select(o => o.Id).ToList();
        if (notTaken.Count == 0)
            return orders;

        var inTheQueue = await (
                from report in db.CourierOperations.AsNoTracking()
                where report.State == CourierOperationState.Recorded && report.DueAt != null && report.FailingSince == null
                join delivery in db.Deliveries.AsNoTracking() on report.DeliveryId equals (Guid?)delivery.Id
                where notTaken.Contains(delivery.OrderId)
                select delivery.OrderId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return inTheQueue.Count == 0
            ? orders
            : orders.Select(o => inTheQueue.Contains(o.Id) ? o with { Gap = PlatformGap.None } : o).ToList();
    }

    private static bool IsOpen(DeliveryRecord? delivery) => delivery?.Status is DeliveryStatus.Assigned or DeliveryStatus.OnTheWay;

    /// <summary><see cref="DeliveryRecords.HasLeft"/> for the two values a list reads.</summary>
    private static bool HasLeft(OrderStatus status, OrderStatus? callTarget) =>
        status == OrderStatus.OnTheWay || (status == OrderStatus.ReadyForPickup && callTarget == OrderStatus.OnTheWay);

    /// <summary>The rule of <see cref="DeliveryService"/>'s withdrawal, so no button is drawn that it refuses.</summary>
    private static bool CanWithdraw(DeliveryStatus delivery, OrderStatus order, OrderStatus? callTarget, bool leftBefore) =>
        delivery == DeliveryStatus.Assigned
        && (leftBefore || order != OrderStatus.ReadyForPickup || callTarget != OrderStatus.OnTheWay);

    private static string Code(int? waslaNumber, string platformCode) => OrderCodeDisplay.For(waslaNumber, platformCode, null).Main;

    private static string AddressLine(string address, string? street, string? houseNumber, string? area)
    {
        if (Trimmed(street) is not { } name)
            return address.Trim();

        var line = Trimmed(houseNumber) is { } number ? $"{name} {number}" : name;
        return Trimmed(area) is { } neighbourhood ? $"{line}, {neighbourhood}" : line;
    }

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private sealed record OrderFacts(
        Guid Id, int? WaslaOrderNumber, string ExternalOrderCode, FoodPlatform Platform, OrderStatus InternalStatus, OrderStatus? ProviderCallTarget,
        DateTime OrderedAt, string CustomerAddress, string? Street, string? HouseNumber, string? Area, string CustomerPhone, string? CustomerCallCode,
        PaymentMethod PaymentMethod, PaymentStatus PaymentStatus, MealCardBrand? MealCardBrand, MealCardForm? MealCardForm,
        decimal? CashGiven, decimal TotalAmount, bool TotalIsUnknown)
    {
        public static readonly Expression<Func<Order, OrderFacts>> From = o => new OrderFacts(
            o.Id, o.WaslaOrderNumber, o.ExternalOrderCode, o.Platform, o.InternalStatus, o.ProviderCallTarget,
            o.OrderedAt, o.CustomerAddress, o.CustomerAddressStreet, o.CustomerAddressHouseNumber, o.CustomerAddressArea, o.CustomerPhone, o.CustomerCallCode,
            o.PaymentMethod, o.PaymentStatus, o.MealCardBrand, o.MealCardForm,
            o.CashGiven, o.TotalAmount, o.ItemRemovalState == OrderItemRemovalState.AmountsUnknown);
    }
}
