using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Orders;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-344: Yemeksepeti pushes its orders to Wasla, so the Worker's empty pass over the connection says nothing about
/// them. The Live Screen calls the connection live only while Wasla's own public webhook address answers and the last
/// order that arrived was taken; it shows the time of the last order, and a quiet hour is not a problem.
/// </summary>
public sealed class YemeksepetiOrderIntakeTests : IDisposable
{
    private const string RemoteId = "wasla-test-hb-54";
    private static readonly DateTime Now = new(2026, 12, 26, 11, 40, 0, DateTimeKind.Utc);

    private readonly CentralTestDatabase _central = new();
    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly YemeksepetiWebhookCheckState _check = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _central.Dispose();
    }

    // The rule -------------------------------------------------------------------------------------------------------

    /// <summary>What the restaurant sees, as the owner approved it on 2026-12-26.</summary>
    [Fact]
    public void TheFourSituations()
    {
        var allFine = Evaluate(Working with { LastOrderUtc = Now.AddMinutes(-8) }, Yemeksepeti());
        Assert.Equal(LiveScreenSyncState.Live, allFine.State);
        Assert.Equal(Now.AddMinutes(-8), allFine.LastOrderUtc);

        var quietHours = Evaluate(Working with { LastOrderUtc = Now.AddHours(-3) }, Yemeksepeti());
        Assert.Equal(LiveScreenSyncState.Live, quietHours.State);
        Assert.Equal(Now.AddHours(-3), quietHours.LastOrderUtc);

        var addressDown = Evaluate(
            Working with { WebhookCheck = new YemeksepetiWebhookCheck(Now.AddSeconds(-90), 2), LastOrderUtc = Now.AddMinutes(-8) },
            Yemeksepeti());
        Assert.Equal(LiveScreenSyncState.Issue, addressDown.State);
        Assert.Null(addressDown.LastOrderUtc);

        var orderNotTaken = Evaluate(
            Working with { LastOrderFailureUtc = Now.AddMinutes(-1), LastOrderUtc = Now.AddMinutes(-8) },
            Yemeksepeti());
        Assert.Equal(LiveScreenSyncState.Issue, orderNotTaken.State);
        Assert.Null(orderNotTaken.LastOrderUtc);
        Assert.Equal([new LiveScreenPlatformSync(FoodPlatform.Yemeksepeti, LiveScreenSyncState.Issue)], orderNotTaken.Platforms);
    }

    /// <summary>
    /// Everything on Wasla's side works; only the setup differs. The Live Screen says what the connections page says: no
    /// "live" before Yemeksepeti mapped the restaurant, and no issue either while that is under way.
    /// </summary>
    [Theory]
    [InlineData(YemeksepetiLinkStatus.Requested, LiveScreenSyncState.SettingUp, PlatformConnectionListState.AwaitingApproval)]
    [InlineData(YemeksepetiLinkStatus.SentToProvider, LiveScreenSyncState.SettingUp, PlatformConnectionListState.AwaitingApproval)]
    [InlineData(YemeksepetiLinkStatus.AwaitingFirstOrder, LiveScreenSyncState.Live, PlatformConnectionListState.AwaitingFirstOrder)]
    [InlineData(YemeksepetiLinkStatus.Connected, LiveScreenSyncState.Live, PlatformConnectionListState.Ready)]
    [InlineData(YemeksepetiLinkStatus.Problem, LiveScreenSyncState.Issue, PlatformConnectionListState.Error)]
    public void TheSetupsStatus_DecidesWithTheRuleOfTheConnectionsPage(
        YemeksepetiLinkStatus setup, LiveScreenSyncState expected, PlatformConnectionListState onTheConnectionsPage)
    {
        var intake = Working with { SetupStatus = setup, LastOrderUtc = Now.AddMinutes(-8) };

        var status = Evaluate(intake, Yemeksepeti());

        Assert.Equal(expected, status.State);
        Assert.Equal([new LiveScreenPlatformSync(FoodPlatform.Yemeksepeti, expected)], status.Platforms);
        Assert.Equal(expected == LiveScreenSyncState.Live, status.LastOrderUtc is not null);
        var view = new YemeksepetiSetupView(
            Guid.NewGuid(), true, new YemeksepetiSetupState("hb54", setup, null, Now.AddDays(-1), null, null), LastOrderAtUtc: null);
        Assert.Equal(onTheConnectionsPage, PlatformConnectionListRules.DescribeYemeksepeti(Yemeksepeti(), view).State);

        // A working Trendyol GO stays live beside a setup under way; a stopped setup is named as before.
        var both = Evaluate(intake, Yemeksepeti(), TrendyolGo(Now.AddSeconds(-30)));
        Assert.Equal(expected == LiveScreenSyncState.Issue ? LiveScreenSyncState.Issue : LiveScreenSyncState.Live, both.State);
        Assert.Equal(expected, both.Platforms[0].State);
        // Its own trouble is never hidden by it.
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(intake, Yemeksepeti(), TrendyolGo(Now.AddHours(-1))).State);
    }

    [Fact]
    public void WhileTheSetupIsUnderWay_OnlyAnOrderThatWasNotTakenIsAnIssue()
    {
        var underWay = Working with { SetupStatus = YemeksepetiLinkStatus.SentToProvider };

        // No order is due yet, so Wasla's address being down is not this restaurant's trouble.
        Assert.Equal(LiveScreenSyncState.SettingUp, Evaluate(underWay with { WebhookCheck = null }, Yemeksepeti()).State);
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(underWay with { LastOrderFailureUtc = Now.AddMinutes(-1) }, Yemeksepeti()).State);
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(underWay, Yemeksepeti(isActive: false)).State);
    }

    /// <summary>The Worker's pass over the connection is empty: neither its success nor its absence changes the state.</summary>
    [Fact]
    public void TheWorkersPass_ProvesNothing()
    {
        var workerJustPassed = Yemeksepeti(lastSuccess: Now.AddSeconds(-5));
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(Working with { WebhookCheck = null }, workerJustPassed).State);

        foreach (var connection in new[]
                 {
                     Yemeksepeti(lastSuccess: Now.AddHours(-9)),
                     Yemeksepeti(lastSuccess: null),
                     Yemeksepeti(lastSuccess: Now.AddHours(-9), failures: 7, circuitOpenUntil: Now.AddMinutes(5))
                 })
            Assert.Equal(LiveScreenSyncState.Live, Evaluate(Working, connection).State);

        // Its empty pass is not shown as a "last successful sync" either.
        Assert.Null(Evaluate(Working, workerJustPassed).LastSuccessfulSyncUtc);
    }

    public static TheoryData<string, YemeksepetiWebhookCheck?, bool> Checks => new()
    {
        { "just answered", new YemeksepetiWebhookCheck(Now, 0), true },
        { "one failed check after a good one", new YemeksepetiWebhookCheck(Now.AddSeconds(-70), 1), true },
        { "two failed checks in a row", new YemeksepetiWebhookCheck(Now.AddSeconds(-130), 2), false },
        { "failing for hours", new YemeksepetiWebhookCheck(Now.AddHours(-2), 120), false },
        { "the last good check is three minutes old", new YemeksepetiWebhookCheck(Now.AddMinutes(-3), 0), true },
        { "the checks have stopped", new YemeksepetiWebhookCheck(Now.AddMinutes(-3).AddSeconds(-1), 0), false },
        { "never answered yet", new YemeksepetiWebhookCheck(null, 1), false },
        { "no check has run", null, false }
    };

    [Theory]
    [MemberData(nameof(Checks))]
    public void OneFailedCheckChangesNothing_AndWithoutARecentAnswerTheScreenIsNeverLive(string scenario, YemeksepetiWebhookCheck? check, bool live)
    {
        Assert.Equal(2, YemeksepetiOrderIntakeRules.FailuresBeforeIssue);
        Assert.Equal(TimeSpan.FromMinutes(3), YemeksepetiOrderIntakeRules.CheckStaleAfter);

        var status = Evaluate(Working with { WebhookCheck = check }, Yemeksepeti());

        Assert.True((status.State == LiveScreenSyncState.Live) == live, scenario);
    }

    [Fact]
    public void WithoutEvidence_TheConnectionIsAnIssue()
    {
        // The receiver refuses every order of a restaurant without a setup, or whose setup names another Remote ID.
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(Working with { RoutedRemoteId = null, SetupStatus = null }, Yemeksepeti()).State);
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(Working with { RoutedRemoteId = "wasla-test-other" }, Yemeksepeti()).State);
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(Working, Yemeksepeti(isActive: false)).State);
        Assert.Equal(LiveScreenSyncState.Issue, LiveScreenSyncRules.Evaluate([Yemeksepeti()], null, Now).State);
    }

    [Fact]
    public void WithBothPlatforms_EachIsJudgedByItsOwnEvidence()
    {
        var intake = Working with { LastOrderUtc = Now.AddMinutes(-4) };

        var bothFine = Evaluate(intake, Yemeksepeti(), TrendyolGo(Now.AddSeconds(-30)));
        Assert.Equal(LiveScreenSyncState.Live, bothFine.State);
        Assert.Equal(Now.AddMinutes(-4), bothFine.LastOrderUtc);
        // The last successful sync is Trendyol GO's own.
        Assert.Equal(Now.AddSeconds(-30), bothFine.LastSuccessfulSyncUtc);

        var addressDown = Evaluate(intake with { WebhookCheck = new YemeksepetiWebhookCheck(null, 5) }, Yemeksepeti(), TrendyolGo(Now.AddSeconds(-30)));
        Assert.Equal(
            [
                new LiveScreenPlatformSync(FoodPlatform.Yemeksepeti, LiveScreenSyncState.Issue),
                new LiveScreenPlatformSync(FoodPlatform.TrendyolYemek, LiveScreenSyncState.Live)
            ],
            addressDown.Platforms);
        Assert.Null(addressDown.LastOrderUtc);

        var trendyolGoStale = Evaluate(intake, Yemeksepeti(), TrendyolGo(Now.AddHours(-1)));
        Assert.Equal(
            [
                new LiveScreenPlatformSync(FoodPlatform.Yemeksepeti, LiveScreenSyncState.Live),
                new LiveScreenPlatformSync(FoodPlatform.TrendyolYemek, LiveScreenSyncState.Issue)
            ],
            trendyolGoStale.Platforms);
        Assert.Equal(LiveScreenSyncState.Issue, trendyolGoStale.State);
    }

    /// <summary>A restaurant with Trendyol GO only: the badge and its rule are as before, without an order time.</summary>
    [Fact]
    public void WithoutYemeksepeti_NothingChanges()
    {
        var live = LiveScreenSyncRules.Evaluate([TrendyolGo(Now.AddSeconds(-30))], null, Now);
        Assert.Equal(LiveScreenSyncState.Live, live.State);
        Assert.Equal(Now.AddSeconds(-30), live.LastSuccessfulSyncUtc);
        Assert.Null(live.LastOrderUtc);

        // Not even Wasla's Yemeksepeti address being down matters to it.
        var down = Working with { WebhookCheck = null, LastOrderUtc = Now.AddMinutes(-4) };
        Assert.Equal(live.State, Evaluate(down, TrendyolGo(Now.AddSeconds(-30))).State);
        Assert.Null(Evaluate(down, TrendyolGo(Now.AddSeconds(-30))).LastOrderUtc);
    }

    /// <summary>In Mock mode nothing is pushed: the Worker makes the mock orders, so its pass stays the evidence.</summary>
    [Fact]
    public void InMockMode_TheWorkersPassStaysTheEvidence()
    {
        var mock = new YemeksepetiOrderIntake { OrdersArePushed = false, LastOrderUtc = Now.AddMinutes(-2) };

        var live = Evaluate(mock, Yemeksepeti(lastSuccess: Now.AddSeconds(-30)));
        Assert.Equal(LiveScreenSyncState.Live, live.State);
        Assert.Equal(Now.AddMinutes(-2), live.LastOrderUtc);

        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(mock, Yemeksepeti(lastSuccess: Now.AddMinutes(-10))).State);
        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(mock, Yemeksepeti(lastSuccess: null)).State);
    }

    [Fact]
    public void TheLastOrdersTime_IsSentAsUtc_AndIsAbsentBeforeTheFirstOrder()
    {
        var read = DateTime.SpecifyKind(Now.AddMinutes(-8), DateTimeKind.Unspecified);
        Assert.Equal(DateTimeKind.Utc, Evaluate(Working with { LastOrderUtc = read }, Yemeksepeti()).LastOrderUtc!.Value.Kind);

        var noOrderYet = Evaluate(Working, Yemeksepeti());
        Assert.Equal(LiveScreenSyncState.Live, noOrderYet.State);
        Assert.Null(noOrderYet.LastOrderUtc);
    }

    // The reader -----------------------------------------------------------------------------------------------------

    /// <summary>Two restaurants share the check's result, and nothing else.</summary>
    [Fact]
    public async Task EachRestaurantHasItsOwnFailureAndLastOrder_AndSharesTheCheck()
    {
        var first = _central.AddTenant("first").Id;
        var second = _central.AddTenant("second").Id;
        AddSetup(first, "wasla-test-first", failedAt: Now.AddMinutes(-1));
        AddSetup(second, "wasla-test-second", failedAt: null, status: YemeksepetiLinkStatus.AwaitingFirstOrder);
        // An earlier setup of the second restaurant, retired with its failure: it marks nobody any more.
        AddSetup(second, "wasla-test-second-old", failedAt: Now.AddMinutes(-1), retired: true);
        await AddOrderAsync(first, "YS-1", FoodPlatform.Yemeksepeti, Now.AddHours(-2));
        await AddOrderAsync(second, "YS-2", FoodPlatform.Yemeksepeti, Now.AddHours(-1));
        await AddOrderAsync(second, "TG-1", FoodPlatform.TrendyolYemek, Now.AddMinutes(-10));
        _check.Record(answered: true, Now);

        var ofFirst = await Reader().GetAsync(first, Ct);
        var ofSecond = await Reader().GetAsync(second, Ct);

        Assert.True(ofFirst.OrdersArePushed);
        Assert.Equal("wasla-test-first", ofFirst.RoutedRemoteId);
        Assert.Equal(YemeksepetiLinkStatus.Connected, ofFirst.SetupStatus);
        Assert.Equal(Now.AddMinutes(-1), ofFirst.LastOrderFailureUtc);
        Assert.Equal(Now.AddHours(-2), ofFirst.LastOrderUtc);
        Assert.Equal("wasla-test-second", ofSecond.RoutedRemoteId);
        Assert.Equal(YemeksepetiLinkStatus.AwaitingFirstOrder, ofSecond.SetupStatus);
        Assert.Null(ofSecond.LastOrderFailureUtc);
        // The latest order of any platform, as the screen lists them.
        Assert.Equal(Now.AddMinutes(-10), ofSecond.LastOrderUtc);
        Assert.Equal(new YemeksepetiWebhookCheck(Now, 0), ofFirst.WebhookCheck);
        Assert.Equal(ofFirst.WebhookCheck, ofSecond.WebhookCheck);

        Assert.Equal(LiveScreenSyncState.Issue, Evaluate(ofFirst, Yemeksepeti(storeId: "wasla-test-first")).State);
        Assert.Equal(LiveScreenSyncState.Live, Evaluate(ofSecond, Yemeksepeti(storeId: "wasla-test-second")).State);
    }

    [Fact]
    public async Task ARestaurantWithoutASetupOrAnOrder_IsReadAsSuch()
    {
        var tenant = _central.AddTenant("empty").Id;

        var intake = await Reader().GetAsync(tenant, Ct);

        Assert.True(intake.OrdersArePushed);
        Assert.Null(intake.WebhookCheck);
        Assert.Null(intake.RoutedRemoteId);
        Assert.Null(intake.SetupStatus);
        Assert.Null(intake.LastOrderFailureUtc);
        Assert.Null(intake.LastOrderUtc);
    }

    /// <summary>Read on every poll of every open Live Screen: one statement per database, however many orders there are.</summary>
    [Fact]
    public async Task ReadingIt_TakesOneStatementPerDatabase()
    {
        var tenant = _central.AddTenant("busy").Id;
        AddSetup(tenant, RemoteId, failedAt: null);
        for (var i = 0; i < 25; i++)
            await AddOrderAsync(tenant, "YS-" + i, FoodPlatform.Yemeksepeti, Now.AddMinutes(-i));
        var tenantStatements = _tenants.StatementCount;
        _central.Counter.Reset();

        await Reader().GetAsync(tenant, Ct);

        Assert.Equal(1, _tenants.StatementCount - tenantStatements);
        Assert.Equal(1, _central.Counter.Count);
    }

    [Fact]
    public async Task InMockMode_OnlyTheLastOrderIsRead()
    {
        var tenant = _central.AddTenant("mock").Id;
        AddSetup(tenant, RemoteId, failedAt: Now);
        await AddOrderAsync(tenant, "YS-1", FoodPlatform.Yemeksepeti, Now.AddMinutes(-3));

        var intake = await Reader(mode: "Mock").GetAsync(tenant, Ct);

        Assert.False(intake.OrdersArePushed);
        Assert.Equal(Now.AddMinutes(-3), intake.LastOrderUtc);
        Assert.Null(intake.LastOrderFailureUtc);
    }

    // Helpers --------------------------------------------------------------------------------------------------------

    /// <summary>The address answered 20 seconds ago, the setup routes the restaurant's Remote ID and no order was lost.</summary>
    private static readonly YemeksepetiOrderIntake Working = new()
    {
        OrdersArePushed = true,
        WebhookCheck = new YemeksepetiWebhookCheck(Now.AddSeconds(-20), 0),
        RoutedRemoteId = RemoteId,
        SetupStatus = YemeksepetiLinkStatus.Connected
    };

    private static LiveScreenSyncStatus Evaluate(YemeksepetiOrderIntake intake, params PlatformConnectionResult[] connections) =>
        LiveScreenSyncRules.Evaluate(connections, intake, Now);

    private static PlatformConnectionResult Yemeksepeti(
        DateTime? lastSuccess = null, int failures = 0, DateTime? circuitOpenUntil = null, bool isActive = true, string storeId = RemoteId) =>
        new(Guid.NewGuid(), FoodPlatform.Yemeksepeti, storeId, isActive, lastSuccess, lastSuccess, failures, circuitOpenUntil, 30);

    private static PlatformConnectionResult TrendyolGo(DateTime lastSuccess) =>
        new(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "tgo-store", true, lastSuccess, lastSuccess, 0, null, 30);

    private YemeksepetiOrderIntakeReader Reader(string mode = "Real") =>
        new(
            _central.CreateContext(counted: true),
            _tenants,
            _check,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Platforms:ProviderMode"] = mode }).Build());

    private void AddSetup(
        Guid tenantId, string remoteId, DateTime? failedAt, bool retired = false, YemeksepetiLinkStatus status = YemeksepetiLinkStatus.Connected)
    {
        using var central = _central.CreateContext();
        central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RemoteId = remoteId,
            RestaurantReference = "https://www.yemeksepeti.com/restaurant/hb54/hardal-burger",
            VendorCode = "hb54",
            Status = status,
            RequestedAtUtc = Now.AddDays(-10),
            RetiredAtUtc = retired ? Now.AddDays(-1) : null,
            LastOrderFailureAtUtc = failedAt,
            UpdatedAtUtc = Now.AddDays(-1)
        });
        central.SaveChanges();
    }

    private async Task AddOrderAsync(Guid tenantId, string code, FoodPlatform platform, DateTime orderedAt)
    {
        await using var db = await _tenants.CreateAsync(tenantId, Ct);
        db.Orders.Add(new Order
        {
            Id = Guid.NewGuid(),
            Platform = platform,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = code,
            InternalStatus = OrderStatus.Delivered,
            PlatformStatus = "Delivered",
            CustomerName = "Test Customer",
            CustomerPhone = "+905550000000",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = orderedAt,
            // Stored later than it was ordered: the time shown is the order's, as on its card.
            ReceivedAt = orderedAt.AddMinutes(30)
        });
        await db.SaveChangesAsync(Ct);
    }
}
