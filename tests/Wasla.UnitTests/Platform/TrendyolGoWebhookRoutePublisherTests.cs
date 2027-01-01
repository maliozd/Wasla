using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The routes of the Trendyol GO webhook (WAS-175) follow the tenants' connections: made, changed, stopped, removed, and
/// kept while a tenant's database cannot be read. SQLite; every identifier is invented.
/// </summary>
public sealed class TrendyolGoWebhookRoutePublisherTests : IDisposable
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _central.Dispose();
    }

    [Fact]
    public async Task EveryActiveConnection_GetsItsRoute_AndAnotherPlatformNone()
    {
        var first = AddTenant("first", Connection("00501001", "7001"));
        // Without a supplier id polling asks with the store id, so the seller is the store id here too.
        var second = AddTenant("second", Connection(null, " 830 "));
        AddTenant("other-platform", Connection("501001", "wasla-ys", FoodPlatform.Yemeksepeti));
        AddTenant("no-connection");
        AddTenant("no-store", Connection("501001", " "));

        Assert.Equal(2, await PublishAsync());

        var routes = await RoutesAsync();
        Assert.Equal(2, routes.Count);
        Assert.Equal((first.ConnectionId, "501001", "7001"), (routes[first.TenantId].ConnectionId, routes[first.TenantId].SellerId, routes[first.TenantId].StoreId));
        Assert.Equal((second.ConnectionId, "830", "830"), (routes[second.TenantId].ConnectionId, routes[second.TenantId].SellerId, routes[second.TenantId].StoreId));
    }

    [Fact]
    public async Task ANextRound_WritesOnlyWhatChanged()
    {
        var steady = AddTenant("steady", Connection("501001", "7001"));
        var moved = AddTenant("moved", Connection("501001", "7002"));
        var stopped = AddTenant("stopped", Connection("501001", "7003"));
        var removed = AddTenant("removed", Connection("501001", "7004"));
        var again = AddTenant("again", Connection("501001", "7005"));
        await PublishAsync();
        var before = await RoutesAsync();

        Assert.Equal(0, await PublishAsync());

        _tenants.Seed(moved.TenantId, db => db.PlatformConnections.Single().StoreId = "7102");
        _tenants.Seed(stopped.TenantId, db => db.PlatformConnections.Single().IsActive = false);
        _tenants.Seed(removed.TenantId, db => db.PlatformConnections.Remove(db.PlatformConnections.Single()));
        // Removed and connected again with the same store: another connection.
        _tenants.Seed(again.TenantId, db => db.PlatformConnections.Remove(db.PlatformConnections.Single()));
        var reconnected = Connection("501001", "7005");
        _tenants.Seed(again.TenantId, db => db.PlatformConnections.Add(reconnected));

        Assert.Equal(4, await PublishAsync());

        var after = await RoutesAsync();
        Assert.Equal(new[] { steady.TenantId, moved.TenantId, again.TenantId }.Order(), after.Keys.Order());
        Assert.Equal(before[steady.TenantId].UpdatedAtUtc, after[steady.TenantId].UpdatedAtUtc);
        Assert.Equal("7102", after[moved.TenantId].StoreId);
        Assert.Equal(reconnected.Id, after[again.TenantId].ConnectionId);
    }

    [Theory]
    [InlineData(false, TenantProduct.Orders)]
    [InlineData(true, TenantProduct.Pos)]
    public async Task ATenantOrdersNoLongerServes_LosesItsRoute_AndItsDatabaseIsNotOpened(bool active, TenantProduct product)
    {
        var tenant = AddTenant("leaving", Connection("501001", "7001"));
        await PublishAsync();
        await using (var central = _central.CreateContext())
        {
            await central.Tenants.Where(t => t.Id == tenant.TenantId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, active).SetProperty(t => t.Product, product), Ct);
        }

        var opened = _tenants.Opened.Count;
        await PublishAsync();

        Assert.Empty(await RoutesAsync());
        Assert.Equal(opened, _tenants.Opened.Count);
    }

    [Fact]
    public async Task ADatabaseThatCannotBeRead_KeepsItsRoute_AndDoesNotHoldUpTheOthers()
    {
        var broken = AddTenant("broken", Connection("501001", "7001"));
        await PublishAsync();
        _tenants.Override(broken.TenantId, _ => throw new InvalidOperationException("Synthetic: the database is away."));
        var added = AddTenant("added", Connection("501001", "7002"));

        Assert.Equal(1, await PublishAsync());

        Assert.Equal(new[] { broken.TenantId, added.TenantId }.Order(), (await RoutesAsync()).Keys.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheUpkeep_KeepsTheRoutesAndDeletesOldEvents_OnlyWhileTheWebhookIsOn(bool enabled)
    {
        var first = AddTenant("first", Connection("501001", "7001"));
        var now = DateTime.UtcNow;
        await using (var central = _central.CreateContext())
        {
            foreach (var (age, status) in new[] { (15, ProviderWebhookEventStatus.Processed), (15, ProviderWebhookEventStatus.Pending), (13, ProviderWebhookEventStatus.Processed) })
                central.TrendyolGoWebhookEvents.Add(Event(first.TenantId, now.AddDays(-age), status));
            await central.SaveChangesAsync(Ct);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TrendyolGoMealWebhook:Enabled"] = enabled ? "true" : "false",
            ["TrendyolGoMealWebhook:SecretSha256:0"] = new string('0', 64)
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ITenantDbContextFactory>(_tenants);
        services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_central.ConnectionString));
        services.AddTrendyolGoMealWebhookWorker(configuration);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var worker = Assert.IsType<TrendyolGoWebhookUpkeepWorker>(Assert.Single(provider.GetServices<IHostedService>(), s => s is TrendyolGoWebhookUpkeepWorker));

        await worker.StartAsync(Ct);
        if (enabled)
        {
            for (var attempt = 0; attempt < 100 && (await RoutesAsync()).Count == 0; attempt++)
                await Task.Delay(50, Ct);
            Assert.Single(await RoutesAsync());
            // Old events go, whatever became of them.
            for (var attempt = 0; attempt < 100 && await EventCountAsync() > 1; attempt++)
                await Task.Delay(50, Ct);
            Assert.Equal(1, await EventCountAsync());
        }
        else
        {
            await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Empty(_tenants.Opened);
            Assert.Empty(await RoutesAsync());
            Assert.Equal(3, await EventCountAsync());
        }

        await worker.StopAsync(Ct);
    }

    private async Task<int> EventCountAsync()
    {
        await using var central = _central.CreateContext();
        return await central.TrendyolGoWebhookEvents.CountAsync(Ct);
    }

    private static TrendyolGoWebhookEvent Event(Guid tenantId, DateTime receivedAt, ProviderWebhookEventStatus status) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        ConnectionId = Guid.NewGuid(),
        EventType = "created",
        ExternalOrderId = Guid.NewGuid().ToString("N"),
        DedupKey = Guid.NewGuid().ToString("N"),
        ReceivedAtUtc = receivedAt,
        LastDeliveredAtUtc = receivedAt,
        NextAttemptAtUtc = receivedAt,
        Status = status
    };

    private async Task<int> PublishAsync()
    {
        await using var central = _central.CreateContext();
        return await new TrendyolGoWebhookRoutePublisher(central, _tenants, TimeProvider.System, NullLogger<TrendyolGoWebhookRoutePublisher>.Instance)
            .PublishAsync(Ct);
    }

    private async Task<Dictionary<Guid, TrendyolGoWebhookRoute>> RoutesAsync()
    {
        await using var central = _central.CreateContext();
        return await central.TrendyolGoWebhookRoutes.AsNoTracking().ToDictionaryAsync(r => r.TenantId, Ct);
    }

    private (Guid TenantId, Guid ConnectionId) AddTenant(string slug, PlatformConnection? connection = null)
    {
        var tenant = _central.AddTenant(slug);
        _tenants.CreateTenantDatabase(tenant.Id);
        if (connection is not null)
            _tenants.Seed(tenant.Id, db => db.PlatformConnections.Add(connection));
        return (tenant.Id, connection?.Id ?? Guid.Empty);
    }

    private static PlatformConnection Connection(string? seller, string store, FoodPlatform platform = FoodPlatform.TrendyolYemek) => new()
    {
        Id = Guid.NewGuid(),
        Platform = platform,
        SupplierId = seller,
        StoreId = store,
        EncryptedApiKey = "fake-key",
        EncryptedApiSecret = "fake-secret",
        IsActive = true
    };
}
