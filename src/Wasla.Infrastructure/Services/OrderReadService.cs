using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Services;

public sealed class OrderReadService : IOrderReadService
{
    private static readonly TimeSpan RecentDeliveredWindow = LiveScreenVisibility.RecentDeliveredWindow;
    private static readonly OrderStatus[] ActiveStatuses = LiveScreenVisibility.ActiveStatuses;

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrderReadService> _logger;
    private readonly bool _reducesYemeksepetiQuantity;

    public OrderReadService(
        ITenantDbContextFactory dbFactory,
        TimeProvider timeProvider,
        ILogger<OrderReadService> logger,
        IOptions<YemeksepetiOptions>? yemeksepeti = null)
    {
        _reducesYemeksepetiQuantity = OrderItemRemovalLines.ReducesQuantity(yemeksepeti);
        _dbFactory = dbFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<OrderListResult> GetListAsync(
        Guid tenantId,
        FoodPlatform? platform,
        OrderStatus? status,
        DateTime? startDateUtc,
        DateTime? endDateUtc,
        string? sortBy,
        string? sortDirection,
        int page,
        int pageSize,
        string? search,
        CancellationToken ct,
        bool includeLineItems = false,
        bool searchCustomerFields = true)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var q = ApplyListFilters(db.Orders.AsNoTracking(), platform, startDateUtc, endDateUtc, search, searchCustomerFields);
        if (status.HasValue) q = q.Where(o => o.InternalStatus == status.Value);

        var safeSortBy = string.IsNullOrWhiteSpace(sortBy) ? OrderListSort.OrderedAt : sortBy.Trim();
        var safeSortDirection = string.Equals(sortDirection, "asc", StringComparison.OrdinalIgnoreCase) ? "asc" : "desc";

        var ascending = safeSortDirection == "asc";

        // WAS-353: a search for a short order code lists the orders that have exactly that code first, whatever the sort:
        // three characters also match parts of numbers, package ids and phones, which would bury them. The orders with
        // exactly that own number come before them, newest first, because a daily number comes back every day (WAS-358).
        IOrderedQueryable<Order>? exactCodeFirst = null;
        if (OrderCodeDisplay.SearchNumber(search) is { } ownNumber)
            exactCodeFirst = q.OrderByDescending(o => o.WaslaOrderNumber == ownNumber ? o.OrderedAt : (DateTime?)null);
        if (ShortOrderCodes.SearchTerm(search) is { } shortCode)
        {
            Expression<Func<Order, bool>> hasShortCode = o => o.ShortOrderCode != null && o.ShortOrderCode.ToUpper() == shortCode;
            exactCodeFirst = exactCodeFirst?.ThenByDescending(hasShortCode) ?? q.OrderByDescending(hasShortCode);
        }

        IOrderedQueryable<Order> SortBy<TKey>(Expression<Func<Order, TKey>> key) => exactCodeFirst is null
            ? ascending ? q.OrderBy(key) : q.OrderByDescending(key)
            : ascending ? exactCodeFirst.ThenBy(key) : exactCodeFirst.ThenByDescending(key);

        var ordered = safeSortBy switch
        {
            "platform" => SortBy(o => o.Platform),
            "status" => SortBy(o => o.InternalStatus),
            "customerName" => SortBy(o => o.CustomerName),
            "totalAmount" => SortBy(o => o.TotalAmount),
            OrderListSort.ReceivedAt => SortBy(o => o.ReceivedAt),
            _ => SortBy(o => o.OrderedAt)
        };

        // Rows that tie on the sorted column (same platform, status, customer, amount or time) need a fixed order,
        // or a row could appear on two pages or on none. Newest order time first, then the unique ID.
        q = ordered.ThenByDescending(o => o.OrderedAt).ThenBy(o => o.Id);

        var total = await q.CountAsync(ct);

        if (_logger.IsEnabled(LogLevel.Debug) && (startDateUtc.HasValue || endDateUtc.HasValue))
        {
            _logger.LogDebug(
                "Orders list UTC filter result: startInclusive={StartUtc} endExclusive={EndExclusiveUtc} totalCount={Count}",
                startDateUtc, endDateUtc, total);
        }

        var pageQuery = q.Skip((page - 1) * pageSize).Take(pageSize);

        // Single SQL projection either way — never 1+N. Line items only when Live Screen asks for them.
        // Items in OrderItemOrdering's order: provider position, stored time, Id.
        List<OrderListResult.Row> items;
        if (includeLineItems)
        {
            items = await pageQuery
                .Select(o => new OrderListResult.Row(
                    o.Id,
                    o.Platform,
                    o.ExternalOrderId,
                    o.ExternalOrderCode,
                    o.CustomerName,
                    o.TotalAmount,
                    o.InternalStatus,
                    o.PlatformStatus,
                    o.CreatedAtPlatform,
                    o.OrderedAt,
                    o.ReceivedAt,
                    o.Items.Count,
                    o.Items.OrderBy(i => i.Sequence).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id).Select(i => i.ProductName).FirstOrDefault(),
                    o.Items
                        .OrderBy(i => i.Sequence).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id)
                        .Select(i => new OrderListResult.LineItem(i.ProductName, i.Quantity, i.Notes))
                        .ToList(),
                    o.AutoApproveState == OrderAutoApproveState.Unconfirmed,
                    o.FulfillmentMode,
                    ShortOrderCodes.ApartFrom(o.ExternalOrderCode, o.ShortOrderCode),
                    o.WaslaOrderNumber,
                    o.IsPreOrder,
                    OrderRequestedTime.For(o.FulfillmentMode, o.ExpectedDeliveryAt, o.CourierPickupAt, o.PickupAt),
                    o.ItemRemovalState == OrderItemRemovalState.AmountsUnknown))
                .ToListAsync(ct);
        }
        else
        {
            items = await pageQuery
                .Select(o => new OrderListResult.Row(
                    o.Id,
                    o.Platform,
                    o.ExternalOrderId,
                    o.ExternalOrderCode,
                    o.CustomerName,
                    o.TotalAmount,
                    o.InternalStatus,
                    o.PlatformStatus,
                    o.CreatedAtPlatform,
                    o.OrderedAt,
                    o.ReceivedAt,
                    o.Items.Count,
                    o.Items.OrderBy(i => i.Sequence).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id).Select(i => i.ProductName).FirstOrDefault(),
                    Array.Empty<OrderListResult.LineItem>(),
                    o.AutoApproveState == OrderAutoApproveState.Unconfirmed,
                    o.FulfillmentMode,
                    ShortOrderCodes.ApartFrom(o.ExternalOrderCode, o.ShortOrderCode),
                    o.WaslaOrderNumber,
                    o.IsPreOrder,
                    OrderRequestedTime.For(o.FulfillmentMode, o.ExpectedDeliveryAt, o.CourierPickupAt, o.PickupAt),
                    o.ItemRemovalState == OrderItemRemovalState.AmountsUnknown))
                .ToListAsync(ct);
        }

        return new OrderListResult
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<IReadOnlyDictionary<OrderStatus, int>> GetStatusCountsAsync(
        Guid tenantId,
        FoodPlatform? platform,
        DateTime? startDateUtc,
        DateTime? endDateUtc,
        string? search,
        CancellationToken ct,
        bool searchCustomerFields = true)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        // One grouped COUNT over the list's own filters, without the status filter; no rows are loaded.
        var counts = await ApplyListFilters(db.Orders.AsNoTracking(), platform, startDateUtc, endDateUtc, search, searchCustomerFields)
            .GroupBy(o => o.InternalStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        return counts.ToDictionary(c => c.Status, c => c.Count);
    }

    /// <summary>
    /// The Orders list's filters other than status, shared by the list and its status counts so the two always agree.
    /// Date filters use the operational order time (WAS-125): the provider's creation time, or the first-import time
    /// when the provider sent none. Without <paramref name="searchCustomerFields"/> the search matches the order codes
    /// (the own number, the platform's number and the short code) only: a customer name hidden by the receipt template (WAS-322) is never searched, nor is the phone.
    /// </summary>
    private static IQueryable<Order> ApplyListFilters(
        IQueryable<Order> q, FoodPlatform? platform, DateTime? startDateUtc, DateTime? endDateUtc, string? search,
        bool searchCustomerFields)
    {
        if (platform.HasValue) q = q.Where(o => o.Platform == platform.Value);
        if (startDateUtc.HasValue) q = q.Where(o => o.OrderedAt >= startDateUtc.Value);
        if (endDateUtc.HasValue) q = q.Where(o => o.OrderedAt < endDateUtc.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            // The short code matches whole and in any letter case (WAS-353), never in part.
            var shortCode = ShortOrderCodes.SearchTerm(search);
            // The own number matches whole too (WAS-358); null finds nothing, as an order without a number must not.
            var ownNumber = OrderCodeDisplay.SearchNumber(search);
            q = searchCustomerFields
                ? q.Where(o =>
                    (ownNumber != null && o.WaslaOrderNumber == ownNumber) ||
                    o.ExternalOrderCode.Contains(term) ||
                    (o.ShortOrderCode != null && o.ShortOrderCode.ToUpper() == shortCode) ||
                    o.ExternalOrderId.Contains(term) ||
                    o.CustomerName.Contains(term) ||
                    (o.CustomerPhone != null && o.CustomerPhone.Contains(term)))
                : q.Where(o =>
                    (ownNumber != null && o.WaslaOrderNumber == ownNumber) ||
                    o.ExternalOrderCode.Contains(term) ||
                    (o.ShortOrderCode != null && o.ShortOrderCode.ToUpper() == shortCode));
        }

        return q;
    }

    public async Task<OrderDetailResult?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var order = await db.Orders.AsNoTracking()
            .IncludeItemsInSequence()
            .FirstOrDefaultAsync(o => o.Id == id, ct);

        if (order is null) return null;

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var totalIsUnknown = order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown;
        var totalRows = totalIsUnknown ? default : OrderTotalRows.For(order);
        var lineAmounts = OrderTotalRows.LineAmounts(order);
        var autoApproveIsOpen = order.AutoApproveState is OrderAutoApproveState.Unconfirmed or OrderAutoApproveState.Calling;
        var canRemoveItems = order.PackageClosedAt is null
            && OrderItemRemovals.IsOffered(order.Platform, order.InternalStatus, order.ItemRemovalState, autoApproveIsOpen);
        var removable = canRemoveItems ? OrderItemRemovalLines.For(order, _reducesYemeksepetiQuantity) : [];
        return new OrderDetailResult
        {
            Id = order.Id,
            Platform = order.Platform,
            ExternalOrderId = order.ExternalOrderId,
            ExternalOrderCode = order.ExternalOrderCode,
            ShortOrderCode = ShortOrderCodes.ApartFrom(order.ExternalOrderCode, order.ShortOrderCode),
            WaslaOrderNumber = order.WaslaOrderNumber,
            CustomerName = order.CustomerName,
            CustomerPhone = order.CustomerPhone,
            CustomerAddress = order.CustomerAddress,
            CustomerAddressDirections = TrimmedOrNull(order.CustomerAddressDirections),
            CustomerCallCode = TrimmedOrNull(order.CustomerCallCode),
            CustomerDoorCode = TrimmedOrNull(order.CustomerDoorCode),
            CustomerNote = string.IsNullOrWhiteSpace(order.CustomerNote) ? null : order.CustomerNote.Trim(),
            CustomerDataRemoved = order.CustomerDataRemovedAt is not null,
            TotalAmount = order.TotalAmount,
            TotalIsUnknown = totalIsUnknown,
            DeliveryFee = order.DeliveryFee,
            ServiceFee = order.ServiceFee,
            DiscountRowAmount = totalRows.Discount,
            VatRowAmount = totalRows.Vat,
            DeliveryFeeOutsideTotal = totalRows.DeliveryFeeOutsideTotal,
            PaymentMethod = order.PaymentMethod,
            PaymentStatus = order.PaymentStatus,
            MealCardBrand = order.MealCardBrand,
            MealCardForm = order.MealCardForm,
            Cash = CashHandover.For(order.PaymentMethod, order.PaymentStatus, order.CashGiven, totalIsUnknown ? null : order.TotalAmount),
            Status = order.InternalStatus,
            PlatformStatus = order.PlatformStatus,
            AutoApproveUnconfirmed = order.AutoApproveState == OrderAutoApproveState.Unconfirmed,
            FulfillmentMode = order.FulfillmentMode,
            PickupCode = order.PickupCode,
            PickupAtUtc = order.PickupAt is null ? null : SpecifyUtc(order.PickupAt.Value),
            IsPreOrder = order.IsPreOrder,
            RequestedTime = OrderRequestedTime.For(order.FulfillmentMode, order.ExpectedDeliveryAt, order.CourierPickupAt, order.PickupAt),
            CourierArrival = OrderCourierArrival.For(
                order.FulfillmentMode, order.InternalStatus, order.CourierArrivalState, order.CourierArrivalEarliestAt, order.CourierArrivalLatestAt,
                _timeProvider.GetUtcNow().UtcDateTime),
            CreatedAtPlatformUtc = order.CreatedAtPlatform,
            PlatformModifiedAtUtc = order.PlatformModifiedAt,
            OrderedAtUtc = order.OrderedAt,
            ReceivedAtUtc = order.ReceivedAt,
            LastChangedAtUtc = order.UpdatedAt,
            AcceptedAtUtc = order.AcceptedAt,
            DeliveredAtUtc = order.DeliveredAt,
            CancelledAtUtc = order.CancelledAt,
            CancellationOrigin = order.CancellationOrigin,
            Items = order.Items.Select((i, line) => new OrderDetailResult.ItemResult(
                i.Id,
                i.ProductName,
                i.Quantity,
                i.UnitPrice,
                i.TotalPrice,
                i.Notes,
                i.Options.Select(o => new OrderDetailResult.OptionResult(o.Id, o.Name, o.Price)).ToList(),
                i.UnavailabilityHandling
            )
            {
                Removable = canRemoveItems ? removable[line] : default,
                Amount = lineAmounts[line]
            }).ToList(),
            RemovedItems = OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson),
            ItemChange = OrderItemChange.For(
                new OrderItemChangeFacts(
                    order.Platform, order.InternalStatus, order.ItemRemovalState, order.ItemRemovalRequestedAt, order.ItemRemovalRequestJson, order.ItemsChangedAt,
                    order.PackageClosedAt, order.PackageStepDue, order.PackageStepTries),
                nowUtc),
            PreviousTotalAmount = order.TotalBeforeItemsChanged is { } before && before != order.TotalAmount ? before : null,
            CanRemoveItems = canRemoveItems,
            RemovalNeedsAcceptance = OrderItemRemovals.HasToBeAcceptedFirst(order.Platform, order.InternalStatus),
            CanSendRemovalAgain = order.PackageClosedAt is null && !autoApproveIsOpen && OrderItemRemovals.CanBeSentAgain(order.Platform, order.InternalStatus, order.ItemRemovalState, order.ItemRemovalRequestedAt, nowUtc),
            CanCancel = OrderCancellations.Refusal(
                order.Platform, order.InternalStatus, order.ItemRemovalState, order.PackageClosedAt, order.ProviderCallTarget) is null,
            ItemsToken = OrderItemRemovals.TokenFor(order.Items.Select(i => (i.ProductName, i.Quantity, i.Options.Select(o => o.Name))))
        };
    }

    private static string? TrimmedOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<LiveScreenSnapshotResult> GetLiveScreenSnapshotAsync(Guid tenantId, CancellationToken ct)
    {
        var serverTimeUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var windowStartUtc = serverTimeUtc - RecentDeliveredWindow;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        // One projection. Delivered rows with a null DeliveredAt are omitted: the current
        // transition writers set that timestamp when they enter Delivered, and this read
        // does not invent a completion time for rows that are already missing it.
        var rows = await db.Orders.AsNoTracking()
            .Where(o =>
                ActiveStatuses.Contains(o.InternalStatus)
                || (o.InternalStatus == OrderStatus.Delivered
                    && o.DeliveredAt != null
                    && o.DeliveredAt >= windowStartUtc
                    && o.DeliveredAt <= serverTimeUtc))
            .OrderBy(o => o.InternalStatus)
            .ThenByDescending(o => o.OrderedAt)
            .ThenBy(o => o.Id)
            .Select(o => new
            {
                o.Id,
                o.ExternalOrderCode,
                o.ShortOrderCode,
                o.WaslaOrderNumber,
                o.Platform,
                o.InternalStatus,
                o.CreatedAtPlatform,
                o.ReceivedAt,
                o.DeliveredAt,
                o.CustomerName,
                o.CustomerAddress,
                o.CustomerAddressDirections,
                o.CustomerNote,
                o.TotalAmount,
                o.ChangeVersion,
                AutoApproveUnconfirmed = o.AutoApproveState == OrderAutoApproveState.Unconfirmed,
                o.FulfillmentMode,
                o.IsPreOrder,
                o.ExpectedDeliveryAt,
                o.CourierPickupAt,
                o.PickupAt,
                o.CourierArrivalState,
                o.CourierArrivalEarliestAt,
                o.CourierArrivalLatestAt,
                o.CustomerDoorCode,
                o.ItemRemovalState,
                o.ItemRemovalRequestedAt,
                o.ItemRemovalRequestJson,
                o.ItemsChangedAt,
                o.PackageClosedAt,
                o.PackageStepDue,
                o.PackageStepTries,
                o.RemovedItemsJson,
                // OrderItemOrdering's order: provider position, stored time, Id; the same for each item's options.
                Items = o.Items
                    .OrderBy(i => i.Sequence).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id)
                    .Select(i => new LiveScreenLineItemDto(i.ProductName, i.Quantity, i.Notes)
                    {
                        Options = i.Options
                            .OrderBy(op => op.Sequence).ThenBy(op => op.CreatedAt).ThenBy(op => op.Id)
                            .Select(op => op.Name)
                            .ToList()
                    })
                    .ToList()
            })
            .ToListAsync(ct);

        var orders = rows.Select(o => new LiveScreenOrderDto(
            o.Id,
            o.ExternalOrderCode,
            o.Platform,
            o.InternalStatus,
            SpecifyUtc(o.ReceivedAt),
            o.DeliveredAt is null ? null : SpecifyUtc(o.DeliveredAt.Value),
            o.CustomerName,
            o.CustomerAddress ?? string.Empty,
            string.IsNullOrWhiteSpace(o.CustomerNote) ? null : o.CustomerNote.Trim(),
            o.TotalAmount,
            o.Items)
        {
            ChangeVersion = o.ChangeVersion,
            ShortOrderCode = ShortOrderCodes.ApartFrom(o.ExternalOrderCode, o.ShortOrderCode),
            WaslaOrderNumber = o.WaslaOrderNumber,
            PlacedAtUtc = o.CreatedAtPlatform is null ? null : SpecifyUtc(o.CreatedAtPlatform.Value),
            AutoApproveUnconfirmed = o.AutoApproveUnconfirmed,
            CustomerAddressDirections = TrimmedOrNull(o.CustomerAddressDirections),
            FulfillmentMode = o.FulfillmentMode,
            RestaurantCompletesPickup = OrderDeliveryPolicy.RestaurantCompletesFrom(o.Platform, o.FulfillmentMode) == OrderStatus.ReadyForPickup,
            RestaurantReportsCourierSteps = OrderDeliveryPolicy.RestaurantReportsCourierSteps(o.Platform, o.FulfillmentMode),
            RestaurantCompletesDelivery = OrderDeliveryPolicy.RestaurantCompletesFrom(o.Platform, o.FulfillmentMode) == OrderStatus.OnTheWay,
            DeliveryIsKnownOnlyToWasla = OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla(o.Platform, o.FulfillmentMode),
            IsPreOrder = o.IsPreOrder,
            RequestedTime = OrderRequestedTime.For(o.FulfillmentMode, o.ExpectedDeliveryAt, o.CourierPickupAt, o.PickupAt),
            CustomerDoorCode = TrimmedOrNull(o.CustomerDoorCode),
            CourierArrival = OrderCourierArrival.For(
                o.FulfillmentMode, o.InternalStatus, o.CourierArrivalState, o.CourierArrivalEarliestAt, o.CourierArrivalLatestAt, serverTimeUtc),
            AcceptDeadline = OrderAcceptDeadline.For(
                o.Platform, o.InternalStatus, o.AutoApproveUnconfirmed, o.IsPreOrder, o.CreatedAtPlatform, o.ReceivedAt),
            ItemChange = OrderItemChange.For(
                new OrderItemChangeFacts(
                    o.Platform, o.InternalStatus, o.ItemRemovalState, o.ItemRemovalRequestedAt, o.ItemRemovalRequestJson, o.ItemsChangedAt,
                    o.PackageClosedAt, o.PackageStepDue, o.PackageStepTries),
                serverTimeUtc),
            RemovedItems = o.RemovedItemsJson is null ? null : OrderItemRemovals.Read<OrderRemovedItem>(o.RemovedItemsJson),
            TotalIsUnknown = o.ItemRemovalState == OrderItemRemovalState.AmountsUnknown
        }).ToList();

        var utcServer = SpecifyUtc(serverTimeUtc);
        var turkeyToday = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(utcServer, TimeZoneHelper.ResolveTurkeyTimeZone()));
        OrdersReceivedAtQueryRange.MapLocalDatesToUtcRange(turkeyToday, turkeyToday, out var todayStartUtc, out var todayEndUtc);
        var todayStart = todayStartUtc ?? throw new InvalidOperationException("Turkey local day did not map to a UTC start.");
        var todayEnd = todayEndUtc ?? throw new InvalidOperationException("Turkey local day did not map to a UTC end.");
        // Orders of today by order time, like the Orders list and Dashboard (WAS-125): a recovery import of yesterday's
        // order does not count as today's.
        var orderedToday = db.Orders.AsNoTracking()
            .Where(o => o.OrderedAt >= todayStart && o.OrderedAt < todayEnd);
        var todayOrderCount = await orderedToday.CountAsync(ct);
        var cancelledOrderCount = await orderedToday.CountAsync(o => o.InternalStatus == OrderStatus.Cancelled, ct);

        return new LiveScreenSnapshotResult(utcServer, orders, todayOrderCount, cancelledOrderCount);
    }

    private static DateTime SpecifyUtc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

