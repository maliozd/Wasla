using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// What the screens show about deliveries (WAS-384), read after real steps of <see cref="DeliveryService"/> on SQLite: every button
/// that is offered works, and every order stands in exactly one place.
/// </summary>
public sealed class DeliveryReaderTests : IDisposable
{
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly DeliveryTestKit _kit;

    public DeliveryReaderTests() => _kit = new DeliveryTestKit(_databases);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    private DeliveryReader Reader() => new(new KitGate(_kit), _databases, NullLogger<DeliveryReader>.Instance);

    private sealed class KitGate(DeliveryTestKit kit) : ICourierModuleGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(kit.ModuleOpen);
    }

    [Fact]
    public async Task OnlyTheRestaurantsOwnOpenOrders_AreOnThePage()
    {
        var ready = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var preparing = await _kit.OrderAsync(status: OrderStatus.Preparing);
        await _kit.OrderAsync(status: OrderStatus.New);
        await _kit.OrderAsync(status: OrderStatus.OnTheWay); // Left without a courier Wasla knows.
        await _kit.OrderAsync(status: OrderStatus.Delivered);
        await _kit.OrderAsync(mode: OrderFulfillmentMode.PlatformCourier);
        await _kit.OrderAsync(mode: OrderFulfillmentMode.CustomerPickup);
        await _kit.OrderAsync(mode: null);
        await _kit.CourierAsync("Merve Örnek");
        await _kit.CourierAsync("Okan Örnek", removed: true);
        await _kit.CourierAsync("Emre Örnek");

        var board = await BoardAsync();

        Assert.Equal([ready], board.Ready.Select(o => o.Id));
        Assert.Equal([preparing], board.Preparing.Select(o => o.Id));
        Assert.Empty(board.CameBack);
        Assert.Empty(board.WaitingForPlatform);
        Assert.Equal(["Emre Örnek", "Merve Örnek"], board.Couriers.Select(c => c.Name));
        Assert.All(board.Couriers, c => Assert.Equal((false, 0), (c.IsOut, c.Stops.Count)));

        _kit.ModuleOpen = false;
        Assert.Null(await Reader().GetBoardAsync(_kit.TenantId, Ct));
    }

    /// <summary>The restaurant pressed "left" without a courier and the platform did not answer: the order is not ready any more.</summary>
    [Fact]
    public async Task AnOrderThatLeftUnanswered_WithoutACourier_CannotBeChosen()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);
        await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, orderId, Ct);

        Assert.Empty((await BoardAsync()).Ready);
        Assert.Equal(DeliveryOutcome.OrderNotReady, Assert.Single(await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome);
    }

    /// <summary>A round: two packages leave, one is handed over and stays in the line, a third one waits.</summary>
    [Fact]
    public async Task ACourier_ShowsTheRound_AndWhatWaits()
    {
        var courier = await _kit.CourierAsync();
        var orders = new[] { await _kit.OrderAsync(), await _kit.OrderAsync(), await _kit.OrderAsync() };
        var first = await _kit.AssignAsync(courier, orders[0]);
        var second = await _kit.AssignAsync(courier, orders[1]);

        var given = Assert.Single((await BoardAsync()).Couriers);
        Assert.Equal((false, 2, 2), (given.IsOut, given.Stops.Count, given.Waiting.Count));
        Assert.All(given.Waiting, s => Assert.True(s.CanWithdraw));

        await _kit.LeaveAsync(courier, first);
        await _kit.LeaveAsync(courier, second);
        await _kit.AssignAsync(courier, orders[2]);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CompleteAsync(_kit.TenantId, first, null, DeliveryActor.Courier(courier), Ct));

        var board = await BoardAsync();
        var out1 = Assert.Single(board.Couriers);
        Assert.Equal((true, 1), (out1.IsOut, out1.StopsLeft));
        Assert.Equal([(orders[0], DeliveryStatus.Delivered), (orders[1], DeliveryStatus.OnTheWay), (orders[2], DeliveryStatus.Assigned)], out1.Stops.Select(s => (s.OrderId, s.Status)));
        Assert.Equal([orders[2]], out1.Waiting.Select(s => s.OrderId));
        Assert.Empty(board.Ready);

        // The round is over with its last package, and a later one starts empty.
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CompleteAsync(_kit.TenantId, second, null, DeliveryActor.Courier(courier), Ct));
        var back = Assert.Single((await BoardAsync()).Couriers);
        Assert.False(back.IsOut);
        Assert.Equal([orders[2]], back.Stops.Select(s => s.OrderId));
    }

    /// <summary>A refusal names the courier until the order is given again.</summary>
    [Fact]
    public async Task ARefusedOrder_IsReadyAgain_AndSaysWhy()
    {
        var courier = await _kit.CourierAsync("Kaan Örnek");
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.VehicleProblem, Ct));

        var last = Assert.Single((await BoardAsync()).Ready).Last!;
        Assert.Equal(("Kaan Örnek", DeliveryStatus.Refused, DeliveryRefusalReason.VehicleProblem), (last.CourierName, last.Status, last.RefusalReason!.Value));

        await _kit.AssignAsync(courier, orderId);
        Assert.Empty((await BoardAsync()).Ready);
    }

    /// <summary>
    /// Undelivered: the notice stands through every attempt that does not leave, in the page, in the order's details and in
    /// the list above the orders; it goes when the package leaves again. Every step that is offered works.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndeliveredOrder_StandsUntilItLeavesAgainOrIsClosed(bool platformSilent)
    {
        var merve = await _kit.CourierAsync("Merve Örnek");
        var kaan = await _kit.CourierAsync("Kaan Örnek");
        var (orderId, _) = await _kit.CameBackAsync(merve, FoodPlatform.TrendyolYemek, platformSilent);

        async Task AssertWaitsAsync()
        {
            var board = await BoardAsync();
            Assert.Equal((orderId, "Merve Örnek", UndeliveredReason.CustomerUnreachable), Assert.Single(board.CameBack) is { Undelivered: { } u } order ? (order.Id, u.CourierName, u.UndeliveredReason!.Value) : default);
            Assert.Empty(board.Ready);
            Assert.Empty(board.WaitingForPlatform);
            Assert.Equal(orderId, Assert.Single(await UndeliveredAsync()).OrderId);
            var details = await DetailsAsync(orderId);
            Assert.Equal((true, true, false, false, false), (details!.CanGive, details.CanClose, details.CanWithdraw, details.CanLeaveAgain, details.CanReportUndelivered));
        }

        await AssertWaitsAsync();

        // Given again: the courier has it, so nothing waits for a decision. Taking it back brings the notice back.
        var again = await _kit.AssignAsync(kaan, orderId);
        Assert.Empty((await BoardAsync()).CameBack);
        Assert.Empty(await UndeliveredAsync());
        var withKaan = await DetailsAsync(orderId);
        Assert.Equal((false, false, true, true, false), (withKaan!.CanGive, withKaan.CanClose, withKaan.CanWithdraw, withKaan.CanLeaveAgain, withKaan.CanReportUndelivered));
        Assert.True(Assert.Single(Assert.Single((await BoardAsync()).Couriers, c => c.Id == kaan).Waiting).CanWithdraw);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, again, _kit.UserId, Ct));
        await AssertWaitsAsync();

        var third = await _kit.AssignAsync(kaan, orderId);
        Assert.Contains(await _kit.LeaveAsync(kaan, third), new[] { DeliveryOutcome.Done, DeliveryOutcome.DoneWithoutPlatformAnswer });
        Assert.Empty(await UndeliveredAsync());
        var left = await DetailsAsync(orderId);
        Assert.Equal((null, false, true), (left!.Undelivered, left.CanClose, left.CanReportUndelivered));

        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().ReportUndeliveredAsync(_kit.TenantId, third, UndeliveredReason.AddressNotFound, DeliveryActor.Restaurant(_kit.UserId), Ct));
        Assert.Equal(orderId, Assert.Single(await UndeliveredAsync()).OrderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));
        Assert.Empty(await UndeliveredAsync());
        Assert.Empty((await BoardAsync()).CameBack);
        var closed = await DetailsAsync(orderId);
        Assert.Equal((false, false, DeliveryEventKind.Closed), (closed!.CanGive, closed.CanClose, closed.History[^1].Kind));
    }

    /// <summary>
    /// The owner's decision of 2026-12-28: without the package the order can still be closed, and nothing else is offered or
    /// works. A tenant Orders does not serve closes nothing.
    /// </summary>
    [Fact]
    public async Task WithoutThePackage_AnUndeliveredOrder_CanOnlyBeClosed()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, deliveryId) = await _kit.CameBackAsync(courier, FoodPlatform.Yemeksepeti);
        var other = await _kit.OrderAsync();
        await _kit.AssignAsync(courier, other);
        _kit.ModuleOpen = false;

        var details = await DetailsAsync(orderId);
        Assert.Equal((false, false, true), (details!.PackageOpen, details.CanGive, details.CanClose));
        Assert.Null(await DetailsAsync(other));
        Assert.Equal(orderId, Assert.Single(await UndeliveredAsync()).OrderId);
        Assert.Equal(DeliveryOutcome.ModuleClosed, Assert.Single(await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome);

        _kit.OrdersTenant = false;
        Assert.Equal(DeliveryOutcome.ModuleClosed, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);

        _kit.OrdersTenant = true;
        Assert.Equal(DeliveryOutcome.AlreadyWithCourier, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, other, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));
        Assert.Equal(OrderStatus.Failed, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal("Closed by Restaurant user", (await _kit.HistoryAsync(deliveryId))[^1]);
        Assert.Equal(["left"], _kit.Yemeksepeti.CallsFor(orderId));
        Assert.Null(await DetailsAsync(orderId));
        Assert.Empty(await UndeliveredAsync());
    }

    /// <summary>The platform is silent, or says no: a step that got no answer waits, a refused departure stays with the courier.</summary>
    [Fact]
    public async Task ThePlatformsGaps_AreNamed()
    {
        var courier = await _kit.CourierAsync();
        var silent = await _kit.OrderAsync();
        var silentDelivery = await _kit.AssignAsync(courier, silent);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);
        await _kit.LeaveAsync(courier, silentDelivery);
        Assert.Equal((silent, PlatformGap.DepartureUnanswered), Assert.Single((await BoardAsync()).WaitingForPlatform) is var one ? (one.Id, one.Gap) : default);
        Assert.Equal(PlatformGap.DepartureUnanswered, (await DetailsAsync(silent))!.Gap);

        await _kit.PlatformReportsAsync(silent, OrderStatus.OnTheWay);
        Assert.Empty((await BoardAsync()).WaitingForPlatform);

        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);
        Assert.Equal(DeliveryOutcome.DoneButOrderNotCompleted, await _kit.Deliveries().CompleteAsync(_kit.TenantId, silentDelivery, null, DeliveryActor.Courier(courier), Ct));
        Assert.Equal(PlatformGap.DeliveryNotTaken, Assert.Single((await BoardAsync()).WaitingForPlatform).Gap);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);
        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _kit.Deliveries().CompleteAsync(_kit.TenantId, silentDelivery, null, DeliveryActor.Courier(courier), Ct));
        Assert.Equal(PlatformGap.DeliveryUnanswered, Assert.Single((await BoardAsync()).WaitingForPlatform).Gap);

        var refused = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var refusedDelivery = await _kit.AssignAsync(courier, refused);
        _kit.Yemeksepeti.FailNext(ScriptedPlatform.Refused);
        Assert.Equal(DeliveryOutcome.PlatformRefused, await _kit.LeaveAsync(courier, refusedDelivery));
        var stop = Assert.Single(Assert.Single((await BoardAsync()).Couriers).Waiting);
        Assert.Equal((refused, true, true), (stop.OrderId, stop.PlatformRefused, stop.CanWithdraw));
    }

    /// <summary>
    /// A courier's report is in the delivery before its platform is asked, and a slow platform can hold it back. While it
    /// waits for its turn nobody has refused it, and the screens say nothing; a platform that said no is named.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportThatWaitsForItsTurn_IsNotCalledRefused(bool recordingFailedFirst)
    {
        var courier = await _kit.CourierAsync();
        var (asked, askedPackage) = await _kit.OnTheRoadAsync(courier);
        var (local, localPackage) = await _kit.OnTheRoadAsync(courier, FoodPlatform.Yemeksepeti);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), askedPackage, DeliveryRecipient.Customer, Ct);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), localPackage, DeliveryRecipient.Customer, Ct);
        _kit.Clock.Advance(TimeSpan.FromMinutes(1));
        if (recordingFailedFirst)
        {
            _databases.FailNextStatementContaining = "\"DeliveryEvents\"";
            await _kit.Finisher().RecordDueAsync(_kit.TenantId, Ct);
            _kit.Clock.Advance(CourierReportFinisher.RetryAfter);
        }

        Assert.True((await _kit.Finisher().RecordDueAsync(_kit.TenantId, Ct)).AnyToTell);

        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(askedPackage)).Status);
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(localPackage)).Status);
        Assert.Empty((await BoardAsync()).WaitingForPlatform);
        Assert.Equal((PlatformGap.None, PlatformGap.None), ((await DetailsAsync(asked))!.Gap, (await DetailsAsync(local))!.Gap));
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(asked));

        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);
        await _kit.Finisher().TellDueAsync(_kit.TenantId, Ct);
        Assert.Equal((asked, PlatformGap.DeliveryNotTaken), Assert.Single((await BoardAsync()).WaitingForPlatform) is var refused ? (refused.Id, refused.Gap) : default);
        Assert.Equal(PlatformGap.DeliveryNotTaken, (await DetailsAsync(asked))!.Gap);

        _kit.Clock.Advance(CourierReportFinisher.RetryAfter);
        Assert.Equal(1, await _kit.FinishReportsAsync());
        Assert.Empty((await BoardAsync()).WaitingForPlatform);
    }

    /// <summary>A restaurant that never had couriers pays one statement for an order's details and shows nothing.</summary>
    [Fact]
    public async Task AnOrderWithoutADelivery_CostsOneStatement()
    {
        var orderId = await _kit.OrderAsync();
        await DetailsAsync(orderId);
        var before = _databases.StatementCount;
        Assert.Null(await DetailsAsync(orderId));
        Assert.Equal(before + 1, _databases.StatementCount);
    }

    private async Task<DeliveryBoard> BoardAsync() => Assert.IsType<DeliveryBoard>(await Reader().GetBoardAsync(_kit.TenantId, Ct));

    private Task<OrderDeliveries?> DetailsAsync(Guid orderId) => Reader().GetForOrderAsync(_kit.TenantId, orderId, Ct);

    private Task<IReadOnlyList<UndeliveredOrder>> UndeliveredAsync() => Reader().GetUndeliveredAsync(_kit.TenantId, Ct);
}
