using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Refunds;

namespace Wasla.Infrastructure.Services;

/// <summary>Refund requests for the screens (WAS-379), from the tenant's own database and a few statements a read.</summary>
public sealed class OrderRefundReader(ITenantDbContextFactory tenants, IOptions<OrderRefundOptions> options, TimeProvider time, ILogger<OrderRefundReader> logger) : IOrderRefundReader
{
    /// <summary>More than a restaurant gets in four hours; a screen never lists them without end.</summary>
    internal const int MaxNotices = 20;

    internal const int MaxPerOrder = 10;

    public Task<IReadOnlyList<OrderRefundNotice>?> GetWaitingAsync(Guid tenantId, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<OrderRefundNotice>>(tenantId, async (db, nowUtc) =>
        {
            // A request that can still be answered was opened within the time to answer, whatever its platform.
            var longest = Enum.GetValues<FoodPlatform>().Max(OrderRefundRules.TimeToAnswer) ?? TimeSpan.Zero;
            var since = nowUtc - longest;
            var rows = await (
                    from request in db.OrderRefundRequests.AsNoTracking()
                    where request.OpenedAt > since && request.Items.Any(item => item.State == OrderRefundItemState.WaitingForRestaurant)
                    join order in db.Orders.AsNoTracking() on request.OrderId equals order.Id into matched
                    from order in matched.DefaultIfEmpty()
                    orderby request.OpenedAt, request.Id
                    select new
                    {
                        request.Id,
                        request.OrderId,
                        request.Platform,
                        request.OrderNumber,
                        request.OpenedAt,
                        request.CreatedAt,
                        request.TotalAmount,
                        request.Settlement,
                        Amounts = request.Items.Select(item => item.Amount).ToList(),
                        WaslaOrderNumber = order == null ? null : order.WaslaOrderNumber,
                        Code = order == null ? null : order.ExternalOrderCode
                    })
                .Take(MaxNotices)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return rows
                .Select(row => (Row: row, AnswerBy: OrderRefundRules.AnswerBy(row.Platform, row.OpenedAt, row.CreatedAt)))
                .Where(row => row.AnswerBy > nowUtc)
                .Select(row => new OrderRefundNotice(
                    row.Row.Id,
                    row.Row.OrderId,
                    row.Row.Platform,
                    OrderCodeDisplay.For(row.Row.WaslaOrderNumber, row.Row.Code ?? row.Row.OrderNumber, null).Main,
                    row.Row.Settlement == OrderRefundSettlement.ProductSentAgain ? null : AmountOf(row.Row.TotalAmount, row.Row.Amounts),
                    row.AnswerBy!.Value,
                    row.AnswerBy.Value - OrderRefundRules.RemindBefore))
                .OrderBy(notice => notice.AnswerByUtc)
                .ToList();
        }, ct);

    public Task<IReadOnlyDictionary<Guid, OrderRefundState>?> GetStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct) =>
        orderIds.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<Guid, OrderRefundState>?>(new Dictionary<Guid, OrderRefundState>())
            : ReadAsync<IReadOnlyDictionary<Guid, OrderRefundState>>(tenantId, async (db, nowUtc) =>
            {
                var rows = await db.OrderRefundRequests.AsNoTracking()
                    .Where(request => request.OrderId != null && orderIds.Contains(request.OrderId.Value))
                    .Select(request => new { OrderId = request.OrderId!.Value, request.Platform, request.OpenedAt, request.CreatedAt, Items = request.Items.Select(item => new ItemState(item.State, item.AnswerState)).ToList() })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                return rows
                    .GroupBy(row => row.OrderId)
                    .ToDictionary(
                        order => order.Key,
                        order => order.Min(row => StateOf(row.Items, OrderRefundRules.AnswerBy(row.Platform, row.OpenedAt, row.CreatedAt), nowUtc)));
            }, ct);

    public Task<IReadOnlyList<OrderRefundRequestResult>?> GetForOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        ReadAsync<IReadOnlyList<OrderRefundRequestResult>>(tenantId, async (db, nowUtc) =>
        {
            var requests = await db.OrderRefundRequests.AsNoTracking()
                .Include(request => request.Items)
                .Where(request => request.OrderId == orderId)
                .OrderByDescending(request => request.OpenedAt)
                .Take(MaxPerOrder)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (requests.Count == 0)
                return [];

            var ordered = (await db.OrderItems.AsNoTracking()
                    .Where(item => item.OrderId == orderId)
                    .Select(item => new { item.ProductName, item.Quantity })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .GroupBy(item => item.ProductName, StringComparer.Ordinal)
                .ToDictionary(product => product.Key, product => product.Sum(item => item.Quantity), StringComparer.Ordinal);

            var userIds = requests.SelectMany(request => request.Items).Select(item => item.AnsweredByUserId).OfType<Guid>().Distinct().ToList();
            var users = userIds.Count == 0
                ? []
                : await db.AppUsers.AsNoTracking().Where(user => userIds.Contains(user.Id)).ToDictionaryAsync(user => user.Id, user => user.FullName, ct).ConfigureAwait(false);
            var platforms = options.Value.Enabled
                ? await db.PlatformConnections.AsNoTracking().Where(connection => connection.IsActive).Select(connection => connection.Platform).ToListAsync(ct).ConfigureAwait(false)
                : [];

            return requests.Select(request => ResultOf(request, ordered, users, platforms.Contains(request.Platform), nowUtc)).OrderBy(request => request.State).ToList();
        }, ct);

    private static OrderRefundRequestResult ResultOf(OrderRefundRequest request, Dictionary<string, int> ordered, Dictionary<Guid, string> users, bool isAnswering, DateTime nowUtc)
    {
        var answerBy = OrderRefundRules.AnswerBy(request.Platform, request.OpenedAt, request.CreatedAt);
        var state = StateOf(request.Items.Select(item => new ItemState(item.State, item.AnswerState)).ToList(), answerBy, nowUtc);
        return new OrderRefundRequestResult(
            request.Id,
            request.Platform,
            state,
            Utc(request.OpenedAt),
            answerBy,
            AmountOf(request.TotalAmount, request.Items.Select(item => item.Amount)),
            request.Settlement == OrderRefundSettlement.ProductSentAgain,
            isAnswering && state == OrderRefundState.Waiting && OrderRefundRules.RejectReasons(request.Platform).Count > 0
                && !request.Items.Any(item => item.AnswerState == OrderRefundAnswerState.StoreMoved),
            request.Items
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.ExternalItemId, StringComparer.Ordinal)
                .Select(item => new OrderRefundItemResult(
                    item.Id,
                    item.ProductName,
                    item.ProductName is not null && ordered.TryGetValue(item.ProductName, out var quantity) ? quantity : null,
                    item.State,
                    item.Amount,
                    item.ReasonCode,
                    item.ReasonText,
                    item.CustomerNote,
                    item.CustomerPhotosJson is null ? [] : OrderItemRemovals.Read<string>(item.CustomerPhotosJson),
                    item.HasPhotosWithoutLink,
                    item.CompletedAt is { } completed ? Utc(completed) : null,
                    item.PaidByRestaurant,
                    item is { Answer: { } answer, AnswerState: { } answerState, AnswerSentAt: { } sentAt }
                        ? new OrderRefundItemAnswerResult(answer, answerState, item.AnswerReasonCode, Utc(sentAt), item.AnsweredByUserId is { } user ? users.GetValueOrDefault(user) : null)
                        : null))
                .ToList());
    }

    /// <summary>The platform's total, otherwise the sum of the pieces when every one has an amount.</summary>
    private static decimal? AmountOf(decimal? total, IEnumerable<decimal?> pieces) => total ?? OrderRefundRules.AmountOf(pieces);

    private static OrderRefundState StateOf(IReadOnlyCollection<ItemState> items, DateTime? answerBy, DateTime nowUtc) =>
        OrderRefundRules.StateOf(
            items.Select(item => item.State).ToList(),
            items.Any(item => item is { State: OrderRefundItemState.WaitingForRestaurant, Answer: OrderRefundAnswerState.Unclear }),
            answerBy,
            nowUtc);

    private sealed record ItemState(OrderRefundItemState State, OrderRefundAnswerState? Answer);

    private async Task<T?> ReadAsync<T>(Guid tenantId, Func<TenantDbContext, DateTime, Task<T>> read, CancellationToken ct)
        where T : class
    {
        try
        {
            await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
            return await read(db, time.GetUtcNow().UtcDateTime).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Refund requests could not be read for a screen, which shows without them. TenantId={TenantId} ExceptionType={ExceptionType}", tenantId, ex.GetType().Name);
            return null;
        }
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
