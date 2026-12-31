using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-319: no platform reports a Yemeksepeti delivery, so the Worker's pass over a restaurant closes such an order one hour
/// after it left. Everything else stays as it is: a pickup, a Trendyol GO order, an order that has not left, and an order
/// that left less than an hour ago. SQLite with the production model; the races run on SQL Server in
/// <see cref="OrderActionConcurrencySqlServerTests"/>.
/// </summary>
public sealed class UnreportedDeliveryClosingTests : IDisposable
{
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    /// <summary>
    /// Whoever carried it, a Yemeksepeti delivery closes at one hour and not before: once, with one new version and one
    /// notification, and without a delivery time, because nobody knows it. The restaurant needs no connection for it.
    /// </summary>
    [Theory]
    [InlineData(OrderFulfillmentMode.RestaurantCourier)]
    [InlineData(OrderFulfillmentMode.PlatformCourier)]
    [InlineData(null)]
    public async Task AYemeksepetiDelivery_ClosesOneHourAfterItLeft_WithoutADeliveryTime(OrderFulfillmentMode? mode)
    {
        var left = _clock.UtcNow;
        var orderId = await SeedAsync(FoodPlatform.Yemeksepeti, mode, OrderStatus.OnTheWay, left);

        _clock.Now = _clock.Now.AddMinutes(59);
        await PassAsync();
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(orderId)).InternalStatus);
        Assert.Empty(_notifier.Changes);

        _clock.Now = _clock.Now.AddMinutes(1);
        await PassAsync();
        await PassAsync();

        var closed = await ReadAsync(orderId);
        Assert.Equal(OrderStatus.Delivered, closed.InternalStatus);
        Assert.Null(closed.DeliveredAt);
        Assert.Null(closed.DeliveredAtSource);
        Assert.Equal(_clock.UtcNow, closed.UpdatedAt);
        Assert.Equal(2, closed.ChangeVersion);
        Assert.Equal([new OrderChanged(orderId, 2)], _notifier.Changes);
    }

    /// <summary>
    /// Nobody knows when such an order was delivered, so its closing decides about its receipt (WAS-341): one that still
    /// waited for Print Bridge then is not printed any more, one an operator asks for afterwards is.
    /// </summary>
    [Fact]
    public async Task TheClosing_StopsAReceiptThatStillWaited_AndNotOneAskedForLater()
    {
        var orderId = await SeedAsync(FoodPlatform.Yemeksepeti, null, OrderStatus.OnTheWay, _clock.UtcNow);
        var waiting = await SeedReceiptAsync(orderId);
        _clock.Now = _clock.Now.AddHours(1);
        await PassAsync();
        _clock.Now = _clock.Now.AddMinutes(1);
        var asked = await SeedReceiptAsync(orderId);

        var bridge = new PrintBridgeJobService(_databases, _notifier, NullLogger<PrintBridgeJobService>.Instance);
        Assert.Equal(PrintJobClaimResult.Skipped, (await bridge.TryMarkPrintingAsync(_tenantId, waiting, "Kitchen", null, Ct)).Result);
        Assert.Equal(PrintJobClaimResult.Claimed, (await bridge.TryMarkPrintingAsync(_tenantId, asked, "Kitchen", null, Ct)).Result);
    }

    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.PlatformCourier, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.TrendyolYemek, null, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.CustomerPickup, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.New)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.Preparing)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.Cancelled)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.Failed)]
    public async Task AnyOtherOrder_StaysAsItIs_HoweverOld(FoodPlatform platform, OrderFulfillmentMode? mode, OrderStatus status)
    {
        var orderId = await SeedAsync(platform, mode, status, _clock.UtcNow.AddDays(-2));

        await PassAsync();

        var order = await ReadAsync(orderId);
        Assert.Equal(status, order.InternalStatus);
        Assert.Equal(1, order.ChangeVersion);
        Assert.Empty(_notifier.Changes);
    }

    /// <summary>
    /// "On the way" whose answer was lost keeps the order Ready with the step recorded, and it is never sent again. The
    /// restaurant said its courier left, so the hour counts from that call; a pickup's lost completion is not touched.
    /// </summary>
    [Fact]
    public async Task ADepartureWhoseAnswerWasLost_ClosesOneHourAfterTheCall()
    {
        var orderId = await SeedAsync(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup,
            _clock.UtcNow.AddHours(-3), callTarget: OrderStatus.OnTheWay, callStartedAt: _clock.UtcNow);
        var pickup = await SeedAsync(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup,
            _clock.UtcNow.AddHours(-3), callTarget: OrderStatus.Delivered, callStartedAt: _clock.UtcNow);

        _clock.Now = _clock.Now.AddMinutes(59);
        await PassAsync();
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(orderId)).InternalStatus);
        _clock.Now = _clock.Now.AddMinutes(1);
        await PassAsync();

        var closed = await ReadAsync(orderId);
        Assert.Equal(OrderStatus.Delivered, closed.InternalStatus);
        Assert.Null(closed.DeliveredAt);
        Assert.Null(closed.DeliveredAtSource);
        Assert.Null(closed.ProviderCallTarget);
        Assert.Null(closed.ProviderCallStartedAt);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(pickup)).InternalStatus);
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(pickup)).ProviderCallTarget);
    }

    /// <summary>A pass closes a bounded number, oldest first; the next pass takes the rest.</summary>
    [Fact]
    public async Task MoreDueOrdersThanOnePassTakes_AreFinishedByTheNextPass()
    {
        var newest = await SeedAsync(FoodPlatform.Yemeksepeti, null, OrderStatus.OnTheWay, _clock.UtcNow.AddHours(-1));
        for (var i = 0; i < UnreportedDeliveryCloser.BatchSize; i++)
            await SeedAsync(FoodPlatform.Yemeksepeti, null, OrderStatus.OnTheWay, _clock.UtcNow.AddHours(-2).AddSeconds(i));

        await PassAsync();
        Assert.Equal(UnreportedDeliveryCloser.BatchSize, _notifier.Changes.Count);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(newest)).InternalStatus);

        await PassAsync();
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(newest)).InternalStatus);
    }

    /// <summary>
    /// A failure leaves the order for the next pass, publishes nothing, and does not stop the restaurant's synchronization:
    /// the pass still answers.
    /// </summary>
    [Theory]
    [InlineData("UPDATE \"Orders\"")]
    [InlineData("SELECT \"o\".\"Id\"")]
    public async Task AFailure_LeavesTheOrderForTheNextPass_AndNeverStopsTheSynchronization(string failingSql)
    {
        var orderId = await SeedAsync(FoodPlatform.Yemeksepeti, null, OrderStatus.OnTheWay, _clock.UtcNow.AddHours(-1));
        _databases.FailNextStatementContaining = failingSql;

        var result = await PassAsync();

        Assert.Null(_databases.FailNextStatementContaining);
        Assert.Equal(_tenantId, result.TenantId);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(orderId)).InternalStatus);
        Assert.Equal(1, (await ReadAsync(orderId)).ChangeVersion);
        Assert.Empty(_notifier.Changes);

        await PassAsync();
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(orderId)).InternalStatus);
        Assert.Single(_notifier.Changes);
    }

    /// <summary>One Worker pass over the restaurant, which has no connection.</summary>
    private Task<OrderSyncTenantResult> PassAsync() =>
        new OrderSyncService(
            _databases,
            [],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutomation(),
            new NoAutomation(),
            _notifier,
            NullLogger<OrderSyncService>.Instance,
            time: _clock).SyncTenantWithResultAsync(_tenantId, Ct);

    private async Task<Guid> SeedAsync(
        FoodPlatform platform,
        OrderFulfillmentMode? mode,
        OrderStatus status,
        DateTime updatedAt,
        OrderStatus? callTarget = null,
        DateTime? callStartedAt = null)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var id = Guid.NewGuid();
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = platform,
            ExternalOrderId = $"ext-{id:N}",
            ExternalOrderCode = $"code-{id:N}"[..16],
            IdempotencyKey = $"{platform}:{id:N}",
            InternalStatus = status,
            PlatformStatus = "synthetic",
            FulfillmentMode = mode,
            CustomerName = "Deneme Müşteri",
            TotalAmount = 100m,
            ReceivedAt = updatedAt,
            RawPayloadJson = "{}",
            ProviderCallTarget = callTarget,
            ProviderCallStartedAt = callStartedAt,
            ChangeVersion = 1,
            CreatedAt = updatedAt,
            UpdatedAt = updatedAt
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Guid> SeedReceiptAsync(Guid orderId)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var job = new PrintJob { OrderId = orderId, Type = PrintJobType.Receipt, PayloadJson = "{}", CreatedAt = _clock.UtcNow, UpdatedAt = _clock.UtcNow };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<Order> ReadAsync(Guid orderId)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
    }

    private sealed class RecordingNotifier : ITenantChangeNotifier
    {
        private readonly ConcurrentQueue<TenantChange> _changes = new();

        public IReadOnlyList<TenantChange> Changes => _changes.ToList();

        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            _changes.Enqueue(change);
            return Task.CompletedTask;
        }
    }

    private sealed class NoAutomation : IOrderAutoApproveService, IOrderReceiptCreationService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }
}
