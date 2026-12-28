using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-322: the Orders list's status chips count orders per status under the list's own filters (tenant, order-time
/// range, platform, search and the hidden-name search rule) without its status filter, so every chip agrees with the
/// list it opens. Uses the real tenant model on SQLite (the stored <c>OrderedAt</c> column included); SQLite says nothing
/// about SQL Server query cost.
/// </summary>
public sealed class OrderStatusCountsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Day = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();

    public OrderStatusCountsTests()
    {
        _db.CreateTenantDatabase(_tenantId);
        _db.CreateTenantDatabase(_otherTenantId);
    }

    public void Dispose() => _db.Dispose();

    private OrderReadService Reader() => new(_db, TimeProvider.System, NullLogger<OrderReadService>.Instance);

    [Fact]
    public async Task CountsEachStatus_UnderTheListFilters_AndAgreesWithTheListItOpens()
    {
        await SeedAsync(_tenantId,
            ("TY-1", FoodPlatform.TrendyolYemek, OrderStatus.New, "Ayşe Kaya", "5551110001", Day),
            ("TY-2", FoodPlatform.TrendyolYemek, OrderStatus.New, "Mert Demir", "5551110002", Day.AddHours(1)),
            ("TY-3", FoodPlatform.TrendyolYemek, OrderStatus.Delivered, "Ayşe Kaya", "5551110003", Day.AddHours(2)),
            ("YS-1", FoodPlatform.Yemeksepeti, OrderStatus.Preparing, "Can Yılmaz", "5551110004", Day.AddHours(3)),
            ("YS-2", FoodPlatform.Yemeksepeti, OrderStatus.Cancelled, "Elif Şahin", "5551110005", Day.AddHours(4)),
            // Outside the range: the day before.
            ("TY-0", FoodPlatform.TrendyolYemek, OrderStatus.New, "Ayşe Kaya", "5551110006", Day.AddDays(-1)));
        // Another tenant's orders never count.
        await SeedAsync(_otherTenantId,
            ("TY-9", FoodPlatform.TrendyolYemek, OrderStatus.New, "Ayşe Kaya", "5551110001", Day));

        var start = Day.Date;
        var end = Day.Date.AddDays(1);

        var all = await Reader().GetStatusCountsAsync(_tenantId, null, start, end, null, Ct);
        Assert.Equal(new Dictionary<OrderStatus, int>
        {
            [OrderStatus.New] = 2,
            [OrderStatus.Delivered] = 1,
            [OrderStatus.Preparing] = 1,
            [OrderStatus.Cancelled] = 1
        }, all);

        var trendyol = await Reader().GetStatusCountsAsync(_tenantId, FoodPlatform.TrendyolYemek, start, end, null, Ct);
        Assert.Equal(2, trendyol[OrderStatus.New]);
        Assert.Equal(1, trendyol[OrderStatus.Delivered]);
        Assert.False(trendyol.ContainsKey(OrderStatus.Preparing));

        // The search covers the same fields as the list: code, external id, customer name and phone.
        var byName = await Reader().GetStatusCountsAsync(_tenantId, null, start, end, " Ayşe ", Ct);
        Assert.Equal(1, byName[OrderStatus.New]);
        Assert.Equal(1, byName[OrderStatus.Delivered]);
        Assert.Equal(2, byName.Values.Sum());

        var byPhone = await Reader().GetStatusCountsAsync(_tenantId, null, start, end, "1110004", Ct);
        Assert.Equal(new Dictionary<OrderStatus, int> { [OrderStatus.Preparing] = 1 }, byPhone);

        // Every chip's count is the total of the list filtered by that status.
        foreach (var (status, count) in all)
        {
            var list = await Reader().GetListAsync(_tenantId, null, status, start, end, null, null, 1, 25, null, Ct);
            Assert.Equal(count, list.TotalCount);
        }

        var unfiltered = await Reader().GetListAsync(_tenantId, null, null, start, end, null, null, 1, 25, null, Ct);
        Assert.Equal(unfiltered.TotalCount, all.Values.Sum());
    }

    [Fact]
    public async Task WithCustomerFieldsHidden_ANameOrPhoneSearchCountsNothing_AndTheCodeStillCounts()
    {
        await SeedAsync(_tenantId,
            ("TY-1", FoodPlatform.TrendyolYemek, OrderStatus.New, "Ayşe Kaya", "5551110001", Day),
            ("YS-1", FoodPlatform.Yemeksepeti, OrderStatus.Delivered, "Can Yılmaz", "5551110004", Day.AddHours(1)));
        var start = Day.Date;
        var end = Day.Date.AddDays(1);

        foreach (var term in new[] { "Ayşe", "Kaya", "5551110001", "1110004" })
        {
            Assert.Empty(await Reader().GetStatusCountsAsync(_tenantId, null, start, end, term, Ct, searchCustomerFields: false));
            // The list agrees: nothing found either.
            Assert.Equal(0, (await Reader().GetListAsync(_tenantId, null, null, start, end, null, null, 1, 25, term, Ct,
                searchCustomerFields: false)).TotalCount);
        }

        Assert.Equal(new Dictionary<OrderStatus, int> { [OrderStatus.New] = 1 },
            await Reader().GetStatusCountsAsync(_tenantId, null, start, end, "TY-1", Ct, searchCustomerFields: false));
        // The default still searches the name.
        Assert.Equal(new Dictionary<OrderStatus, int> { [OrderStatus.New] = 1 },
            await Reader().GetStatusCountsAsync(_tenantId, null, start, end, "Ayşe", Ct));
    }

    [Fact]
    public async Task NoOrders_GivesNoCounts()
    {
        var counts = await Reader().GetStatusCountsAsync(_tenantId, null, Day.Date, Day.Date.AddDays(1), null, Ct);

        Assert.Empty(counts);
    }

    private async Task SeedAsync(Guid tenantId,
        params (string Code, FoodPlatform Platform, OrderStatus Status, string Customer, string Phone, DateTime PlacedUtc)[] orders)
    {
        await using var db = await _db.CreateAsync(tenantId, Ct);
        foreach (var o in orders)
        {
            db.Orders.Add(new Order
            {
                Id = Guid.NewGuid(),
                Platform = o.Platform,
                ExternalOrderId = o.Code,
                ExternalOrderCode = o.Code,
                IdempotencyKey = $"{o.Platform}:{o.Code}",
                InternalStatus = o.Status,
                PlatformStatus = o.Status.ToString(),
                CustomerName = o.Customer,
                CustomerPhone = o.Phone,
                CustomerAddress = "Moda Cd. 12",
                TotalAmount = 100m,
                CreatedAtPlatform = o.PlacedUtc,
                ReceivedAt = o.PlacedUtc,
                RawPayloadJson = "{}",
                CreatedAt = o.PlacedUtc,
                UpdatedAt = o.PlacedUtc
            });
        }

        await db.SaveChangesAsync(Ct);
    }
}
