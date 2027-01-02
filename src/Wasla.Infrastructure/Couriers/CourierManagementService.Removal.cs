using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Couriers;

internal sealed partial class CourierManagementService
{
    private const int DeadlockVictim = 1205;

    /// <summary>How often a removal that meets a running step of one of the courier's orders is tried, and the wait between.</summary>
    private const int RemovalAttempts = 10;
    private static readonly TimeSpan RemovalWait = TimeSpan.FromMilliseconds(300);

    public async Task<CourierRemoval> RemoveAsync(Guid tenantId, Guid courierId, Guid userId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return new CourierRemoval(CourierOutcome.ModuleClosed);
        if (await WorkingNameAsync(tenantId, courierId, ct).ConfigureAwait(false) is null)
            return new CourierRemoval(CourierOutcome.NotFound);

        // First and on its own: a lost phone must not keep its access because an order is busy.
        await EndAccessAsync(tenantId, courierId, ct).ConfigureAwait(false);

        for (var attempt = 1; attempt <= RemovalAttempts; attempt++)
        {
            if (await TryRemoveAsync(tenantId, courierId, DeliveryActor.Restaurant(userId), ct).ConfigureAwait(false) is { } removal)
            {
                // A code made while the removal ran connects nobody (the courier is removed); it only must not stay behind.
                if (removal.Outcome == CourierOutcome.Done)
                    await EndAccessAsync(tenantId, courierId, CancellationToken.None).ConfigureAwait(false);
                return removal;
            }

            if (attempt < RemovalAttempts)
                await Task.Delay(RemovalWait, time, ct).ConfigureAwait(false);
        }

        return new CourierRemoval(CourierOutcome.Busy);
    }

    /// <summary>
    /// One attempt; null when it has to be repeated: a step of one of the orders is running, or the courier's packages
    /// changed before the courier was locked. It takes the claim of every order the courier holds, then in one transaction
    /// locks the orders (by id, so two transactions never wait for each other), then the courier, whose lock stops new
    /// assignments, and only then the deliveries: the order written in <see cref="Courier"/>.
    /// </summary>
    private async Task<CourierRemoval?> TryRemoveAsync(Guid tenantId, Guid courierId, DeliveryActor actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var orderIds = (await OpenDeliveries(db, courierId).Select(d => d.OrderId).ToListAsync(ct).ConfigureAwait(false)).Order().ToList();

        var claims = new List<TenantApplicationLock>();
        try
        {
            foreach (var orderId in orderIds)
            {
                if (await OrderActionLock.TryAcquireAsync(db, orderId, ct).ConfigureAwait(false) is not { } claim)
                    return null;
                claims.Add(claim);
            }

            return await RemoveWithPackagesAsync(tenantId, db, courierId, orderIds, actor, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDeadlockVictim(ex))
        {
            logger.LogWarning("Removing a courier was rolled back as a deadlock victim. TenantId={TenantId} CourierId={CourierId}", tenantId, courierId);
            return null;
        }
        finally
        {
            foreach (var claim in claims)
                await claim.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<CourierRemoval?> RemoveWithPackagesAsync(
        Guid tenantId, TenantDbContext db, Guid courierId, IReadOnlyList<Guid> orderIds, DeliveryActor actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var orders = new Dictionary<Guid, Order>();
        foreach (var orderId in orderIds)
        {
            if (await DeliveryRecords.LockOrderAsync(db, orderId, ct).ConfigureAwait(false) is { } order)
                orders.Add(orderId, order);
        }

        var nowUtc = Now();
        if (!await DeliveryRecords.LockWorkingCourierAsync(db, courierId, nowUtc, ct).ConfigureAwait(false))
            return new CourierRemoval(CourierOutcome.NotFound);

        var held = await OpenDeliveries(db, courierId).ToListAsync(ct).ConfigureAwait(false);
        if (held.Any(d => !orders.ContainsKey(d.OrderId)))
            return null;

        int returned = 0, onTheWay = 0;
        foreach (var delivery in held)
        {
            if (await ReturnPackageAsync(db, orders[delivery.OrderId], delivery, actor, nowUtc, ct).ConfigureAwait(false))
                onTheWay++;
            else
                returned++;
        }

        await db.Couriers
            .Where(c => c.Id == courierId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.RemovedAt, (DateTime?)nowUtc)
                .SetProperty(c => c.PhoneNumber, (string?)null)
                .SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);

        foreach (var order in orders.Values)
            await TenantChangePublisher.PublishAsync(notifier, tenantId, new OrderChanged(order.Id, order.ChangeVersion), logger).ConfigureAwait(false);
        logger.LogInformation(
            "Courier removed. TenantId={TenantId} CourierId={CourierId} ReturnedPackages={ReturnedPackages} PackagesOnTheWay={PackagesOnTheWay}",
            tenantId, courierId, returned, onTheWay);
        return new CourierRemoval(CourierOutcome.Done, returned, onTheWay);
    }

    /// <summary>
    /// Gives one open delivery back to the restaurant. True when its package had left: it is then undelivered, which keeps
    /// the order as it stands, stops its closing on its own and lets it be given again without a second report to the
    /// platform.
    /// </summary>
    private static async Task<bool> ReturnPackageAsync(
        TenantDbContext db, Order order, Delivery delivery, DeliveryActor actor, DateTime nowUtc, CancellationToken ct)
    {
        if (delivery.Status == DeliveryStatus.Assigned)
        {
            // Still at the restaurant, unless its departure was sent to the platform and the result was never recorded: then
            // the platform may have it, and it counts as gone (WAS-373). Nobody reported that it left, so it gets no time.
            var left = DeliveryRecords.LeftUnanswered(order)
                       && await DeliveryRecords.CameBackAsync(db, order.Id, ct).ConfigureAwait(false) is null;
            if (!left)
            {
                await DeliveryRecords.GiveUpAssignmentAsync(db, delivery, refusal: null, actor, nowUtc, ct).ConfigureAwait(false);
                return false;
            }

            await DeliveryRecords.DepartAsync(db, delivery, DeliveryActor.System, nowUtc, ct).ConfigureAwait(false);
            delivery = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == delivery.Id, ct).ConfigureAwait(false);
        }

        await DeliveryRecords.BringBackAsync(db, delivery, UndeliveredReason.CourierRemoved, actor, nowUtc, nowUtc, ct).ConfigureAwait(false);
        return true;
    }

    private static IQueryable<Delivery> OpenDeliveries(TenantDbContext db, Guid courierId) =>
        db.Deliveries.AsNoTracking()
            .Where(d => d.CourierId == courierId && (d.Status == DeliveryStatus.Assigned || d.Status == DeliveryStatus.OnTheWay));

    private static bool IsDeadlockVictim(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
                return sql.Number == DeadlockVictim;
        }

        return false;
    }
}
