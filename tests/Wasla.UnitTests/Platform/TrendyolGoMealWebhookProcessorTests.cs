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
using Wasla.Domain.Entities.Central;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Sync;
using Wasla.Infrastructure.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// What becomes of the stored Trendyol GO Meal webhook events (WAS-175), over a SQLite central and tenant database and a fake
/// windowed Trendyol GO client. Events come in through the real receiver. They become reads or status-only observations
/// through the shared ingestion, every effect stays single, and the polling state (checkpoint, attempt, failure counters)
/// is never touched. All values are invented.
/// </summary>
public sealed class TrendyolGoMealWebhookProcessorTests : IDisposable
{
    private const string Seller = "107385";
    private const string Store = "1331";
    private static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly Guid _tenantId;
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private readonly FakeWindowedClient _client = new();
    private IFoodPlatformClient? _providerClient;
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingReceipts _receipts = new();
    private readonly RecordingAutoApprove _autoApprove = new();

    public TrendyolGoMealWebhookProcessorTests()
    {
        _tenantId = _central.AddTenant("restaurant").Id;
        _tenants.CreateTenantDatabase(_tenantId);
        using (var central = _central.CreateContext())
        {
            central.TrendyolGoWebhookRoutes.Add(new TrendyolGoWebhookRoute
            {
                TenantId = _tenantId, ConnectionId = _connectionId, SellerId = Seller, StoreId = Store, UpdatedAtUtc = DateTime.UtcNow
            });
            central.SaveChanges();
        }

        Seed(storeId: Store, supplierId: Seller);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _central.Dispose();
    }

    [Fact]
    public async Task CreatedEvent_IsReconciled_StoresTheOrderOnce_AndLeavesPollingStateAlone()
    {
        _client.Set(Package("pkg-1", "Created"));
        await AcceptAsync("created", Created("pkg-1"));

        Assert.Equal(1, await ProcessDueAsync());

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
        await ProcessDueAsync();

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(2, stored.DeliveryCount);
        Assert.True(await ReplayAsync(stored.Id));
        Assert.Equal(1, await ProcessDueAsync());

        var order = await SingleOrderAsync("pkg-dup");
        Assert.Equal("AlreadyKnown", Assert.Single(await EventsAsync()).Outcome);
        Assert.Single(_client.Windows);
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

        _client.Windows.Clear();
        await AcceptAsync("created", Created("pkg-polled"));
        await ProcessDueAsync();

        // Polling was faster: the event finds the order and asks for nothing.
        Assert.Empty(_client.Windows);
        var stored = Assert.Single(await EventsAsync());
        Assert.Equal("AlreadyKnown", stored.Outcome);
        Assert.Equal(order.Id, stored.OrderId);
        Assert.Equal([order.Id], _autoApprove.Processed);
        Assert.Equal([order.Id], _receipts.Created);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
    }

    [Fact]
    public async Task CancelledEventForAStoredOrder_AppliesOnlyTheStatus_WithoutAFetch()
    {
        await StoreNewOrderAsync("pkg-cancel");
        var before = await SingleOrderAsync("pkg-cancel");
        _client.FailWith(new InvalidOperationException("No fetch is expected."));

        await AcceptAsync("cancelled", Cancellation("pkg-cancel", "cancelled", "Cancelled"));
        await ProcessDueAsync();

        var stored = await EventAsync("cancelled");
        Assert.Equal("StatusApplied", stored.Outcome);
        var after = await SingleOrderAsync("pkg-cancel");
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal(before.CustomerName, after.CustomerName);
        Assert.Equal(before.TotalAmount, after.TotalAmount);
        Assert.Empty(_client.Windows);
        Assert.Equal([before.ChangeVersion, after.ChangeVersion], _notifier.VersionsFor(after.Id));

        // A replay finds the status already applied: nothing changes and nothing is announced again.
        Assert.True(await ReplayAsync(stored.Id));
        await ProcessDueAsync();
        Assert.Equal("StatusUnchanged", (await EventAsync("cancelled")).Outcome);
        Assert.Equal(after.ChangeVersion, (await SingleOrderAsync("pkg-cancel")).ChangeVersion);
    }

    [Theory]
    [InlineData("cancelled", "Shipped")]
    [InlineData("cancelled", null)]
    [InlineData("unsupplied", "Cancelled")]
    public async Task CancellationWithoutItsDocumentedStatus_IsReconciled_NotApplied(string eventType, string? status)
    {
        await StoreNewOrderAsync("pkg-odd");

        await AcceptAsync(eventType, Cancellation("pkg-odd", eventType, status));
        await ProcessDueAsync();

        Assert.Equal("Reconciled", (await EventAsync(eventType)).Outcome);
        Assert.Single(_client.Windows);
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-odd")).InternalStatus);
    }

    /// <summary>
    /// WAS-375: Trendyol GO closes a package as UnSupplied also when it goes on with a new one for the products that are left,
    /// so the event cancels nothing itself: the package is read and decides. The id of an earlier package finds its order too.
    /// </summary>
    [Fact]
    public async Task AnUnsuppliedEvent_IsReconciled_AndCancelsNothingItself()
    {
        await StoreNewOrderAsync("pkg-part");
        var order = await SingleOrderAsync("pkg-part");
        await RememberPackageAsync("pkg-earlier");
        await using (var db = await _tenants.CreateAsync(_tenantId, Ct))
        {
            db.OrderPreviousPackages.Add(new OrderPreviousPackage
            {
                Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = "pkg-earlier", OrderId = order.Id, ReplacedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }

        _client.Set(Package("pkg-part", "Created"), Package("pkg-earlier", "UnSupplied") with { IsReplacedPackage = true });
        await AcceptAsync("unsupplied", Cancellation("pkg-earlier", "unsupplied", "UnSupplied"));
        await ProcessDueAsync();

        var stored = await EventAsync("unsupplied");
        Assert.Equal(("Reconciled", (Guid?)order.Id), (stored.Outcome, stored.OrderId));
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-part")).InternalStatus);

        // The whole package cancelled is still a cancellation, by what the package itself says.
        _client.Set(Package("pkg-part", "UnSupplied"));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        Assert.Equal(OrderStatus.Cancelled, (await SingleOrderAsync("pkg-part")).InternalStatus);
    }

    /// <summary>
    /// Seen on Stage (2027-01-01): a read right after the cancellation did not return the package yet. The order was there
    /// before the event, so finding it proves nothing: the event waits until the package shows the change.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Created")]
    public async Task AnUnsuppliedEvent_IsReadAgain_UntilThePackageShowsTheCancellation(string? shownFirst)
    {
        await StoreNewOrderAsync("pkg-early");
        _client.Set(shownFirst is null ? [] : [Package("pkg-early", shownFirst)]);
        await AcceptAsync("unsupplied", Cancellation("pkg-early", "unsupplied", "UnSupplied"));

        Assert.Equal(1, await ProcessDueAsync());
        var early = await EventAsync("unsupplied");
        Assert.Equal((ProviderWebhookEventStatus.Pending, "PackageNotVisible"), (early.Status, early.Outcome));
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-early")).InternalStatus);

        _client.Set(Package("pkg-early", "UnSupplied") with { ProviderCancellationReasonCode = 623 });
        _clock.Advance(TrendyolGoMealWebhookProcessor.RetryDelays[0]);
        Assert.Equal(1, await ProcessDueAsync());

        var stored = await EventAsync("unsupplied");
        Assert.Equal((ProviderWebhookEventStatus.Processed, "Reconciled", 2), (stored.Status, stored.Outcome, stored.Attempts));
        var order = await SingleOrderAsync("pkg-early");
        Assert.Equal((OrderStatus.Cancelled, 623), (order.InternalStatus, order.CancellationReasonCode));
    }

    /// <summary>An event without a status is done once its package was returned, whatever that says.</summary>
    [Fact]
    public async Task AShippedEvent_IsReadAgain_UntilItsPackageIsReturned()
    {
        await StoreNewOrderAsync("pkg-leaves");
        _client.Set(Package("pkg-other", "Created"));
        await AcceptAsync("shipped", Thin("pkg-leaves"));

        await ProcessDueAsync();
        Assert.Equal("PackageNotVisible", (await EventAsync("shipped")).Outcome);

        _client.Set(Package("pkg-leaves", "Shipped"));
        _clock.Advance(TrendyolGoMealWebhookProcessor.RetryDelays[0]);
        await ProcessDueAsync();
        Assert.Equal("Reconciled", (await EventAsync("shipped")).Outcome);
        Assert.Equal(OrderStatus.OnTheWay, (await SingleOrderAsync("pkg-leaves")).InternalStatus);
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
        await ProcessDueAsync();

        Assert.Equal(eventType == "unsupplied" ? "Reconciled" : "StatusApplied", (await EventAsync(eventType)).Outcome);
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
        await ProcessDueAsync();

        Assert.Equal("StatusApplied", (await EventAsync("cancelled")).Outcome);
        var after = await SingleOrderAsync("pkg-event-no-reason");
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal(OrderCancellationOrigin.ProviderOrCustomer, after.CancellationOrigin);
        Assert.Null(after.CancellationReasonPlatform);
        Assert.Null(after.CancellationReasonCode);
    }

    [Fact]
    public async Task CancellationEvent_AfterPollingRecordedTheCancellation_ChangesNothing()
    {
        await StoreNewOrderAsync("pkg-polled-reason");
        _client.Set(Package("pkg-polled-reason", "Cancelled") with { ProviderCancellationReasonCode = 604 });
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        var polled = await SingleOrderAsync("pkg-polled-reason");
        Assert.Equal(604, polled.CancellationReasonCode);

        await AcceptAsync("cancelled", CancellationWith("pkg-polled-reason", "Cancelled", """ "cancelInfo": { "reasonCode": 644 }, """));
        await ProcessDueAsync();

        Assert.Equal("StatusUnchanged", (await EventAsync("cancelled")).Outcome);
        var after = await SingleOrderAsync("pkg-polled-reason");
        Assert.Equal(604, after.CancellationReasonCode);
        Assert.Equal(polled.ChangeVersion, after.ChangeVersion);
    }

    [Fact]
    public async Task CancellationEventForAnOrderNotStored_IsReconciled_AndUsesThePackagesCode()
    {
        // Cancelled before its created event was processed: both are due together and share one read.
        _client.Set(Package("pkg-unknown-reason", "Cancelled") with { ProviderCancellationReasonCode = 605 });

        await AcceptAsync("created", Created("pkg-unknown-reason"));
        await AcceptAsync("cancelled", Cancellation("pkg-unknown-reason", "cancelled", "Cancelled"));
        await ProcessDueAsync();

        Assert.All(await EventsAsync(), e => Assert.Equal("Reconciled", e.Outcome));
        Assert.Single(_client.Windows);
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
        await ProcessDueAsync();

        Assert.Equal("StatusUnchanged", (await EventAsync("cancelled")).Outcome);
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
        await StoreNewOrderAsync("pkg-ship");
        _client.Set(Package("pkg-ship", providerStatus));

        await AcceptAsync("shipped", Thin("pkg-ship"));
        await ProcessDueAsync();

        Assert.Equal("Reconciled", (await EventAsync("shipped")).Outcome);
        Assert.Equal(expected, (await SingleOrderAsync("pkg-ship")).InternalStatus);
    }

    [Fact]
    public void RetrySchedule_UsesEveryDelay_ThenFails()
    {
        // Attempt n failed -> wait RetryDelays[n - 1]; the failure of the last attempt is final.
        Assert.Equal(new[] { 2, 5, 15, 30, 60, 120, 300 }, TrendyolGoMealWebhookProcessor.RetryDelays.Select(d => (int)d.TotalSeconds));
        Assert.Equal(8, TrendyolGoMealWebhookProcessor.MaxAttempts);
        Assert.Equal(TrendyolGoMealWebhookProcessor.RetryDelays[6], TrendyolGoMealWebhookProcessor.RetryDelayAfter(7));
        Assert.Null(TrendyolGoMealWebhookProcessor.RetryDelayAfter(8));
        Assert.True(TrendyolGoMealWebhookProcessor.RunLimit < TrendyolGoMealWebhookProcessor.ClaimDuration);
    }

    [Fact]
    public async Task EventForAPackageNoReconciliationReturns_IsRetriedAfterEachDelayExactly_ThenFailed_AndCreatesNothing()
    {
        _client.Set();
        await AcceptAsync("created", Created("pkg-unknown"));
        var received = _clock.GetUtcNow().UtcDateTime;
        var attemptedAt = new List<TimeSpan>();

        for (var attempt = 1; attempt <= TrendyolGoMealWebhookProcessor.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await ProcessDueAsync());
            attemptedAt.Add(_clock.GetUtcNow().UtcDateTime - received);
            var stored = Assert.Single(await EventsAsync());
            Assert.Equal(attempt, stored.Attempts);
            Assert.Equal("PackageNotVisible", stored.Outcome);
            Assert.Equal("Trendyol GO does not show the event's package, or its change, yet.", stored.LastError);
            Assert.Null(stored.LockedUntilUtc);

            if (attempt == TrendyolGoMealWebhookProcessor.MaxAttempts)
            {
                Assert.Equal(ProviderWebhookEventStatus.Failed, stored.Status);
                break;
            }

            var delay = TrendyolGoMealWebhookProcessor.RetryDelays[attempt - 1];
            Assert.Equal(ProviderWebhookEventStatus.Pending, stored.Status);
            Assert.Equal(_clock.GetUtcNow().UtcDateTime + delay, stored.NextAttemptAtUtc);
            // Not due a tick before its delay ends; due exactly when it ends.
            _clock.Advance(delay - TimeSpan.FromTicks(1));
            Assert.Equal(0, await ProcessDueAsync());
            _clock.Advance(TimeSpan.FromTicks(1));
        }

        Assert.Equal(new[] { 0, 2, 7, 22, 52, 112, 232, 532 }, attemptedAt.Select(a => (int)a.TotalSeconds));

        // Failed is final: never taken up again however long it waits, until an operator replays it.
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await ProcessDueAsync());
        Assert.Equal(TrendyolGoMealWebhookProcessor.MaxAttempts, Assert.Single(await EventsAsync()).Attempts);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.Empty(await db.Orders.ToListAsync(Ct));
        Assert.Empty(_notifier.All);
    }

    [Fact]
    public async Task ReplayedFailedEvent_GetsTheWholeScheduleAgain()
    {
        _client.Set();
        await AcceptAsync("created", Created("pkg-replay"));
        for (var attempt = 1; attempt <= TrendyolGoMealWebhookProcessor.MaxAttempts; attempt++)
        {
            await ProcessDueAsync();
            _clock.Advance(TimeSpan.FromMinutes(5));
        }

        var failed = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Failed, failed.Status);
        Assert.True(await ReplayAsync(failed.Id));

        Assert.Equal(1, await ProcessDueAsync());
        var retried = Assert.Single(await EventsAsync());
        Assert.Equal(1, retried.Attempts);
        Assert.Equal(ProviderWebhookEventStatus.Pending, retried.Status);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.RetryDelays[0], retried.NextAttemptAtUtc);
    }

    [Fact]
    public async Task EventWithoutAPlausibleTime_IsReconciledFromItsReceiptTime()
    {
        _client.Set(Package("pkg-no-time", "Created"));
        await AcceptAsync("created", Created("pkg-no-time", timestamp: "9223372036854775807"));

        Assert.Equal(1, await ProcessDueAsync());

        var stored = Assert.Single(await EventsAsync());
        Assert.Null(stored.EventTimestampUtc);
        Assert.Equal("Reconciled", stored.Outcome);
        var window = Assert.Single(_client.Windows);
        Assert.True(window.StartUtc <= stored.ReceivedAtUtc && stored.ReceivedAtUtc <= window.EndUtc);
    }

    [Fact]
    public async Task FailedAttempt_IsRetriedAfterItsBackoff_AndNeverCountsAsAConnectionFailure()
    {
        _client.Set(Package("pkg-retry", "Created"));
        _client.FailWith(new InvalidOperationException("Simulated provider failure"));
        await AcceptAsync("created", Created("pkg-retry"));

        await ProcessDueAsync();
        var failed = Assert.Single(await EventsAsync());
        Assert.Equal(ProviderWebhookEventStatus.Pending, failed.Status);
        Assert.Equal("Error", failed.Outcome);
        Assert.Equal("Simulated provider failure", failed.LastError);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.RetryDelays[0], failed.NextAttemptAtUtc);

        _client.Succeed();
        Assert.Equal(0, await ProcessDueAsync());
        _clock.Advance(TrendyolGoMealWebhookProcessor.RetryDelays[0]);
        Assert.Equal(1, await ProcessDueAsync());

        var processed = Assert.Single(await EventsAsync());
        Assert.Equal("Reconciled", processed.Outcome);
        Assert.Null(processed.LastError);
        var connection = await ConnectionAsync();
        Assert.Equal(0, connection.ConsecutiveFailures);
        Assert.Null(connection.CircuitOpenUntil);
        Assert.Null(connection.LastSuccessfulSync);
    }

    [Fact]
    public async Task AConnectionRemovedSince_EndsItsEvents_WithoutAFetch()
    {
        await StoreNewOrderAsync("pkg-left");
        await AcceptAsync("created", Created("pkg-new"));
        await AcceptAsync("cancelled", Cancellation("pkg-left", "cancelled", "Cancelled"));
        _tenants.Execute(_tenantId, "DELETE FROM PlatformConnections;");

        await ProcessDueAsync();

        Assert.All((await EventsAsync()).Where(e => e.Attempts > 0 && e.Outcome != "Reconciled"), e =>
            Assert.Equal((ProviderWebhookEventStatus.Rejected, "ConnectionMissing"), (e.Status, e.Outcome)));
        Assert.Equal("ConnectionMissing", (await EventAsync("cancelled")).Outcome);
        Assert.Empty(_client.Windows);
        Assert.Equal(OrderStatus.New, (await SingleOrderAsync("pkg-left")).InternalStatus);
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

        await ProcessDueAsync();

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
        await StoreNewOrderAsync("pkg-open");
        _tenants.Execute(_tenantId, "UPDATE PlatformConnections SET IsActive = 0;");
        _client.Set(Package("pkg-new", "Created"));

        await AcceptAsync("cancelled", Cancellation("pkg-open", "cancelled", "Cancelled"));
        await AcceptAsync("created", Created("pkg-new"));
        await ProcessDueAsync();

        var events = await EventsAsync();
        Assert.Equal("StatusApplied", Assert.Single(events, e => e.EventType == "cancelled").Outcome);
        var created = Assert.Single(events, e => e.ExternalOrderId == "pkg-new");
        Assert.Equal(ProviderWebhookEventStatus.Processed, created.Status);
        Assert.Equal("ConnectionInactive", created.Outcome);
        Assert.Empty(_client.Windows);
        Assert.Equal(OrderStatus.Cancelled, (await SingleOrderAsync("pkg-open")).InternalStatus);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.False(await db.Orders.AnyAsync(o => o.ExternalOrderId == "pkg-new", Ct));
    }

    // ---- Stops, repeats and order of arrival ----

    /// <summary>The Worker stopped after Wasla.Api stored and acknowledged the event: the next Worker finds it.</summary>
    [Fact]
    public async Task AStopBetweenStoringAndProcessing_LosesNothing()
    {
        _client.Set(Package("pkg-stop", "Created"));
        await AcceptAsync("created", Created("pkg-stop"));
        _clock.Advance(TimeSpan.FromHours(3));

        Assert.Equal(1, await ProcessDueAsync());

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
        Assert.Equal([(await SingleOrderAsync("pkg-stop")).Id], _autoApprove.Processed);
    }

    /// <summary>It stopped after it had taken the event: the event is free again when the claim ends.</summary>
    [Fact]
    public async Task AStopAfterTheClaim_FreesTheEventWhenTheClaimEnds()
    {
        _client.Set(Package("pkg-claim", "Created"));
        await AcceptAsync("created", Created("pkg-claim"));
        await using (var central = _central.CreateContext())
        {
            await central.TrendyolGoWebhookEvents.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ProviderWebhookEventStatus.Processing)
                .SetProperty(e => e.LockedUntilUtc, _clock.GetUtcNow().UtcDateTime + TrendyolGoMealWebhookProcessor.ClaimDuration), Ct);
        }

        Assert.Equal(0, await ProcessDueAsync());
        _clock.Advance(TrendyolGoMealWebhookProcessor.ClaimDuration + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await ProcessDueAsync());

        Assert.Equal("Reconciled", Assert.Single(await EventsAsync()).Outcome);
    }

    /// <summary>
    /// It stopped after the order was stored, approved and printed, and before the event was marked: the event is taken up
    /// again and nothing happens twice.
    /// </summary>
    [Fact]
    public async Task AStopAfterTheOrderWasStored_RepeatsNoEffect()
    {
        _client.Set(Package("pkg-twice", "Picking"));
        await AcceptAsync("created", Created("pkg-twice"));
        var stop = new StopBeforeTheEventIsMarked();
        await using (var central = _central.CreateContextWith(stop))
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => Processor(central).ProcessAsync(Due, stop.Token));
        }

        Assert.True(stop.Stopped);
        var order = await SingleOrderAsync("pkg-twice");
        Assert.Equal(ProviderWebhookEventStatus.Processing, Assert.Single(await EventsAsync()).Status);
        _clock.Advance(TrendyolGoMealWebhookProcessor.ClaimDuration + TimeSpan.FromSeconds(1));

        Assert.Equal(1, await ProcessDueAsync());

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal((ProviderWebhookEventStatus.Processed, "AlreadyKnown", 2), (stored.Status, stored.Outcome, stored.Attempts));
        Assert.Equal(order.ChangeVersion, (await SingleOrderAsync("pkg-twice")).ChangeVersion);
        Assert.Equal([order.Id], _autoApprove.Processed);
        Assert.Equal([order.Id], _receipts.Created);
        Assert.Equal([OrderChangeVersions.Initial], _notifier.VersionsFor(order.Id));
    }

    [Fact]
    public async Task EventsInTheWrongOrder_EndWithWhatThePackageSays()
    {
        await StoreNewOrderAsync("pkg-order");
        _client.Set(Package("pkg-order", "Delivered"));

        await AcceptAsync("delivered", Thin("pkg-order"));
        await ProcessDueAsync();
        // Sent before the other one, arrived after it.
        await AcceptAsync("shipped", Thin("pkg-order", secondsAgo: 60));
        await ProcessDueAsync();

        Assert.Equal(OrderStatus.Delivered, (await SingleOrderAsync("pkg-order")).InternalStatus);
        Assert.Equal("Reconciled", (await EventAsync("shipped")).Outcome);
    }

    /// <summary>
    /// An accepted order the restaurant cancelled through Wasla (WAS-302): the platform announces the same cancellation
    /// afterwards. Who cancelled it and why stay as Wasla recorded them.
    /// </summary>
    [Theory]
    [InlineData("unsupplied", "UnSupplied", OrderCancellationOrigin.OperatorCancelled)]
    [InlineData("cancelled", "Cancelled", OrderCancellationOrigin.OperatorCancelled)]
    [InlineData("unsupplied", "UnSupplied", OrderCancellationOrigin.OperatorRejected)]
    public async Task AnOrderCancelledThroughWasla_KeepsItsOriginAndReason(string eventType, string status, OrderCancellationOrigin origin)
    {
        await StoreNewOrderAsync("pkg-ours");
        _tenants.Execute(_tenantId, $"""
            UPDATE Orders SET InternalStatus = {(int)OrderStatus.Cancelled}, CancellationOrigin = {(int)origin},
                CancellationReasonPlatform = {(int)FoodPlatform.TrendyolYemek}, CancellationReasonCode = 622
            WHERE ExternalOrderId = 'pkg-ours';
            """);
        _client.Set(Package("pkg-ours", status) with { ProviderCancellationReasonCode = 621 });

        await AcceptAsync(eventType, Cancellation("pkg-ours", eventType, status));
        await ProcessDueAsync();

        Assert.Equal(ProviderWebhookEventStatus.Processed, (await EventAsync(eventType)).Status);
        var after = await SingleOrderAsync("pkg-ours");
        Assert.Equal((OrderStatus.Cancelled, origin, 622), (after.InternalStatus, after.CancellationOrigin, after.CancellationReasonCode));
    }

    // ---- Requests ----

    [Fact]
    public async Task EventsOfOneRestaurant_ShareOneRead()
    {
        var packages = Enumerable.Range(1, 30).Select(i => $"pkg-{i:00}").ToList();
        _client.Set([.. packages.Select(p => Package(p, "Created"))]);
        foreach (var package in packages)
            await AcceptAsync("created", Created(package));

        Assert.Equal(30, await ProcessDueAsync());

        Assert.Single(_client.Windows);
        Assert.All(await EventsAsync(), e => Assert.Equal("Reconciled", e.Outcome));
        Assert.Equal(30, _autoApprove.Processed.Count);
    }

    /// <summary>After a switched-off registration a day of events can come at once. Polling has read all of it long ago.</summary>
    [Fact]
    public async Task OldEventsPollingHasCovered_AskForNothing()
    {
        await StoreNewOrderAsync("pkg-old");
        _client.Set(Package("pkg-old", "Delivered"));
        _clock.Advance(TimeSpan.FromHours(6));
        await Sync().SyncTenantWithResultAsync(_tenantId, Ct);
        // The sync's checkpoint: everything up to now has been read.
        _tenants.Execute(_tenantId, $"UPDATE PlatformConnections SET LastSuccessfulSync = '{_clock.GetUtcNow().UtcDateTime:yyyy-MM-dd HH:mm:ss}';");
        _client.Windows.Clear();

        await AcceptAsync("shipped", Thin("pkg-old", secondsAgo: 5 * 3600));
        await AcceptAsync("delivered", Thin("pkg-old", secondsAgo: 4 * 3600));
        Assert.Equal(2, await ProcessDueAsync());

        Assert.Empty(_client.Windows);
        Assert.Equal("AlreadyKnown", (await EventAsync("shipped")).Outcome);
        Assert.Equal("AlreadyKnown", (await EventAsync("delivered")).Outcome);

        // A change of just now is read, whatever polling has read before.
        await AcceptAsync("delivered", Thin("pkg-old"));
        await ProcessDueAsync();
        Assert.Single(_client.Windows);
    }

    /// <summary>
    /// A burst over many restaurants: webhook events start at most ten reads in any ten seconds, so thirty of the forty
    /// package requests of that time stay free for polling, which then waits for none of them.
    /// </summary>
    [Fact]
    public async Task ABurst_LeavesPollingItsRequests()
    {
        var clock = new LimiterClock();
        var packageRequests = new TrendyolRequestRateLimiter(clock, clock.Delay, TrendyolRequestRateLimiter.DefaultPermitLimit, TrendyolRequestRateLimiter.DefaultWindow);
        var webhookReads = new TrendyolGoWebhookReadLimit(
            new TrendyolRequestRateLimiter(clock, clock.Delay, TrendyolGoWebhookReadLimit.MaxReads, TrendyolRequestRateLimiter.DefaultWindow));
        var reads = new List<DateTimeOffset>();
        _client.OnFetch = async () =>
        {
            await packageRequests.AcquireAsync(Ct);
            reads.Add(clock.Now);
        };

        for (var restaurant = 0; restaurant < 25; restaurant++)
        {
            _client.Set(Package($"pkg-{restaurant}", "Created"));
            await AcceptAsync("created", Created($"pkg-{restaurant}"));
            await using var central = _central.CreateContext();
            Assert.Equal(1, await Processor(central, reads: webhookReads).ProcessAsync(Due, Ct));

            if (restaurant != TrendyolGoWebhookReadLimit.MaxReads - 1)
                continue;

            // The burst has just used its share. Polling's thirty requests of the same ten seconds start at once.
            for (var request = 0; request < 30; request++)
                await packageRequests.AcquireAsync(Ct);
            Assert.Empty(clock.Waits);
        }

        Assert.Equal(25, reads.Count);
        Assert.All(reads, start => Assert.InRange(reads.Count(r => r >= start && r < start + TimeSpan.FromSeconds(10)), 1, 10));
    }

    [Fact]
    public async Task TheOperatorsList_NamesTheRestaurant_AndHoldsNoCustomer()
    {
        _client.Set(Package("pkg-inspect", "Picking"));
        await AcceptAsync("created", Created("pkg-inspect"));
        await AcceptAsync("created", Created("pkg-inspect"));
        await ProcessDueAsync();

        await using var central = _central.CreateContext();
        var view = Assert.Single(await TrendyolGoMealWebhookInspection.ListAsync(central, 20, _tenantId, Ct));

        Assert.Equal(("restaurant", "created", "pkg-inspect", 2), (view.TenantSlug, view.EventType, view.ExternalOrderId, view.DeliveryCount));
        Assert.Equal((ProviderWebhookEventStatus.Processed, "Reconciled"), (view.Status, view.Outcome));
        Assert.Equal((await SingleOrderAsync("pkg-inspect")).Id, view.OrderId);
        Assert.DoesNotContain("Webhook Customer", view.ToString(), StringComparison.Ordinal);
        Assert.Empty(await TrendyolGoMealWebhookInspection.ListAsync(central, 20, Guid.NewGuid(), Ct));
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
    public async Task TheTestShopsConnection_IsReadAndPolledOnTheStageApiOnly_ARestaurantsStaysOnProduction()
    {
        // The deployment keeps the production API (wasla-preflight requires it); only the test shop's connection is routed.
        // A tenant has at most one connection per platform, so the restaurant's Trendyol GO connection is in its own
        // tenant, polled by the same Worker with the same client.
        var stage = new TrendyolGoMealWebhookPilotOptions
        {
            PlatformConnectionId = _connectionId, SellerId = Seller, StoreId = Store, ProviderApiBaseUrl = "https://stageapi.tgoapis.com"
        };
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
            new TrendyolGoMealWebhookPilotApiRouter(Options.Create(stage)),
            NullLogger<TrendyolGoFoodPlatformClient>.Instance,
            new LimiterClock().Limiter(),
            _clock);

        // The read of a webhook event asks only for the test shop's connection, on the stage API.
        await AcceptAsync("created", Created("pkg-1"));
        await ProcessDueAsync();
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
    /// WAS-235: the tenant is on Wasla Orders when its events are found, and leaves it before they are taken. Nothing is
    /// taken, read or stored, and the event stays as it was.
    /// </summary>
    [Fact]
    public async Task ATenantThatLeavesOrders_KeepsItsEventsUntouched()
    {
        _client.Set(Package("pkg-1", "Created"));
        await AcceptAsync("created", Created("pkg-1"));
        await using var central = _central.CreateContext();
        Assert.Equal(Due, Assert.Single(await Processor(central).FindDueAsync([], 10, Ct)));
        await central.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.MovingToPos), Ct);

        Assert.Equal(0, await Processor(central, products: new TenantProductReader(central)).ProcessAsync(Due, Ct));
        Assert.Empty(await Processor(central).FindDueAsync([], 10, Ct));

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal((ProviderWebhookEventStatus.Pending, 0), (stored.Status, stored.Attempts));
        Assert.Empty(_client.Windows);
        await using var db = await _tenants.CreateAsync(_tenantId, Ct);
        Assert.False(await db.Orders.AnyAsync(Ct));
    }

    private TrendyolGoWebhookDueConnection Due => new(_tenantId, _connectionId);

    private async Task AcceptAsync(string eventType, string body)
    {
        await using var central = _central.CreateContext();
        var result = await new TrendyolGoMealWebhookReceiver(
                Options.Create(new TrendyolGoMealWebhookOptions { Enabled = true, SecretSha256 = [new string('0', 64)] }),
                central,
                new TrendyolGoMealWebhookTally(NullLogger<TrendyolGoMealWebhookTally>.Instance, _clock),
                NullLogger<TrendyolGoMealWebhookReceiver>.Instance,
                _clock)
            .ReceiveAsync(eventType, Encoding.UTF8.GetBytes(body), Ct);
        Assert.True(result is TrendyolGoMealWebhookResult.Stored or TrendyolGoMealWebhookResult.Duplicate, $"The receiver answered {result}.");
    }

    /// <summary>One look at the due events, as the Worker takes it, one restaurant after the other.</summary>
    private async Task<int> ProcessDueAsync()
    {
        await using var central = _central.CreateContext();
        var processed = 0;
        foreach (var due in await Processor(central).FindDueAsync([], 10, Ct))
            processed += await Processor(central).ProcessAsync(due, Ct);
        return processed;
    }

    private async Task<bool> ReplayAsync(Guid eventId)
    {
        await using var central = _central.CreateContext();
        return await TrendyolGoMealWebhookInspection.ReplayAsync(central, eventId, _clock.GetUtcNow().UtcDateTime, Ct);
    }

    private TrendyolGoMealWebhookProcessor Processor(
        CentralDbContext central,
        ITenantProductReader? products = null,
        TrendyolGoWebhookReadLimit? reads = null) =>
        new(central, _tenants, Sync(products), new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            reads ?? new TrendyolGoWebhookReadLimit(TimeProvider.System), NullLogger<TrendyolGoMealWebhookProcessor>.Instance, _clock);

    private OrderSyncService Sync(ITenantProductReader? products = null) =>
        new(_tenants, [_providerClient ?? _client], new PassthroughSecrets(), new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance), _autoApprove, _receipts, _notifier,
            NullLogger<OrderSyncService>.Instance, time: _clock, products: products);

    private async Task<List<TrendyolGoWebhookEvent>> EventsAsync()
    {
        await using var central = _central.CreateContext();
        return await central.TrendyolGoWebhookEvents.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<TrendyolGoWebhookEvent> EventAsync(string eventType) => Assert.Single(await EventsAsync(), e => e.EventType == eventType);

    /// <summary>An earlier event of a package Wasla no longer has as an order of its own.</summary>
    private async Task RememberPackageAsync(string packageId)
    {
        await AcceptAsync("created", Created(packageId));
        await using var central = _central.CreateContext();
        await central.TrendyolGoWebhookEvents.Where(e => e.ExternalOrderId == packageId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, ProviderWebhookEventStatus.Processed).SetProperty(e => e.Outcome, "Reconciled"), Ct);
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

    private string Created(string packageId, string? timestamp = null) =>
        $$"""
        { "id": "{{packageId}}", "supplierId": {{Seller}}, "storeId": {{Store}}, "orderNumber": "946511491", "orderCode": "047",
          "timestamp": {{timestamp ?? _clock.GetUtcNow().ToUnixTimeMilliseconds().ToString()}}, "packageStatus": "Created" }
        """;

    private string Thin(string packageId, int secondsAgo = 0) =>
        $$"""{ "id": "{{packageId}}", "orderNumber": "946511491", "orderCode": "047", "timestamp": {{_clock.GetUtcNow().AddSeconds(-secondsAgo).ToUnixTimeMilliseconds()}} }""";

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

    /// <summary>A new order that came with its own created event.</summary>
    private async Task StoreNewOrderAsync(string packageId)
    {
        _client.Set(Package(packageId, "Created"));
        await AcceptAsync("created", Created(packageId));
        await ProcessDueAsync();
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
        public Func<Task>? OnFetch { get; set; }

        public void Set(params ExternalOrderDto[] orders) => _orders = orders;
        public void FailWith(Exception failure) => _failure = failure;
        public void Succeed() => _failure = null;

        public async Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct)
        {
            Windows.Add(window);
            if (OnFetch is { } onFetch)
                await onFetch();
            return _failure is null ? _orders : throw _failure;
        }

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => Task.CompletedTask;
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// The host stops at the moment the processor marks its event: the order and its effects are stored, the mark is not.
    /// </summary>
    private sealed class StopBeforeTheEventIsMarked : DbCommandInterceptor
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken Token => _stopping.Token;

        public bool Stopped { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"ProcessedAtUtc\"", StringComparison.Ordinal))
            {
                Stopped = true;
                _stopping.Cancel();
                throw new OperationCanceledException(_stopping.Token);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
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
