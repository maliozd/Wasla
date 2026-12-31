using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Printing;

namespace Wasla.Infrastructure.CustomerData;

/// <summary>What is due in one restaurant's database, counted without changing anything.</summary>
/// <param name="Orders">Ended orders whose customer data is due.</param>
/// <param name="Receipts">Stored receipts of those orders.</param>
/// <param name="Notices">Stored provider notices whose body is due.</param>
/// <param name="OpenOrders">Orders as old as that which never ended and so keep their data.</param>
public sealed record OrderCustomerDataDue(int Orders, int Receipts, int Notices, int OpenOrders);

/// <summary>What one pass over one restaurant's database did.</summary>
/// <param name="Failed">Orders whose data could not be removed; they stay due for the next run.</param>
/// <param name="Finished">False when the pass stopped before it had handled everything that is due.</param>
public sealed record OrderCustomerDataRemoved(int Orders, int Receipts, int Notices, int Failed, bool Finished);

/// <summary>
/// Removes the personal data of the people who ordered from one restaurant's database, once it is due
/// (<see cref="OrderCustomerDataRetention"/>, WAS-369).
/// </summary>
/// <remarks>
/// <para><b>One order, one short transaction.</b> Every statement finds its rows by the order's own key, so it locks that
/// ended order, its items and its receipts, and never a row of an incoming order. A stop or a failure leaves whole orders
/// done and the rest due, so a run can be repeated at any time.</para>
/// <para><b>Receipts are cleaned before and after the order.</b> A receipt is built from the order inside a serializable
/// transaction that reads the order's receipts and then the order. Touching the receipts first takes the same path, so
/// the two never wait for each other; a receipt queued in between was built from the order as it was and is found by the
/// second look, and one built later finds nothing to copy.</para>
/// <para><b>Silent.</b> <c>UpdatedAt</c> and <c>ChangeVersion</c> stay and nothing is announced: no operator did
/// anything, and no screen that follows orders shows one this old. Logs carry ids, counts and exception types only.</para>
/// </remarks>
internal static class OrderCustomerDataRemover
{
    /// <summary>Ids read at once. Each order is still changed on its own.</summary>
    internal const int ReadBatchSize = 100;

    /// <summary>After this many failed orders something is wrong with the database, and the pass stops.</summary>
    internal const int MaxFailures = 20;

    public static async Task<OrderCustomerDataDue> CountAsync(TenantDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var due = db.Orders.AsNoTracking().Where(OrderCustomerDataRetention.DueAt(nowUtc));
        return new OrderCustomerDataDue(
            await due.CountAsync(ct).ConfigureAwait(false),
            await db.PrintJobs.AsNoTracking().CountAsync(j => due.Any(o => o.Id == j.OrderId), ct).ConfigureAwait(false),
            await db.ProviderWebhookEvents.AsNoTracking().CountAsync(OrderCustomerDataRetention.NoticeDueAt(nowUtc), ct).ConfigureAwait(false),
            await db.Orders.AsNoTracking().CountAsync(OrderCustomerDataRetention.OpenPastPeriodAt(nowUtc), ct).ConfigureAwait(false));
    }

    /// <param name="mayContinue">Asked before every order; false ends the pass and leaves the rest due.</param>
    /// <param name="pause">The rest between two batches, which leaves the database to the restaurant's own work.</param>
    public static async Task<OrderCustomerDataRemoved> RemoveDueAsync(
        TenantDbContext db,
        DateTime nowUtc,
        Func<bool> mayContinue,
        TimeSpan pause,
        ILogger logger,
        CancellationToken ct)
    {
        var orders = 0;
        var receipts = 0;
        var failed = new List<Guid>();
        while (true)
        {
            var ids = await db.Orders.AsNoTracking()
                .Where(OrderCustomerDataRetention.DueAt(nowUtc))
                .Where(o => !failed.Contains(o.Id))
                .OrderBy(o => o.OrderedAt)
                .ThenBy(o => o.Id)
                .Select(o => o.Id)
                .Take(ReadBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (ids.Count == 0)
                break;

            foreach (var id in ids)
            {
                if (!mayContinue())
                    return new OrderCustomerDataRemoved(orders, receipts, 0, failed.Count, Finished: false);

                try
                {
                    if (await RemoveAsync(db, id, nowUtc, ct).ConfigureAwait(false) is { } cleaned)
                    {
                        orders++;
                        receipts += cleaned;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failed.Add(id);
                    logger.LogError(
                        "The customer data of an order could not be removed; the next run tries again. OrderId={OrderId} ExceptionType={ExceptionType} SqlErrorNumber={SqlErrorNumber}",
                        id,
                        ex.GetType().Name,
                        SqlErrorNumber(ex));
                    if (failed.Count >= MaxFailures)
                        return new OrderCustomerDataRemoved(orders, receipts, 0, failed.Count, Finished: false);
                }
            }

            await Task.Delay(pause, ct).ConfigureAwait(false);
        }

        // A refund request read at the very moment its order was cleaned.
        await RemoveFromRefundsAsync(db, db.OrderRefundRequests.Where(r => db.Orders.Any(o => o.Id == r.OrderId && o.CustomerDataRemovedAt != null)), ct).ConfigureAwait(false);

        var (notices, noticesFinished) = await EmptyNoticesAsync(db, nowUtc, mayContinue, pause, ct).ConfigureAwait(false);
        return new OrderCustomerDataRemoved(orders, receipts, notices, failed.Count, noticesFinished);
    }

    /// <summary>One order. Returns how many of its receipts were cleaned, or null when the order is no longer due.</summary>
    private static async Task<int?> RemoveAsync(TenantDbContext db, Guid orderId, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var receipts = await RemoveFromReceiptsAsync(db, orderId, ct).ConfigureAwait(false);

        var rows = await db.Orders
            .Where(o => o.Id == orderId)
            .Where(OrderCustomerDataRetention.DueAt(nowUtc))
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.CustomerDataRemovedAt, nowUtc)
                .SetProperty(o => o.CustomerName, string.Empty)
                .SetProperty(o => o.CustomerPhone, string.Empty)
                .SetProperty(o => o.CustomerCallCode, (string?)null)
                .SetProperty(o => o.CustomerAddress, string.Empty)
                .SetProperty(o => o.CustomerAddressDirections, (string?)null)
                .SetProperty(o => o.CustomerAddressStreet, (string?)null)
                .SetProperty(o => o.CustomerAddressHouseNumber, (string?)null)
                .SetProperty(o => o.CustomerAddressBuilding, (string?)null)
                .SetProperty(o => o.CustomerAddressEntrance, (string?)null)
                .SetProperty(o => o.CustomerAddressFloor, (string?)null)
                .SetProperty(o => o.CustomerAddressFlat, (string?)null)
                .SetProperty(o => o.CustomerAddressArea, (string?)null)
                .SetProperty(o => o.CustomerAddressMainArea, (string?)null)
                .SetProperty(o => o.CustomerAddressCity, (string?)null)
                .SetProperty(o => o.CustomerAddressPostcode, (string?)null)
                .SetProperty(o => o.CustomerAddressLatitude, (decimal?)null)
                .SetProperty(o => o.CustomerAddressLongitude, (decimal?)null)
                .SetProperty(o => o.CustomerAddressMapUrl, (string?)null)
                .SetProperty(o => o.CustomerDoorCode, (string?)null)
                .SetProperty(o => o.CustomerNote, (string?)null)
                .SetProperty(o => o.PickupCode, (string?)null)
                .SetProperty(o => o.RawPayloadJson, string.Empty), ct)
            .ConfigureAwait(false);
        if (rows == 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return null;
        }

        receipts += await RemoveFromReceiptsAsync(db, orderId, ct).ConfigureAwait(false);
        await db.OrderItems
            .Where(i => i.OrderId == orderId && i.Notes != null)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Notes, (string?)null), ct)
            .ConfigureAwait(false);
        await RemoveFromRefundsAsync(db, db.OrderRefundRequests.Where(r => r.OrderId == orderId), ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return receipts;
    }

    /// <summary>What the customer wrote and the links of their photos in a refund request (WAS-379). The request stays.</summary>
    private static Task RemoveFromRefundsAsync(TenantDbContext db, IQueryable<OrderRefundRequest> requests, CancellationToken ct) =>
        db.OrderRefundItems
            .Where(i => (i.CustomerNote != null || i.CustomerPhotosJson != null || i.HasPhotosWithoutLink) && requests.Any(r => r.Id == i.RequestId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CustomerNote, (string?)null)
                .SetProperty(i => i.CustomerPhotosJson, (string?)null)
                .SetProperty(i => i.HasPhotosWithoutLink, false), ct);

    private static async Task<int> RemoveFromReceiptsAsync(TenantDbContext db, Guid orderId, CancellationToken ct)
    {
        var jobs = await db.PrintJobs.AsNoTracking()
            .Where(j => j.OrderId == orderId)
            .Select(j => new { j.Id, j.PayloadJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var cleaned = 0;
        foreach (var job in jobs)
        {
            if (ReceiptPayloadCustomerData.Remove(job.PayloadJson) is not { } payload)
                continue;

            cleaned += await db.PrintJobs
                .Where(j => j.Id == job.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.PayloadJson, payload), ct)
                .ConfigureAwait(false);
        }

        return cleaned;
    }

    /// <summary>
    /// Empties the bodies of due notices and keeps the rows: a repeated delivery still finds its event, and an operator's
    /// replay of an emptied one reads the package from the provider like any other event.
    /// </summary>
    private static async Task<(int Emptied, bool Finished)> EmptyNoticesAsync(
        TenantDbContext db,
        DateTime nowUtc,
        Func<bool> mayContinue,
        TimeSpan pause,
        CancellationToken ct)
    {
        var emptied = 0;
        while (true)
        {
            var ids = await db.ProviderWebhookEvents.AsNoTracking()
                .Where(OrderCustomerDataRetention.NoticeDueAt(nowUtc))
                .OrderBy(e => e.ReceivedAt)
                .Select(e => e.Id)
                .Take(ReadBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (ids.Count == 0)
                return (emptied, true);

            foreach (var id in ids)
            {
                if (!mayContinue())
                    return (emptied, false);

                // The rule again: an event queued for a replay since the read keeps its body until it is processed.
                emptied += await db.ProviderWebhookEvents
                    .Where(e => e.Id == id)
                    .Where(OrderCustomerDataRetention.NoticeDueAt(nowUtc))
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.PayloadJson, string.Empty), ct)
                    .ConfigureAwait(false);
            }

            await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    internal static int? SqlErrorNumber(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
                return sql.Number;
        }

        return null;
    }
}
