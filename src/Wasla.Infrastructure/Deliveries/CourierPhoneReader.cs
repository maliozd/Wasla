using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary><see cref="ICourierPhoneReader"/> (WAS-428): a fixed number of statements a read, whatever the courier carries.</summary>
internal sealed class CourierPhoneReader(CentralDbContext central, ITenantDbContextFactory dbFactory, TimeProvider time) : ICourierPhoneReader
{
    public async Task<CourierRestaurant> GetRestaurantAsync(ConnectedCourier courier, CancellationToken ct)
    {
        var restaurant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == courier.TenantId)
            .Select(t => new
            {
                t.Name,
                Phone = central.TenantMemberships.Where(m => m.TenantId == t.Id).Select(m => m.BusinessPhone).FirstOrDefault()
            })
            .SingleAsync(ct)
            .ConfigureAwait(false);

        await using var db = await dbFactory.CreateAsync(courier.TenantId, ct).ConfigureAwait(false);
        var address = await db.OwnChannelSettings.AsNoTracking().Select(s => s.PickupAddress).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new CourierRestaurant(restaurant.Name, Trimmed(restaurant.Phone), Trimmed(address));
    }

    public Task<CourierRound> GetRoundAsync(ConnectedCourier courier, CancellationToken ct) =>
        DeliveryReads.RunAsync(dbFactory, courier.TenantId, async (db, token) =>
        {
            var shownSince = time.GetUtcNow().UtcDateTime - CourierLimits.EndedTripShownFor;
            var trip = await db.DeliveryTrips.AsNoTracking()
                .Where(t => t.CourierId == courier.CourierId)
                .OrderByDescending(t => t.StartedAt)
                .FirstOrDefaultAsync(token)
                .ConfigureAwait(false);
            if (trip?.EndedAt < shownSince)
                trip = null;

            var tripId = trip?.Id;
            var packages = await PackagesAsync(
                db,
                d => d.CourierId == courier.CourierId
                     && (d.Status == DeliveryStatus.Assigned || d.Status == DeliveryStatus.OnTheWay || (tripId != null && d.TripId == tripId)),
                token).ConfigureAwait(false);
            return new CourierRound(
                trip is null ? null : new CourierTrip(trip.Id, trip.StartedAt, trip.EndedAt),
                packages
                    .OrderBy(p => p.Status switch { DeliveryStatus.Assigned => 0, DeliveryStatus.OnTheWay => 1, _ => 2 })
                    .ThenBy(p => p.End?.AtUtc ?? p.DepartedAtUtc ?? p.AssignedAtUtc)
                    .ThenBy(p => p.AssignedAtUtc)
                    .ThenBy(p => p.Id)
                    .ToList());
        }, ct);

    public Task<CarriedPackage?> FindPackageAsync(ConnectedCourier courier, Guid packageId, CancellationToken ct) =>
        DeliveryReads.RunAsync(
            dbFactory,
            courier.TenantId,
            async (db, token) => (await PackagesAsync(db, d => d.Id == packageId && d.CourierId == courier.CourierId, token).ConfigureAwait(false)).SingleOrDefault(),
            ct);

    private static async Task<IReadOnlyList<CarriedPackage>> PackagesAsync(
        TenantDbContext db, Expression<Func<Delivery, bool>> which, CancellationToken ct)
    {
        var rows = await (
                from delivery in db.Deliveries.AsNoTracking().Where(which)
                join order in db.Orders.AsNoTracking() on delivery.OrderId equals order.Id
                select new
                {
                    delivery,
                    order.WaslaOrderNumber,
                    order.ExternalOrderCode,
                    order.ShortOrderCode,
                    order.ExternalOrderId,
                    order.Platform,
                    order.OrderedAt,
                    order.ExpectedDeliveryAt,
                    TotalAmount = order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown ? (decimal?)null : order.TotalAmount,
                    order.PaymentMethod,
                    order.PaymentStatus,
                    order.MealCardBrand,
                    order.MealCardForm,
                    ItemCount = db.OrderItems.Where(i => i.OrderId == order.Id).Sum(i => (int?)i.Quantity) ?? 0,
                    Report = db.CourierOperations.FirstOrDefault(o => o.DeliveryId == delivery.Id && o.State == CourierOperationState.Waiting),
                    Customer = delivery.Status == DeliveryStatus.Assigned || delivery.Status == DeliveryStatus.OnTheWay
                        ? new
                        {
                            order.CustomerName,
                            order.CustomerPhone,
                            order.CustomerCallCode,
                            order.CustomerNote,
                            order.CashGiven,
                            order.CustomerAddress,
                            order.CustomerAddressStreet,
                            order.CustomerAddressHouseNumber,
                            order.CustomerAddressBuilding,
                            order.CustomerAddressEntrance,
                            order.CustomerAddressFloor,
                            order.CustomerAddressFlat,
                            order.CustomerAddressArea,
                            order.CustomerAddressMainArea,
                            order.CustomerAddressCity,
                            order.CustomerAddressPostcode,
                            order.CustomerAddressDirections,
                            order.CustomerDoorCode,
                            order.CustomerAddressLatitude,
                            order.CustomerAddressLongitude
                        }
                        : null
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // How they ended, in a statement of its own: inside the one above the database goes through every event there is. The
        // restaurant's later closing of an undelivered order is not the end of the delivery.
        var ended = rows.Where(r => !IsHeld(r.delivery)).Select(r => r.delivery.Id).ToList();
        var events = ended.Count == 0
            ? []
            : await db.DeliveryEvents.AsNoTracking()
                .Where(e => ended.Contains(e.DeliveryId) && e.Kind != DeliveryEventKind.Closed)
                .Select(e => new { e.DeliveryId, e.Id, e.ActorKind, e.OccurredAt })
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var ends = events.GroupBy(e => e.DeliveryId).ToDictionary(own => own.Key, own => own.MaxBy(e => e.Id)!);

        return rows.Select(r =>
        {
            var delivery = r.delivery;
            var held = IsHeld(delivery);
            var last = ends.GetValueOrDefault(delivery.Id);
            var code = OrderCodeDisplay.For(r.WaslaOrderNumber, r.ExternalOrderCode, r.ShortOrderCode, r.ExternalOrderId);
            return new CarriedPackage(
                delivery.Id,
                delivery.Status,
                code.Main,
                code.PlatformCodes,
                r.Platform,
                r.ItemCount,
                r.OrderedAt,
                r.ExpectedDeliveryAt,
                delivery.AssignedAt,
                delivery.DepartedAt,
                held && delivery.PlatformRefusedAt is not null,
                new CourierPayment(
                    OrderPaymentWordings.IsToCollect(r.PaymentMethod, r.PaymentStatus), r.PaymentMethod, r.TotalAmount, r.MealCardBrand, r.MealCardForm,
                    CashHandover.For(r.PaymentMethod, r.PaymentStatus, r.Customer?.CashGiven, r.TotalAmount)),
                held && r.Report is { } report
                    ? new CourierReport(
                        report.OperationId, report.Kind == CourierOperationKind.Deliver, report.Recipient, report.UndeliveredReason, report.ReportedAt, report.UndoUntil!.Value)
                    : null,
                held
                    ? null
                    : new CarriedPackageEnd(
                        last?.OccurredAt ?? delivery.UpdatedAt, last?.ActorKind ?? DeliveryActorKind.System,
                        delivery.Recipient, delivery.UndeliveredReason, delivery.RefusalReason),
                held && r.Customer is { } customer
                    ? new CourierCustomer(
                        CustomerShortName.For(customer.CustomerName),
                        Trimmed(customer.CustomerPhone),
                        Trimmed(customer.CustomerCallCode),
                        Trimmed(customer.CustomerNote),
                        new CourierAddress(
                            customer.CustomerAddress.Trim(),
                            Trimmed(customer.CustomerAddressStreet),
                            Trimmed(customer.CustomerAddressHouseNumber),
                            Trimmed(customer.CustomerAddressBuilding),
                            Trimmed(customer.CustomerAddressEntrance),
                            Trimmed(customer.CustomerAddressFloor),
                            Trimmed(customer.CustomerAddressFlat),
                            Trimmed(customer.CustomerAddressArea),
                            Trimmed(customer.CustomerAddressMainArea),
                            Trimmed(customer.CustomerAddressCity),
                            Trimmed(customer.CustomerAddressPostcode),
                            Trimmed(customer.CustomerAddressDirections),
                            Trimmed(customer.CustomerDoorCode),
                            customer.CustomerAddressLatitude,
                            customer.CustomerAddressLongitude))
                    : null);
        }).ToList();
    }

    private static bool IsHeld(Delivery delivery) => delivery.Status is DeliveryStatus.Assigned or DeliveryStatus.OnTheWay;

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
