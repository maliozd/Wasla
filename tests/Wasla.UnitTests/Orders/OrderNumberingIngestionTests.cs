using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-358: the restaurant's own order number through the real ingestion, order settings and order reads, on the real
/// tenant model in SQLite and with a clock the test sets. Orders stored at the same moment are in
/// <see cref="OrderNumberingSqlServerTests"/>, because SQLite does not lock like SQL Server.
/// </summary>
public sealed class OrderNumberingIngestionTests : IDisposable
{
    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    // 26 December 2026, 15:00 in Turkey.
    private readonly OperationalModeTestClock _clock = new() { Now = At("2026-12-26T12:00:00Z") };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OrderNumberingIngestionTests() => _db.CreateTenantDatabase(_tenantId);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ByDefault_OneSequenceForEveryPlatform_CountsOnOverADayChange()
    {
        Assert.Equal((1, 0), await StoreAsync("a-1", FoodPlatform.TrendyolYemek));
        Assert.Equal((2, 0), await StoreAsync("b-1", FoodPlatform.Yemeksepeti));

        _clock.Now = At("2026-12-27T01:59:59Z");
        Assert.Equal((3, 0), await StoreAsync("a-2", FoodPlatform.TrendyolYemek));
        _clock.Now = At("2026-12-27T02:00:00Z");
        Assert.Equal((4, 0), await StoreAsync("b-2", FoodPlatform.Yemeksepeti));
    }

    [Fact]
    public async Task ARepeatedObservation_KeepsTheNumber_AndUsesUpNoOther()
    {
        await StoreAsync("a-1");
        await StoreAsync("a-1");
        // Later with another status: still the same order.
        Assert.Equal((1, 0), await StoreAsync("a-1", status: "Picking"));

        Assert.Equal((2, 0), await StoreAsync("a-2"));
    }

    [Theory]
    [InlineData(OrderNumberingMode.KeepCounting)]
    [InlineData(OrderNumberingMode.RestartDaily)]
    public async Task ADeletedOrCancelledOrder_DoesNotFreeItsNumber(OrderNumberingMode mode)
    {
        await ApplyNowAsync(mode);
        await StoreAsync("a-1");
        await StoreAsync("a-2", status: "Cancelled");
        Assert.Equal(3, (await StoreAsync("a-3")).Number);

        await using (var db = await _db.CreateAsync(_tenantId, Ct))
            await db.Orders.Where(o => o.ExternalOrderId != "a-1").ExecuteDeleteAsync(Ct);

        Assert.Equal(4, (await StoreAsync("a-4")).Number);
        // The deleted order reported again is a new order: a new number, never its old one.
        Assert.Equal(5, (await StoreAsync("a-3")).Number);
    }

    [Fact]
    public async Task Daily_StartsFrom1At0500_NotAtMidnight()
    {
        await ApplyNowAsync(OrderNumberingMode.RestartDaily);

        _clock.Now = At("2026-12-26T20:59:59Z"); // 23:59:59
        Assert.Equal((1, 20261226), await StoreAsync("a-1"));
        _clock.Now = At("2026-12-26T21:00:00Z"); // 00:00
        Assert.Equal((2, 20261226), await StoreAsync("b-1", FoodPlatform.Yemeksepeti));
        _clock.Now = At("2026-12-27T01:59:59Z"); // 04:59:59
        Assert.Equal((3, 20261226), await StoreAsync("a-2"));
        _clock.Now = At("2026-12-27T02:00:00Z"); // 05:00
        Assert.Equal((1, 20261227), await StoreAsync("a-3"));
        Assert.Equal((2, 20261227), await StoreAsync("b-2", FoodPlatform.Yemeksepeti));
    }

    [Fact]
    public async Task TheDay_FollowsWhenWaslaStoresTheOrder_NotWhenItWasPlaced()
    {
        await ApplyNowAsync(OrderNumberingMode.RestartDaily);
        _clock.Now = At("2026-12-27T02:10:00Z"); // 05:10

        Assert.Equal((1, 20261227), await StoreAsync("a-1", placedAt: At("2026-12-27T01:50:00Z").UtcDateTime));
    }

    [Fact]
    public async Task ChangingTheSetting_AppliesFromTheNext0500_InBothDirections_AndNoGivenNumberChanges()
    {
        for (var i = 1; i <= 3; i++)
            await StoreAsync($"keep-{i}");

        var saved = await ChooseAsync(OrderNumberingMode.RestartDaily);
        Assert.Equal(OrderNumberingMode.RestartDaily, saved.OrderNumbering);
        Assert.Equal(At("2026-12-27T02:00:00Z").UtcDateTime, saved.OrderNumberingChangesAtUtc);
        Assert.Equal((4, 0), await StoreAsync("keep-4"));

        _clock.Now = At("2026-12-27T02:00:00Z");
        Assert.Null((await Settings().GetAsync(_tenantId, Ct)).OrderNumberingChangesAtUtc);
        for (var i = 1; i <= 6; i++)
            Assert.Equal((i, 20261227), await StoreAsync($"daily-{i}"));

        saved = await ChooseAsync(OrderNumberingMode.KeepCounting);
        Assert.Equal(At("2026-12-28T02:00:00Z").UtcDateTime, saved.OrderNumberingChangesAtUtc);
        Assert.Equal((7, 20261227), await StoreAsync("daily-7"));

        // Counting on continues above the highest number ever given, daily or not: 7, not 4.
        _clock.Now = At("2026-12-28T02:00:00Z");
        Assert.Equal((8, 0), await StoreAsync("keep-5"));

        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var numbers = await db.Orders.OrderBy(o => o.ExternalOrderId).Select(o => $"{o.ExternalOrderId}={o.WaslaOrderNumber}").ToListAsync(Ct);
        Assert.Equal(
            ["daily-1=1", "daily-2=2", "daily-3=3", "daily-4=4", "daily-5=5", "daily-6=6", "daily-7=7",
             "keep-1=1", "keep-2=2", "keep-3=3", "keep-4=4", "keep-5=8"],
            numbers);
    }

    [Fact]
    public async Task CountingOnAfterShortDays_ContinuesAboveItsOwnHighestNumber()
    {
        for (var i = 1; i <= 5; i++)
            await StoreAsync($"keep-{i}");
        await ApplyNowAsync(OrderNumberingMode.RestartDaily);
        Assert.Equal(1, (await StoreAsync("daily-1")).Number);
        await ApplyNowAsync(OrderNumberingMode.KeepCounting);

        Assert.Equal((6, 0), await StoreAsync("keep-6"));
    }

    [Fact]
    public async Task SettingsSavedWithoutTheNumbering_KeepTheChoice()
    {
        await ChooseAsync(OrderNumberingMode.RestartDaily);

        // The printer settings page saves the same row and does not show the numbering.
        var saved = await Settings().UpdateAsync(_tenantId, new UpdateTenantOrderSettingsCommand(true, true, 2), Ct);

        Assert.Equal(OrderNumberingMode.RestartDaily, saved.OrderNumbering);
        Assert.Equal(At("2026-12-27T02:00:00Z").UtcDateTime, saved.OrderNumberingChangesAtUtc);
        Assert.True(saved.AutoApproveNewOrders);
    }

    [Theory]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 2)]
    public async Task TheNumberingSavedAlone_LeavesTheOtherSettingsAsStored(bool autoApprove, bool autoPrint, int copies)
    {
        await Settings().UpdateAsync(_tenantId, new UpdateTenantOrderSettingsCommand(autoApprove, autoPrint, copies), Ct);

        var saved = await ChooseAsync(OrderNumberingMode.RestartDaily);

        Assert.Equal(saved, await Settings().GetAsync(_tenantId, Ct));
        Assert.Equal(
            (autoApprove, autoPrint, copies, OrderNumberingMode.RestartDaily),
            (saved.AutoApproveNewOrders, saved.AutoPrintReceiptOnAutoApprove, saved.ReceiptPrintCopyCount, saved.OrderNumbering));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ChooseAsync((OrderNumberingMode)7));
    }

    [Fact]
    public async Task TheNumberingSavedAlone_KeepsASettingThatIsSavedAtTheSameTime()
    {
        await Settings().UpdateAsync(_tenantId, new UpdateTenantOrderSettingsCommand(true, true, 2), Ct);
        // Automatic approval is turned off after the numbering save has read the row and before it writes it.
        var between = new BeforeTheFirstSave(() =>
            Settings().UpdateAsync(_tenantId, new UpdateTenantOrderSettingsCommand(false, false, 3), Ct));
        var contexts = new InterceptedTenant(_db.ConnectionStringFor(_tenantId), between);

        await Settings(contexts).UpdateOrderNumberingAsync(_tenantId, OrderNumberingMode.RestartDaily, Ct);

        Assert.True(between.Ran);
        var stored = await Settings().GetAsync(_tenantId, Ct);
        Assert.Equal(
            (false, false, 3, OrderNumberingMode.RestartDaily),
            (stored.AutoApproveNewOrders, stored.AutoPrintReceiptOnAutoApprove, stored.ReceiptPrintCopyCount, stored.OrderNumbering));
    }

    [Fact]
    public async Task TheNumberingSavedAlone_WithoutASettingsRow_StartsTheOthersWithTheirDefaults()
    {
        await using (var db = await _db.CreateAsync(_tenantId, Ct))
            await db.TenantOperationalSettings.ExecuteDeleteAsync(Ct);
        var defaults = await Settings().GetAsync(_tenantId, Ct);

        var saved = await ChooseAsync(OrderNumberingMode.RestartDaily);

        Assert.Equal(
            defaults with { OrderNumbering = OrderNumberingMode.RestartDaily, OrderNumberingChangesAtUtc = At("2026-12-27T02:00:00Z").UtcDateTime },
            saved);
    }

    /// <summary>A provider may list its orders newest first (a Trendyol GO Stage read did): the older order still gets the lower number.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdersOfOneFetch_AreNumberedOldestFirst_WhateverTheProvidersListOrder(bool reconcile)
    {
        var connectionId = await AddConnectionAsync();
        var now = _clock.UtcNow;
        var provider = new ListedOrders(
            Package("no-time", null),
            // A provider clock far ahead counts as no time, as for the stored order time.
            Package("broken-time", now.AddDays(2)),
            Package("newest", now.AddMinutes(-1)),
            Package("same-time-listed-first", now.AddMinutes(-5)),
            Package("same-time-listed-second", now.AddMinutes(-5)),
            Package("oldest", now.AddMinutes(-20)));

        await FetchAsync(provider, connectionId, reconcile);

        Assert.Equal(
            ["oldest", "same-time-listed-first", "same-time-listed-second", "newest", "no-time", "broken-time"],
            await IdsByNumberAsync());

        // The next fetch overlaps this one: stored orders keep their numbers and new ones follow, oldest first again.
        provider.Orders = [Package("later-2", now.AddSeconds(20)), Package("later-1", now.AddSeconds(10)), .. provider.Orders];
        _clock.Now = _clock.Now.AddMinutes(1);
        await FetchAsync(provider, connectionId, reconcile);

        Assert.Equal(
            ["oldest", "same-time-listed-first", "same-time-listed-second", "newest", "no-time", "broken-time", "later-1", "later-2"],
            await IdsByNumberAsync());
    }

    /// <summary>One package listed twice has one order time, so its two observations are applied in the provider's order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APackageListedTwiceInOneFetch_IsOneOrder_AndItsObservationsKeepTheirOrder(bool reconcile)
    {
        var connectionId = await AddConnectionAsync();
        var at = _clock.UtcNow.AddMinutes(-5);
        var provider = new ListedOrders(
            Package("newer", at.AddMinutes(1)),
            Package("twice", at) with { CustomerName = "First observation" },
            Package("twice", at) with { CustomerName = "Second observation" });

        await FetchAsync(provider, connectionId, reconcile);

        Assert.Equal(["twice", "newer"], await IdsByNumberAsync());
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        Assert.Equal("Second observation", (await db.Orders.SingleAsync(o => o.ExternalOrderId == "twice", Ct)).CustomerName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_FindsTheOwnNumberFirst_NewestOnTop_ThenThePlatformsCodes(bool searchCustomerFields)
    {
        await ApplyNowAsync(OrderNumberingMode.RestartDaily);
        await StoreAsync("day1-1", code: "9000000001", shortCode: "8F2");
        _clock.Now = _clock.Now.AddDays(1);
        await StoreAsync("day2-1", code: "9000000003", shortCode: "3C4");
        await StoreAsync("day2-2", code: "9000000204", shortCode: "7D5");

        // Number 1 of both days, the newest first; only then an order whose phone contains a 1.
        string[] byOne = searchCustomerFields ? ["day2-1", "day1-1", "day2-2"] : ["day2-1", "day1-1"];
        Assert.Equal(byOne, await SearchAsync("1", searchCustomerFields));
        Assert.Equal(["day2-2"], (await SearchAsync("2", searchCustomerFields)).Take(1));
        Assert.Equal(["day2-2"], await SearchAsync("9000000204", searchCustomerFields));
        Assert.Equal(["day2-2"], await SearchAsync("7d5", searchCustomerFields));
        Assert.Empty(await SearchAsync("47", searchCustomerFields));

        var counts = await Reader().GetStatusCountsAsync(_tenantId, null, null, null, "1", Ct, searchCustomerFields);
        Assert.Equal(byOne.Length, counts[OrderStatus.New]);
    }

    [Fact]
    public async Task EveryReadAndTheReceipt_CarryTheNumber_AndAnOlderOrderCarriesNone()
    {
        await StoreAsync("new-1", code: "10000032505", shortCode: "1E1");
        var older = await StoreWithoutNumberAsync("old-1", "10000030000");
        Guid numbered;
        await using (var db = await _db.CreateAsync(_tenantId, Ct))
        {
            numbered = (await db.Orders.SingleAsync(o => o.ExternalOrderId == "new-1", Ct)).Id;
            foreach (var orderId in new[] { numbered, older })
                db.PrintJobs.Add(new PrintJob { OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}" });
            await db.SaveChangesAsync(Ct);
        }

        var expected = new Dictionary<Guid, int?> { [numbered] = 1, [older] = null };
        foreach (var includeLineItems in new[] { true, false })
        {
            var list = await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, null, Ct, includeLineItems);
            Assert.Equal(expected, list.Items.ToDictionary(o => o.Id, o => o.WaslaOrderNumber));
        }

        var live = await Reader().GetLiveScreenSnapshotAsync(_tenantId, Ct);
        Assert.Equal(expected, live.Orders.ToDictionary(o => o.Id, o => o.WaslaOrderNumber));
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(live, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        {
            var orders = json.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());
            Assert.Equal(1, orders[numbered].GetProperty("waslaOrderNumber").GetInt32());
            Assert.Equal("10000032505", orders[numbered].GetProperty("displayNumber").GetString());
        }

        foreach (var (id, number) in expected)
            Assert.Equal(number, (await Reader().GetByIdAsync(_tenantId, id, Ct))!.WaslaOrderNumber);

        var history = new PrintJobHistoryService(_db, null!, NullTenantChangeNotifier.Instance, NullLogger<PrintJobHistoryService>.Instance);
        var jobs = await history.GetRecentReceiptJobsAsync(_tenantId, 10, Ct);
        Assert.Equal(expected, jobs.ToDictionary(j => j.OrderId, j => j.WaslaOrderNumber));

        await using var check = await _db.CreateAsync(_tenantId, Ct);
        foreach (var order in await check.Orders.Include(o => o.Items).AsNoTracking().ToListAsync(Ct))
        {
            using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));
            // The platform's number stays where every installed Print Bridge reads it.
            Assert.Equal(order.ExternalOrderCode, payload.RootElement.GetProperty("externalOrderCode").GetString());
            Assert.Equal(expected[order.Id] is not null, payload.RootElement.TryGetProperty("waslaOrderNumber", out var number));
            if (expected[order.Id] is { } own)
                Assert.Equal(own, number.GetInt32());
        }
    }

    private OrderReadService Reader() => new(_db, _clock, NullLogger<OrderReadService>.Instance);

    private TenantOrderSettingsService Settings(ITenantDbContextFactory? contexts = null) =>
        new(contexts ?? _db, new UpdateTenantOrderSettingsCommandValidator(), NullTenantChangeNotifier.Instance, _clock, NullLogger<TenantOrderSettingsService>.Instance);

    private Task<TenantOrderSettingsResult> ChooseAsync(OrderNumberingMode mode) =>
        Settings().UpdateOrderNumberingAsync(_tenantId, mode, Ct);

    /// <summary>Chooses <paramref name="mode"/> and moves the clock past its start, 15:00 on a later day.</summary>
    private async Task ApplyNowAsync(OrderNumberingMode mode)
    {
        var started = _clock.Now;
        _clock.Now = started.AddDays(-1);
        await ChooseAsync(mode);
        _clock.Now = started;
        Assert.Null((await Settings().GetAsync(_tenantId, Ct)).OrderNumberingChangesAtUtc);
    }

    private async Task<IReadOnlyList<string>> SearchAsync(string term, bool searchCustomerFields)
    {
        var found = await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, term, Ct, searchCustomerFields: searchCustomerFields);
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var ids = await db.Orders.ToDictionaryAsync(o => o.Id, o => o.ExternalOrderId, Ct);
        return found.Items.Select(o => ids[o.Id]).ToList();
    }

    /// <summary>One observation of the order through the real ingestion; returns the number the stored order has.</summary>
    private async Task<(int? Number, int? Sequence)> StoreAsync(
        string externalId,
        FoodPlatform platform = FoodPlatform.TrendyolYemek,
        string status = "Created",
        DateTime? placedAt = null,
        string? code = null,
        string? shortCode = null)
    {
        await using (var db = await _db.CreateAsync(_tenantId, Ct))
        {
            var connection = new PlatformConnection { Id = Guid.NewGuid(), Platform = platform, StoreId = "store-1" };
            var package = Package(externalId, placedAt ?? _clock.UtcNow, platform, status, code, shortCode);
            await Ingestion().IngestPackageAsync(_tenantId, db, connection, package, milestonesObservedLive: true, Ct);
        }

        await using var check = await _db.CreateAsync(_tenantId, Ct);
        var order = await check.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalId, Ct);
        return (order.WaslaOrderNumber, order.WaslaOrderNumberSequence);
    }

    private static ExternalOrderDto Package(
        string externalId,
        DateTime? placedAt,
        FoodPlatform platform = FoodPlatform.TrendyolYemek,
        string status = "Created",
        string? code = null,
        string? shortCode = null) =>
        new(
            platform == FoodPlatform.Yemeksepeti ? ProviderPlatform.Yemeksepeti : ProviderPlatform.TrendyolYemek,
            externalId,
            code ?? externalId,
            placedAt,
            "Synthetic Customer",
            "5551110000",
            "Synthetic Street 1",
            100m,
            0m,
            0m,
            100m,
            ProviderPaymentMethod.CreditCard,
            ProviderPaymentStatus.Paid,
            status,
            "{}",
            [new ExternalOrderItemDto(externalId + "-line", "Synthetic Dish", 1, 100m, 100m, null, [])])
        {
            ShortOrderCode = shortCode
        };

    private async Task<Guid> AddConnectionAsync()
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "store-1",
            SupplierId = "supplier-1",
            EncryptedApiKey = "fake-encrypted-key",
            EncryptedApiSecret = "fake-encrypted-secret",
            IsActive = true,
            SyncIntervalSeconds = 0
        };
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync(Ct);
        return connection.Id;
    }

    /// <summary>One fetch of <paramref name="provider"/>'s orders through the polling pass, or through the reconciliation of a webhook event.</summary>
    private async Task FetchAsync(ListedOrders provider, Guid connectionId, bool reconcile)
    {
        var sync = new OrderSyncService(
            _db,
            [provider],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutoApprove(),
            new NoReceipts(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance,
            time: _clock);
        if (reconcile)
            await sync.ReconcileConnectionAsync(_tenantId, connectionId, _clock.UtcNow, Ct);
        else
            Assert.Equal(0, (await sync.SyncTenantWithResultAsync(_tenantId, Ct)).FailedConnections);
    }

    private async Task<List<string>> IdsByNumberAsync()
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var orders = await db.Orders.OrderBy(o => o.WaslaOrderNumber).Select(o => new { o.ExternalOrderId, o.WaslaOrderNumber }).ToListAsync(Ct);
        Assert.Equal(Enumerable.Range(1, orders.Count).Cast<int?>(), orders.Select(o => o.WaslaOrderNumber));
        return orders.Select(o => o.ExternalOrderId).ToList();
    }

    private async Task<Guid> StoreWithoutNumberAsync(string externalId, string code)
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        var order = new Order
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = externalId,
            ExternalOrderCode = code,
            IdempotencyKey = externalId,
            InternalStatus = OrderStatus.New,
            PlatformStatus = "Created",
            CustomerName = "Synthetic Customer",
            CustomerPhone = "5551110000",
            CustomerAddress = "Synthetic Street 1",
            RawPayloadJson = "{}",
            CreatedAtPlatform = _clock.UtcNow,
            ReceivedAt = _clock.UtcNow,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    private OrderIngestion Ingestion() =>
        new(
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutoApprove(),
            new NoReceipts(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderNumberingIngestionTests>.Instance,
            _clock);

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A provider that is fetched by window and lists its orders in the given order.</summary>
    private sealed class ListedOrders(params ExternalOrderDto[] orders) : IFoodPlatformClient
    {
        public IReadOnlyCollection<ExternalOrderDto> Orders { get; set; } = orders;

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

        public TimeSpan? MaxFetchWindow => TimeSpan.FromHours(1);

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult(Orders);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Runs another save once, when the first save has read its row and is about to write it.</summary>
    private sealed class BeforeTheFirstSave(Func<Task> other) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await other();
            }

            return result;
        }
    }

    private sealed class InterceptedTenant(string connectionString, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options));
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
