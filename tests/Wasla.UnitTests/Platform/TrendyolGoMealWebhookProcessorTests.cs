using System.Collections.Concurrent;
using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO Meal webhook stage pilot's processor over a SQLite tenant database and a fake windowed Trendyol GO
/// client: stored events become reconciliations or status-only observations through the shared ingestion path, every
/// effect stays single, and the polling state (checkpoint, attempt, failure counters) is never touched.
/// </summary>
public sealed class TrendyolGoMealWebhookProcessorTests : IDisposable
{
    private const string Seller = "107385";
    private const string Store = "1331";
    private static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private readonly FakeWindowedClient _client = new();
    private IFoodPlatformClient? _providerClient;
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingReceipts _receipts = new();
    private readonly RecordingAutoApprove _autoApprove = new();
    private readonly TrendyolGoMealWebhookPilotOptions _options;

    public TrendyolGoMealWebhookProcessorTests()
    {
        _tenants.CreateTenantDatabase(_tenantId);
        _options = new TrendyolGoMealWebhookPilotOptions
        {
            Enabled = true,
            TenantId = _tenantId,
            PlatformConnectionId = _connectionId,
            SellerId = Seller,
            StoreId = Store,
            SecretSha256 = new string('0', 64)
        };
        Seed(storeId: Store, supplierId: Seller);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _tenants.Dispose();

    [Fact]
    public async Task CreatedEvent_IsReconciled_StoresTheOrderOnce_AndLeavesPollingStateAlone()
    {
        _client.Set(Package("pkg-1", "Created"));
        await AcceptAsync("created", Created("pkg-1"));

        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));

        var stored = Assert.Single(await EventsAsync());
        var order = await SingleOrderAsync("pkg-1");
        Assert.Equal(ProviderWebhookEventStatus.Processed, stored.Status);
        Assert.Equal("Reconciled", stored.Outcome);
        Assert.Equal(order.Id, stored.OrderId);
        Assert.Equal([order.Id], _autoApprove.Processed);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
        // A short window ending now, from just before the event's own time.
        var window = Assert.Single(_client.Windows);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, window.EndUtc);
        Assert.True(window.EndUtc - window.StartUtc <= TimeSpan.FromHours(1));
        var connection = await ConnectionAsync();
        Assert.Null(connection.LastSuccessfulSync);
        Assert.Null(connection.LastSyncAttempt);
        Assert.Equal(0, connection.ConsecutiveFailures);
    }

    [Fact]
    public async Task DuplicateDeliveriesAndAReplay_StayOneEventAndOneOrder_WithEffectsOnce()
    {
        _client.Set(Package("pkg-dup", "Picking"));
        await AcceptAsync("created", Created("pkg-dup"));
        await AcceptAsync("created", Created("pkg-dup"));
        await Processor().ProcessDueAsync(10, Ct);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(2, stored.DeliveryCount);
        Assert.True(await Processor().ReplayAsync(stored.Id, Ct));
        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));

        var order = await SingleOrderAsync("pkg-dup");
        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        Assert.Equal([order.Id], _autoApprove.Processed);
        Assert.Equal([order.Id], _receipts.Created);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
    }

    [Fact]
    public async Task WebhookAfterPollingStoredTheOrder_FindsIt_AndRepeatsNoEffect()
    {
        _client.Set(Package("pkg-polled", "Picking"));
        var polled = await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        Assert.Equal(1, polled.InsertedCount);
        var order = await SingleOrderAsync("pkg-polled");

        await AcceptAsync("created", Created("pkg-polled"));
        await Processor().ProcessDueAsync(10, Ct);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal("Reconciled", stored.Outcome);
        Assert.Equal(order.Id, stored.OrderId);
        Assert.Equal([order.Id], _autoApprove.Processed);
        Assert.Equal([order.Id], _receipts.Created);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
    }

    [Fact]
    public async Task CancelledEventForAStoredOrder_AppliesOnlyTheStatus_WithoutAFetch()
    {
        _client.Set(Package("pkg-cancel", "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        var before = await SingleOrderAsync("pkg-cancel");
        _client.Windows.Clear();
        _client.FailWith(new InvalidOperationException("No fetch is expected."));

        await AcceptAsync("cancelled", Cancellation("pkg-cancel", "cancelled", "Cancelled"));
        await Processor().ProcessDueAsync(10, Ct);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal("StatusApplied", stored.Outcome);
        var after = await SingleOrderAsync("pkg-cancel");
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal(before.CustomerName, after.CustomerName);
        Assert.Equal(before.TotalAmount, after.TotalAmount);
        Assert.Empty(_client.Windows);
        Assert.Equal([before.ChangeVersion, after.ChangeVersion], _notifier.VersionsFor(after.Id));

        // A replay finds the status already applied: nothing changes and nothing is announced again.
        Assert.True(await Processor().ReplayAsync(stored.Id, Ct));
        await Processor().ProcessDueAsync(10, Ct);
        Assert.Equal("StatusUnchanged", Assert.Single(await EventsAsync()).Outcome);
        Assert.Equal(after.ChangeVersion, (await SingleOrderAsync("pkg-cancel")).ChangeVersion);
    }

    [Theory]
    [InlineData("cancelled", "Shipped")]
    [InlineData("cancelled", null)]
    [InlineData("unsupplied", "Cancelled")]
    public async Task CancellationWithoutItsDocumentedStatus_IsReconciled_NotApplied(string eventType, string? status)
    {
        _client.Set(Package("pkg-odd", "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        _client.Windows.Clear();

        await AcceptAsync(eventType, Cancellation("pkg-odd", eventType, status));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        Assert.Single(_client.Windows);
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-odd")).InternalStatus);
    }

    /// <summary>
    /// WAS-375: Trendyol GO closes a package as UnSupplied also when it goes on with a new one for the products that are left,
    /// so the event cancels nothing itself: the package is read and decides. The id of an earlier package finds its order too.
    /// </summary>
    [Theory]
    [InlineData("pkg-part")]
    [InlineData("pkg-earlier")]
    public async Task AnUnsuppliedEvent_IsReconciled_AndCancelsNothingItself(string package)
    {
        _client.Set(Package("pkg-part", "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        var order = await SingleOrderAsync("pkg-part");
        await using (var db = await _tenants.CreateAsync(_tenantId, Ct))
        {
            db.OrderPreviousPackages.Add(new OrderPreviousPackage
            {
                Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = "pkg-earlier", OrderId = order.Id, ReplacedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }

        await AcceptAsync("unsupplied", Cancellation(package, "unsupplied", "UnSupplied"));
        await Processor().ProcessDueAsync(10, Ct);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(("Reconciled", (Guid?)order.Id), (stored.Outcome, stored.OrderId));
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-part")).InternalStatus);

        // The whole package cancelled is still a cancellation, by what the package itself says.
        _client.Set(Package("pkg-part", "UnSupplied"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        Assert.Equal(OrderStatus.Cancelled, (await SingleOrderAsync("pkg-part")).InternalStatus);
    }

    // WAS-200. Payloads have the documented shape of "Event Types and Event Payloads"; values are synthetic.

    [Theory]
    [InlineData("cancelled", "Cancelled", 601, OrderCancellationOrigin.ProviderOrCustomer)]
    [InlineData("unsupplied", "UnSupplied", 621, OrderCancellationOrigin.RestaurantOnPlatform)]
    public async Task CancellationEventForAStoredOrder_StoresTheCodeItCarries_AndNoFreeText(
        string eventType, string status, int code, OrderCancellationOrigin origin)
    {
        await StoreNewOrderAsync("pkg-event-reason");
        // An unsupplied event only makes Wasla read the package (WAS-375).
        _client.Set(Package("pkg-event-reason", status) with { ProviderCancellationReasonCode = code });

        await AcceptAsync(eventType, Cancellation("pkg-event-reason", eventType, status));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal(eventType == "unsupplied" ? "Reconciled" : "StatusApplied", Assert.Single(await EventsAsync()).Outcome);
        var after = await SingleOrderAsync("pkg-event-reason");
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal(origin, after.CancellationOrigin);
        Assert.Equal(FoodPlatform.TrendyolYemek, after.CancellationReasonPlatform);
        Assert.Equal(code, after.CancellationReasonCode);
        Assert.DoesNotContain("Synthetic reason", after.RawPayloadJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""" "cancelInfo": null, """)]
    [InlineData(""" "cancelInfo": { "reason": "Synthetic reason" }, """)]
    [InlineData(""" "cancelInfo": { "reasonCode": "604" }, """)]
    [InlineData(""" "cancelInfo": { "reasonCode": 664 }, """)]
    [InlineData(""" "cancelInfo": "Synthetic reason", """)]
    public async Task CancellationEvent_WithoutAUsableCode_StillAppliesTheStatusAndOrigin(string cancelInfoMember)
    {
        await StoreNewOrderAsync("pkg-event-no-reason");

        await AcceptAsync("cancelled", CancellationWith("pkg-event-no-reason", "Cancelled", cancelInfoMember));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("StatusApplied", Assert.Single(await EventsAsync()).Outcome);
        var after = await SingleOrderAsync("pkg-event-no-reason");
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal(OrderCancellationOrigin.ProviderOrCustomer, after.CancellationOrigin);
        Assert.Null(after.CancellationReasonPlatform);
        Assert.Null(after.CancellationReasonCode);
    }

    [Fact]
    public async Task CancellationEvent_AfterPollingRecordedTheCancellation_ChangesNothing()
    {
        _client.Set(Package("pkg-polled-reason", "Cancelled") with { ProviderCancellationReasonCode = 604 });
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        var polled = await SingleOrderAsync("pkg-polled-reason");
        Assert.Equal(604, polled.CancellationReasonCode);

        await AcceptAsync("cancelled", CancellationWith("pkg-polled-reason", "Cancelled", """ "cancelInfo": { "reasonCode": 644 }, """));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("StatusUnchanged", Assert.Single(await EventsAsync()).Outcome);
        var after = await SingleOrderAsync("pkg-polled-reason");
        Assert.Equal(604, after.CancellationReasonCode);
        Assert.Equal(polled.ChangeVersion, after.ChangeVersion);
    }

    [Fact]
    public async Task CancellationEventForAnOrderNotStored_IsReconciled_AndUsesThePackagesCode()
    {
        _client.Set(Package("pkg-unknown-reason", "Cancelled") with { ProviderCancellationReasonCode = 605 });

        await AcceptAsync("cancelled", Cancellation("pkg-unknown-reason", "cancelled", "Cancelled"));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        var after = await SingleOrderAsync("pkg-unknown-reason");
        Assert.Equal(OrderCancellationOrigin.ProviderOrCustomer, after.CancellationOrigin);
        Assert.Equal(605, after.CancellationReasonCode);
    }

    [Fact]
    public async Task CancellationEventForAnOrderThatEndedUnknown_DoesNotBackfillIt()
    {
        await StoreNewOrderAsync("pkg-history-event");
        _tenants.Execute(_tenantId, $"UPDATE Orders SET InternalStatus = {(int)OrderStatus.Cancelled} WHERE ExternalOrderId = 'pkg-history-event';");

        await AcceptAsync("cancelled", Cancellation("pkg-history-event", "cancelled", "Cancelled"));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("StatusUnchanged", Assert.Single(await EventsAsync()).Outcome);
        var after = await SingleOrderAsync("pkg-history-event");
        Assert.Null(after.CancellationOrigin);
        Assert.Null(after.CancellationReasonPlatform);
        Assert.Null(after.CancellationReasonCode);
    }

    [Theory]
    [InlineData("Shipped", OrderStatus.OnTheWay)]
    [InlineData("Picking", OrderStatus.Preparing)]
    public async Task ShippedEvent_TakesTheStatusFromTheReconciledPackage_NotFromItsName(string providerStatus, OrderStatus expected)
    {
        _client.Set(Package("pkg-ship", "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        _client.Set(Package("pkg-ship", providerStatus));

        await AcceptAsync("shipped", Thin("pkg-ship"));
        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        Assert.Equal(expected, (await SingleOrderAsync("pkg-ship")).InternalStatus);
    }

    [Fact]
    public void RetrySchedule_UsesEveryDelay_ThenFails()
    {
        // Attempt n failed -> wait RetryDelays[n - 1]; the sixth failure is final.
        Assert.Equal(
            [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)],
            TrendyolGoMealWebhookProcessor.RetryDelays);
        Assert.Equal(6, TrendyolGoMealWebhookProcessor.MaxAttempts);
        Assert.Equal(
            new TimeSpan?[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), null, null },
            Enumerable.Range(1, 7).Select(TrendyolGoMealWebhookProcessor.RetryDelayAfter));
    }

    [Fact]
    public async Task EventForAPackageNoReconciliationReturns_IsRetriedAfterEachDelayExactly_ThenFailed_AndCreatesNothing()
    {
        _client.Set();
        await AcceptAsync("delivered", Thin("pkg-unknown"));
        var received = _clock.GetUtcNow().UtcDateTime;
        var attemptedAt = new List<TimeSpan>();

        for (var attempt = 1; attempt <= TrendyolGoMealWebhookProcessor.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));
            attemptedAt.Add(_clock.GetUtcNow().UtcDateTime - received);
            var stored = Assert.Single(await EventsAsync());
            Assert.Equal(attempt, stored.Attempts);
            Assert.Equal("PackageNotVisible", stored.Outcome);
            Assert.Equal("The reconciliation did not return the package yet.", stored.LastError);
            Assert.Null(stored.LockedUntil);

            if (attempt == TrendyolGoMealWebhookProcessor.MaxAttempts)
            {
                Assert.Equal(ProviderWebhookEventStatus.Failed, stored.Status);
                break;
            }

            var delay = TrendyolGoMealWebhookProcessor.RetryDelays[attempt - 1];
            Assert.Equal(ProviderWebhookEventStatus.Pending, stored.Status);
            Assert.Equal(_clock.GetUtcNow().UtcDateTime + delay, stored.NextAttemptAt);
            // Not due a tick before its delay ends; due exactly when it ends.
            _clock.Advance(delay - TimeSpan.FromTicks(1));
            Assert.Equal(0, await Processor().ProcessDueAsync(10, Ct));
            _clock.Advance(TimeSpan.FromTicks(1));
        }

        Assert.Equal(
            [TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(220), TimeSpan.FromSeconds(520)],
            attemptedAt);

        // Failed is final: never taken up again however long it waits, until an operator replays it.
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await Processor().ProcessDueAsync(10, Ct));
        Assert.Equal(TrendyolGoMealWebhookProcessor.MaxAttempts, Assert.Single(await EventsAsync()).Attempts);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.Empty(await db.Orders.ToListAsync(Ct));
        Assert.Empty(_notifier.All);
    }

    [Fact]
    public async Task ReplayedFailedEvent_GetsTheWholeScheduleAgain()
    {
        _client.Set();
        await AcceptAsync("delivered", Thin("pkg-replay"));
        for (var attempt = 1; attempt <= TrendyolGoMealWebhookProcessor.MaxAttempts; attempt++)
        {
            await Processor().ProcessDueAsync(10, Ct);
            _clock.Advance(TimeSpan.FromMinutes(5));
        }

        var failed = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Failed, failed.Status);
        Assert.True(await Processor().ReplayAsync(failed.Id, Ct));

        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));
        var retried = Assert.Single(await EventsAsync());
        Assert.Equal(1, retried.Attempts);
        Assert.Equal(ProviderWebhookEventStatus.Pending, retried.Status);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.RetryDelays[0], retried.NextAttemptAt);
    }

    [Fact]
    public async Task EventWithoutAPlausibleTime_IsReconciledFromItsReceiptTime()
    {
        _client.Set(Package("pkg-no-time", "Created"));
        await AcceptAsync("created", Created("pkg-no-time").Replace("\"timestamp\": 1734951413945", "\"timestamp\": 9223372036854775807", StringComparison.Ordinal));

        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));

        var stored = Assert.Single(await EventsAsync());
        Assert.Null(stored.EventTimestampUtc);
        Assert.Equal("Reconciled", stored.Outcome);
        var window = Assert.Single(_client.Windows);
        Assert.True(window.StartUtc <= stored.ReceivedAt && stored.ReceivedAt <= window.EndUtc);
    }

    [Fact]
    public async Task FailedAttempt_IsRetriedAfterItsBackoff_AndNeverCountsAsAConnectionFailure()
    {
        _client.Set(Package("pkg-retry", "Created"));
        _client.FailWith(new InvalidOperationException("Simulated provider failure"));
        await AcceptAsync("created", Created("pkg-retry"));

        await Processor().ProcessDueAsync(10, Ct);
        var failed = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Pending, failed.Status);
        Assert.Equal("Error", failed.Outcome);
        Assert.Equal("Simulated provider failure", failed.LastError);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.RetryDelays[0], failed.NextAttemptAt);

        _client.Succeed();
        Assert.Equal(0, await Processor().ProcessDueAsync(10, Ct));
        _clock.Advance(TrendyolGoMealWebhookProcessor.RetryDelays[0]);
        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));

        var processed = Assert.Single(await EventsAsync());
        Assert.Equal("Reconciled", processed.Outcome);
        Assert.Null(processed.LastError);
        var connection = await ConnectionAsync();
        Assert.Equal(0, connection.ConsecutiveFailures);
        Assert.Null(connection.CircuitOpenUntil);
        Assert.Null(connection.LastSuccessfulSync);
    }

    [Theory]
    [InlineData("4242", Seller)]
    [InlineData(Store, "999999")]
    public async Task ConnectionThatIsNotThePilots_IsRefused_WithoutAFetch(string storeId, string supplierId)
    {
        Seed(storeId, supplierId, replace: true);
        _client.Set(Package("pkg-wrong", "Created"));
        await AcceptAsync("created", Thin("pkg-wrong"));

        await Processor().ProcessDueAsync(10, Ct);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Rejected, stored.Status);
        Assert.Equal("ConnectionMismatch", stored.Outcome);
        Assert.Empty(_client.Windows);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.Empty(await db.Orders.ToListAsync(Ct));
    }

    /// <summary>
    /// WAS-343: no tenant setting stops order intake, so a created event of an Orders tenant with a settings row is
    /// always reconciled into an order.
    /// </summary>
    [Fact]
    public async Task CreatedEvent_IsNeverRefusedBecauseOfASetting()
    {
        Seed(Store, Seller, replace: true);
        _client.Set(Package("pkg-on", "Created"));
        await AcceptAsync("created", Created("pkg-on"));

        await Processor().ProcessDueAsync(10, Ct);

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        Assert.NotEmpty(_client.Windows);
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-on")).InternalStatus);
    }

    /// <summary>
    /// WAS-343: an inactive connection (internal state only) brings no new order, but the documented cancellation of an
    /// order Wasla already has from it is still applied.
    /// </summary>
    [Fact]
    public async Task InactiveConnection_StillAppliesTheCancellationOfAStoredOrder_ButFetchesNoNewOrder()
    {
        _client.Set(Package("pkg-open", "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        _tenants.Execute(_tenantId, "UPDATE PlatformConnections SET IsActive = 0;");
        _client.Windows.Clear();
        _client.Set(Package("pkg-new", "Created"));

        await AcceptAsync("cancelled", Cancellation("pkg-open", "cancelled", "Cancelled"));
        await AcceptAsync("created", Created("pkg-new"));
        await Processor().ProcessDueAsync(10, Ct);

        var events = await EventsAsync();
        Assert.Equal("StatusApplied", Assert.Single(events, e => e.ExternalOrderId == "pkg-open").Outcome);
        var created = Assert.Single(events, e => e.ExternalOrderId == "pkg-new");
        Assert.Equal(ProviderWebhookEventStatus.Processed, created.Status);
        Assert.Equal("ConnectionInactive", created.Outcome);
        Assert.Empty(_client.Windows);
        Assert.Equal(OrderStatus.Cancelled, (await SingleOrderAsync("pkg-open")).InternalStatus);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.False(await db.Orders.AnyAsync(o => o.ExternalOrderId == "pkg-new", Ct));
    }

    [Fact]
    public async Task RejectedAndIgnoredEvents_AreNeverProcessed()
    {
        _client.Set(Package("pkg-x", "Created"));
        await AcceptAsync("created", Created("pkg-x", store: "4242"));
        await AcceptAsync("courierNearby", Thin("pkg-x"));
        await AcceptAsync("storeChanged", Thin("pkg-x"));

        Assert.Equal(0, await Processor().ProcessDueAsync(10, Ct));

        Assert.Empty(_client.Windows);
        Assert.Equal(
            [ProviderWebhookEventStatus.Ignored, ProviderWebhookEventStatus.Ignored, ProviderWebhookEventStatus.Rejected],
            (await EventsAsync()).Select(e => e.Status).Order());
    }

    [Fact]
    public async Task EventClaimedByAStoppedProcessor_IsTakenUpAfterItsClaimExpires()
    {
        _client.Set(Package("pkg-claim", "Created"));
        await AcceptAsync("created", Created("pkg-claim"));
        await using (var db = await _tenants.CreateAsync(_tenantId, Ct))
        {
            await db.ProviderWebhookEvents.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ProviderWebhookEventStatus.Processing)
                .SetProperty(e => e.LockedUntil, _clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.ClaimDuration), Ct);
        }

        Assert.Equal(0, await Processor().ProcessDueAsync(10, Ct));
        _clock.Advance(TrendyolGoMealWebhookProcessor.ClaimDuration + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await Processor().ProcessDueAsync(10, Ct));

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
    }

    [Fact]
    public async Task Inspection_ShowsDeliveryProcessingAndTheMatchedOrder_WithoutThePayload()
    {
        _client.Set(Package("pkg-inspect", "Picking"));
        await AcceptAsync("created", Created("pkg-inspect"));
        await AcceptAsync("created", Created("pkg-inspect"));
        await Processor().ProcessDueAsync(10, Ct);

        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        var view = Assert.Single(await TrendyolGoMealWebhookInspection.ListAsync(db, 20, Ct));

        Assert.Equal("created", view.EventType);
        Assert.Equal("pkg-inspect", view.ExternalOrderId);
        Assert.Equal(2, view.DeliveryCount);
        Assert.Equal(ProviderWebhookEventStatus.Processed, view.Status);
        Assert.Equal("Reconciled", view.Outcome);
        Assert.Equal("946511491", view.OrderCode);
        Assert.Equal(OrderStatus.Preparing, view.OrderStatus);
        Assert.DoesNotContain("Gündoğdu", view.ToString(), StringComparison.Ordinal);
    }

    // ---- Helpers ----

    private void Seed(string storeId, string? supplierId, bool replace = false)
    {
        if (replace)
            _tenants.Execute(_tenantId, "DELETE FROM PlatformConnections; DELETE FROM TenantOperationalSettings;");

        _tenants.Seed(_tenantId, db =>
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = SettingsId,
                OperationalMode = TenantOperationalMode.Live,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = _connectionId,
                Platform = FoodPlatform.TrendyolYemek,
                StoreId = storeId,
                SupplierId = supplierId,
                EncryptedApiKey = "fake-key",
                EncryptedApiSecret = "fake-secret",
                IsActive = true,
                SyncIntervalSeconds = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        });
    }

    [Fact]
    public async Task PilotConnection_IsReconciledAndPolledOnTheStageApiOnly_TheRestaurantConnectionStaysOnProduction()
    {
        // The deployment keeps the production API (wasla-preflight requires it); only the pilot connection is routed.
        // A tenant has at most one connection per platform, so the restaurant's Trendyol GO connection is in its own
        // tenant, polled by the same Worker with the same client.
        _options.ProviderApiBaseUrl = "https://stageapi.tgoapis.com";
        var restaurantTenant = Guid.NewGuid();
        _tenants.CreateTenantDatabase(restaurantTenant);
        _tenants.Execute(_tenantId, "UPDATE PlatformConnections SET ExecutorEmail = 'executor@example.invalid';");
        _tenants.Seed(restaurantTenant, db => db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = SettingsId,
            OperationalMode = TenantOperationalMode.Live,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        }));
        _tenants.Seed(restaurantTenant, db => db.PlatformConnections.Add(new PlatformConnection
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "9423",
            SupplierId = "200412",
            ExecutorEmail = "executor@example.invalid",
            EncryptedApiKey = "restaurant-key",
            EncryptedApiSecret = "restaurant-secret",
            IsActive = true,
            SyncIntervalSeconds = 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        }));
        var requests = new ConcurrentQueue<Uri>();
        _providerClient = new TrendyolGoFoodPlatformClient(
            new HttpClient(new DelegateHandler(request =>
            {
                requests.Enqueue(request.RequestUri!);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"page":0,"size":50,"totalPages":0,"totalCount":0,"content":[]}""")
                };
            }))
            {
                BaseAddress = new Uri("https://api.tgoapis.com/")
            },
            Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = "https://api.tgoapis.com" }),
            new TrendyolGoMealWebhookPilotApiRouter(Options.Create(_options)),
            NullLogger<TrendyolGoFoodPlatformClient>.Instance,
            new LimiterClock().Limiter(),
            _clock);

        // Targeted reconciliation of a webhook event reads only the pilot connection, on the stage API.
        await AcceptAsync("created", Created("pkg-1"));
        await Processor().ProcessDueAsync(10, Ct);
        Assert.NotEmpty(requests);
        Assert.All(requests, r =>
        {
            Assert.Equal("stageapi.tgoapis.com", r.Host);
            Assert.StartsWith($"/integrator/order/meal/suppliers/{Seller}/", r.AbsolutePath, StringComparison.Ordinal);
        });

        // Polling reads both connections: each on its own API, and never the other's.
        requests.Clear();
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        await Sync().SyncTenantWithResultAsync(restaurantTenant, Ct);
        var bySupplier = requests.GroupBy(r => r.AbsolutePath.Split('/')[5]).ToDictionary(g => g.Key, g => g.Select(r => r.Host).Distinct().ToList());
        Assert.Equal(["stageapi.tgoapis.com"], bySupplier[Seller]);
        Assert.Equal(["api.tgoapis.com"], bySupplier["200412"]);
        Assert.Equal(2, bySupplier.Count);
    }

    /// <summary>
    /// WAS-235: the pilot tenant is on Wasla Orders when the processor starts, and leaves it after the due events are
    /// listed but before the first claim. The processor checks the assignment again before that claim: nothing is
    /// claimed, reconciled or stored, and the event stays pending.
    /// </summary>
    [Fact]
    public async Task AnAssignmentChangeAfterTheEventsAreListed_IsSeenBeforeTheFirstClaim_AndTheEventStaysPending()
    {
        _client.Set(Package("pkg-1", "Created"));
        await AcceptAsync("created", Created("pkg-1"));
        var products = new MovableProduct();
        var listing = new AfterTheEventsAreListed(() => products.Product = TenantProduct.MovingToPos);
        _tenants.Override(_tenantId, _ => Task.FromResult(new TenantDbContext(
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_tenants.ConnectionStringFor(_tenantId)).AddInterceptors(listing).Options)));
        var openedBefore = _tenants.Opened.Count;

        var processed = await Processor(products).ProcessDueAsync(10, Ct);
        var openedByTheProcessor = _tenants.Opened.Count - openedBefore;

        Assert.Equal(0, processed);
        Assert.True(listing.Listed);
        // Orders before the list was read; no longer Orders at the check before the first claim.
        Assert.Equal([TenantProduct.Orders, TenantProduct.MovingToPos], products.Answered);
        // The tenant database was opened only to list the events: no claim was attempted.
        Assert.Equal(1, openedByTheProcessor);
        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Pending, stored.Status);
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.LockedUntil);
        Assert.Null(stored.Outcome);
        Assert.Empty(_client.Windows);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.False(await db.Orders.AnyAsync(Ct));
    }

    private async Task AcceptAsync(string eventType, string body) =>
        await new TrendyolGoMealWebhookInbox(Options.Create(_options), _tenants, NullLogger<TrendyolGoMealWebhookInbox>.Instance, _clock)
            .AcceptAsync(eventType, Encoding.UTF8.GetBytes(body), Ct);

    private TrendyolGoMealWebhookProcessor Processor(ITenantProductReader? products = null) =>
        new(Options.Create(_options), _tenants, Sync(products), new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            NullLogger<TrendyolGoMealWebhookProcessor>.Instance, _clock);

    private OrderSyncService Sync(ITenantProductReader? products = null) =>
        new(_tenants, [_providerClient ?? _client], new PassthroughSecrets(), new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance), _autoApprove, _receipts, _notifier,
            NullLogger<OrderSyncService>.Instance, time: _clock, products: products);

    private async Task<List<ProviderWebhookEvent>> EventsAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        return await db.ProviderWebhookEvents.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<Order> SingleOrderAsync(string externalOrderId)
    {
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, Ct);
    }

    private async Task<PlatformConnection> ConnectionAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        return await db.PlatformConnections.AsNoTracking().SingleAsync(Ct);
    }

    private static string Created(string packageId, string seller = Seller, string store = Store) =>
        TrendyolGoMealWebhookReceiverTests.Created(packageId, seller, store);

    private string Thin(string packageId) =>
        $$"""{ "id": "{{packageId}}", "orderNumber": "946511491", "orderCode": "047", "timestamp": {{_clock.GetUtcNow().ToUnixTimeMilliseconds()}} }""";

    private string Cancellation(string packageId, string eventType, string? status) =>
        $$"""
        { "id": "{{packageId}}", "orderNumber": "946511491", "orderCode": "047",
          {{(status is null ? "" : $"\"status\": \"{status}\",")}}
          "timestamp": {{_clock.GetUtcNow().ToUnixTimeMilliseconds()}},
          "lines": [ { "items": [ { "packageItemId": "1", "lineItemId": 1000004632264 } ] } ],
          "cancelInfo": { "reasonCode": {{(eventType == "unsupplied" ? 621 : 601)}}, "reason": "Synthetic reason" } }
        """;

    private string CancellationWith(string packageId, string status, string cancelInfoMember) =>
        $$"""
        { "id": "{{packageId}}", "orderNumber": "946511491", "orderCode": "047", "status": "{{status}}",
          {{cancelInfoMember}}
          "timestamp": {{_clock.GetUtcNow().ToUnixTimeMilliseconds()}} }
        """;

    private async Task StoreNewOrderAsync(string packageId)
    {
        _client.Set(Package(packageId, "Created"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        _client.Windows.Clear();
    }

    private static ExternalOrderDto Package(string packageId, string providerStatus) =>
        new(
            ProviderPlatform.TrendyolYemek,
            packageId,
            "946511491",
            DateTime.UtcNow.AddMinutes(-2),
            "Webhook Customer",
            "0000000000",
            "Synthetic Street 1",
            173.93m,
            0m,
            0m,
            173.93m,
            ProviderPaymentMethod.OnlinePayment,
            ProviderPaymentStatus.Paid,
            providerStatus,
            "{}",
            [new ExternalOrderItemDto(packageId + "-line-1", "Synthetic drink", 1, 173.93m, 173.93m, null, [])])
        {
            ProviderSupplierId = Seller,
            ProviderStoreId = Store
        };

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A Trendyol GO-like client that fetches by window and returns its packages for any window.</summary>
    private sealed class FakeWindowedClient : IFoodPlatformClient
    {
        private IReadOnlyCollection<ExternalOrderDto> _orders = [];
        private Exception? _failure;

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => TimeSpan.FromHours(1);
        public List<OrderFetchWindow> Windows { get; } = [];

        public void Set(params ExternalOrderDto[] orders) => _orders = orders;
        public void FailWith(Exception failure) => _failure = failure;
        public void Succeed() => _failure = null;

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct)
        {
            Windows.Add(window);
            return _failure is null ? Task.FromResult(_orders) : Task.FromException<IReadOnlyCollection<ExternalOrderDto>>(_failure);
        }

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => Task.CompletedTask;
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The pilot tenant's product assignment as the processor reads it, with the product seen at each check.</summary>
    private sealed class MovableProduct : ITenantProductReader
    {
        public TenantProduct Product { get; set; } = TenantProduct.Orders;

        public List<TenantProduct> Answered { get; } = [];

        public Task<bool> IsOrdersTenantAsync(Guid tenantId, CancellationToken ct)
        {
            Answered.Add(Product);
            return Task.FromResult(Product == TenantProduct.Orders);
        }

        public Task<bool> IsActiveOrdersTenantAsync(Guid tenantId, CancellationToken ct) =>
            throw new InvalidOperationException("The webhook processor reads only the product assignment.");

        public Task<IReadOnlyList<Guid>> ListActiveOrdersTenantIdsAsync(CancellationToken ct) =>
            throw new InvalidOperationException("The webhook processor reads only the product assignment.");
    }

    /// <summary>Runs an action once, when the first read of the webhook events has been read to its end.</summary>
    private sealed class AfterTheEventsAreListed(Action onListed) : DbCommandInterceptor
    {
        public bool Listed { get; private set; }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (!Listed && command.CommandText.Contains("\"ProviderWebhookEvents\"", StringComparison.Ordinal))
            {
                Listed = true;
                onListed();
            }

            return base.DataReaderDisposing(command, eventData, result);
        }
    }

    private sealed class RecordingNotifier : ITenantChangeNotifier
    {
        private readonly ConcurrentQueue<TenantChange> _changes = new();

        public IReadOnlyList<TenantChange> All => _changes.ToList();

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
