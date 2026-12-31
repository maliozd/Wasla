using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using static Wasla.UnitTests.Web.TenantWebFakes;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-340: the Live Screen's receipt warning statements on a real SQL Server, where they run in production: the grouped
/// count, the coalesced claim time, the "latest receipt of its order" subquery, the order status join, and the screen's
/// order ids sent as one JSON parameter (OPENJSON). The rules themselves are covered on SQLite in
/// <see cref="LiveScreenPrintStatusTests"/>. The class's throwaway database is created and dropped by its fixture.
/// </summary>
public sealed class LiveScreenPrintStatusSqlServerTests : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly DateTime Now = new(2026, 10, 13, 9, 30, 0, DateTimeKind.Utc);

    private readonly SqlServerTenantDatabase _database;
    private int _orderNumber;

    public LiveScreenPrintStatusSqlServerTests(SqlServerTenantDatabase database)
    {
        _database = database;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheWarningIsCountedAndMarked_OnSqlServer()
    {
        await using (var db = _database.Open())
        {
            await db.PrintJobs.ExecuteDeleteAsync(Ct);
            await db.OrderItemOptions.ExecuteDeleteAsync(Ct);
            await db.OrderItems.ExecuteDeleteAsync(Ct);
            await db.Orders.ExecuteDeleteAsync(Ct);
        }

        var waiting = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(waiting, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-2));
        var stuck = await SeedOrderAsync(OrderStatus.ReadyForPickup);
        await SeedJobAsync(stuck, PrintJobStatus.Printing, createdAt: Now.AddMinutes(-6), lockedAt: Now.AddMinutes(-4));
        // Taken without a recorded claim time (older rows): the last change stands in for it.
        var stuckWithoutClaimTime = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(stuckWithoutClaimTime, PrintJobStatus.Printing, createdAt: Now.AddMinutes(-9), updatedAt: Now.AddMinutes(-8), noClaimTime: true);
        var failed = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(failed, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-20), updatedAt: Now.AddMinutes(-19));

        // Not problems: printed again after failing, a cancelled order, a fresh receipt, an old failure.
        var reprinted = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(reprinted, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-30), updatedAt: Now.AddMinutes(-29), version: 2);
        await SeedJobAsync(reprinted, PrintJobStatus.Printed, createdAt: Now.AddMinutes(-28), updatedAt: Now.AddMinutes(-28), version: 4);
        var cancelled = await SeedOrderAsync(OrderStatus.Cancelled);
        await SeedJobAsync(cancelled, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-20), updatedAt: Now.AddMinutes(-19));
        var fresh = await SeedOrderAsync(OrderStatus.New);
        await SeedJobAsync(fresh, PrintJobStatus.Pending, createdAt: Now.AddSeconds(-30));
        var old = await SeedOrderAsync(OrderStatus.Delivered);
        await SeedJobAsync(old, PrintJobStatus.Failed, createdAt: Now.AddHours(-5), updatedAt: Now.AddHours(-4));

        // Not a problem either: it waited when its order was delivered, so it will not be printed (WAS-341).
        var delivered = await SeedOrderAsync(OrderStatus.Delivered);
        await SeedJobAsync(delivered, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-70));

        // Many orders on the screen, so their ids travel as one parameter whatever their number.
        var onScreen = new List<Guid> { waiting, stuck, stuckWithoutClaimTime, failed, reprinted, cancelled, fresh, old, delivered };
        onScreen.AddRange(Enumerable.Range(0, 300).Select(_ => Guid.NewGuid()));

        var devices = new FakePrintBridgeDevices();
        devices.Add(Guid.Empty, "Kitchen", lastSeenAtUtc: Now.AddSeconds(-5));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var reading = await new LiveScreenPrintStatusReader(_database.Instance("live-screen"), devices, cache, NullLogger<LiveScreenPrintStatusReader>.Instance)
            .ReadAsync(Guid.Empty, onScreen, Now, Ct);

        Assert.Equal(new LiveScreenPrintingStatus(1, 2, 1, LiveScreenPrintBridgePresence.Seen) { WaitingOrderNumber = 1 }, reading.Status);
        Assert.Equal(
            new Dictionary<Guid, LiveScreenReceiptProblem>
            {
                [waiting] = LiveScreenReceiptProblem.Waiting,
                [stuck] = LiveScreenReceiptProblem.Stuck,
                [stuckWithoutClaimTime] = LiveScreenReceiptProblem.Stuck,
                [failed] = LiveScreenReceiptProblem.Failed
            },
            reading.OrderProblems);
    }

    private async Task<Guid> SeedOrderAsync(OrderStatus status)
    {
        var id = Guid.NewGuid();
        var code = "print-sql-" + ++_orderNumber;
        await using var db = _database.Open();
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = "Yemeksepeti:" + code,
            InternalStatus = status,
            PlatformStatus = "Created",
            CustomerName = "Test Customer",
            CustomerPhone = "+905550000000",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = Now.AddMinutes(-15),
            ReceivedAt = Now.AddMinutes(-15),
            DeliveredAt = status == OrderStatus.Delivered ? Now.AddMinutes(-1) : null,
            WaslaOrderNumber = _orderNumber,
            WaslaOrderNumberSequence = 0
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task SeedJobAsync(
        Guid orderId,
        PrintJobStatus status,
        DateTime createdAt,
        DateTime? updatedAt = null,
        DateTime? lockedAt = null,
        long version = 1,
        bool noClaimTime = false)
    {
        await using var db = _database.Open();
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = orderId,
            Type = PrintJobType.Receipt,
            Status = status,
            PayloadJson = "{}",
            CreatedAt = createdAt,
            UpdatedAt = updatedAt ?? lockedAt ?? createdAt,
            LockedAt = noClaimTime || status == PrintJobStatus.Pending ? null : lockedAt ?? createdAt,
            StatusVersion = version
        });
        await db.SaveChangesAsync(Ct);
    }
}
