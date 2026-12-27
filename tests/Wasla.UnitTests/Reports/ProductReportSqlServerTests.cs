using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// WAS-198: the product report's one statement on a real SQL Server: decimal sums, exact names under the database's
/// case-insensitive collation, the local hour, and the limit. Türkiye is UTC+3. Every test starts from an empty Orders table.
/// </summary>
public sealed class ProductReportSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly DateTime Now = new(2026, 11, 7, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderReportFilter Filter(string start = "2026-11-05", string end = "2026-11-06", string? platform = null) =>
        OrderReportFilters.Resolve("custom", start, end, platform, Now, TimeZoneHelper.ResolveTurkeyTimeZone()).Filter!;

    private async Task SeedKnownAsync()
    {
        await SeedAsync(
            // 5 November, 12:30 and 19:10 in Türkiye.
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(5, 9, 30), ("Lahmacun", 3, 94.95m), ("Ayran", 2, 30.05m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(5, 16, 10), ("Lahmacun", 1, 94.95m), ("LAHMACUN", 1, 100m)),
            // The last tick before and the first instant of a local midnight: hours 23 and 0.
            O(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, Utc(5, 21).AddTicks(-1), ("lahmacun", 2, 100.10m)),
            O(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, Utc(5, 21), ("Köfte", 1, 250m), ("Kofte", 1, 1m)),
            // Not sold: a line the platform cancelled, orders in every other status, and orders outside the period.
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(6, 9), ("Baklava", 0, 0m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, Utc(5, 9), ("Lahmacun", 50, 1m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.New, Utc(5, 9), ("Lahmacun", 50, 1m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.OnTheWay, Utc(5, 9), ("Lahmacun", 50, 1m)),
            O(FoodPlatform.Yemeksepeti, OrderStatus.Failed, Utc(5, 9), ("Lahmacun", 50, 1m)),
            O(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, Utc(4, 21).AddTicks(-1), ("Lahmacun", 50, 1m)),
            O(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, Utc(6, 21), ("Lahmacun", 50, 1m)));
    }

    [Fact]
    public async Task KnownItems_GiveExactQuantitiesSumsAndHours()
    {
        await SeedKnownAsync();

        var report = await Service().GetProductsAsync(_tenantId, Filter(), Ct);

        Assert.Equal(
            ["Lahmacun 7 680.00", "Ayran 2 60.10", "Köfte 1 250.00", "Kofte 1 1.00"],
            Rows(report));
        Assert.Equal([new(FoodPlatform.Yemeksepeti, 2, 200.20m), new(FoodPlatform.TrendyolYemek, 5, 479.80m)], report.Products[0].Platforms);
        Assert.Equal((11, 991.10m), (report.Quantity, report.Amount));
        Assert.Equal([0, 12, 19, 23], report.Hours.Select(h => h.Hour));
        Assert.Equal([2, 5, 2, 2], report.Hours.Select(h => h.Quantity));
    }

    [Fact]
    public async Task ThePlatformFilter_ReadsOnlyThatPlatformsItems()
    {
        await SeedKnownAsync();

        // The database compares names without case; a platform's list still keeps every spelling apart.
        Assert.Equal(["lahmacun 2 200.20", "Köfte 1 250.00", "Kofte 1 1.00"], Rows(await Service().GetProductsAsync(_tenantId, Filter(platform: "Yemeksepeti"), Ct)));
        Assert.Equal(["Lahmacun 4 379.80", "Ayran 2 60.10", "LAHMACUN 1 100.00"], Rows(await Service().GetProductsAsync(_tenantId, Filter(platform: "TrendyolYemek"), Ct)));
    }

    [Fact]
    public async Task ARenamedProduct_IsANewRow()
    {
        await SeedAsync(
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(5, 9), ("Adana", 1, 300m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(6, 9), ("Adana Kebap", 1, 300m)));

        var report = await Service().GetProductsAsync(_tenantId, Filter(), Ct);

        Assert.Equal(["Adana", "Adana Kebap"], report.Products.Select(p => p.Name).Order());
    }

    [Fact]
    public async Task OnlyTheBestSellersAreRead_WithAllTheirHours_WhenThereAreMoreProductsThanTheLimit()
    {
        await SeedAsync(
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(5, 9), ("A", 5, 1m), ("B", 4, 1m), ("C", 3, 1m), ("D", 2, 1m)),
            O(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, Utc(5, 16), ("A", 1, 1m), ("D", 3, 1m)));
        await using var db = database.Open();

        var groups = await ProductReportService.QueryAsync(db, Filter(), maxProducts: 2, Ct);

        // Two products and the one that shows there are more: A 6, D 5 (both hours of each), then B 4. C is never read.
        Assert.Equal(["A12", "A19", "B12", "D12", "D19"], groups.Select(g => $"{g.Name}{g.Hour}").Order());
        var report = ProductReportService.Build(Filter(), groups, maxProducts: 2);
        Assert.True(report.IsLimited);
        Assert.Equal(["A 6 6.00", "D 5 5.00"], Rows(report));
    }

    [Fact]
    public async Task TheReport_IsOneGroupedStatement_WithoutCustomerDataNotesOrPayload_FromTheTenantsOwnDatabase()
    {
        await SeedKnownAsync();
        await using var other = new SqlServerTenantDatabase();
        await other.InitializeAsync();
        var otherTenant = Guid.NewGuid();
        var statements = new List<string>();
        var service = new ProductReportService(new Factory(
            new Dictionary<Guid, string> { [_tenantId] = database.ConnectionString("products"), [otherTenant] = other.ConnectionString("products-b") },
            new Recorder(statements)));

        Assert.Equal(11, (await service.GetProductsAsync(_tenantId, Filter(), Ct)).Quantity);
        var sql = Assert.Single(statements);
        Assert.Contains("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
        foreach (var column in new[] { "CustomerName", "CustomerPhone", "CustomerAddress", "CustomerNote", "RawPayloadJson", "Notes" })
            Assert.DoesNotContain(column, sql, StringComparison.Ordinal);

        Assert.Empty((await service.GetProductsAsync(otherTenant, Filter(), Ct)).Products);
    }

    /// <summary>
    /// WAS-281: orders are counted, each once per product, by how they ended; a line set to quantity 0 by the cancellation
    /// still counts, a lack of stock is read from each platform's own code, and the product's other orders are its base.
    /// </summary>
    [Fact]
    public async Task CancelledProducts_CountOrdersByHowTheyEnded_OverThePlatforms()
    {
        const FoodPlatform Go = FoodPlatform.TrendyolYemek, Ys = FoodPlatform.Yemeksepeti;
        await SeedAsync(
            Ended(O(Go, OrderStatus.Cancelled, Utc(5, 9), ("Lahmacun", 1, 1m), ("Lahmacun", 2, 1m), ("Ayran", 0, 1m)), OrderCancellationOrigin.OperatorRejected, 621),
            Ended(O(Go, OrderStatus.Cancelled, Utc(5, 10), ("Lahmacun", 1, 1m)), OrderCancellationOrigin.ProviderOrCustomer, 604),
            Ended(O(Go, OrderStatus.Cancelled, Utc(5, 11), ("Lahmacun", 1, 1m)), OrderCancellationOrigin.RestaurantOnPlatform, 621),
            // Two spellings in one order: still one order.
            Ended(O(Go, OrderStatus.Cancelled, Utc(5, 12), ("LAHMACUN", 1, 1m), ("Lahmacun", 1, 1m)), null, null),
            O(Go, OrderStatus.Delivered, Utc(5, 13), ("Lahmacun", 1, 1m), ("LAHMACUN", 1, 1m)),
            O(Go, OrderStatus.New, Utc(5, 13), ("Lahmacun", 1, 1m), ("Künefe", 1, 1m)),
            Ended(O(Ys, OrderStatus.Cancelled, Utc(5, 9), ("LAHMACUN", 1, 1m)), OrderCancellationOrigin.OperatorRejected, 2),
            Ended(O(Ys, OrderStatus.Cancelled, Utc(5, 9), ("LAHMACUN", 1, 1m)), OrderCancellationOrigin.OperatorRejected, 3),
            Ended(O(Ys, OrderStatus.Cancelled, Utc(4, 9), ("Lahmacun", 1, 1m)), OrderCancellationOrigin.OperatorRejected, 2));

        Assert.Equal(
            ["Lahmacun 6 = 3 + 1 + 2, stock 3, of 8 | Yemeksepeti 2, TrendyolYemek 4", "Ayran 1 = 1 + 0 + 0, stock 1, of 1 | TrendyolYemek 1"],
            await CancelledAsync(Filter()));
        Assert.Equal(
            ["Lahmacun 4 = 1 + 1 + 2, stock 2, of 6 | TrendyolYemek 4", "Ayran 1 = 1 + 0 + 0, stock 1, of 1 | TrendyolYemek 1", "LAHMACUN 1 = 0 + 0 + 1, stock 0, of 2 | TrendyolYemek 1"],
            await CancelledAsync(Filter(platform: "TrendyolYemek")));
        Assert.Empty(await CancelledAsync(Filter("2026-11-06", "2026-11-06")));
    }

    /// <summary>The database joins the names the way <see cref="ProductNames.Fold"/> does for the best sellers, in Turkish and Cyrillic too.</summary>
    [Fact]
    public async Task CancelledProducts_JoinTheSameNamesAsTheBestSellers()
    {
        string[] names = ["Kıymalı Pide", "KIYMALI PİDE", " kiymali pide ", "ÇÖP ŞİŞ", "Çöp Şiş", "İçli Köfte", "içli köfte", "Ilık Süt", "ılık süt", "Плов", "ПЛОВ", "Köfte", "Kofte", "Lahmacun", "Lahmaçun", "Ayran 300 ml", "Ayran 300ml", "Chicken Burger", "CHICKEN BURGER"];
        // Two of every name in one order each, cancelled in an order of that name alone; ten products are listed at most.
        foreach (var part in names.Chunk(9))
        {
            await SeedAsync(part.Select(n => Ended(O(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, Utc(5, 9), (n, 1, 1m)), null, null)).ToArray());

            var rows = await Service().GetCancelledProductsAsync(_tenantId, Filter(), Ct);

            Assert.Equal(
                part.GroupBy(ProductNames.Fold).Select(g => (g.Key, g.Count())).Order(),
                rows.Select(r => (ProductNames.Fold(r.Name), r.CancelledOrderCount)).Order());
        }
    }

    [Fact]
    public async Task CancelledProducts_ListTenAtMost_FromTwoStatements_WithoutCustomerData()
    {
        await SeedAsync(Enumerable.Range(1, 12)
            .Select(n => Ended(O(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, Utc(5, 9), Enumerable.Range(n, 13 - n).Select(p => ($"P{p:00}", 1, 1m)).ToArray()), null, null))
            .ToArray());
        var statements = new List<string>();
        var service = new ProductReportService(new Factory(new Dictionary<Guid, string> { [_tenantId] = database.ConnectionString("cancelled") }, new Recorder(statements)));

        var rows = await service.GetCancelledProductsAsync(_tenantId, Filter(), Ct);

        Assert.Equal(Enumerable.Range(0, 10).Select(i => ($"P{12 - i:00}", 12 - i)), rows.Select(p => (p.Name, p.CancelledOrderCount)));
        Assert.Equal(2, statements.Count);
        foreach (var column in new[] { "CustomerName", "CustomerPhone", "CustomerAddress", "CustomerNote", "RawPayloadJson", "Notes" })
            Assert.All(statements, sql => Assert.DoesNotContain(column, sql, StringComparison.Ordinal));
    }

    private async Task<List<string>> CancelledAsync(OrderReportFilter filter) =>
        (await Service().GetCancelledProductsAsync(_tenantId, filter, Ct))
        .Select(p => $"{p.Name} {p.CancelledOrderCount} = {p.KnownRejectedOrderCount} + {p.KnownCancelledOrderCount} + {p.UnknownOutcomeOrderCount}, stock {p.OutOfStockOrderCount}, of {p.OrderCount} | {string.Join(", ", p.Platforms.Select(s => $"{s.Platform} {s.CancelledOrderCount}"))}")
        .ToList();

    private static Order Ended(Order order, OrderCancellationOrigin? origin, int? reason)
    {
        order.CancellationOrigin = origin;
        order.CancellationReasonCode = reason;
        order.CancellationReasonPlatform = reason is null ? null : order.Platform;
        return order;
    }

    private ProductReportService Service() => new(database.Instance("products"));

    private static List<string> Rows(ProductReport report) =>
        report.Products.Select(p => FormattableString.Invariant($"{p.Name} {p.Quantity} {p.Amount:0.00}")).ToList();

    private static DateTime Utc(int day, int hour, int minute = 0) => new(2026, 11, day, hour, minute, 0, DateTimeKind.Utc);

    private async Task SeedAsync(params Order[] orders)
    {
        await using var db = database.Open();
        await db.OrderItems.ExecuteDeleteAsync(Ct);
        await db.Orders.ExecuteDeleteAsync(Ct);
        db.Orders.AddRange(orders);
        await db.SaveChangesAsync(Ct);
    }

    private static Order O(FoodPlatform platform, OrderStatus status, DateTime placed, params (string Name, int Quantity, decimal UnitPrice)[] items)
    {
        var id = Guid.NewGuid();
        return new Order
        {
            Id = id,
            Platform = platform,
            ExternalOrderId = id.ToString("N"),
            ExternalOrderCode = id.ToString("N"),
            IdempotencyKey = id.ToString("N"),
            InternalStatus = status,
            PlatformStatus = "synthetic",
            CustomerName = "Ürün Raporu",
            CustomerPhone = "",
            CustomerAddress = "",
            CreatedAtPlatform = placed,
            ReceivedAt = placed,
            RawPayloadJson = "{}",
            Items = items.Select((i, n) => new OrderItem { ProductName = i.Name, Quantity = i.Quantity, UnitPrice = i.UnitPrice, TotalPrice = i.Quantity * i.UnitPrice, Notes = "gizli not", Sequence = n }).ToList()
        };
    }

    private sealed class Factory(IReadOnlyDictionary<Guid, string> connections, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(new TenantDbContext(
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connections[tenantId]).AddInterceptors(interceptor).Options));
    }

    private sealed class Recorder(List<string> statements) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
