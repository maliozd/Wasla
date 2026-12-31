using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Refunds;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit.FakePlatform;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// WAS-379: what the Worker asks a platform about refund requests, what it keeps, and that nothing it meets reaches the
/// orders, the connection or another restaurant. SQLite; the platform is a script.
/// </summary>
public sealed class OrderRefundRoundTests : IDisposable
{
    private readonly OrderRefundTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    // ---- What is kept ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ANewRequest_IsKeptBesideItsOrder_WithTheProductsName()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: [Piece("piece-1", line: "1"), Piece("piece-2", line: "3")]));

        await _kit.RunAsync(tenant);

        var kept = Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal((order, "request-1", "98765001", 120m, OrderRefundSettlement.Money), (kept.OrderId, kept.ExternalRequestId, kept.OrderNumber, kept.TotalAmount, kept.Settlement));
        Assert.Equal((_kit.Now.AddMinutes(-10), _kit.Now), (kept.OpenedAt, kept.CreatedAt));
        Assert.Equal(["Künefe", "Ayran"], kept.Items.Select(i => i.ProductName));
        Assert.All(kept.Items, i => Assert.Equal((OrderRefundItemState.WaitingForRestaurant, 4005, "Eksik ürün", "Paketten çıkmadı."), (i.State, i.ReasonCode, i.ReasonText, i.CustomerNote)));
        Assert.Equal(["https://photos.example.invalid/1.jpeg"], OrderItemRemovals.Read<string>(kept.Items[0].CustomerPhotosJson));
    }

    /// <summary>
    /// Photos whose address leads nowhere are remembered: a later read that names none does not forget them, one with whole
    /// links does.
    /// </summary>
    [Fact]
    public async Task PhotosWithoutALink_AreRemembered()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        foreach (var (hidden, links, expected) in new (bool, string[], bool)[] { (true, [], true), (false, [], true), (false, ["https://photos.example.invalid/1.jpeg"], false) })
        {
            _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: Piece() with { PhotoUrls = links, HasPhotosWithoutLink = hidden }));
            await _kit.RunAsync(tenant);

            var shown = Assert.Single(Assert.Single((await _kit.Reader().GetForOrderAsync(tenant, order, Ct))!).Items);
            Assert.Equal((expected, links.Length), (shown.HasPhotosWithoutLink, shown.CustomerPhotos.Count));
        }
    }

    /// <summary>Answered in the platform's panel: the next read brings the result, in place and without a second row.</summary>
    [Fact]
    public async Task AnAnsweredRequest_TakesThePlatformsResult_AndAnUnchangedOneWritesNothing()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request());
        await _kit.RunAsync(tenant);
        var first = Assert.Single(await _kit.StoredAsync(tenant));

        _kit.Clock.Now = _kit.Clock.Now.AddMinutes(5);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request() with { OpenedAtUtc = first.OpenedAt });
        await _kit.RunAsync(tenant);
        var unchanged = Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal((first.UpdatedAt, first.Items[0].UpdatedAt), (unchanged.UpdatedAt, unchanged.Items[0].UpdatedAt));

        var answered = _kit.Now;
        _kit.Platform.Answer = (_, query) => query.OnlyWaiting
            ? Of()
            : Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.Accepted) with { CompletedAtUtc = answered, PaidByRestaurant = true }]) with { OpenedAtUtc = first.OpenedAt });
        await _kit.RunAsync(tenant);

        var result = Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal(first.Id, result.Id);
        Assert.Equal((OrderRefundItemState.Accepted, answered, true), (result.Items[0].State, result.Items[0].CompletedAt, result.Items[0].PaidByRestaurant));
        Assert.Equal(first.Items[0].Id, result.Items[0].Id);
    }

    /// <summary>In one round the list of the last days is read after the waiting ones, so its state is the newer one.</summary>
    [Fact]
    public async Task WithinARound_TheLaterReadWins()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, query) => Of(_kit.Request(items: [Piece(state: query.OnlyWaiting ? PlatformRefundItemState.WaitingForRestaurant : PlatformRefundItemState.UnderReview)]));

        await _kit.RunAsync(tenant);

        Assert.Equal(OrderRefundItemState.UnderReview, Assert.Single(await _kit.StoredAsync(tenant)).Items[0].State);
    }

    [Theory]
    [InlineData("package-1", null, true)]
    // The package was replaced since (WAS-375): its old id still leads to the order.
    [InlineData("package-old", null, true)]
    // The platform has no package id yet: the order number finds the order.
    [InlineData(null, "98765001", true)]
    [InlineData("package-other", "11111111", false)]
    public async Task TheOrder_IsFoundByItsPackage_ThenByItsNumber(string? package, string? number, bool found)
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        await using (var db = await _kit.Databases.CreateAsync(tenant, Ct))
        {
            db.OrderPreviousPackages.Add(new() { Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = "package-old", OrderId = order, ReplacedAt = _kit.Now });
            await db.SaveChangesAsync(Ct);
        }

        _kit.Platform.Answer = (_, _) => Of(_kit.Request(package: package, number: number));
        await _kit.RunAsync(tenant);

        Assert.Equal(found ? order : null, Assert.Single(await _kit.StoredAsync(tenant)).OrderId);
    }

    /// <summary>Two orders with one number: a guess could show one customer's request on another's order.</summary>
    [Fact]
    public async Task ANumberTwoOrdersHave_LeadsToNone()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant, "package-1");
        await _kit.AddOrderAsync(tenant, "package-2");
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(package: null));

        await _kit.RunAsync(tenant);

        Assert.Null(Assert.Single(await _kit.StoredAsync(tenant)).OrderId);
    }

    /// <summary>The name stays unknown, and is found later when the order arrives.</summary>
    [Fact]
    public async Task AnUnknownProduct_StaysWithoutAName_AndAnOrderThatComesLaterIsFound()
    {
        var tenant = await _kit.AddTenantAsync();
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: [Piece("piece-1", line: "1"), Piece("piece-2", line: "99")]));
        await _kit.RunAsync(tenant);
        var alone = Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Null(alone.OrderId);
        Assert.All(alone.Items, i => Assert.Equal((null, null, null), (i.ProductName, i.CustomerNote, i.CustomerPhotosJson)));

        var order = await _kit.AddOrderAsync(tenant);
        await _kit.RunAsync(tenant);

        var matched = Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal(order, matched.OrderId);
        Assert.Equal(["Künefe", null], matched.Items.Select(i => i.ProductName));
        Assert.Equal("Paketten çıkmadı.", matched.Items[0].CustomerNote);
    }

    // ---- What is not kept -------------------------------------------------------------------------------------------

    /// <summary>One seller account can hold several stores, each another restaurant in Wasla.</summary>
    [Fact]
    public async Task ARequestOfAnotherStore_IsNeverKept_EvenWithAKnownOrderNumber()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(store: "900003"));

        await _kit.RunAsync(tenant);

        Assert.Empty(await _kit.StoredAsync(tenant));
    }

    [Fact]
    public async Task ARequestThatNamesNoStore_IsKeptOnlyWithAnOrderOfThisRestaurant()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request("known", store: null), _kit.Request("stranger", "package-9", "99999999", store: null));

        await _kit.RunAsync(tenant);

        Assert.Equal("known", Assert.Single(await _kit.StoredAsync(tenant)).ExternalRequestId);
    }

    /// <summary>Nothing to open and nothing to answer: a finished request without an order would only be stored.</summary>
    [Fact]
    public async Task AFinishedRequestWithoutAnOrder_IsNotKept()
    {
        var tenant = await _kit.AddTenantAsync();
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.Accepted)]));

        await _kit.RunAsync(tenant);

        Assert.Empty(await _kit.StoredAsync(tenant));
    }

    /// <summary>
    /// A store that moved to Uber Eats: its requests come already accepted and never wait. They are kept beside their order,
    /// and nothing announces them (WAS-379).
    /// </summary>
    [Fact]
    public async Task AMovedStoresRequest_IsKeptForInformation_WithoutANotice()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, query) => query.OnlyWaiting ? Of() : Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.Accepted) with { PaidByRestaurant = true, CompletedAtUtc = _kit.Now }]));

        await _kit.RunAsync(tenant);

        Assert.Empty((await _kit.Reader().GetWaitingAsync(tenant, Ct))!);
        Assert.Equal(OrderRefundState.Accepted, Assert.Single((await _kit.Reader().GetForOrderAsync(tenant, order, Ct))!).State);
    }

    /// <summary>WAS-369: after the customer's data was removed, a later read must not bring it back.</summary>
    [Fact]
    public async Task ARequestOfACleanedOrder_IsKeptWithoutTheCustomersWordsAndPhotos()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant, customerDataRemovedAt: _kit.Now.AddDays(-1), payload: string.Empty);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: Piece() with { HasPhotosWithoutLink = true }));

        await _kit.RunAsync(tenant);

        var item = Assert.Single(Assert.Single(await _kit.StoredAsync(tenant)).Items);
        Assert.False(item.HasPhotosWithoutLink);
        Assert.Equal((null, null, null, "Eksik ürün"), (item.CustomerNote, item.CustomerPhotosJson, item.ProductName, item.ReasonText));
    }

    [Fact]
    public async Task ATextLongerThanItsColumn_IsCut_AndALongIdIsNotKept()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(
            _kit.Request(items: [Piece() with { CustomerNote = new string('a', 1999) + "😀 more", ReasonText = new string('b', 900) }]),
            _kit.Request(new string('x', 129)));

        await _kit.RunAsync(tenant);

        var item = Assert.Single(Assert.Single(await _kit.StoredAsync(tenant)).Items);
        Assert.Equal((new string('a', 1999), new string('b', 200)), (item.CustomerNote, item.ReasonText));
    }

    // ---- What is asked ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The waiting ones and the last three days in every round; an open one that neither list names, once an hour by its
    /// order number, until it is decided.
    /// </summary>
    [Fact]
    public async Task ARoundAsksTwice_AndOnceAnHourForAnOpenRequestTheListsLeaveOut()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        var schedule = new OrderRefundSchedule();
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.UnderReview)]));
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(["waiting", "since " + _kit.Now.AddDays(-3).ToString("O")], _kit.Platform.Reads);

        // Four days later the lists no longer name it.
        _kit.Clock.Now = _kit.Clock.Now.AddDays(4);
        _kit.Platform.Answer = (_, query) => query.OrderNumber is null ? Of() : Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.UnderReview)]));
        await _kit.RunAsync(tenant, schedule);
        _kit.Clock.Now = _kit.Clock.Now.AddMinutes(5);
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(["order 98765001"], _kit.Platform.Reads.Where(read => read.StartsWith("order", StringComparison.Ordinal)));

        _kit.Clock.Now = _kit.Clock.Now.AddHours(1);
        _kit.Platform.Answer = (_, query) => query.OrderNumber is null ? Of() : Of(_kit.Request(items: [Piece(state: PlatformRefundItemState.Rejected)]));
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(OrderRefundItemState.Rejected, Assert.Single(await _kit.StoredAsync(tenant)).Items[0].State);

        _kit.Clock.Now = _kit.Clock.Now.AddHours(2);
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(2, _kit.Platform.Reads.Count(read => read.StartsWith("order", StringComparison.Ordinal)));
    }

    /// <summary>A platform that refuses the call is left alone for an hour; a passing fault is tried again next time.</summary>
    [Theory]
    [InlineData(PlatformCallOutcome.NotSupported, true)]
    [InlineData(PlatformCallOutcome.AuthFailed, true)]
    [InlineData(PlatformCallOutcome.Rejected, true)]
    [InlineData(PlatformCallOutcome.Unknown, false)]
    [InlineData(PlatformCallOutcome.Throttled, false)]
    public async Task ARefusedConnection_Rests(PlatformCallOutcome outcome, bool rests)
    {
        var tenant = await _kit.AddTenantAsync();
        var schedule = new OrderRefundSchedule();
        _kit.Platform.Answer = (_, _) => PlatformCallResult<PlatformRefundRequests>.Failed(outcome, PlatformCallFailure.Status, 404);

        await _kit.RunAsync(tenant, schedule);
        _kit.Clock.Now = _kit.Clock.Now.AddMinutes(5);
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(rests ? 1 : 2, _kit.Platform.Reads.Count);

        _kit.Clock.Now = _kit.Clock.Now.AddHours(1);
        await _kit.RunAsync(tenant, schedule);
        Assert.Equal(rests ? 2 : 3, _kit.Platform.Reads.Count);
    }

    /// <summary>The waiting requests are kept although the second list failed, and nothing is asked by order number on that evidence.</summary>
    [Fact]
    public async Task AFailedSecondList_DoesNotLoseTheFirst()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, query) => query.OnlyWaiting ? Of(_kit.Request()) : PlatformCallResult<PlatformRefundRequests>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);

        await _kit.RunAsync(tenant);

        Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal(2, _kit.Platform.Reads.Count);
    }

    [Fact]
    public async Task AnInactiveConnection_AndAPlatformWithoutRefunds_AreNotAsked()
    {
        await _kit.RunAsync(await _kit.AddTenantAsync("inactive", connectionIsActive: false));
        await _kit.RunAsync(await _kit.AddTenantAsync("yemeksepeti", FoodPlatform.Yemeksepeti));

        Assert.Empty(_kit.Platform.Reads);
    }

    // ---- What it never touches --------------------------------------------------------------------------------------

    /// <summary>A read that fails or throws changes no order and nothing on the connection, whose badge the screens show.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailure_LeavesTheConnectionAndTheOrdersAsTheyWere(bool throws)
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        var before = await SnapshotAsync(tenant);
        _kit.Platform.Answer = (_, _) => throws
            ? throw new InvalidOperationException("boom")
            : PlatformCallResult<PlatformRefundRequests>.Failed(PlatformCallOutcome.NotSupported, PlatformCallFailure.Status, 404);

        await _kit.RunAsync(tenant);

        Assert.Single(_kit.Platform.Reads);
        Assert.Equal(before, await SnapshotAsync(tenant));
        await using var db = await _kit.Databases.CreateAsync(tenant, Ct);
        Assert.Equal((0, 0), (await db.SyncLogs.CountAsync(Ct), await db.IntegrationErrors.CountAsync(Ct)));
    }

    /// <summary>A kept request changes the order's own row in no way: its version and time belong to the order.</summary>
    [Fact]
    public async Task AKeptRequest_LeavesTheOrderRowAlone()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        var before = await SnapshotAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request());

        await _kit.RunAsync(tenant);

        Assert.Single(await _kit.StoredAsync(tenant));
        Assert.Equal(before, await SnapshotAsync(tenant));
    }

    // ---- The hosted service -----------------------------------------------------------------------------------------

    [Fact]
    public async Task OneRestaurantsFailure_DoesNotStopTheOthers_AndOnlyActiveOrdersTenantsAreRead()
    {
        var failing = await _kit.AddTenantAsync("failing");
        var healthy = await _kit.AddTenantAsync("healthy");
        await _kit.AddTenantAsync("inactive", isActive: false);
        await _kit.AddTenantAsync("pos", product: TenantProduct.Pos);
        await _kit.AddOrderAsync(healthy);
        Guid failingConnection;
        await using (var db = await _kit.Databases.CreateAsync(failing, Ct))
            failingConnection = await db.PlatformConnections.Select(c => c.Id).SingleAsync(Ct);
        _kit.Platform.Answer = (connection, _) => connection.ConnectionId == failingConnection ? throw new InvalidOperationException("boom") : Of(_kit.Request());

        await _kit.Worker().RunRoundAsync(Ct);

        Assert.Single(await _kit.StoredAsync(healthy));
        // One read of the failing restaurant and two of the healthy one; the other two were not asked.
        Assert.Equal(3, _kit.Platform.Reads.Count);
    }

    [Fact]
    public async Task ItIsOffByDefault()
    {
        await _kit.AddTenantAsync();
        var log = new Lines();
        Assert.False(new OrderRefundOptions().Enabled);
        using var worker = _kit.Worker(enabled: false, log);

        await worker.StartAsync(Ct);
        await worker.ExecuteTask!;

        Assert.Empty(_kit.Platform.Reads);
        Assert.Contains("OrderRefunds:Enabled", Assert.Single(log.Entries), StringComparison.Ordinal);
    }

    private async Task<string> SnapshotAsync(Guid tenant)
    {
        await using var db = await _kit.Databases.CreateAsync(tenant, Ct);
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(Ct);
        var orders = await db.Orders.AsNoTracking().OrderBy(o => o.Id).ToListAsync(Ct);
        return System.Text.Json.JsonSerializer.Serialize(new { connection, orders });
    }

    private sealed class Lines : ILogger<OrderRefundWorker>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(formatter(state, exception));
    }
}
