using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Worker's service for Trendyol GO webhook events (WAS-175), as Wasla.Worker registers it: restaurants side by side, a
/// stuck one never in the way of another. SQLite and a fake Trendyol GO client; every value is invented.
/// </summary>
public sealed class TrendyolGoMealWebhookWorkerTests : IAsyncDisposable
{
    // An upper bound only; nothing waits for it to pass.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly FakeClient _client = new();
    private readonly CancellationTokenSource _host = new();
    private ServiceProvider? _services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _host.CancelAsync();
        if (_services is not null)
            await _services.DisposeAsync();
        _host.Dispose();
        _tenants.Dispose();
        _central.Dispose();
    }

    /// <summary>Trendyol GO does not answer for one restaurant, or its database does not open: the others go on.</summary>
    [Theory]
    [InlineData("provider")]
    [InlineData("database")]
    public async Task AStuckRestaurant_DelaysNoOther(string stuckAt)
    {
        var stuck = AddRestaurant("7001");
        var other = AddRestaurant("7002");
        if (stuckAt == "provider")
            _client.Hang("7001");
        else
            _tenants.Override(stuck.TenantId, async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });
        // The stuck one waits longest, so it is started first.
        await AddEventAsync(stuck, "pkg-stuck", minutesAgo: 1);
        await AddEventAsync(other, "pkg-1");
        var worker = Worker();

        await worker.StartDueAsync(_host.Token);
        await UntilAsync(async () => await StatusAsync("pkg-1") == ProviderWebhookEventStatus.Processed);
        // Started first, but the two run side by side: the other one can be done before this one has taken its event.
        await UntilAsync(async () => await StatusAsync("pkg-stuck") == ProviderWebhookEventStatus.Processing);

        // It still hangs, and the next look serves the other one again without starting it a second time.
        await AddEventAsync(other, "pkg-2");
        await worker.StartDueAsync(_host.Token);
        await UntilAsync(async () => await StatusAsync("pkg-2") == ProviderWebhookEventStatus.Processed);
        Assert.Equal((ProviderWebhookEventStatus.Processing, 1), await StateAsync("pkg-stuck"));
        Assert.Equal(stuckAt == "provider" ? 1 : 0, _client.Fetches.Count(store => store == "7001"));

        // The host stops: the hanging run ends with it, and its event is free again when the claim ends.
        await _host.CancelAsync();
        await worker.WhenIdleAsync().WaitAsync(Deadline, Ct);
        Assert.Equal(ProviderWebhookEventStatus.Processing, await StatusAsync("pkg-stuck"));
    }

    /// <summary>A run that hangs ends with its time limit; the event has failed once and is tried again.</summary>
    [Fact]
    public async Task ARunThatHangs_EndsWithItsLimit()
    {
        var restaurant = AddRestaurant("7001");
        _client.Hang("7001");
        await AddEventAsync(restaurant, "pkg-hang");
        // The limit of 90 seconds passes in 0.3.
        var worker = Worker(new FastTimers(300));

        await worker.StartDueAsync(_host.Token);
        await worker.WhenIdleAsync().WaitAsync(Deadline, Ct);

        Assert.Equal((ProviderWebhookEventStatus.Pending, 1), await StateAsync("pkg-hang"));
    }

    [Fact]
    public async Task MoreRestaurantsThanPlaces_AreAllServed_FiveAtOnce()
    {
        const int restaurants = TrendyolGoMealWebhookWorker.ParallelRestaurants + 2;
        for (var i = 0; i < restaurants; i++)
            await AddEventAsync(AddRestaurant($"70{i:00}"), $"pkg-{i}");
        // The first reads answer only once five of them are open, so five places are really used side by side.
        _client.AnswerWhenOpen(TrendyolGoMealWebhookWorker.ParallelRestaurants);
        var worker = Worker();

        for (var look = 0; look < 2; look++)
        {
            await worker.StartDueAsync(_host.Token);
            await worker.WhenIdleAsync().WaitAsync(Deadline, Ct);
        }

        Assert.Equal(0, await OpenEventsAsync());
        Assert.Equal(restaurants, _client.Fetches.Distinct().Count());
        Assert.Equal(TrendyolGoMealWebhookWorker.ParallelRestaurants, _client.MostAtOnce);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHostedService_ProcessesOnlyWhileTheWebhookIsOn(bool enabled)
    {
        await AddEventAsync(AddRestaurant("7001"), "pkg-hosted");
        var worker = Worker(enabled: enabled);

        await worker.StartAsync(Ct);
        if (enabled)
            await UntilAsync(async () => await StatusAsync("pkg-hosted") == ProviderWebhookEventStatus.Processed);
        else
            await worker.ExecuteTask!.WaitAsync(Deadline, Ct);
        await worker.StopAsync(Ct);

        Assert.Equal(enabled ? ProviderWebhookEventStatus.Processed : ProviderWebhookEventStatus.Pending, await StatusAsync("pkg-hosted"));
    }

    private TrendyolGoMealWebhookWorker Worker(TimeProvider? time = null, bool enabled = true)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TrendyolGoMealWebhook:Enabled"] = enabled ? "true" : "false",
            ["TrendyolGoMealWebhook:SecretSha256:0"] = new string('0', 64)
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddSingleton<ITenantDbContextFactory>(_tenants);
        services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_central.ConnectionString));
        var mapper = new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance);
        services.AddSingleton<IOrderStatusMapper>(mapper);
        services.AddScoped(_ => new OrderSyncService(
            _tenants, [_client], new PassthroughSecrets(), mapper, new NoAutoApprove(), new NoReceipts(), NullTenantChangeNotifier.Instance, NullLogger<OrderSyncService>.Instance));
        services.AddTrendyolGoMealWebhookWorker(configuration);
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return _services.GetServices<IHostedService>().OfType<TrendyolGoMealWebhookWorker>().Single();
    }

    private (Guid TenantId, Guid ConnectionId) AddRestaurant(string store)
    {
        var tenant = _central.AddTenant("store-" + store).Id;
        var connection = Guid.NewGuid();
        _tenants.CreateTenantDatabase(tenant);
        _tenants.Seed(tenant, db =>
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), OperationalMode = TenantOperationalMode.Live, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = connection, Platform = FoodPlatform.TrendyolYemek, SupplierId = "501001", StoreId = store, EncryptedApiKey = "fake-key", EncryptedApiSecret = "fake-secret", IsActive = true
            });
        });
        return (tenant, connection);
    }

    private async Task AddEventAsync((Guid TenantId, Guid ConnectionId) restaurant, string package, int minutesAgo = 0)
    {
        _client.Packages[restaurant.ConnectionId] = package;
        var received = DateTime.UtcNow.AddMinutes(-minutesAgo);
        await using var central = _central.CreateContext();
        central.TrendyolGoWebhookEvents.Add(new TrendyolGoWebhookEvent
        {
            Id = Guid.NewGuid(), TenantId = restaurant.TenantId, ConnectionId = restaurant.ConnectionId, EventType = "created",
            ExternalOrderId = package, DedupKey = package, ReceivedAtUtc = received, LastDeliveredAtUtc = received, NextAttemptAtUtc = received
        });
        await central.SaveChangesAsync(Ct);
    }

    private async Task<(ProviderWebhookEventStatus Status, int Attempts)> StateAsync(string package)
    {
        await using var central = _central.CreateContext();
        var stored = await central.TrendyolGoWebhookEvents.AsNoTracking().SingleAsync(e => e.ExternalOrderId == package, Ct);
        return (stored.Status, stored.Attempts);
    }

    private async Task<ProviderWebhookEventStatus> StatusAsync(string package) => (await StateAsync(package)).Status;

    private async Task<int> OpenEventsAsync()
    {
        await using var central = _central.CreateContext();
        return await central.TrendyolGoWebhookEvents.CountAsync(e => e.Status != ProviderWebhookEventStatus.Processed, Ct);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "The expected state never came.");
            await Task.Delay(25, Ct);
        }
    }

    /// <summary>The real clock with timers that run <paramref name="times"/> times as fast.</summary>
    private sealed class FastTimers(int times) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? dueTime / times : dueTime, period);
    }

    /// <summary>Returns the newest announced package of the asking connection, or never answers for a store that hangs.</summary>
    private sealed class FakeClient : IFoodPlatformClient
    {
        private readonly ConcurrentDictionary<string, bool> _hanging = new();
        private readonly ConcurrentQueue<string> _fetches = new();
        private readonly TaskCompletionSource _enoughOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _answerWhenOpen;
        private int _now;
        private int _most;

        public ConcurrentDictionary<Guid, string> Packages { get; } = new();
        public IReadOnlyList<string> Fetches => _fetches.ToList();
        public int MostAtOnce => _most;
        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => TimeSpan.FromHours(1);

        public void Hang(string store) => _hanging[store] = true;

        public void AnswerWhenOpen(int reads) => _answerWhenOpen = reads;

        public async Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct)
        {
            _fetches.Enqueue(connection.StoreId!);
            var now = Interlocked.Increment(ref _now);
            int seen;
            while (now > (seen = _most) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
            }

            try
            {
                if (_hanging.ContainsKey(connection.StoreId!))
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                if (now >= _answerWhenOpen)
                    _enoughOpen.TrySetResult();
                await _enoughOpen.Task.WaitAsync(Deadline, ct);
                return [Package(Packages[connection.ConnectionId], connection.StoreId!)];
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }

        private static ExternalOrderDto Package(string packageId, string store) =>
            new(
                ProviderPlatform.TrendyolYemek, packageId, "900000001", DateTime.UtcNow.AddMinutes(-1), "Synthetic Person", "0000000000", "Synthetic Street 1",
                100m, 0m, 0m, 100m, ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid, "Created", "{}",
                [new ExternalOrderItemDto(packageId + "-line-1", "Synthetic drink", 1, 100m, 100m, null, [])])
            {
                ProviderSupplierId = "501001",
                ProviderStoreId = store
            };

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => Task.CompletedTask;
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }
}
