using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.OwnChannel;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-413 on a real SQL Server: a double tap, or a retry while the first request still runs, is one order. Every caller
/// has its own service and connection pool, as separate Web processes would.
/// </summary>
public sealed class OwnChannelSubmissionRaceSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SimultaneousSubmissionsOfOneCart_StoreOneOrder_AndAllGetItsKey()
    {
        var tenantId = Guid.NewGuid();
        var notifier = new CountingNotifier();
        await using (var db = database.Open())
        {
            db.OwnChannelSettings.Add(OwnChannelTestKit.Settings());
            db.CatalogCategories.Add(OwnChannelTestKit.Menu());
            await db.SaveChangesAsync(Ct);
        }

        for (var round = 0; round < 5; round++)
        {
            var request = OwnChannelTestKit.Pickup() with { CustomerPhone = $"053200000{round:D2}" };
            using var start = new Barrier(6);
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
            {
                var storefront = Storefront($"web-{i}");
                start.SignalAndWait(Ct);
                return await storefront.PlaceOrderAsync(tenantId, request, Ct);
            }, Ct)));

            Assert.All(results, r => Assert.Equal(StorefrontOrderOutcome.Placed, r.Outcome));
            Assert.Single(results.Select(r => r.StatusKey).Distinct());
            await using var db = database.Open();
            var key = Guid.Parse(request.SubmissionKey!).ToString("N");
            var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.Platform == FoodPlatform.OwnChannel && o.ExternalOrderId == key, Ct);
            Assert.Equal(2, order.Items.Count);
            Assert.Equal(round + 1, order.WaslaOrderNumber);
            Assert.Equal(round + 1, notifier.Count);
        }

        OwnChannelStorefront Storefront(string name) => new(
            database.Instance(name), new OpenGate(), new Released(), OwnChannelTestKit.Keys, notifier, TimeProvider.System, NullLogger<OwnChannelStorefront>.Instance);
    }

    private sealed class OpenGate : IOwnChannelGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Released : IOptionsMonitor<OwnChannelOptions>
    {
        public OwnChannelOptions CurrentValue { get; } = new() { Enabled = true, CustomerPrivacyNoticeUrl = OwnChannelTestKit.NoticeUrl };
        public OwnChannelOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<OwnChannelOptions, string?> listener) => null;
    }

    private sealed class CountingNotifier : ITenantChangeNotifier
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }
    }
}
