using Microsoft.EntityFrameworkCore;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Persistence.Tenant.Configurations;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.Refunds;

namespace Wasla.Infrastructure.Refunds;

/// <param name="OtherStore">Requests that were not kept because they belong to another store of the same seller.</param>
internal readonly record struct OrderRefundRecorded(int New, int Changed, int OtherStore);

/// <summary>
/// Keeps what the platform reports about refund requests (WAS-379): one row per request and one per product piece, changed
/// in place and never deleted. The platform's last word always wins. Unchanged requests write nothing.
/// </summary>
/// <remarks>
/// <para><b>Whose request it is.</b> One seller account can have several stores, each its own Wasla tenant. A request of
/// another store is never kept. One that names no store is kept only when it belongs to an order of this database.</para>
/// <para><b>Whose data it is.</b> The customer's note and photo links are kept only beside an order whose customer data is
/// still there: the 30-day removal (WAS-369) finds them through the order, and a later read must not bring them back.</para>
/// </remarks>
internal sealed class OrderRefundRecorder
{
    /// <summary>How far back an order is looked up by its number, which has no index.</summary>
    internal static readonly TimeSpan RecentOrders = TimeSpan.FromDays(30);

    /// <param name="readAtUtc">When the read began: an older one never takes back what an answer from Wasla has changed since.</param>
    public async Task<OrderRefundRecorded> RecordAsync(
        TenantDbContext db,
        PlatformConnection connection,
        IPlatformRefundClient client,
        IEnumerable<PlatformRefundRequest> reported,
        DateTime nowUtc,
        DateTime readAtUtc,
        CancellationToken ct)
    {
        var otherStore = 0;
        // The same request can come from more than one read of the round; the later one is the newer one.
        var requests = new Dictionary<string, PlatformRefundRequest>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in reported)
        {
            if (request.Id.Length > OrderRefundSchema.IdLength)
                continue;
            if (!string.IsNullOrWhiteSpace(request.StoreId) && !string.IsNullOrWhiteSpace(connection.StoreId) && !ProviderIdentifier.Same(request.StoreId, connection.StoreId))
                otherStore++;
            else
                requests[request.Id] = request;
        }

        if (requests.Count == 0)
            return new OrderRefundRecorded(0, 0, otherStore);

        var ids = requests.Keys.ToList();
        var stored = await db.OrderRefundRequests
            .Include(request => request.Items)
            .Where(request => request.Platform == connection.Platform && ids.Contains(request.ExternalRequestId))
            .ToDictionaryAsync(request => request.ExternalRequestId, StringComparer.OrdinalIgnoreCase, ct)
            .ConfigureAwait(false);
        var orders = await OrdersOfAsync(db, connection.Platform, requests, stored, nowUtc, ct).ConfigureAwait(false);

        var added = 0;
        var kept = new List<(OrderRefundRequest Row, PlatformRefundRequest Request)>(requests.Count);
        foreach (var (id, request) in requests)
        {
            var order = orders.GetValueOrDefault(id);
            if (!stored.TryGetValue(id, out var row))
            {
                if (order is null && !IsWorthKeepingAlone(request))
                    continue;

                row = new OrderRefundRequest { Platform = connection.Platform, ExternalRequestId = id, OpenedAt = request.OpenedAtUtc ?? nowUtc, CreatedAt = nowUtc, UpdatedAt = nowUtc };
                db.OrderRefundRequests.Add(row);
                added++;
            }

            Apply(row, request, order, nowUtc, readAtUtc);
            kept.Add((row, request));
        }

        await NameProductsAsync(db, client, kept, ct).ConfigureAwait(false);

        var changed = db.ChangeTracker.Entries<OrderRefundRequest>().Count(entry => entry.State != EntityState.Added && (entry.State == EntityState.Modified || HasChangedItem(db, entry.Entity)));
        if (added > 0 || changed > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new OrderRefundRecorded(added, changed, otherStore);
    }

    /// <summary>
    /// Without an order there is nothing to open in Wasla, so only a request the restaurant still has to answer is kept, and
    /// only when it says that it is this store's.
    /// </summary>
    private static bool IsWorthKeepingAlone(PlatformRefundRequest request) =>
        !string.IsNullOrWhiteSpace(request.StoreId) && request.Items.Any(item => item.State == PlatformRefundItemState.WaitingForRestaurant);

    private static void Apply(OrderRefundRequest row, PlatformRefundRequest request, RefundedOrder? order, DateTime nowUtc, DateTime readAtUtc)
    {
        row.OrderId = order?.Id ?? row.OrderId;
        row.OrderNumber = Whole(request.OrderNumber, OrderRefundSchema.OrderNumberLength) ?? row.OrderNumber;
        row.OpenedAt = request.OpenedAtUtc ?? row.OpenedAt;
        row.TotalAmount = request.TotalAmount ?? row.TotalAmount;
        row.Settlement = request.Settlement == PlatformRefundSettlement.Unknown ? row.Settlement : request.Settlement.ToOrderRefundSettlement();

        var answerBy = OrderRefundRules.AnswerBy(row.Platform, row.OpenedAt, row.CreatedAt);
        var keepsCustomerData = order is { CustomerDataRemoved: false };
        foreach (var item in request.Items.Where(item => item.Id.Length <= OrderRefundSchema.IdLength))
        {
            var piece = row.Items.FirstOrDefault(i => string.Equals(i.ExternalItemId, item.Id, StringComparison.OrdinalIgnoreCase));
            if (piece is null)
            {
                piece = new OrderRefundItem { ExternalItemId = item.Id, CreatedAt = nowUtc, UpdatedAt = nowUtc };
                row.Items.Add(piece);
            }

            var reported = item.State.ToOrderRefundItemState();
            if (piece.State != OrderRefundItemState.WaitingForRestaurant && OrderRefundRules.MayBeOlderThanTheAnswer(reported, piece.AnswerSentAt, readAtUtc))
                continue;

            piece.State = reported;
            piece.Amount = item.Amount ?? piece.Amount;
            piece.ReasonCode = item.ReasonCode ?? piece.ReasonCode;
            piece.ReasonText = Cut(item.ReasonText, OrderRefundSchema.ReasonTextLength) ?? piece.ReasonText;
            piece.CompletedAt = item.CompletedAtUtc ?? piece.CompletedAt;
            // Not kept from an earlier read: after an objection the platform can take the payment over.
            piece.PaidByRestaurant = item.PaidByRestaurant;
            if (piece is { Answer: { } answer, AnswerState: { } answerState, AnswerSentAt: { } sentAt })
                piece.AnswerState = OrderRefundRules.SettleAnswer(answer, answerState, sentAt, reported, item.CompletedAtUtc, readAtUtc, answerBy);
            piece.CustomerNote = keepsCustomerData ? Cut(item.CustomerNote, OrderRefundSchema.NoteLength) ?? piece.CustomerNote : null;
            piece.CustomerPhotosJson = keepsCustomerData ? OrderItemRemovals.Write(item.PhotoUrls) ?? piece.CustomerPhotosJson : null;
            // A read that names no photo says nothing about the ones an earlier read had.
            piece.HasPhotosWithoutLink = keepsCustomerData && (item.HasPhotosWithoutLink || item.PhotoUrls.Count == 0 && piece.HasPhotosWithoutLink);
        }
    }

    private static bool HasChangedItem(TenantDbContext db, OrderRefundRequest request) =>
        request.Items.Any(item => db.Entry(item).State is EntityState.Added or EntityState.Modified);

    /// <summary>
    /// The order of each request: by its package, by a package the platform replaced (WAS-375), by what an earlier read
    /// found, and last by the order number, when exactly one of the recent orders has it.
    /// </summary>
    private static async Task<Dictionary<string, RefundedOrder>> OrdersOfAsync(
        TenantDbContext db,
        FoodPlatform platform,
        IReadOnlyDictionary<string, PlatformRefundRequest> requests,
        IReadOnlyDictionary<string, OrderRefundRequest> stored,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var packages = requests.Values.Select(request => request.ExternalOrderId).OfType<string>().Distinct().ToList();
        var previous = (await db.OrderPreviousPackages.AsNoTracking()
                .Where(package => package.Platform == platform && packages.Contains(package.ExternalOrderId))
                .Select(package => new { package.ExternalOrderId, package.OrderId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(package => package.ExternalOrderId, package => package.OrderId, StringComparer.OrdinalIgnoreCase);
        var known = previous.Values.Concat(stored.Values.Select(row => row.OrderId).OfType<Guid>()).Distinct().ToList();
        var orders = await db.Orders.AsNoTracking()
            .Where(order => order.Platform == platform && packages.Contains(order.ExternalOrderId) || known.Contains(order.Id))
            .Select(order => new RefundedOrder(order.Id, order.ExternalOrderId, order.ExternalOrderCode, order.CustomerDataRemovedAt != null))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byPackage = orders.DistinctBy(order => order.ExternalOrderId, StringComparer.OrdinalIgnoreCase).ToDictionary(order => order.ExternalOrderId, StringComparer.OrdinalIgnoreCase);
        var byId = orders.ToDictionary(order => order.Id);

        var found = new Dictionary<string, RefundedOrder>(StringComparer.OrdinalIgnoreCase);
        var byNumber = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, request) in requests)
        {
            if (request.ExternalOrderId is { } package
                && (byPackage.TryGetValue(package, out var order) || previous.TryGetValue(package, out var replaced) && byId.TryGetValue(replaced, out order))
                || stored.TryGetValue(id, out var row) && row.OrderId is { } orderId && byId.TryGetValue(orderId, out order))
            {
                found[id] = order;
            }
            else if (request.OrderNumber is { } number)
            {
                (byNumber.TryGetValue(number, out var ids) ? ids : byNumber[number] = []).Add(id);
            }
        }

        if (byNumber.Count == 0)
            return found;

        var numbers = byNumber.Keys.ToList();
        var since = nowUtc - RecentOrders;
        var recent = await db.Orders.AsNoTracking()
            .Where(order => order.OrderedAt > since && order.Platform == platform && numbers.Contains(order.ExternalOrderCode))
            .Select(order => new RefundedOrder(order.Id, order.ExternalOrderId, order.ExternalOrderCode, order.CustomerDataRemovedAt != null))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var same in recent.GroupBy(order => order.OrderNumber, StringComparer.Ordinal).Where(same => same.Count() == 1))
        {
            foreach (var id in byNumber.GetValueOrDefault(same.Key) ?? [])
                found[id] = same.Single();
        }

        return found;
    }

    /// <summary>Names the pieces that have none yet. What the stored order does not name stays without a name.</summary>
    private static async Task NameProductsAsync(
        TenantDbContext db,
        IPlatformRefundClient client,
        IReadOnlyList<(OrderRefundRequest Row, PlatformRefundRequest Request)> kept,
        CancellationToken ct)
    {
        var unnamed = kept.Where(k => k.Row.OrderId is not null && k.Row.Items.Any(item => item.ProductName is null)).ToList();
        if (unnamed.Count == 0)
            return;

        var orderIds = unnamed.Select(k => k.Row.OrderId!.Value).Distinct().ToList();
        var stored = await db.Orders.AsNoTracking()
            .Where(order => orderIds.Contains(order.Id))
            .Select(order => new { order.Id, order.RawPayloadJson })
            .ToDictionaryAsync(order => order.Id, order => client.ProductNames(order.RawPayloadJson), ct)
            .ConfigureAwait(false);
        foreach (var (row, request) in unnamed)
        {
            var names = stored[row.OrderId!.Value];
            foreach (var piece in row.Items.Where(item => item.ProductName is null))
            {
                var lineItemId = request.Items.FirstOrDefault(item => string.Equals(item.Id, piece.ExternalItemId, StringComparison.OrdinalIgnoreCase))?.LineItemId;
                if (lineItemId is not null && names.TryGetValue(lineItemId, out var name))
                    piece.ProductName = Cut(name, OrderRefundSchema.ProductNameLength);
            }
        }
    }

    /// <summary>The value when it fits, never a part of it: a cut number names another order.</summary>
    private static string? Whole(string? value, int length) => value is { Length: > 0 } && value.Length <= length ? value : null;

    private static string? Cut(string? value, int length)
    {
        if (value is null || value.Length <= length)
            return value;

        // Not between the two halves of one character.
        return char.IsHighSurrogate(value[length - 1]) ? value[..(length - 1)] : value[..length];
    }

    private sealed record RefundedOrder(Guid Id, string ExternalOrderId, string OrderNumber, bool CustomerDataRemoved);
}
