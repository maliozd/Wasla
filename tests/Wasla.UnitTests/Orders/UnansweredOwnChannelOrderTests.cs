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
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-417: nobody but Wasla ends an own-channel order that the restaurant does not answer, so the Worker's pass over the
/// restaurant cancels it ten minutes after it was placed. The restaurant has no connection. Platform orders and answered
/// orders stay as they are. SQLite with the production model; the race with an approval runs on SQL Server in
/// <see cref="OrderActionConcurrencySqlServerTests"/>.
/// </summary>
public sealed class UnansweredOwnChannelOrderTests : IDisposable
{
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly NoAutomation _automation = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    /// <summary>At ten minutes and not before, once: one version, one notification, no receipt, and nobody named as its rejecter.</summary>
    [Theory]
    [InlineData(OrderFulfillmentMode.CustomerPickup)]
    [InlineData(OrderFulfillmentMode.RestaurantCourier)]
    public async Task AnUnansweredOrder_IsCancelledTenMinutesAfterItWasPlaced(OrderFulfillmentMode mode)
    {
        var orderId = await SeedAsync(o =>
        {
            o.FulfillmentMode = mode;
            o.FirstReceiptDue = true;
            o.AutoApproveState = OrderAutoApproveState.Due;
        });

        // The approval it still waits for is run by the recovery, which has its own tests; here it never answers.
        _clock.Now = _clock.Now.AddMinutes(10).AddSeconds(-1);
        await PassAsync();
        Assert.Equal(OrderStatus.New, (await ReadAsync(orderId)).InternalStatus);
        Assert.Empty(_notifier.Changes);

        _clock.Now = _clock.Now.AddSeconds(1);
        await PassAsync();
        await PassAsync();

        var order = await ReadAsync(orderId);
        Assert.Equal((OrderStatus.Cancelled, 2L), (order.InternalStatus, order.ChangeVersion));
        Assert.Equal((_clock.UtcNow, OrderMilestoneSource.AutomaticCancellation), (order.CancelledAt, order.CancelledAtSource));
        Assert.Equal(OrderCancellationOrigin.NotAnswered, order.CancellationOrigin);
        Assert.Null(order.CancellationReasonPlatform);
        Assert.Null(order.CancellationReasonCode);
        Assert.Null(order.AcceptedAt);
        Assert.Null(order.AutoApproveState);
        Assert.False(order.FirstReceiptDue);
        Assert.Equal(_clock.UtcNow, order.UpdatedAt);
        Assert.Equal([new OrderChanged(orderId, 2)], _notifier.Changes);
        Assert.Empty(_automation.Receipts);
    }

    /// <summary>The same clock as the warning: the order time, without one the arrival, and a pre-order's arrival.</summary>
    [Fact]
    public async Task TheTimeRunsFromTheMomentTheWarningUses()
    {
        var placedLongAgo = await SeedAsync(o => o.CreatedAtPlatform = _clock.UtcNow.AddMinutes(-10));
        var withoutAnOrderTime = await SeedAsync(o => (o.CreatedAtPlatform, o.ReceivedAt) = (null, _clock.UtcNow.AddMinutes(-10)));
        var preOrder = await SeedAsync(o => (o.IsPreOrder, o.CreatedAtPlatform) = (true, _clock.UtcNow.AddHours(-5)));

        await PassAsync();

        Assert.Equal(OrderStatus.Cancelled, (await ReadAsync(placedLongAgo)).InternalStatus);
        Assert.Equal(OrderStatus.Cancelled, (await ReadAsync(withoutAnOrderTime)).InternalStatus);
        Assert.Equal(OrderStatus.New, (await ReadAsync(preOrder)).InternalStatus);
    }

    [Theory]
    [InlineData(FoodPlatform.OwnChannel, OrderStatus.Preparing)]
    [InlineData(FoodPlatform.OwnChannel, OrderStatus.ReadyForPickup)]
    [InlineData(FoodPlatform.OwnChannel, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.OwnChannel, OrderStatus.Delivered)]
    [InlineData(FoodPlatform.OwnChannel, OrderStatus.Cancelled)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderStatus.New)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderStatus.New)]
    public async Task AnyOtherOrder_StaysAsItIs_HoweverOld(FoodPlatform platform, OrderStatus status)
    {
        var orderId = await SeedAsync(o => (o.Platform, o.InternalStatus, o.CreatedAtPlatform) = (platform, status, _clock.UtcNow.AddDays(-2)));

        await PassAsync();

        var order = await ReadAsync(orderId);
        Assert.Equal((status, 1L), (order.InternalStatus, order.ChangeVersion));
        Assert.Null(order.CancellationOrigin);
        Assert.Empty(_notifier.Changes);
    }

    /// <summary>A pass cancels a bounded number, oldest first; the next pass takes the rest.</summary>
    [Fact]
    public async Task MoreDueOrdersThanOnePassTakes_AreFinishedByTheNextPass()
    {
        var newest = await SeedAsync(o => o.ReceivedAt = _clock.UtcNow.AddMinutes(-10));
        for (var i = 0; i < UnansweredOrderCanceller.BatchSize; i++)
        {
            var receivedAt = _clock.UtcNow.AddHours(-1).AddSeconds(i);
            await SeedAsync(o => o.ReceivedAt = receivedAt);
        }

        await PassAsync();
        Assert.Equal(UnansweredOrderCanceller.BatchSize, _notifier.Changes.Count);
        Assert.Equal(OrderStatus.New, (await ReadAsync(newest)).InternalStatus);

        await PassAsync();
        Assert.Equal(OrderStatus.Cancelled, (await ReadAsync(newest)).InternalStatus);
    }

    /// <summary>A failure leaves the order for the next pass, publishes nothing, and does not stop the restaurant's synchronization.</summary>
    [Fact]
    public async Task AFailure_LeavesTheOrderForTheNextPass_AndNeverStopsTheSynchronization()
    {
        var orderId = await SeedAsync(o => o.CreatedAtPlatform = _clock.UtcNow.AddMinutes(-11));
        _databases.FailNextStatementContaining = "UPDATE \"Orders\"";

        var result = await PassAsync();

        Assert.Null(_databases.FailNextStatementContaining);
        Assert.Equal(_tenantId, result.TenantId);
        var left = await ReadAsync(orderId);
        Assert.Equal((OrderStatus.New, 1L), (left.InternalStatus, left.ChangeVersion));
        Assert.Empty(_notifier.Changes);

        await PassAsync();
        Assert.Equal(OrderStatus.Cancelled, (await ReadAsync(orderId)).InternalStatus);
        Assert.Single(_notifier.Changes);
    }

    /// <summary>One Worker pass over the restaurant, which has no connection.</summary>
    private Task<OrderSyncTenantResult> PassAsync() =>
        new OrderSyncService(
            _databases,
            [],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            _automation,
            _automation,
            _notifier,
            NullLogger<OrderSyncService>.Instance,
            time: _clock).SyncTenantWithResultAsync(_tenantId, Ct);

    /// <summary>An own-channel order that came in now and waits for an answer, changed by <paramref name="change"/>.</summary>
    private async Task<Guid> SeedAsync(Action<Order> change)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var id = Guid.NewGuid();
        var order = new Order
        {
            Id = id,
            Platform = FoodPlatform.OwnChannel,
            ExternalOrderId = $"own-{id:N}",
            ExternalOrderCode = $"own-{id:N}"[..16],
            IdempotencyKey = $"own:{id:N}",
            InternalStatus = OrderStatus.New,
            PlatformStatus = "synthetic",
            FulfillmentMode = OrderFulfillmentMode.CustomerPickup,
            CustomerName = "Deneme Müşteri",
            TotalAmount = 100m,
            ReceivedAt = _clock.UtcNow,
            RawPayloadJson = "{}",
            ChangeVersion = 1,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        change(order);
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return id;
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
        public List<Guid> Receipts { get; } = [];

        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;

        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct)
        {
            Receipts.Add(orderId);
            return Task.CompletedTask;
        }
    }
}
