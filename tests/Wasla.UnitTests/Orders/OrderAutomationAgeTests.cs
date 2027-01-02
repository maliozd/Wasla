using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-345: an order older than <see cref="OrderIngestion.AutomationAgeLimit"/> is never approved or printed without a
/// person, whether synchronization finds it after a long gap or the recovery finds its approval or receipt still
/// pending; it stays on the screens for the operator. The real sync, approval, action and receipt services run on
/// SQLite against a fake provider that answers by fetch window, as Trendyol GO does. The sync clock stands still at
/// <see cref="_now"/>, so the limit is tested to the second. This proves Wasla's own rules, not the real provider.
/// </summary>
public sealed class OrderAutomationAgeTests : IDisposable
{
    private static readonly TimeSpan Limit = OrderIngestion.AutomationAgeLimit;

    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly SqliteConnection _centralConnection = new("Data Source=:memory:");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly OperationalModeTestClock _clock;
    private readonly WindowedProvider _trendyol = new(ProviderPlatform.TrendyolYemek, TimeSpan.FromHours(1));
    private readonly WindowedProvider _yemeksepeti = new(ProviderPlatform.Yemeksepeti, maxFetchWindow: null);

    public OrderAutomationAgeTests()
    {
        _clock = new OperationalModeTestClock { Now = _now };
        _centralConnection.Open();
        using var central = Central();
        central.Database.EnsureCreated();
        central.Tenants.Add(new Tenant
        {
            Id = _tenant,
            Name = "Age Restaurant",
            Slug = "age",
            PrimaryDomain = "age.app.wasla.local",
            DatabaseName = "unused",
            EncryptedConnectionString = "unused",
            EncryptionKeyVersion = 1,
            IsActive = true,
            CreatedAt = _now,
            UpdatedAt = _now
        });
        central.SaveChanges();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheLimitIsOneHour_AndNotLongerThanACurrentFetchWindow()
    {
        Assert.Equal(TimeSpan.FromHours(1), Limit);
        // Otherwise the recovery could approve an order before backfill has read what happened to it in the gap.
        Assert.True(Limit <= TrendyolGoFoodPlatformClient.FetchWindowLength);
    }

    [Fact]
    public async Task AfterALongGap_OnlyTheFreshOrderIsApprovedAndPrinted()
    {
        var gapStart = _now.AddHours(-8);
        await SeedTenantAsync(checkpoint: gapStart);
        // Stored before the gap: an approval that was still pending, and an order waiting for the operator.
        await StoreAsync("due-then-cancelled", gapStart, OrderAutoApproveState.Due);
        await StoreAsync("due-then-accepted", gapStart, OrderAutoApproveState.Due);
        await StoreAsync("waiting-then-accepted", gapStart);
        // What the platform reports after the gap.
        _trendyol.Put("due-then-cancelled", "Cancelled", gapStart, _now.AddHours(-6));
        _trendyol.Put("due-then-accepted", "Picking", gapStart, _now.AddHours(-6));
        _trendyol.Put("waiting-then-accepted", "Picking", gapStart, _now.AddHours(-6));
        _trendyol.Put("old-picking", "Picking", _now.AddHours(-7), _now.AddHours(-7));
        _trendyol.Put("old-created", "Created", _now.AddHours(-5), _now.AddHours(-5));
        _trendyol.Put("old-delivered", "Delivered", _now.AddHours(-5), _now.AddHours(-4));
        _trendyol.Put("fresh-created", "Created", _now.AddMinutes(-3), _now.AddMinutes(-3));
        _trendyol.Put("fresh-picking", "Picking", _now.AddMinutes(-4), _now.AddMinutes(-2));

        // The current pass and its recovery run before any backfill.
        await Worker().SyncTenantAsync(_tenant, Ct);
        Assert.Equal(["fresh-created"], _trendyol.Accepted);

        await BackfillToTheEndAsync();
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal(["fresh-created"], _trendyol.Accepted);
        Assert.Equal(["fresh-created", "fresh-picking"], await PrintedAsync());
        var orders = await OrdersAsync();
        Assert.Equal(8, orders.Count);
        Assert.Equal(OrderStatus.Preparing, orders["fresh-created"].InternalStatus);
        Assert.Equal(OrderStatus.New, orders["old-created"].InternalStatus);
        Assert.Equal(OrderStatus.Preparing, orders["old-picking"].InternalStatus);
        Assert.Equal(OrderStatus.Preparing, orders["due-then-accepted"].InternalStatus);
        Assert.Equal(OrderStatus.Preparing, orders["waiting-then-accepted"].InternalStatus);
        Assert.Equal(OrderStatus.Cancelled, orders["due-then-cancelled"].InternalStatus);
        Assert.Equal(OrderStatus.Delivered, orders["old-delivered"].InternalStatus);
        Assert.All(orders.Values, o => Assert.Null(o.AutoApproveState));
        Assert.All(orders.Values, o => Assert.False(o.FirstReceiptDue));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task ANewOrder_IsApprovedAndPrintedUpToTheLimit_AndNotPastIt(int secondsPastTheLimit, bool automated)
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        var placed = _now - Limit - TimeSpan.FromSeconds(secondsPastTheLimit);
        _trendyol.Put("created", "Created", placed, _now.AddSeconds(-30));
        _trendyol.Put("picking", "Picking", placed, _now.AddSeconds(-30));

        await Worker().SyncTenantAsync(_tenant, Ct);

        var orders = await OrdersAsync();
        Assert.Equal(automated ? ["created"] : [], _trendyol.Accepted);
        Assert.Equal(automated ? OrderStatus.Preparing : OrderStatus.New, orders["created"].InternalStatus);
        Assert.Equal(OrderStatus.Preparing, orders["picking"].InternalStatus);
        Assert.Equal(automated ? ["created", "picking"] : [], await PrintedAsync());
    }

    [Fact]
    public async Task ANewOrder_WithoutAProviderTime_IsMeasuredFromItsImport()
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        _trendyol.Put("undated", "Created", placed: null, _now.AddSeconds(-30));

        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal(["undated"], _trendyol.Accepted);
        Assert.Equal(["undated"], await PrintedAsync());
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task TheRecovery_ApprovesAPendingOrderUpToTheLimit_AndLeavesAnOlderOneToTheOperator(int secondsPastTheLimit, bool approved)
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        // The import was recent: the provider's order time decides.
        await StoreAsync("pending", _now - Limit - TimeSpan.FromSeconds(secondsPastTheLimit), OrderAutoApproveState.Due, receivedAt: _now.AddMinutes(-10));

        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        var order = (await OrdersAsync())["pending"];
        Assert.Equal(approved ? ["pending"] : [], _trendyol.Accepted);
        Assert.Equal(approved ? OrderStatus.Preparing : OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.Equal(approved ? ["pending"] : [], await PrintedAsync());
    }

    [Fact]
    public async Task TheRecovery_StillResolvesAnOldApprovalWhoseCallHadStarted()
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        await StoreAsync("calling", _now.AddHours(-5), OrderAutoApproveState.Calling);

        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        Assert.Empty(_trendyol.Accepted);
        Assert.Equal(OrderAutoApproveState.Unconfirmed, (await OrdersAsync())["calling"].AutoApproveState);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task TheRecovery_PrintsAPendingReceipt_ByTheTimeSinceTheAcceptance(int secondsPastTheLimit, bool printed)
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        var since = _now - Limit - TimeSpan.FromSeconds(secondsPastTheLimit);
        // Accepted at a known time, whatever the order's age; and accepted at an unknown time, so the order's age counts.
        await StoreAsync("accepted", _now.AddHours(-9), status: OrderStatus.Preparing, acceptedAt: since, receiptDue: true);
        await StoreAsync("undated", since, status: OrderStatus.Preparing, receiptDue: true);

        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        Assert.Equal(printed ? ["accepted", "undated"] : [], await PrintedAsync());
        Assert.All((await OrdersAsync()).Values, o =>
        {
            Assert.False(o.FirstReceiptDue);
            Assert.Equal(OrderStatus.Preparing, o.InternalStatus);
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(30, false)]
    public async Task AnOldOrderAcceptedOnThePlatform_IsPrintedOnlyWhenTheAcceptanceIsSeenLive(int checkpointMinutesAgo, bool printed)
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-checkpointMinutesAgo));
        await StoreAsync("panel", _now.AddHours(-5));
        _trendyol.Put("panel", "Picking", _now.AddHours(-5), _now.AddSeconds(-30));

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        Assert.Equal(OrderStatus.Preparing, (await OrdersAsync())["panel"].InternalStatus);
        Assert.Equal(printed ? ["panel"] : [], await PrintedAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatusOnlyAcceptanceOfAnOldOrder_FollowsTheSameRule(bool seenLive)
    {
        var connection = await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        await StoreAsync("event", _now.AddHours(-5));

        await Worker().ApplyStatusObservationAsync(
            _tenant,
            connection,
            new OrderStatusObservation(FoodPlatform.TrendyolYemek, "event", OrderStatus.Preparing, "Picking"),
            seenLive,
            Ct);

        Assert.Equal(OrderStatus.Preparing, (await OrdersAsync())["event"].InternalStatus);
        Assert.Equal(seenLive ? ["event"] : [], await PrintedAsync());
    }

    [Fact]
    public async Task AnOldOrder_StaysOnTheLiveScreen_AndTheOperatorApprovesAndPrintsIt()
    {
        await SeedTenantAsync(checkpoint: _now.AddHours(-8));
        _trendyol.Put("approve-me", "Created", _now.AddHours(-5), _now.AddHours(-5));
        _trendyol.Put("print-me", "Picking", _now.AddHours(-5), _now.AddHours(-5));
        await Worker().SyncTenantAsync(_tenant, Ct);
        await BackfillToTheEndAsync();
        var orders = await OrdersAsync();

        var snapshot = await new OrderReadService(_tenants, _clock, NullLogger<OrderReadService>.Instance).GetLiveScreenSnapshotAsync(_tenant, Ct);
        Assert.Equal(orders.Values.Select(o => o.Id).Order(), snapshot.Orders.Select(o => o.Id).Order());
        Assert.All(snapshot.Orders, o => Assert.False(o.AutoApproveUnconfirmed));
        Assert.Empty(await PrintedAsync());

        // The operator's Approve, as OrdersController runs it: the provider accept, then the automatic receipt.
        var approval = await Actions().TryApproveAsync(_tenant, orders["approve-me"].Id, Ct);
        await ReceiptCreation().TryCreateOnOrderAcceptedAsync(_tenant, orders["approve-me"].Id, Ct);
        var print = await new ManualOrderPrintService(_tenants, ReceiptJobs(), printJobHistory: null!, NullLogger<ManualOrderPrintService>.Instance)
            .QueueReceiptPrintAsync(_tenant, orders["print-me"].Id, "Age Restaurant", Ct);

        Assert.True(approval.Succeeded);
        Assert.True(print.Success);
        Assert.Equal(["approve-me"], _trendyol.Accepted);
        Assert.Equal(["approve-me", "print-me"], await PrintedAsync());
    }

    /// <summary>The age limit counts from the operator's approval, so an old order approved just now still gets its receipt.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(61, false)]
    public async Task AReceiptTheOperatorsApprovalStillOwes_IsPrintedByTheRecovery_WithinAnHourOfTheApproval(int minutesSinceTheApproval, bool printed)
    {
        await SeedTenantAsync(checkpoint: _now.AddMinutes(-1));
        await StoreAsync("old", _now.AddHours(-5));
        Assert.True((await Actions().TryApproveAsync(_tenant, (await OrdersAsync())["old"].Id, Ct)).Succeeded);
        Assert.True((await OrdersAsync())["old"].FirstReceiptDue);

        _clock.Now = _now.AddMinutes(minutesSinceTheApproval);
        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        Assert.Equal(printed ? ["old"] : [], await PrintedAsync());
        Assert.False((await OrdersAsync())["old"].FirstReceiptDue);
    }

    /// <summary>
    /// WAS-413: the receipt an own-channel order still owes is made up in a pass that reads no connection: the restaurant has
    /// none, only an inactive one, or its one waits with an open circuit. A platform order waits for a pass that reads its connection.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("inactive")]
    [InlineData("circuit open")]
    public async Task AnOwnChannelOrdersOwedReceipt_IsPrintedWithoutAConnectionToRead(string connection)
    {
        await SeedTenantAsync();
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
        {
            var only = await db.PlatformConnections.SingleAsync(Ct);
            if (connection == "none")
                db.PlatformConnections.Remove(only);
            only.IsActive = connection != "inactive";
            only.CircuitOpenUntil = connection == "circuit open" ? _now.AddMinutes(5) : null;
            await db.SaveChangesAsync(Ct);
        }

        foreach (var (id, platform, acceptedAt, status) in new[]
                 {
                     ("own", FoodPlatform.OwnChannel, _now.AddMinutes(-5), OrderStatus.Preparing),
                     ("own-late", FoodPlatform.OwnChannel, _now.AddHours(-2), OrderStatus.Preparing),
                     ("own-ended", FoodPlatform.OwnChannel, _now.AddMinutes(-5), OrderStatus.Cancelled),
                     ("platform", FoodPlatform.TrendyolYemek, _now.AddMinutes(-5), OrderStatus.Preparing)
                 })
            await StoreAsync(id, _now.AddHours(-3), status: status, acceptedAt: acceptedAt, receiptDue: true, platform: platform);

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal(["own"], await PrintedAsync());
        Assert.Equal(["platform"], (await OrdersAsync()).Values.Where(o => o.FirstReceiptDue).Select(o => o.ExternalOrderId));
    }

    [Fact]
    public async Task AYemeksepetiOrder_PlacedLongAgoButPushedNow_IsApprovedAndPrinted()
    {
        var connection = await SeedTenantAsync(platform: FoodPlatform.Yemeksepeti);
        var pushed = WindowedProvider.Order(ProviderPlatform.Yemeksepeti, "advance", "RECEIVED", _now.AddHours(-9), _now);

        await Worker().IngestPushedOrderAsync(_tenant, connection, pushed, Ct);
        var stored = (await OrdersAsync())["advance"];
        Assert.Equal(OrderAutoApproveState.Due, stored.AutoApproveState);
        await Worker().RunPushedOrderAutomationAsync(_tenant, stored.Id, Ct);

        Assert.Equal(["advance"], _yemeksepeti.Accepted);
        Assert.Equal(["advance"], await PrintedAsync());
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task TheRecovery_MeasuresAYemeksepetiOrderFromItsArrival(int secondsPastTheLimit, bool approved)
    {
        await SeedTenantAsync(platform: FoodPlatform.Yemeksepeti);
        await StoreAsync(
            "pushed",
            placed: _now.AddHours(-9),
            OrderAutoApproveState.Due,
            receivedAt: _now - Limit - TimeSpan.FromSeconds(secondsPastTheLimit),
            platform: FoodPlatform.Yemeksepeti);

        await Worker().RecoverPendingAutomationAsync(_tenant, Ct);

        Assert.Equal(approved ? ["pushed"] : [], _yemeksepeti.Accepted);
        Assert.Equal(approved ? ["pushed"] : [], await PrintedAsync());
        Assert.Null((await OrdersAsync())["pushed"].AutoApproveState);
    }

    /// <summary>The kitchen gets a pre-order's receipt at the acceptance, like any other order's (owner's decision of 2026-12-26).</summary>
    [Fact]
    public async Task APreOrder_IsApprovedAndPrintedAtOnce_HoweverFarAwayItsTimeIs()
    {
        var connection = await SeedTenantAsync(platform: FoodPlatform.Yemeksepeti);
        var pushed = WindowedProvider.Order(ProviderPlatform.Yemeksepeti, "advance", "RECEIVED", _now.AddMinutes(-1), _now) with
        {
            IsPreOrder = true,
            ExpectedDeliveryAtUtc = _now.AddHours(20)
        };

        await Worker().IngestPushedOrderAsync(_tenant, connection, pushed, Ct);
        await Worker().RunPushedOrderAutomationAsync(_tenant, (await OrdersAsync())["advance"].Id, Ct);

        var order = (await OrdersAsync())["advance"];
        Assert.True(order.IsPreOrder);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.False(order.FirstReceiptDue);
        Assert.Equal(["advance"], _yemeksepeti.Accepted);
        Assert.Equal(["advance"], await PrintedAsync());
    }

    public void Dispose()
    {
        _tenants.Dispose();
        _centralConnection.Dispose();
    }

    private OrderSyncService Worker() =>
        new(
            _tenants,
            [_trendyol, _yemeksepeti],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new OrderAutoApproveService(_tenants, Actions(), ReceiptCreation(), new Plans.FixedPackageGate(), NullLogger<OrderAutoApproveService>.Instance),
            ReceiptCreation(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance,
            time: _clock);

    private async Task BackfillToTheEndAsync()
    {
        for (var turn = 0; turn < 24; turn++)
        {
            if ((await Worker().BackfillTenantAsync(_tenant, Ct)).ConnectionCount == 0)
                return;
        }

        Assert.Fail("Backfill did not catch up.");
    }

    private OrderActionService Actions() =>
        new(_tenants, [_trendyol, _yemeksepeti], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

    private OrderReceiptCreationService ReceiptCreation() =>
        new(_tenants, Central(), ReceiptJobs(), NullLogger<OrderReceiptCreationService>.Instance);

    private ReceiptPrintJobService ReceiptJobs() =>
        new(_tenants, new DefaultTemplates(), NullTenantChangeNotifier.Instance, NullLogger<ReceiptPrintJobService>.Instance);

    private CentralDbContext Central() =>
        new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_centralConnection).Options);

    /// <summary>A Live tenant with Auto Approve and automatic receipts on, and one connection.</summary>
    private async Task<Guid> SeedTenantAsync(DateTime? checkpoint = null, FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        var connection = new PlatformConnection
        {
            Platform = platform,
            StoreId = "store-age",
            EncryptedApiKey = "encrypted",
            EncryptedApiSecret = "encrypted",
            IsActive = true,
            SyncIntervalSeconds = 0,
            LastSuccessfulSync = checkpoint
        };
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync(Ct);
        return connection.Id;
    }

    /// <summary>An order Wasla already has, as ingestion stored it earlier.</summary>
    private async Task StoreAsync(
        string id,
        DateTime placed,
        OrderAutoApproveState? approval = null,
        DateTime? receivedAt = null,
        OrderStatus status = OrderStatus.New,
        DateTime? acceptedAt = null,
        bool receiptDue = false,
        FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        db.Orders.Add(new Order
        {
            Platform = platform,
            ExternalOrderId = id,
            ExternalOrderCode = id,
            IdempotencyKey = OrderIngestion.IdempotencyKey(platform, id),
            StoreId = "store-age",
            InternalStatus = status,
            PlatformStatus = status == OrderStatus.New ? "Created" : "Picking",
            CreatedAtPlatform = placed,
            ReceivedAt = receivedAt ?? placed,
            AcceptedAt = acceptedAt,
            RawPayloadJson = "{}",
            ChangeVersion = 1,
            AutoApproveState = approval,
            FirstReceiptDue = receiptDue || approval is not null
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Dictionary<string, Order>> OrdersAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        return (await db.Orders.AsNoTracking().ToListAsync(Ct)).ToDictionary(o => o.ExternalOrderId, StringComparer.Ordinal);
    }

    /// <summary>The order of every receipt job, once per job.</summary>
    private async Task<string[]> PrintedAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        var printed = await db.PrintJobs.AsNoTracking()
            .Where(j => j.Type == PrintJobType.Receipt)
            .Join(db.Orders, j => j.OrderId, o => o.Id, (_, o) => o.ExternalOrderId)
            .ToListAsync(Ct);
        return printed.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Returns the orders last modified inside the requested window and records every accept call.</summary>
    private sealed class WindowedProvider(ProviderPlatform platform, TimeSpan? maxFetchWindow) : IFoodPlatformClient
    {
        private readonly List<ExternalOrderDto> _orders = [];

        public List<string> Accepted { get; } = [];

        public ProviderPlatform Platform => platform;

        public TimeSpan? MaxFetchWindow => maxFetchWindow;

        public void Put(string id, string status, DateTime? placed, DateTime modified) =>
            _orders.Add(Order(platform, id, status, placed, modified));

        public static ExternalOrderDto Order(ProviderPlatform platform, string id, string status, DateTime? placed, DateTime modified) =>
            new(
                Platform: platform,
                ExternalOrderId: id,
                ExternalOrderCode: id,
                OrderedAtUtc: placed,
                CustomerName: "Test Customer",
                CustomerPhone: "+905555555555",
                CustomerAddress: "Test Address",
                Subtotal: 100m,
                DeliveryFee: 0m,
                ServiceFee: 0m,
                Total: 100m,
                PaymentMethod: ProviderPaymentMethod.CreditCard,
                PaymentStatus: ProviderPaymentStatus.Paid,
                ExternalStatus: status,
                RawPayloadJson: "{}",
                Items: [new ExternalOrderItemDto($"{id}-item", "Lahmacun", 1, 100m, 100m, null, [])],
                ModifiedAtUtc: modified);

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>(
                _orders.Where(o => o.ModifiedAtUtc >= window.StartUtc && o.ModifiedAtUtc <= window.EndUtc).ToList());

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
        {
            Accepted.Add(externalOrderId);
            return Task.CompletedTask;
        }

        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class DefaultTemplates : IReceiptTemplateSettingsService
    {
        public Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct) =>
            Task.FromResult(ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, defaultReceiptLanguage));

        public Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
