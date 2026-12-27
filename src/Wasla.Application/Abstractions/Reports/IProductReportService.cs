using Wasla.Application.Reports;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// Which products sold, how many and at which hours, for the shared report filter (WAS-198): the items of its
/// <c>Delivered</c> orders. No customer data, notes or payloads. See docs/orders/reporting.md.
/// </summary>
public interface IProductReportService
{
    Task<ProductReport> GetProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct);

    /// <summary>
    /// The products found in the most cancelled or rejected orders of the filter, at most
    /// <see cref="CancelledProductRow.MaxProducts"/>, most first (WAS-281). Names are joined as in
    /// <see cref="GetProductsAsync"/>. It says which products those orders held, not why they ended.
    /// </summary>
    Task<IReadOnlyList<CancelledProductRow>> GetCancelledProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct);
}

/// <summary>
/// Orders are counted, not items: an order holding a product twice, or in two spellings, counts once, and a line the
/// platform set to quantity 0 when it cancelled still counts. The three outcome counts, and the platforms' counts, each
/// add up to <paramref name="CancelledOrderCount"/>.
/// </summary>
/// <param name="Name">The stored name; of several spellings the one in the most of those orders.</param>
/// <param name="OutOfStockOrderCount">Those orders whose stored reason is a lack of stock (<c>OutOfStockReasons</c>). The reason is the order's, not the product's.</param>
/// <param name="OrderCount">Every order of the filter that held the product, whatever its status.</param>
public sealed record CancelledProductRow(
    string Name,
    int CancelledOrderCount,
    int KnownRejectedOrderCount,
    int KnownCancelledOrderCount,
    int UnknownOutcomeOrderCount,
    int OutOfStockOrderCount,
    int OrderCount,
    IReadOnlyList<CancelledProductShare> Platforms)
{
    /// <summary>The most products one report lists.</summary>
    public const int MaxProducts = 10;
}

/// <summary>The cancelled or rejected orders of one platform that held the product.</summary>
public sealed record CancelledProductShare(FoodPlatform Platform, int CancelledOrderCount);

/// <param name="Products">
/// Best selling first. Without a platform filter, names that differ only in letter case or surrounding spaces are one
/// product (<see cref="ProductNames"/>); with one, every name is listed exactly as that platform sent it.
/// </param>
/// <param name="Hours">The local hours in which something sold, earliest first.</param>
/// <param name="IsLimited">True when the period holds more products than <see cref="MaxProducts"/>; the best selling ones are listed.</param>
public sealed record ProductReport(
    OrderReportFilter Filter,
    IReadOnlyList<ProductReportRow> Products,
    IReadOnlyList<ProductReportHour> Hours,
    bool IsLimited)
{
    /// <summary>The most products (a platform and a stored name) one report reads.</summary>
    public const int MaxProducts = 500;

    public int Quantity { get; } = Products.Sum(p => p.Quantity);

    /// <summary>The sum of the items' own totals. Not an order value: order totals can hold fees, discounts and other amounts.</summary>
    public decimal Amount { get; } = Products.Sum(p => p.Amount);
}

/// <param name="Name">The stored name; of several spellings the best selling one.</param>
/// <param name="Amount">The sum of the items' stored line totals.</param>
/// <param name="Platforms">The platforms that sold it; their quantities and amounts add up to the row's.</param>
public sealed record ProductReportRow(string Name, int Quantity, decimal Amount, IReadOnlyList<ProductReportShare> Platforms);

public sealed record ProductReportShare(FoodPlatform Platform, int Quantity, decimal Amount);

/// <summary>One local hour: how many items sold in it, and the products that sold most in it, at most <see cref="TopCount"/>.</summary>
public sealed record ProductReportHour(int Hour, int Quantity, IReadOnlyList<ProductReportHourTop> Top)
{
    public const int TopCount = 5;
}

public sealed record ProductReportHourTop(string Name, int Quantity);
