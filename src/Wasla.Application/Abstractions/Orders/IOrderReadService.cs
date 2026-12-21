using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public interface IOrderReadService
{
    /// <param name="startDateUtc">Inclusive lower bound on <c>ReceivedAt</c> (UTC), or null for no lower bound.</param>
    /// <param name="endDateUtc">Exclusive upper bound on <c>ReceivedAt</c> (UTC), or null for no upper bound.</param>
    /// <param name="includeLineItems">
    /// When true, projects product/qty/notes for Live Screen cards.
    /// Keep false for management list/history to avoid loading item rows unnecessarily.
    /// </param>
    /// <param name="searchCustomerFields">
    /// When false, <paramref name="search"/> matches the order code only, never the customer's name or phone: the Orders
    /// list passes false while the receipt template hides the customer's name, so a search cannot reveal it (WAS-322).
    /// </param>
    Task<OrderListResult> GetListAsync(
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
        bool searchCustomerFields = true);

    /// <summary>
    /// The number of orders per status under the same filters as <see cref="GetListAsync"/> (tenant, order-time range,
    /// platform, search and <paramref name="searchCustomerFields"/>) without its status filter: the counts of the Orders
    /// list's status chips (WAS-322). One grouped count query; statuses without orders are absent.
    /// </summary>
    Task<IReadOnlyDictionary<OrderStatus, int>> GetStatusCountsAsync(
        Guid tenantId,
        FoodPlatform? platform,
        DateTime? startDateUtc,
        DateTime? endDateUtc,
        string? search,
        CancellationToken ct,
        bool searchCustomerFields = true);

    Task<OrderDetailResult?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct);

    /// <summary>
    /// Read-only operational snapshot for Live Screen.
    /// Includes every active order and Delivered orders whose DeliveredAt is inside the last two minutes.
    /// Delivered orders with no DeliveredAt are omitted; a completion time is not invented.
    /// Today and cancelled counts are Turkey-local-day aggregates and are not loaded into <c>Orders</c>.
    /// </summary>
    Task<LiveScreenSnapshotResult> GetLiveScreenSnapshotAsync(Guid tenantId, CancellationToken ct);
}

