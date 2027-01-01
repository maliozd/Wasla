using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The processing of Trendyol GO webhook events (WAS-175) on a real SQL Server, racing checkpointed polling and a second
/// processor from separate contexts and connection pools. One order is stored; auto-approve, the provider-accepted receipt
/// and the new order's live notification run once; nobody fails.
/// </summary>
public sealed class TrendyolGoMealWebhookProcessingRaceSqlServerTests
    : IClassFixture<SqlServerTenantDatabase>, IClassFixture<SqlServerCentralDatabase>
{
    private static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private const string Seller = "107385";
    private const string Store = "1331";

    private readonly SqlServerTenantDatabase _database;
    private readonly SqlServerCentralDatabase _central;
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingReceipts _receipts = new();
    private readonly RecordingAutoApprove _autoApprove = new();

    public TrendyolGoMealWebhookProcessingRaceSqlServerTests(SqlServerTenantDatabase database, SqlServerCentralDatabase central)
    {
        _database = database;
        _central = central;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AWebhookReadAndAPollInsertingTogether_StoreOneOrder_WithEffectsOnce()
    {
        var due = await SeedAsync();
        var packageId = $"MEAL-RACE-{Guid.NewGuid():N}";
        await AddEventsAsync(due, packageId);
        var client = new FakeWindowedClient(Package(packageId));

        // Both reach their order INSERT having read that the order is missing; SQL Server decides the winner.
        var barrier = new OrderInsertBarrier(parties: 2);
        await using var central = _central.Open("worker-webhook");
        var webhook = Processor(central, "worker-webhook", client, barrier).ProcessAsync(due, Ct);
        var polling = Sync("worker-polling", client, barrier).SyncTenantWithResultAsync(due.TenantId, Ct);
        await Task.WhenAll(webhook, polling).WaitAsync(Deadline, Ct);

        Assert.True(barrier.Released, "The webhook and the polling pass never reached their inserts together.");
        Assert.Equal(1, await webhook);
        Assert.Equal(0, (await polling).FailedConnections);
        var order = await AssertStoredOnceAsync(packageId);
        var stored = await central.TrendyolGoWebhookEvents.AsNoTracking().SingleAsync(e => e.ExternalOrderId == packageId, Ct);
        Assert.Equal((ProviderWebhookEventStatus.Processed, "Reconciled", (Guid?)order), (stored.Status, stored.Outcome, stored.OrderId));
        await using var db = _database.Open();
        Assert.Equal(0, (await db.PlatformConnections.AsNoTracking().SingleAsync(Ct)).ConsecutiveFailures);
    }

    /// <summary>
    /// Two Worker processes for a moment, as while a release replaces one: both have read the same events as due and take them
    /// at the same time. Each event goes to one of them, and nothing happens twice.
    /// </summary>
    [Fact]
    public async Task TwoProcessorsTakingTheSameEvents_ProcessEachOnce()
    {
        var due = await SeedAsync();
        var packageIds = Enumerable.Range(0, 6).Select(_ => $"MEAL-TWICE-{Guid.NewGuid():N}").ToArray();
        await AddEventsAsync(due, packageIds);
        var client = new FakeWindowedClient([.. packageIds.Select(Package)]);
        var barrier = new ClaimBarrier(parties: 2);

        var taken = await Task.WhenAll(new[] { "worker-a", "worker-b" }.Select(async instance =>
            {
                await using var central = _central.Open(instance, barrier);
                return await Processor(central, instance, client, new OrderInsertBarrier(parties: 1)).ProcessAsync(due, Ct);
            }))
            .WaitAsync(Deadline, Ct);

        Assert.True(barrier.Released, "The processors never took the first event together.");
        Assert.Equal(packageIds.Length, taken.Sum());
        await using var events = _central.Open();
        var stored = await events.TrendyolGoWebhookEvents.AsNoTracking().Where(e => packageIds.Contains(e.ExternalOrderId)).ToListAsync(Ct);
        Assert.All(stored, e => Assert.Equal((ProviderWebhookEventStatus.Processed, 1), (e.Status, e.Attempts)));
        foreach (var packageId in packageIds)
            await AssertStoredOnceAsync(packageId);
    }

    /// <summary>One order, approved, printed and announced once.</summary>
    private async Task<Guid> AssertStoredOnceAsync(string packageId)
    {
        await using var db = _database.Open();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == packageId, Ct);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Single(_autoApprove.Processed, order.Id);
        Assert.Single(_receipts.Created, order.Id);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
        return order.Id;
    }

    private async Task AddEventsAsync(TrendyolGoWebhookDueConnection due, params string[] packageIds)
    {
        await using var central = _central.Open();
        foreach (var packageId in packageIds)
        {
            central.TrendyolGoWebhookEvents.Add(new TrendyolGoWebhookEvent
            {
                Id = Guid.NewGuid(),
                TenantId = due.TenantId,
                ConnectionId = due.ConnectionId,
                EventType = "created",
                ExternalOrderId = packageId,
                DedupKey = packageId[^40..],
                ReceivedAtUtc = DateTime.UtcNow,
                LastDeliveredAtUtc = DateTime.UtcNow,
                NextAttemptAtUtc = DateTime.UtcNow
            });
        }

        await central.SaveChangesAsync(Ct);
    }

    private TrendyolGoMealWebhookProcessor Processor(CentralDbContext central, string instance, IFoodPlatformClient client, IInterceptor barrier) =>
        new(
            central,
            new InterceptedFactory(_database.ConnectionString(instance), barrier),
            Sync(instance, client, barrier),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new TrendyolGoWebhookReadLimit(TimeProvider.System),
            NullLogger<TrendyolGoMealWebhookProcessor>.Instance,
            TimeProvider.System);

    private async Task<TrendyolGoWebhookDueConnection> SeedAsync()
    {
        await using var db = _database.Open();
        if (!await db.TenantOperationalSettings.AnyAsync(s => s.Id == SettingsId, Ct))
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = SettingsId,
                OperationalMode = TenantOperationalMode.Live,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        if (!await db.PlatformConnections.AnyAsync(c => c.Platform == FoodPlatform.TrendyolYemek, Ct))
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = Guid.NewGuid(),
                Platform = FoodPlatform.TrendyolYemek,
                StoreId = Store,
                SupplierId = Seller,
                EncryptedApiKey = "fake-key",
                EncryptedApiSecret = "fake-secret",
                IsActive = true,
                SyncIntervalSeconds = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(Ct);
        return new TrendyolGoWebhookDueConnection(Guid.NewGuid(), (await db.PlatformConnections.AsNoTracking().SingleAsync(Ct)).Id);
    }

    private OrderSyncService Sync(string instance, IFoodPlatformClient client, IInterceptor barrier) =>
        new(
            new InterceptedFactory(_database.ConnectionString(instance), barrier),
            [client],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            _autoApprove,
            _receipts,
            _notifier,
            NullLogger<OrderSyncService>.Instance);

    private static ExternalOrderDto Package(string packageId) =>
        new(
            ProviderPlatform.TrendyolYemek,
            packageId,
            "946511491",
            DateTime.UtcNow.AddMinutes(-2),
            "Race Customer",
            "0000000000",
            "Synthetic Street 1",
            100m,
            0m,
            0m,
            100m,
            ProviderPaymentMethod.OnlinePayment,
            ProviderPaymentStatus.Paid,
            "Picking",
            "{}",
            [new ExternalOrderItemDto(packageId + "-line-1", "Synthetic drink", 1, 100m, 100m, null, [])])
        {
            ProviderSupplierId = Seller,
            ProviderStoreId = Store
        };

    /// <summary>
    /// Lets each party start its order insert only when every party has reached its own: at the write that takes the
    /// restaurant's number lock (WAS-358), the first of the insert's transaction.
    /// </summary>
    private sealed class OrderInsertBarrier(int parties) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public bool Released => _all.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[OrderNumberCounters]", StringComparison.Ordinal) && !_all.Task.IsCompleted)
            {
                if (Interlocked.Increment(ref _arrived) >= parties)
                    _all.TrySetResult();
                await _all.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }

    /// <summary>Lets the processors take their first event only when all of them are about to.</summary>
    private sealed class ClaimBarrier(int parties) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public bool Released => _all.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Attempts] + 1", StringComparison.Ordinal) && !_all.Task.IsCompleted)
            {
                if (Interlocked.Increment(ref _arrived) >= parties)
                    _all.TrySetResult();
                await _all.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }

    private sealed class InterceptedFactory(string connectionString, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptor).Options));
    }

    private sealed class FakeWindowedClient(params ExternalOrderDto[] packages) : IFoodPlatformClient
    {
        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => TimeSpan.FromHours(1);

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>(packages);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => Task.CompletedTask;
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingNotifier : ITenantChangeNotifier
    {
        private readonly ConcurrentQueue<TenantChange> _changes = new();

        public IReadOnlyList<long> VersionsFor(Guid orderId) =>
            _changes.OfType<OrderChanged>().Where(c => c.OrderId == orderId).Select(c => c.Version).ToList();

        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            _changes.Enqueue(change);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingReceipts : IOrderReceiptCreationService
    {
        private readonly ConcurrentQueue<Guid> _created = new();
        public IReadOnlyList<Guid> Created => _created.ToList();

        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct)
        {
            _created.Enqueue(orderId);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAutoApprove : IOrderAutoApproveService
    {
        private readonly ConcurrentQueue<Guid> _processed = new();
        public IReadOnlyList<Guid> Processed => _processed.ToList();

        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct)
        {
            _processed.Enqueue(orderId);
            return Task.CompletedTask;
        }
    }
}
