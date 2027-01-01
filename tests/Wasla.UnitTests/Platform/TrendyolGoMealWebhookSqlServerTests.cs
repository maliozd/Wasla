using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.UnitTests.Billing;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO Meal webhook receiver (WAS-175) on a real SQL Server with this build's central migrations. Trendyol GO
/// was seen delivering each event twice within a tenth of a second, so two requests that both read "not stored yet" and
/// insert at once are the usual case, not a rare one.
/// </summary>
public sealed class TrendyolGoMealWebhookSqlServerTests(SqlServerCentralDatabase database) : IClassFixture<SqlServerCentralDatabase>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DeliveriesOfOneEventAtTheSameMoment_StoreItOnce_AndAllAreAcknowledged()
    {
        const int deliveries = 4;
        var (tenantId, seller, store) = await AddRestaurantAsync();
        var package = PackageId();
        var barrier = new EventInsertBarrier(deliveries);

        var results = await Task.WhenAll(Enumerable.Range(0, deliveries).Select(i => ReceiveAsync("created", Created(package, seller, store), $"delivery-{i}", barrier)))
            .WaitAsync(Deadline, Ct);

        Assert.True(barrier.Released, "The deliveries never reached their inserts together.");
        Assert.Single(results, r => r == TrendyolGoMealWebhookResult.Stored);
        Assert.Equal(deliveries - 1, results.Count(r => r == TrendyolGoMealWebhookResult.Duplicate));
        await using var db = database.Open();
        var stored = await db.TrendyolGoWebhookEvents.AsNoTracking().SingleAsync(e => e.ExternalOrderId == package, Ct);
        Assert.Equal((tenantId, deliveries), (stored.TenantId, stored.DeliveryCount));
    }

    [Fact]
    public async Task EveryRule_HoldsOnSqlServerToo()
    {
        var (first, seller, store) = await AddRestaurantAsync();
        var package = PackageId();

        Assert.Equal(TrendyolGoMealWebhookResult.UnknownPackage, await ReceiveAsync("cancelled", Cancelled(package)));
        Assert.Equal(TrendyolGoMealWebhookResult.NotOurs, await ReceiveAsync("created", Created(package, seller, store + "9")));
        Assert.Equal(TrendyolGoMealWebhookResult.Stored, await ReceiveAsync("created", Created(package, seller, store)));
        Assert.Equal(TrendyolGoMealWebhookResult.Duplicate, await ReceiveAsync("created", Created(package, seller, store)));
        Assert.Equal(TrendyolGoMealWebhookResult.Stored, await ReceiveAsync("cancelled", Cancelled(package)));

        await AddRestaurantAsync(seller, store);
        Assert.Equal(TrendyolGoMealWebhookResult.Ambiguous, await ReceiveAsync("created", Created(PackageId(), seller, store)));

        await using var db = database.Open();
        var events = await db.TrendyolGoWebhookEvents.AsNoTracking().Where(e => e.ExternalOrderId == package).ToListAsync(Ct);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(first, e.TenantId));
        var cancelled = Assert.Single(events, e => e.EventType == "cancelled");
        Assert.Equal(("Cancelled", 601, ProviderWebhookEventStatus.Pending), (cancelled.PackageStatus, cancelled.CancelReasonCode, cancelled.Status));
    }

    [Fact]
    public async Task OldEventsAreDeleted_AndTheDueOnesAreFound_LongestWaitingFirst()
    {
        var (first, seller, store) = await AddRestaurantAsync();
        var (second, otherSeller, otherStore) = await AddRestaurantAsync();
        var (old, young, late) = (PackageId(), PackageId(), PackageId());
        await ReceiveAsync("created", Created(old, seller, store));
        await ReceiveAsync("created", Created(young, seller, store));
        await ReceiveAsync("created", Created(late, otherSeller, otherStore));
        var now = DateTime.UtcNow;
        await using var db = database.Open();
        await db.TrendyolGoWebhookEvents.Where(e => e.ExternalOrderId == old).ExecuteUpdateAsync(s => s.SetProperty(e => e.ReceivedAtUtc, now.AddDays(-15)), Ct);
        await db.TrendyolGoWebhookEvents.Where(e => e.ExternalOrderId == late).ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAtUtc, now.AddDays(-1)), Ct);

        Assert.Equal(1, await TrendyolGoWebhookUpkeepWorker.DeleteOldEventsAsync(db, now, Ct));
        Assert.False(await db.TrendyolGoWebhookEvents.AnyAsync(e => e.ExternalOrderId == old, Ct));

        var processor = new TrendyolGoMealWebhookProcessor(
            db, null!, null!, null!, new TrendyolGoWebhookReadLimit(TimeProvider.System), NullLogger<TrendyolGoMealWebhookProcessor>.Instance, TimeProvider.System);
        var due = await processor.FindDueAsync([], 50, Ct);
        Assert.Equal([second, first], due.Select(d => d.TenantId).Where(t => t == first || t == second));
        var busy = due.Single(d => d.TenantId == second).ConnectionId;
        Assert.DoesNotContain(await processor.FindDueAsync([busy], 50, Ct), d => d.ConnectionId == busy);
    }

    private async Task<TrendyolGoMealWebhookResult> ReceiveAsync(string eventType, string body, string instance = "api", params IInterceptor[] interceptors)
    {
        await using var central = database.Open(instance, interceptors);
        var options = Options.Create(new TrendyolGoMealWebhookOptions { Enabled = true, SecretSha256 = [new string('0', 64)] });
        var tally = new TrendyolGoMealWebhookTally(NullLogger<TrendyolGoMealWebhookTally>.Instance, TimeProvider.System);
        return await new TrendyolGoMealWebhookReceiver(options, central, tally, NullLogger<TrendyolGoMealWebhookReceiver>.Instance, TimeProvider.System)
            .ReceiveAsync(eventType, Encoding.UTF8.GetBytes(body), Ct);
    }

    private async Task<(Guid TenantId, string Seller, string Store)> AddRestaurantAsync(string? seller = null, string? store = null)
    {
        seller ??= RandomNumberGenerator.GetInt32(100_000, 999_999).ToString();
        store ??= RandomNumberGenerator.GetInt32(100_000, 999_999).ToString();
        var slug = "tgo-" + Guid.NewGuid().ToString("N")[..12];
        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            Name = slug,
            Slug = slug,
            PrimaryDomain = slug + ".app.wasla.test",
            DatabaseName = "Wasla_Tenant_" + slug,
            EncryptedConnectionString = "fake",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        await using var db = database.Open();
        db.Tenants.Add(tenant);
        db.TrendyolGoWebhookRoutes.Add(new TrendyolGoWebhookRoute
        {
            TenantId = tenant.Id,
            ConnectionId = Guid.NewGuid(),
            SellerId = seller,
            StoreId = store,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Ct);
        return (tenant.Id, seller, store);
    }

    private static string PackageId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string Created(string package, string seller, string store) =>
        $$"""{"id":"{{package}}","supplierId":{{seller}},"storeId":{{store}},"orderCode":"047","orderNumber":"900000001","timestamp":1798750000000,"packageStatus":"Created"}""";

    private static string Cancelled(string package) =>
        $$"""{"id":"{{package}}","orderCode":"047","orderNumber":"900000001","status":"Cancelled","timestamp":1798750100000,"cancelInfo":{"reasonCode":601,"reason":"Deneme"} }""";

    /// <summary>Holds each event insert until all parties have reached theirs, so that every one has read "not stored yet".</summary>
    private sealed class EventInsertBarrier(int parties) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public bool Released => _all.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await WaitAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await WaitAsync(command, cancellationToken);
            return result;
        }

        private async Task WaitAsync(DbCommand command, CancellationToken ct)
        {
            if (!command.CommandText.Contains("INSERT INTO [TrendyolGoWebhookEvents]", StringComparison.Ordinal))
                return;
            if (Interlocked.Increment(ref _arrived) == parties)
                _all.TrySetResult();
            await _all.Task.WaitAsync(Deadline, ct);
        }
    }
}
