using System.Collections.Concurrent;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// One restaurant with couriers (WAS-373): the real delivery and order action services over the given tenant databases,
/// scripted platforms, a recorded notifier and an open courier module. Fictional data only.
/// </summary>
internal sealed class DeliveryTestKit(ITenantDbContextFactory databases, Func<string, ITenantDbContextFactory>? instances = null)
{
    private const string StoreId = "store-kurye";

    public Guid TenantId { get; init; } = Guid.NewGuid();
    public Guid UserId { get; } = Guid.NewGuid();
    public ScriptedPlatform TrendyolGo { get; } = new(ProviderPlatform.TrendyolYemek);
    public ScriptedPlatform Yemeksepeti { get; } = new(ProviderPlatform.Yemeksepeti);
    public RecordingNotifier Notifier { get; } = new();

    /// <summary>Starts at the real time, because the order's own steps use the system clock.</summary>
    public OperationalModeTestClock Clock { get; init; } = new() { Now = DateTimeOffset.UtcNow };
    public bool ModuleOpen { get; set; } = true;

    /// <summary>The gate the delivery service asks instead of <see cref="ModuleOpen"/>, for tests of the real one (WAS-381).</summary>
    public ICourierModuleGate? Module { get; set; }
    public bool OrdersTenant { get; set; } = true;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ScriptedPlatform Platform(FoodPlatform platform) => platform == FoodPlatform.Yemeksepeti ? Yemeksepeti : TrendyolGo;

    public ITenantDbContextFactory Databases(string instance) => instances?.Invoke(instance) ?? databases;

    /// <summary>The order's own steps, as one application instance.</summary>
    /// <param name="over">The instance's databases instead of its own ones, for a process that stops.</param>
    public OrderActionService Orders(string instance = "orders", ITenantDbContextFactory? over = null) =>
        new(over ?? Databases(instance), [TrendyolGo, Yemeksepeti], new PassthroughSecrets(), Notifier, NullLogger<OrderActionService>.Instance);

    /// <inheritdoc cref="Orders"/>
    public DeliveryService Deliveries(string instance = "deliveries", ITenantDbContextFactory? over = null, TimeProvider? clock = null) =>
        new(Module ?? new Gate(this), new Products(this), over ?? Databases(instance), Orders(instance, over), Notifier, clock ?? Clock, NullLogger<DeliveryService>.Instance);

    /// <summary>The steps of couriers' phones (WAS-428), as one application instance.</summary>
    /// <param name="turns">What several calls of one process share. Without it every call is a process of its own.</param>
    public CourierStepService Steps(string instance = "phone", ITenantDbContextFactory? over = null, CourierStepTurns? turns = null) =>
        new(over ?? Databases(instance), Deliveries(instance, over), turns ?? new CourierStepTurns(), Clock, NullLogger<CourierStepService>.Instance);

    /// <summary>A Worker's two passes over the phones' reports. Returns how many it finished.</summary>
    /// <param name="ahead">How far the Worker's clock is ahead of the kit's.</param>
    public async Task<int> FinishReportsAsync(string instance = "worker", TimeSpan ahead = default, ITenantDbContextFactory? over = null)
    {
        var finisher = Finisher(instance, ahead, over);
        return (await finisher.RecordDueAsync(TenantId, Ct)).Finished + await finisher.TellDueAsync(TenantId, Ct);
    }

    /// <summary>The Worker's passes one by one.</summary>
    /// <inheritdoc cref="FinishReportsAsync" path="/param"/>
    public CourierReportFinisher Finisher(string instance = "worker", TimeSpan ahead = default, ITenantDbContextFactory? over = null)
    {
        var clock = new OperationalModeTestClock { Now = Clock.Now + ahead };
        return new(over ?? Databases(instance), Deliveries(instance, over, clock), clock, NullLogger<CourierReportFinisher>.Instance);
    }

    /// <summary>What the restaurant's screens read.</summary>
    public DeliveryReader Screen(string instance = "screen") => new(new Gate(this), Databases(instance), NullLogger<DeliveryReader>.Instance);

    /// <summary>What a courier's phone reads. It asks CentralDb only for the restaurant's name, which these tests do not.</summary>
    public CourierPhoneReader PhoneReader(string instance = "phone") => new(null!, Databases(instance), Clock);

    public ConnectedCourier Phone(Guid courierId) => new(TenantId, courierId, "Kurgu Kurye");

    public CourierStep Step(Guid courierId, Guid? operationId = null) => new(TenantId, courierId, operationId ?? Guid.NewGuid());

    /// <summary>A package on the road with the courier.</summary>
    public async Task<(Guid OrderId, Guid DeliveryId)> OnTheRoadAsync(Guid courierId, FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        var orderId = await OrderAsync(platform);
        var deliveryId = await AssignAsync(courierId, orderId);
        Assert.Equal(DeliveryOutcome.Done, await LeaveAsync(courierId, deliveryId));
        return (orderId, deliveryId);
    }

    /// <summary>Gives a departure that was just recorded the kit's time. The order's own steps, which record it, use the system clock.</summary>
    public async Task LeftNowAsync(Guid deliveryId)
    {
        var (delivery, leftAt) = (await ReadDeliveryAsync(deliveryId), Clock.UtcNow);
        await using var db = await OpenAsync();
        await db.Deliveries.Where(d => d.Id == deliveryId).ExecuteUpdateAsync(
            s => s.SetProperty(d => d.UpdatedAt, leftAt).SetProperty(d => d.DepartedAt, d => d.DepartedAt == null ? null : leftAt), Ct);
        await db.DeliveryTrips.Where(t => t.Id == delivery.TripId).ExecuteUpdateAsync(s => s.SetProperty(t => t.StartedAt, leftAt), Ct);
        await db.Orders.Where(o => o.Id == delivery.OrderId).ExecuteUpdateAsync(
            s => s.SetProperty(o => o.OnTheWayAt, o => o.OnTheWayAt == null ? null : leftAt), Ct);
    }

    public async Task<List<CourierOperation>> OperationsAsync(Guid courierId)
    {
        await using var db = await OpenAsync();
        return await db.CourierOperations.AsNoTracking().Where(o => o.CourierId == courierId).OrderBy(o => o.Id).ToListAsync(Ct);
    }

    public Task<TenantDbContext> OpenAsync(string instance = "inspector") => Databases(instance).CreateAsync(TenantId, Ct);

    /// <summary>The Worker's closing pass at the kit's clock. Returns how many orders it closed.</summary>
    public async Task<int> CloseDueAsync(string instance = "worker")
    {
        await using var db = await OpenAsync(instance);
        return await UnreportedDeliveryCloser.CloseDueAsync(TenantId, db, Clock.UtcNow, Notifier, NullLogger.Instance, Ct);
    }

    /// <summary>A status the platform reported for a stored order, through the shared ingestion.</summary>
    public async Task PlatformReportsAsync(Guid orderId, OrderStatus status, string instance = "sync")
    {
        await using var db = await OpenAsync(instance);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(c => c.Platform == order.Platform, Ct);
        await Ingestion().ApplyStatusObservationAsync(
            TenantId, db, connection, new OrderStatusObservation(order.Platform, order.ExternalOrderId, status, null), milestonesObservedLive: true, Ct);
    }

    /// <summary>The whole order as the platform reports it, with a provider status, through the shared ingestion.</summary>
    public async Task PlatformSendsAsync(Guid orderId, string providerStatus)
    {
        await using var db = await OpenAsync("sync");
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(c => c.Platform == order.Platform, Ct);
        await Ingestion().IngestPackageAsync(
            TenantId,
            db,
            connection,
            new ExternalOrderDto(
                order.Platform == FoodPlatform.Yemeksepeti ? ProviderPlatform.Yemeksepeti : ProviderPlatform.TrendyolYemek,
                order.ExternalOrderId, order.ExternalOrderCode, null, order.CustomerName, order.CustomerPhone, order.CustomerAddress,
                100m, 0m, 0m, 100m, ProviderPaymentMethod.CreditCard, ProviderPaymentStatus.Paid, providerStatus, "{}",
                [new ExternalOrderItemDto("line-1", "Lahmacun", 1, 100m, 100m, null, [])]),
            milestonesObservedLive: true,
            Ct);
    }

    private OrderIngestion Ingestion() =>
        new(new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance), new NoAutomation(), new NoAutomation(), Notifier, NullLogger.Instance, Clock);

    public async Task<Guid> CourierAsync(string name = "Emre Örnek", bool removed = false)
    {
        await using var db = await OpenAsync();
        var courier = new Courier { Name = name, RemovedAt = removed ? DateTime.UtcNow : null };
        db.Couriers.Add(courier);
        await db.SaveChangesAsync(Ct);
        return courier.Id;
    }

    public async Task<Guid> OrderAsync(
        FoodPlatform platform = FoodPlatform.TrendyolYemek,
        OrderStatus status = OrderStatus.ReadyForPickup,
        OrderFulfillmentMode? mode = OrderFulfillmentMode.RestaurantCourier)
    {
        await using var db = await OpenAsync();
        if (!await db.PlatformConnections.AnyAsync(c => c.Platform == platform, Ct))
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = platform,
                StoreId = StoreId,
                EncryptedApiKey = "fake-key",
                EncryptedApiSecret = "fake-secret",
                IsActive = true
            });
        }

        var id = Guid.NewGuid();
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = platform,
            FulfillmentMode = mode,
            ExternalOrderId = $"ext-{id:N}",
            ExternalOrderCode = $"code-{id:N}"[..16],
            IdempotencyKey = OrderIngestion.IdempotencyKey(platform, $"ext-{id:N}"),
            StoreId = StoreId,
            InternalStatus = status,
            PlatformStatus = "synthetic",
            CustomerName = "Kurgu Müşteri",
            CustomerPhone = "",
            CustomerAddress = "Deneme Sokağı 1",
            TotalAmount = 100m,
            ReceivedAt = DateTime.UtcNow,
            RawPayloadJson = "{}",
            ChangeVersion = 1
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>Gives one order to the courier and returns the delivery.</summary>
    public async Task<Guid> AssignAsync(Guid courierId, Guid orderId)
    {
        var result = Assert.Single(await Deliveries().AssignAsync(TenantId, courierId, [orderId], UserId, Ct));
        Assert.Equal(DeliveryOutcome.Done, result.Outcome);
        return result.DeliveryId!.Value;
    }

    public async Task<DeliveryOutcome> LeaveAsync(Guid courierId, Guid deliveryId, string instance = "deliveries") =>
        Assert.Single(await Deliveries(instance).StartTripAsync(TenantId, courierId, [deliveryId], DeliveryActor.Courier(courierId), Ct)).Outcome;

    /// <summary>An order whose package left and came back undelivered.</summary>
    public async Task<(Guid OrderId, Guid DeliveryId)> CameBackAsync(Guid courierId, FoodPlatform platform, bool platformSilent = false)
    {
        var orderId = await OrderAsync(platform);
        var deliveryId = await AssignAsync(courierId, orderId);
        if (platformSilent)
            Platform(platform).FailNext(ScriptedPlatform.NoAnswer);
        Assert.Equal(platformSilent ? DeliveryOutcome.DoneWithoutPlatformAnswer : DeliveryOutcome.Done, await LeaveAsync(courierId, deliveryId));
        Assert.Equal(
            DeliveryOutcome.Done,
            await Deliveries().ReportUndeliveredAsync(TenantId, deliveryId, UndeliveredReason.CustomerUnreachable, DeliveryActor.Courier(courierId), Ct));
        return (orderId, deliveryId);
    }

    public async Task<Order> ReadOrderAsync(Guid orderId)
    {
        await using var db = await OpenAsync();
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
    }

    public async Task<Delivery> ReadDeliveryAsync(Guid deliveryId)
    {
        await using var db = await OpenAsync();
        return await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId, Ct);
    }

    public async Task<List<DeliveryTrip>> TripsAsync(Guid courierId)
    {
        await using var db = await OpenAsync();
        return await db.DeliveryTrips.AsNoTracking().Where(t => t.CourierId == courierId).OrderBy(t => t.StartedAt).ToListAsync(Ct);
    }

    /// <summary>The delivery's history as "Kind by Actor", in order.</summary>
    public async Task<List<string>> HistoryAsync(Guid deliveryId)
    {
        await using var db = await OpenAsync();
        var events = await db.DeliveryEvents.AsNoTracking().Where(e => e.DeliveryId == deliveryId).OrderBy(e => e.Id).ToListAsync(Ct);
        Assert.All(events, e => Assert.Equal(DateTime.UtcNow, e.OccurredAt, TimeSpan.FromDays(2)));
        return events.Select(e => $"{e.Kind} by {e.ActorKind}{(e.ActorId is null ? "" : " " + NameOf(e))}").ToList();
    }

    private string NameOf(DeliveryEvent change) => change.ActorId == UserId ? "user" : "courier";

    private sealed class Gate(DeliveryTestKit kit) : ICourierModuleGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(kit.ModuleOpen && tenantId == kit.TenantId);
    }

    private sealed class Products(DeliveryTestKit kit) : ITenantProductReader
    {
        public Task<bool> IsOrdersTenantAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(kit.OrdersTenant);
        public Task<bool> IsActiveOrdersTenantAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(kit.OrdersTenant);
        public Task<IReadOnlyList<Guid>> ListActiveOrdersTenantIdsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([kit.TenantId]);
    }

    private sealed class NoAutomation : IOrderAutoApproveService, IOrderReceiptCreationService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }
}

internal sealed class RecordingNotifier : ITenantChangeNotifier
{
    private readonly ConcurrentQueue<TenantChange> _changes = new();
    private Action? _next;

    /// <summary>Runs once, when the next change is announced, which is right after it was saved.</summary>
    public void OnNext(Action action) => _next = action;

    public IReadOnlyList<long> VersionsFor(Guid orderId) =>
        _changes.OfType<OrderChanged>().Where(c => c.OrderId == orderId).Select(c => c.Version).ToList();

    public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
    {
        _changes.Enqueue(change);
        Interlocked.Exchange(ref _next, null)?.Invoke();
        return Task.CompletedTask;
    }
}

/// <summary>A platform that records every lifecycle call and can refuse, lose its answer, or hold a call.</summary>
internal sealed class ScriptedPlatform(ProviderPlatform platform) : IFoodPlatformClient
{
    private readonly ConcurrentQueue<(string ExternalOrderId, string Step)> _calls = new();
    private readonly ConcurrentQueue<Func<Exception>?> _failures = new();
    private TaskCompletionSource? _entered;
    private TaskCompletionSource? _release;

    public static Exception Refused() => new HttpRequestException("refused", null, HttpStatusCode.Unauthorized);
    public static Exception NoAnswer() => new TimeoutException("no answer");

    public ProviderPlatform Platform => platform;
    public TimeSpan? MaxFetchWindow => null;

    /// <summary>What the next call throws; null lets that call succeed.</summary>
    public void FailNext(Func<Exception>? failure) => _failures.Enqueue(failure);

    /// <summary>Holds the next calls until <see cref="Release"/>; the task ends when the first one has arrived.</summary>
    public Task Hold()
    {
        _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _entered.Task;
    }

    public void Release() => _release!.TrySetResult();

    public IReadOnlyList<string> CallsFor(Guid orderId) =>
        _calls.Where(c => c.ExternalOrderId == $"ext-{orderId:N}").Select(c => c.Step).ToList();

    public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>([]);

    public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => Act(externalOrderId, "accept");
    public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Act(externalOrderId, "ready");
    public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Act(externalOrderId, "left");
    public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Act(externalOrderId, "delivered");
    public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Act(order.ExternalOrderId, "reject");

    private async Task Act(string externalOrderId, string step)
    {
        _calls.Enqueue((externalOrderId, step));
        _entered?.TrySetResult();
        if (_release is { } release)
            await release.Task.ConfigureAwait(false);
        if (_failures.TryDequeue(out var failure) && failure is not null)
            throw failure();
    }
}
