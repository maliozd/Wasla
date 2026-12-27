using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The product report (WAS-198, docs/orders/reporting.md). One SQL statement groups the items of the filter's delivered
/// orders by platform, exact stored name and local hour, for at most <see cref="ProductReport.MaxProducts"/> products; the
/// list, its platforms and its hours are summed from those rows, so they always agree. No order row, note or payload is loaded.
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

    public async Task<IReadOnlyList<CancelledProductRow>> GetCancelledProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        // The key is what makes two names one product. It is made in SQL, because an order that holds both must count once.
        var lines = filter.Platform is null
            ? Lines(db).Select(l => new { l.OrderId, l.Name, Key = l.Name.Trim().Replace("İ", "i").Replace("I", "i").Replace("ı", "i").ToLower() })
            : Lines(db).Select(l => new { l.OrderId, l.Name, Key = l.Name });
        var held =
            from o in OrderReportService.Cohort(db, filter)
            join l in lines on o.Id equals l.OrderId
            select new { o.Id, o.Platform, l.Name, l.Key, o.InternalStatus, o.CancellationOrigin, o.CancellationReasonCode };
        var cancelledOnly = held.Where(h => h.InternalStatus == OrderStatus.Cancelled);
        var most = cancelledOnly
            .GroupBy(h => h.Key)
            .Select(g => new { Key = g.Key, Orders = g.Select(h => h.Id).Distinct().Count() })
            .OrderByDescending(p => p.Orders).ThenBy(p => p.Key)
            .Take(CancelledProductRow.MaxProducts);

        // Every order of the period that held them, once each. An order has one platform, status, origin and reason, so the
        // groups of a product add up.
        var groups = await (
                from h in held
                join p in most on h.Key equals p.Key
                group h by new { h.Key, h.Platform, h.InternalStatus, h.CancellationOrigin, h.CancellationReasonCode } into g
                select new
                {
                    g.Key.Key,
                    g.Key.Platform,
                    g.Key.InternalStatus,
                    g.Key.CancellationOrigin,
                    g.Key.CancellationReasonCode,
                    Orders = g.Select(h => h.Id).Distinct().Count()
                })
            .ToListAsync(ct);
        if (groups.Count == 0)
            return [];

        var spellings = filter.Platform is null
            ? await (
                    from h in cancelledOnly
                    join p in most on h.Key equals p.Key
                    group h by new { h.Key, h.Name } into g
                    select new { g.Key.Key, g.Key.Name, Orders = g.Select(h => h.Id).Distinct().Count() })
                .ToListAsync(ct)
            : groups.Select(g => new { g.Key, Name = g.Key, Orders = 0 }).Distinct().ToList();
        var names = spellings
            .GroupBy(n => n.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.OrderByDescending(n => n.Orders).ThenBy(n => n.Name, StringComparer.Ordinal).First().Name.Trim(), StringComparer.Ordinal);

        return groups
            .GroupBy(g => g.Key, StringComparer.Ordinal)
            .Select(product =>
            {
                var cancelled = product.Where(g => g.InternalStatus == OrderStatus.Cancelled).ToList();
                int Ended(OrderReportCancellationOutcome outcome) =>
                    cancelled.Where(g => OrderReportStatuses.ClassifyCancellation(g.CancellationOrigin) == outcome).Sum(g => g.Orders);
                return new CancelledProductRow(
                    names.GetValueOrDefault(product.Key, product.Key),
                    cancelled.Sum(g => g.Orders),
                    Ended(OrderReportCancellationOutcome.KnownRejected),
                    Ended(OrderReportCancellationOutcome.KnownCancelled),
                    Ended(OrderReportCancellationOutcome.Unknown),
                    cancelled.Where(g => OutOfStockReasons.Includes(g.Platform, g.CancellationReasonCode)).Sum(g => g.Orders),
                    product.Sum(g => g.Orders),
                    cancelled.GroupBy(g => g.Platform).OrderBy(p => p.Key).Select(p => new CancelledProductShare(p.Key, p.Sum(g => g.Orders))).ToList());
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
        // One platform's list keeps every name as that platform sent it; over all platforms one name is one product.
        var rows = listed
            .GroupBy(g => filter.Platform is null ? ProductNames.Fold(g.Name) : g.Name, StringComparer.Ordinal)
            .Select(p => (
                Row: new ProductReportRow(
                    p.GroupBy(g => g.Name.Trim(), StringComparer.Ordinal)
                        .OrderByDescending(n => n.Sum(g => g.Quantity)).ThenBy(n => n.Key, StringComparer.Ordinal).First().Key,
                    p.Sum(g => g.Quantity),
                    p.Sum(g => g.Amount),
                    p.GroupBy(g => g.Platform).OrderBy(g => g.Key)
                        .Select(g => new ProductReportShare(g.Key, g.Sum(x => x.Quantity), g.Sum(x => x.Amount))).ToList()),
                Hours: p.ToLookup(g => g.Hour, g => g.Quantity)))
            .OrderByDescending(p => p.Row.Quantity).ThenByDescending(p => p.Row.Amount).ThenBy(p => p.Row.Name, StringComparer.Ordinal)
            .ToList();
        var hours = listed
            .GroupBy(g => g.Hour).OrderBy(h => h.Key)
            .Select(h => new ProductReportHour(
                h.Key,
                h.Sum(g => g.Quantity),
                rows.Select(p => new ProductReportHourTop(p.Row.Name, p.Hours[h.Key].Sum()))
                    .Where(p => p.Quantity > 0)
                    .OrderByDescending(p => p.Quantity)
                    .Take(ProductReportHour.TopCount)
                    .ToList()))
            .ToList();
        return new ProductReport(filter, rows.Select(p => p.Row).ToList(), hours, products.Count > maxProducts);
    }
}
