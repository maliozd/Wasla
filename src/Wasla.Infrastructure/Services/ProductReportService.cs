using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The product report (WAS-198, docs/orders/reporting.md). One SQL statement groups the items of the filter's delivered
/// orders by platform, exact stored name and local hour, for at most <see cref="ProductReport.MaxProducts"/> products; both
/// lists and their hours are summed from those rows, so they always agree. No order row, note or payload is loaded.
/// </summary>
public sealed class ProductReportService(ITenantDbContextFactory dbFactory) : IProductReportService
{
    // The database's own collation can ignore case and accents; a platform's list keeps every spelling apart.
    private const string ExactCollation = "Latin1_General_100_BIN2";

    public async Task<ProductReport> GetProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        return Build(filter, await QueryAsync(db, filter, ProductReport.MaxProducts, ct), ProductReport.MaxProducts);
    }

    internal sealed record Group(FoodPlatform Platform, string Name, int Hour, int Quantity, decimal Amount);

    private sealed class OrderAtHour
    {
        public Guid Id { get; init; }
        public FoodPlatform Platform { get; init; }
        public int Hour { get; init; }
    }

    private sealed class Line
    {
        public Guid OrderId { get; init; }
        public string Name { get; init; } = "";
        public int Quantity { get; init; }
        public decimal Amount { get; init; }
    }

    private static IQueryable<Line> Lines(TenantDbContext db)
    {
        var items = db.OrderItems.AsNoTracking();
        return db.Database.IsSqlServer()
            ? items.Select(i => new Line { OrderId = i.OrderId, Name = EF.Functions.Collate(i.ProductName, ExactCollation), Quantity = i.Quantity, Amount = i.TotalPrice })
            : items.Select(i => new Line { OrderId = i.OrderId, Name = i.ProductName, Quantity = i.Quantity, Amount = i.TotalPrice });
    }

    public async Task<IReadOnlyList<CancelledProductList>> GetCancelledProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var lists = new List<CancelledProductList>();
        foreach (var platform in filter.Platform is { } one ? [one] : Enum.GetValues<FoodPlatform>())
        {
            var rows = await QueryCancelledAsync(db, filter with { Platform = platform }, ct);
            if (rows.Count > 0)
                lists.Add(new CancelledProductList(platform, rows));
        }

        return lists;
    }

    /// <summary>
    /// One platform's products, from one statement: the names found in the most cancelled orders, then every order of the
    /// period that held them, counted once each and grouped by how it ended. An order has one status, origin and reason, so
    /// the groups of a name add up.
    /// </summary>
    private static async Task<IReadOnlyList<CancelledProductRow>> QueryCancelledAsync(TenantDbContext db, OrderReportFilter filter, CancellationToken ct)
    {
        var platform = filter.Platform!.Value;
        var held =
            from o in OrderReportService.Cohort(db, filter)
            join l in Lines(db) on o.Id equals l.OrderId
            select new { o.Id, l.Name, o.InternalStatus, o.CancellationOrigin, o.CancellationReasonCode };
        var most = held
            .Where(h => h.InternalStatus == OrderStatus.Cancelled)
            .GroupBy(h => h.Name)
            .Select(g => new { Name = g.Key, Orders = g.Select(h => h.Id).Distinct().Count() })
            .OrderByDescending(p => p.Orders).ThenBy(p => p.Name)
            .Take(CancelledProductList.MaxProducts);

        var groups = await (
                from h in held
                join p in most on h.Name equals p.Name
                group h by new { h.Name, h.InternalStatus, h.CancellationOrigin, h.CancellationReasonCode } into g
                select new
                {
                    g.Key.Name,
                    g.Key.InternalStatus,
                    g.Key.CancellationOrigin,
                    g.Key.CancellationReasonCode,
                    Orders = g.Select(h => h.Id).Distinct().Count()
                })
            .ToListAsync(ct);

        return groups
            .GroupBy(g => g.Name, StringComparer.Ordinal)
            .Select(product =>
            {
                var cancelled = product.Where(g => g.InternalStatus == OrderStatus.Cancelled).ToList();
                int Ended(OrderReportCancellationOutcome outcome) =>
                    cancelled.Where(g => OrderReportStatuses.ClassifyCancellation(g.CancellationOrigin) == outcome).Sum(g => g.Orders);
                return new CancelledProductRow(
                    product.Key.Trim(),
                    cancelled.Sum(g => g.Orders),
                    Ended(OrderReportCancellationOutcome.KnownRejected),
                    Ended(OrderReportCancellationOutcome.KnownCancelled),
                    Ended(OrderReportCancellationOutcome.Unknown),
                    cancelled.Where(g => OutOfStockReasons.Includes(platform, g.CancellationReasonCode)).Sum(g => g.Orders),
                    product.Sum(g => g.Orders));
            })
            .OrderByDescending(p => p.CancelledOrderCount).ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The groups of the best selling <paramref name="maxProducts"/> products and of one more, which shows that there are more.</summary>
    internal static async Task<IReadOnlyList<Group>> QueryAsync(TenantDbContext db, OrderReportFilter filter, int maxProducts, CancellationToken ct)
    {
        var orders = OrderReportService.Cohort(db, filter)
            .Where(o => o.InternalStatus == OrderStatus.Delivered)
            .Select(OrderReportService.WithLocalHour(filter.Period, (o, hour) => new OrderAtHour { Id = o.Id, Platform = o.Platform, Hour = hour }));

        // A line the platform cancelled inside a delivered order is stored with quantity 0: nothing of it sold.
        var lines = Lines(db).Where(l => l.Quantity > 0);

        var sold =
            from o in orders
            join i in lines on o.Id equals i.OrderId
            select new { o.Platform, i.Name, o.Hour, i.Quantity, i.Amount };
        var best = sold
            .GroupBy(l => new { l.Platform, l.Name })
            .Select(g => new { g.Key.Platform, g.Key.Name, Quantity = g.Sum(l => l.Quantity) })
            .OrderByDescending(p => p.Quantity).ThenBy(p => p.Name).ThenBy(p => p.Platform)
            .Take(maxProducts + 1);

        var rows = await (
                from l in sold
                join p in best on new { l.Platform, l.Name } equals new { p.Platform, p.Name }
                group l by new { l.Platform, l.Name, l.Hour } into g
                select new { g.Key.Platform, g.Key.Name, g.Key.Hour, Quantity = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) })
            .ToListAsync(ct);
        return rows.Select(r => new Group(r.Platform, r.Name, r.Hour, r.Quantity, r.Amount)).ToList();
    }

    internal static ProductReport Build(OrderReportFilter filter, IReadOnlyList<Group> groups, int maxProducts)
    {
        var products = groups
            .GroupBy(g => (g.Platform, g.Name))
            .OrderByDescending(p => p.Sum(g => g.Quantity)).ThenBy(p => p.Key.Name, StringComparer.Ordinal).ThenBy(p => p.Key.Platform)
            .ToList();
        var listed = products.Take(maxProducts).SelectMany(p => p).ToList();

        return new ProductReport(
            filter,
            List(null, listed, g => ProductNames.Fold(g.Name)),
            listed.GroupBy(g => g.Platform)
                .Select(p => List(p.Key, p.ToList(), g => g.Name))
                .OrderByDescending(p => p.Quantity).ThenBy(p => p.Platform)
                .ToList(),
            products.Count > maxProducts);
    }

    private static ProductReportList List(FoodPlatform? platform, IReadOnlyList<Group> groups, Func<Group, string> product)
    {
        var rows = groups
            .GroupBy(product, StringComparer.Ordinal)
            .Select(p => new ProductReportRow(
                p.GroupBy(g => g.Name.Trim(), StringComparer.Ordinal)
                    .OrderByDescending(n => n.Sum(g => g.Quantity)).ThenBy(n => n.Key, StringComparer.Ordinal).First().Key,
                p.Sum(g => g.Quantity),
                p.Sum(g => g.Amount),
                p.GroupBy(g => g.Platform).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity)),
                Enumerable.Range(0, 24).Select(hour => p.Where(g => g.Hour == hour).Sum(g => g.Quantity)).ToList()))
            .OrderByDescending(r => r.Quantity).ThenByDescending(r => r.Amount).ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
        var hours = Enumerable.Range(0, 24)
            .Select(hour => new ProductReportHour(
                hour,
                rows.Sum(r => r.HourQuantities[hour]),
                rows.Where(r => r.HourQuantities[hour] > 0)
                    .OrderByDescending(r => r.HourQuantities[hour])
                    .Take(ProductReportHour.TopCount)
                    .Select(r => new ProductReportHourTop(r.Name, r.HourQuantities[hour]))
                    .ToList()))
            .Where(h => h.Quantity > 0)
            .ToList();
        return new ProductReportList(platform, rows, hours);
    }
}
