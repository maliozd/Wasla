using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-353: the platform's short order code beside the order number: how the Orders list finds it, and which reads and
/// which receipt payload carry it. Uses the real tenant model on SQLite; the same search on SQL Server is in
/// <see cref="OrderShortCodeMigrationSqlServerTests"/>.
/// </summary>
public sealed class ShortOrderCodeReadTests : IDisposable
{
    private static readonly DateTime Placed = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ShortOrderCodeReadTests() => _db.CreateTenantDatabase(_tenantId);

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("1E1", true)]
    [InlineData(" 1E1 ", true)]
    [InlineData("1E1", false)]
    public async Task TheShortCode_FindsItsOrders_AheadOfPartialMatches(string term, bool searchCustomerFields)
    {
        // Newer than the coded orders, and its number contains the code: the default sort alone would list it first.
        await SeedAsync("90001E1777", "pkg-1", null, Placed.AddHours(3));
        await SeedAsync("1199521762", "pkg-2", "1E1", Placed);
        await SeedAsync("1199521763", "pkg-3", "1E1", Placed.AddHours(1));
        await SeedAsync("1199521764", "pkg-4", "1E1AB", Placed.AddHours(2));

        Assert.Equal(["1199521763", "1199521762", "90001E1777"], await SearchAsync(term, searchCustomerFields));
        Assert.Equal(["1199521762", "1199521763", "90001E1777"], await SearchAsync(term, searchCustomerFields, OrderListSort.OrderedAt, "asc"));

        var counts = await Reader().GetStatusCountsAsync(_tenantId, null, null, null, term, Ct, searchCustomerFields);
        Assert.Equal(3, counts[OrderStatus.New]);
    }

    /// <summary>
    /// Only the code's own letter case is checked here: SQLite compares the partial matches case-sensitively, SQL Server
    /// does not (<see cref="OrderShortCodeMigrationSqlServerTests"/> searches both in lower case).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheShortCode_IsFoundInAnyLetterCase(bool searchCustomerFields)
    {
        await SeedAsync("1199521762", "pkg-2", "1E1", Placed);
        await SeedAsync("1199521764", "pkg-4", "1E1AB", Placed);

        Assert.Equal(["1199521762"], await SearchAsync("1e1", searchCustomerFields));
        Assert.Equal(["1199521764"], await SearchAsync("1e1Ab", searchCustomerFields));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheNumberStillFindsTheOrder_AndPartOfAShortCodeDoesNot(bool searchCustomerFields)
    {
        await SeedAsync("1199521762", "pkg-2", "047", Placed);

        Assert.Equal(["1199521762"], await SearchAsync("1199521762", searchCustomerFields));
        Assert.Equal(["1199521762"], await SearchAsync("21762", searchCustomerFields));
        Assert.Equal(["1199521762"], await SearchAsync("047", searchCustomerFields));
        Assert.Empty(await SearchAsync("04", searchCustomerFields));
        Assert.Empty(await SearchAsync("47", searchCustomerFields));
    }

    [Fact]
    public async Task AShortSearch_StillFindsTheLastDigitsOfAPhone()
    {
        await SeedAsync("1199521762", "pkg-2", "1E1", Placed, phone: "5551110123");

        Assert.Equal(["1199521762"], await SearchAsync("123", searchCustomerFields: true));
        Assert.Empty(await SearchAsync("123", searchCustomerFields: false));
    }

    /// <summary>
    /// Every order read carries the code beside the number; an order without one, and one whose number is missing so the code
    /// already stands in for it, carry none. The dashboard's recent orders need SQL Server: <c>OrderReportSqlServerTests</c>.
    /// </summary>
    [Fact]
    public async Task EveryRead_CarriesTheShortCode_OnlyApartFromTheNumber()
    {
        var coded = await SeedAsync("1199521762", "pkg-1", "047", Placed);
        var older = await SeedAsync("1199521700", "pkg-2", null, Placed);
        var numberless = await SeedAsync("4D5AC", "pkg-3", "4D5AC", Placed);
        var expected = new Dictionary<Guid, string?> { [coded] = "047", [older] = null, [numberless] = null };

        foreach (var includeLineItems in new[] { true, false })
        {
            var list = await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, null, Ct, includeLineItems);
            Assert.Equal(expected, list.Items.ToDictionary(o => o.Id, o => o.ShortOrderCode));
        }

        var live = await Reader().GetLiveScreenSnapshotAsync(_tenantId, Ct);
        Assert.Equal(expected, live.Orders.ToDictionary(o => o.Id, o => o.ShortOrderCode));
        Assert.Equal("1199521762", live.Orders.Single(o => o.Id == coded).DisplayNumber);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(live, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var orders = json.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());
        Assert.Equal("047", orders[coded].GetProperty("shortOrderCode").GetString());
        Assert.Equal(JsonValueKind.Null, orders[older].GetProperty("shortOrderCode").ValueKind);

        foreach (var (id, code) in expected)
            Assert.Equal(code, (await Reader().GetByIdAsync(_tenantId, id, Ct))!.ShortOrderCode);

        var history = new PrintJobHistoryService(_db, new NoTemplates(), NullTenantChangeNotifier.Instance, NullLogger<PrintJobHistoryService>.Instance);
        await SeedReceiptsAsync(expected.Keys);
        var jobs = await history.GetRecentReceiptJobsAsync(_tenantId, 10, Ct);
        Assert.Equal(expected, jobs.ToDictionary(j => j.OrderId, j => j.ShortOrderCode));
    }

    /// <summary>
    /// The receipt payload adds the code and keeps the number where it was, so a Print Bridge that does not know the new
    /// property prints the number as before (<c>ReceiptShortOrderCodeTests</c> in the Print Bridge tests).
    /// </summary>
    [Theory]
    [InlineData("1199521762", "047", "047")]
    [InlineData("1199521762", null, null)]
    [InlineData("1199521762", "  ", null)]
    [InlineData("4D5AC", "4D5AC", null)]
    public void ReceiptPayload_AddsTheShortCode_AndKeepsTheNumber(string number, string? shortCode, string? expected)
    {
        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(NewOrder(number, "pkg-1", shortCode, Placed, "5551110001"), null));

        Assert.Equal(number, payload.RootElement.GetProperty("externalOrderCode").GetString());
        Assert.Equal(expected is not null, payload.RootElement.TryGetProperty("shortOrderCode", out var code));
        if (expected is not null)
            Assert.Equal(expected, code.GetString());
    }

    private OrderReadService Reader() => new(_db, new FixedClock(), NullLogger<OrderReadService>.Instance);

    private async Task<IReadOnlyList<string>> SearchAsync(
        string term, bool searchCustomerFields, string? sortBy = null, string? sortDirection = null) =>
        (await Reader().GetListAsync(_tenantId, null, null, null, null, sortBy, sortDirection, 1, 25, term, Ct,
            searchCustomerFields: searchCustomerFields)).Items.Select(i => i.ExternalOrderCode).ToList();

    private async Task<Guid> SeedAsync(string number, string externalId, string? shortCode, DateTime placed, string phone = "5559990000")
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var order = NewOrder(number, externalId, shortCode, placed, phone);
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    private async Task SeedReceiptsAsync(IEnumerable<Guid> orderIds)
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        foreach (var orderId in orderIds)
            db.PrintJobs.Add(new PrintJob { OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}" });
        await db.SaveChangesAsync(Ct);
    }

    private static Order NewOrder(string number, string externalId, string? shortCode, DateTime placed, string phone) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = externalId,
        ExternalOrderCode = number,
        ShortOrderCode = shortCode,
        IdempotencyKey = $"TrendyolYemek:{externalId}",
        InternalStatus = OrderStatus.New,
        PlatformStatus = "Created",
        CustomerName = "Synthetic Customer",
        CustomerPhone = phone,
        CustomerAddress = "Moda Cd. 12",
        TotalAmount = 100m,
        CreatedAtPlatform = placed,
        ReceivedAt = placed,
        RawPayloadJson = "{}",
        CreatedAt = placed,
        UpdatedAt = placed
    };

    /// <summary>The history read uses no template.</summary>
    private sealed class NoTemplates : IReceiptTemplateSettingsService
    {
        public Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Placed.AddHours(4));
    }
}
