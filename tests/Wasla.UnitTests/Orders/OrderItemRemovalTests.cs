using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Taking a sold-out product out of an order (WAS-375) from the form post to the next poll: the real Web pipeline, order
/// action service, Trendyol GO client, synchronization and receipt services, over <see cref="FakeTrendyolGoStore"/>. It
/// proves what Wasla sends and what it does with each answer, not that Trendyol GO behaves like the fake.
/// </summary>
public sealed class OrderItemRemovalTests : IAsyncLifetime
{
    private const string Package = "pkg-soldout";

    /// <summary>The package the platform opens in its place.</summary>
    private const string Second = Package + "--2";

    private readonly FakeTrendyolGoStore _store = new();
    private readonly List<TenantSessionClient> _clients = [];
    private TenantSessionWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantSessionWebHost.StartAsync(configureServices: _store.Register);
        OrderChangeFixtures.SeedSyncableTenant(_host.Tenants, _host.AlphaId);
        OrderChangeFixtures.SeedSyncableTenant(_host.Tenants, _host.BetaId);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            client.Dispose();
        await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("Created", OrderStatus.New)]
    [InlineData("Picking", OrderStatus.Preparing)]
    public async Task TheChosenUnitsAreSent_AndTheOrderGoesOnWithThePlatformsNewPackage(string packageStatus, OrderStatus status)
    {
        var order = await ImportAsync(packageStatus);
        var (client, token) = await SignInAsync(UserRole.Kitchen);

        // One of three Lahmacun and the only Künefe.
        var answer = await RemoveAsync(client, token, order, (0, 1), (1, 1));

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), answer);
        Assert.Equal([$$"""{"packageId":"{{Package}}","itemIdList":["{{Package}}-u3","{{Package}}-u4"],"reasonId":621}"""], _store.CancelRequests);
        var changed = await ReadAsync();
        Assert.Equal(order.Id, changed.Id);
        Assert.Equal(order.CreatedAt, changed.CreatedAt);
        Assert.Equal(order.CreatedAtPlatform, changed.CreatedAtPlatform);
        Assert.Equal(order.ReceivedAt, changed.ReceivedAt);
        Assert.Equal(order.WaslaOrderNumber, changed.WaslaOrderNumber);
        Assert.Equal(status, changed.InternalStatus);
        Assert.Equal(Second, changed.ExternalOrderId);
        Assert.Equal([("Lahmacun", 2), ("Ayran", 2)], Lines(changed));
        Assert.Equal(250m, changed.TotalAmount);
        Assert.Equal(460m, changed.TotalBeforeItemsChanged);
        Assert.NotNull(changed.ItemsChangedAt);
        Assert.Null(changed.ItemRemovalState);
        Assert.Null(changed.ItemRemovalRequestJson);
        Assert.Equal([new("Lahmacun", 1, 90m, 0, false), new OrderRemovedItem("Künefe", 1, 120m, 1, true)], Removed(changed));
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
        {
            var previous = await db.OrderPreviousPackages.SingleAsync(Ct);
            Assert.Equal((Package, order.Id, (int?)20), (previous.ExternalOrderId, previous.OrderId, previous.PreparationMinutes));
        }

        // The new package is a new order there, so an order that was accepted is accepted again, with the same time.
        Assert.Equal(status == OrderStatus.Preparing ? [$"picked {Second} 20"] : [], _store.Steps);
        Assert.Null(changed.PackageStepDue);

        // Both packages again: one order, and no change.
        await PollAsync();
        var version = (await ReadAsync()).ChangeVersion;
        await PollAsync();
        Assert.Equal(version, (await ReadAsync()).ChangeVersion);
        Assert.Equal(changed.ItemsChangedAt, (await ReadAsync()).ItemsChangedAt);
    }

    [Fact]
    public async Task ASecondRequest_CountsTheLinesThatAreLeft()
    {
        await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, await ReadAsync(), (0, 1), (1, 1));

        // Ayran is the second line now; its units are the new package's third and fourth.
        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, await ReadAsync(), (1, 2)));

        Assert.Equal([$"{Package}--3"], _store.Open);
        Assert.Equal([$"{Package}--3-u1", $"{Package}--3-u2"], _store.UnitsLeft($"{Package}--3"));
        var order = await ReadAsync();
        Assert.Equal([("Lahmacun", 2)], Lines(order));
        Assert.Equal(460m, order.TotalBeforeItemsChanged);
        Assert.Equal(
            [new("Lahmacun", 1, 90m, 0, false), new("Künefe", 1, 120m, 1, true), new OrderRemovedItem("Ayran", 2, 35m, 1, true)],
            Removed(order));
        Assert.Equal([$"picked {Second} 20", $"picked {Package}--3 20"], _store.Steps);
    }

    [Fact]
    public async Task ARefusal_ChangesNothing_AndTheRestaurantMayAskAgain()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.Refuse;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsRefused"), await RemoveAsync(client, token, order, (1, 1)));

        var refused = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.Refused, refused.ItemRemovalState);
        Assert.Equal([("Lahmacun", 3), ("Künefe", 1), ("Ayran", 2)], Lines(refused));
        Assert.Equal(OrderItemChangeKind.Refused, (await DetailAsync()).ItemChange!.Kind);
        Assert.Empty(_store.Pauses.Asked);

        _store.Answer = CancelAnswer.Accept;
        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, refused, (1, 1)));
    }

    // --- No usable answer (owner, 2026-12-27): look first, send once more, look again ---

    [Fact]
    public async Task ALostAnswer_IsLookedUp_AndNotAskedAgain()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.AcceptButLoseTheAnswer;
        OrderItemRemovalState? meanwhile = null;
        OrderItemChangeKind? shown = null;
        _store.Pauses.Meanwhile = async () => (meanwhile, shown) = ((await ReadAsync()).ItemRemovalState, (await DetailAsync()).ItemChange!.Kind);

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        Assert.Equal((OrderItemRemovalState.Checking, OrderItemChangeKind.Checking), (meanwhile, shown));
        Assert.Single(_store.CancelRequests);
        Assert.Equal([("Lahmacun", 3), ("Ayran", 2)], Lines(await ReadAsync()));
    }

    [Fact]
    public async Task ALostRequest_IsSentOnceMoreUnchanged_AndThenThePersonDecides()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.LoseTheRequest;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotDone"), await RemoveAsync(client, token, order, (0, 1), (1, 1)));

        Assert.Equal(2, _store.CancelRequests.Count);
        Assert.Single(_store.CancelRequests.Distinct());
        Assert.Equal([2, 3, 2, 3], _store.Pauses.Asked.Select(p => p.TotalSeconds));
        var detail = await DetailAsync();
        Assert.Equal(OrderItemChangeKind.NotDone, detail.ItemChange!.Kind);
        Assert.True(detail.CanRemoveItems);
        Assert.Equal([("Lahmacun", 3), ("Künefe", 1), ("Ayran", 2)], Lines(await ReadAsync()));

        // "Yeniden dene" asks for the same products.
        _store.Answer = CancelAnswer.Accept;
        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await PostAsync(client, token, "remove-items/retry"));
        Assert.Single(_store.CancelRequests.Distinct());
        Assert.Equal([("Lahmacun", 2), ("Ayran", 2)], Lines(await ReadAsync()));
        // Nothing is left to try again.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNothingChosen"), await PostAsync(client, token, "remove-items/retry"));
        Assert.Equal(3, _store.CancelRequests.Count);
    }

    /// <summary>A refusal of the second request says nothing about the first one: only the order decides.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAnswerToTheSecondRequest_IsNotTheResult(bool firstOneWorkedLate)
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.LoseTheRequest;
        _store.DuringCancel = () =>
        {
            if (_store.CancelRequests.Count == 2)
            {
                _store.Answer = CancelAnswer.Refuse;
                if (firstOneWorkedLate)
                    _store.CancelOnThePanel(Package, $"{Package}-u4");
            }

            return Task.CompletedTask;
        };

        Assert.Equal(
            firstOneWorkedLate ? (HttpStatusCode.OK, "ordersItemsRemoved") : (HttpStatusCode.BadRequest, "ordersItemsNotDone"),
            await RemoveAsync(client, token, order, (1, 1)));

        Assert.Equal(2, _store.CancelRequests.Count);
        Assert.Equal(firstOneWorkedLate ? null : OrderItemRemovalState.NotDone, (await ReadAsync()).ItemRemovalState);
    }

    /// <summary>Neither an answer nor a look at the order: the Worker's next complete read decides, and never sends the request.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheOrderCannotBeReadEither_ThePollDecides(bool itWorked)
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = itWorked ? CancelAnswer.AcceptButLoseTheAnswer : CancelAnswer.LoseTheRequest;
        _store.ReadsFail = true;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await RemoveAsync(client, token, order, (1, 1)));
        var unknown = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.Unconfirmed, unknown.ItemRemovalState);
        Assert.False((await DetailAsync()).CanRemoveItems);
        // Asking again for the same or for another product reaches nobody.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await RemoveAsync(client, token, unknown, (2, 1)));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await PostAsync(client, token, "remove-items/retry"));

        _store.ReadsFail = false;
        await PollAsync();
        // Read a moment after the request, an unchanged order proves nothing yet.
        Assert.Equal(itWorked ? null : OrderItemRemovalState.Unconfirmed, (await ReadAsync()).ItemRemovalState);
        var sentAt = DateTime.UtcNow.AddMinutes(-1);
        if (!itWorked)
            await SetAsync(s => s.SetProperty(o => o.ItemRemovalSentAt, sentAt));
        await PollAsync();

        Assert.Equal(itWorked ? null : OrderItemRemovalState.NotDone, (await ReadAsync()).ItemRemovalState);
        Assert.Equal(itWorked ? [("Lahmacun", 3), ("Ayran", 2)] : [("Lahmacun", 3), ("Künefe", 1), ("Ayran", 2)], Lines(await ReadAsync()));
        Assert.True((await DetailAsync()).CanRemoveItems);
        Assert.Single(_store.CancelRequests);
    }

    /// <summary>The platform said yes, but nothing ever changed: the order does not stay "not known" until it ends.</summary>
    [Fact]
    public async Task AnAcceptedRequestWithoutAnyChange_CanBeTriedAgain()
    {
        var order = await ImportAsync("Picking");
        var minute = DateTime.UtcNow.AddMinutes(-1);
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Accepted)
            .SetProperty(o => o.ItemRemovalRequestedAt, minute).SetProperty(o => o.ItemRemovalSentAt, minute));
        await PollAsync();
        Assert.Equal(OrderItemRemovalState.Accepted, (await ReadAsync()).ItemRemovalState);

        var longAgo = DateTime.UtcNow.AddMinutes(-6);
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalSentAt, longAgo));
        await PollAsync();
        Assert.Equal((order.Id, OrderItemRemovalState.NotDone), ((await ReadAsync()).Id, (await ReadAsync()).ItemRemovalState));
    }

    // --- Which package belongs to which order ---

    /// <summary>The old package is closed and the new one is not there yet: that is no cancellation, and nobody may ask meanwhile.</summary>
    [Fact]
    public async Task AClosedPackageWithoutItsSuccessor_WaitsForIt()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.HoldNewPackages = true;

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        var waiting = await ReadAsync();
        Assert.Equal(OrderStatus.Preparing, waiting.InternalStatus);
        Assert.NotNull(waiting.PackageClosedAt);
        Assert.Equal([("Lahmacun", 3), ("Künefe", 1), ("Ayran", 2)], Lines(waiting));
        Assert.Equal(OrderItemChangeKind.Accepted, (await DetailAsync()).ItemChange!.Kind);
        Assert.False((await DetailAsync()).CanRemoveItems);
        await PollAsync();
        Assert.Equal(OrderStatus.Preparing, (await ReadAsync()).InternalStatus);

        _store.ShowNewPackages();
        await PollAsync();
        var joined = await ReadAsync();
        Assert.Equal((order.Id, Second), (joined.Id, joined.ExternalOrderId));
        Assert.Null(joined.PackageClosedAt);
        Assert.Equal([$"picked {Second} 20"], _store.Steps);
    }

    /// <summary>The same order number is not enough: an order that ended, or a package with other products, stays apart.</summary>
    [Theory]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.OnTheWay)]
    [InlineData(null)]
    public async Task APackageWithTheSameOrderNumber_NeverTakesOverAnotherOrder(OrderStatus? ended)
    {
        var order = await ImportAsync("Picking");
        if (ended is { } status)
        {
            await SetAsync(s => s.SetProperty(o => o.InternalStatus, status));
            // Its own closed package never shows, so an order on the way is not known to be replaceable.
            _store.CancelOnThePanel(Package, $"{Package}-u4");
            _store.Change(Package, p => p["packageStatus"] = "Picking");
            _store.Change(Package, p => { foreach (var line in p["lines"]!.AsArray()) foreach (var unit in line!["items"]!.AsArray()) unit!["isCancelled"] = false; });
        }
        else
        {
            _store.Add("pkg-other", "Created", ("Ayran", 1, 35m));
            _store.Change("pkg-other", p => p["orderNumber"] = order.ExternalOrderCode);
        }

        await PollAsync();

        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        var orders = await db.Orders.AsNoTracking().Include(o => o.Items).ToListAsync(Ct);
        Assert.Equal(2, orders.Count);
        var first = orders.Single(o => o.Id == order.Id);
        Assert.Equal((Package, ended ?? OrderStatus.Preparing, 3), (first.ExternalOrderId, first.InternalStatus, first.Items.Count));
        Assert.Empty(await db.OrderPreviousPackages.ToListAsync(Ct));
        Assert.Empty(_store.Steps);
    }

    [Theory]
    [InlineData("Picking")]
    [InlineData("Cancelled")]
    public async Task ALateReportOfTheOldPackage_ChangesNothing(string status)
    {
        await ImportAsync("Picking");
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();
        await PollAsync();
        var before = await ReadAsync();

        _store.Change(Package, p => p["packageStatus"] = status);
        await PollAsync();

        var after = await ReadAsync();
        Assert.Equal((before.Id, Second, OrderStatus.Preparing, before.ChangeVersion), (after.Id, after.ExternalOrderId, after.InternalStatus, after.ChangeVersion));
    }

    [Fact]
    public async Task EveryProductTakenOutOnThePanel_IsACancellation()
    {
        await ImportAsync("Picking");
        _store.CancelOnThePanel(Package, [.. _store.UnitsLeft(Package)]);
        await PollAsync();

        var order = await ReadAsync();
        Assert.Equal(OrderStatus.Cancelled, order.InternalStatus);
        Assert.Null(order.PackageClosedAt);
        Assert.Equal(460m, order.TotalAmount);
    }

    /// <summary>Between two polls a product goes and then the rest: the order is cancelled, not left waiting beside a second one.</summary>
    [Fact]
    public async Task AChangeAndACancellationBetweenTwoPolls_CancelTheOrder()
    {
        var order = await ImportAsync("Picking");
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        _store.CancelOnThePanel(Second, [.. _store.UnitsLeft(Second)]);
        await PollAsync();

        var cancelled = await ReadAsync();
        Assert.Equal((order.Id, OrderStatus.Cancelled), (cancelled.Id, cancelled.InternalStatus));
        Assert.Empty(_store.Steps);
    }

    /// <summary>Two changes between two polls: the package in the middle is skipped, and the last one still fits the order.</summary>
    [Fact]
    public async Task TwoChangesBetweenTwoPolls_AreOneChange()
    {
        var order = await ImportAsync("Picking");
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        _store.CancelOnThePanel(Second, $"{Second}-u1");
        await PollAsync();

        var changed = await ReadAsync();
        Assert.Equal((order.Id, $"{Package}--3"), (changed.Id, changed.ExternalOrderId));
        Assert.Equal([("Lahmacun", 2), ("Ayran", 2)], Lines(changed));
        Assert.Equal([$"picked {Package}--3 20"], _store.Steps);
    }

    /// <summary>The restaurant sees such an order for the first time as it is: nothing changed for it.</summary>
    [Fact]
    public async Task AnOrderFirstSeenInItsSecondPackage_IsOneOrder_ThatHasNotChanged()
    {
        _store.Add(Package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();

        var order = await ReadAsync();
        Assert.Equal((Second, OrderStatus.New), (order.ExternalOrderId, order.InternalStatus));
        Assert.Null(order.RemovedItemsJson);
        Assert.Null((await DetailAsync()).ItemChange);
    }

    // --- Telling the platform about the new package ---

    [Fact]
    public async Task AnAcceptThatDoesNotArrive_IsSentThreeTimes_ThenThePersonIsAsked()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        await RemoveAsync(client, token, order, (1, 1));
        Assert.Single(_store.Steps);

        // Not before the pause is over, and counted on the order.
        await PollAsync();
        Assert.Single(_store.Steps);
        await LaterAsync();
        Assert.Equal((2, OrderItemChangeKind.Changed), ((await ReadAsync()).PackageStepTries, (await DetailAsync()).ItemChange!.Kind));
        await LaterAsync();
        Assert.Equal(OrderItemChangeKind.NotTold, (await DetailAsync()).ItemChange!.Kind);
        await LaterAsync();
        Assert.Equal(3, _store.Steps.Count);
        Assert.Equal(OrderStatus.Preparing, (await ReadAsync()).InternalStatus);

        // "Şimdi bildir"
        Assert.Equal((HttpStatusCode.BadRequest, "ordersPlatformNotTold"), await PostAsync(client, token, "tell-platform"));
        Assert.Equal(OrderItemChangeKind.NotTold, (await DetailAsync()).ItemChange!.Kind);
        _store.StepAnswer = CancelAnswer.Accept;
        Assert.Equal((HttpStatusCode.OK, "ordersPlatformTold"), await PostAsync(client, token, "tell-platform"));
        Assert.Equal(OrderItemChangeKind.Changed, (await DetailAsync()).ItemChange!.Kind);
        Assert.Equal([$"picked {Second} 20"], _store.Steps.Distinct());
        Assert.Equal(5, _store.Steps.Count);
    }

    /// <summary>Before it is sent again the package is read, so an accept that only lost its answer is not repeated.</summary>
    [Fact]
    public async Task AnAcceptWhoseAnswerIsLost_IsNotSentTwice()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.StepAnswer = CancelAnswer.AcceptButLoseTheAnswer;
        await RemoveAsync(client, token, order, (1, 1));
        Assert.Equal(OrderStatus.Preparing, (await ReadAsync()).PackageStepDue);

        Assert.Equal((HttpStatusCode.OK, "ordersPlatformTold"), await PostAsync(client, token, "tell-platform"));

        Assert.Single(_store.Steps);
        Assert.Null((await ReadAsync()).PackageStepDue);
    }

    /// <summary>While the package cannot be read, nothing is sent and no try is used up.</summary>
    [Fact]
    public async Task WithoutALook_NothingIsSentAgain()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        await RemoveAsync(client, token, order, (1, 1));
        _store.ReadsFail = true;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersPlatformNotTold"), await PostAsync(client, token, "tell-platform"));

        Assert.Single(_store.Steps);
        Assert.Equal(1, (await ReadAsync()).PackageStepTries);
    }

    [Fact]
    public async Task Ready_BeforeThePlatformKnowsOfThePackage_IsKept_AndToldAfterTheAccept()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        await RemoveAsync(client, token, order, (1, 1));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "mark-ready")).Status);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync()).InternalStatus);
        Assert.Single(_store.Steps);

        _store.StepAnswer = CancelAnswer.Accept;
        await LaterAsync();
        Assert.Equal([$"picked {Second} 20", $"picked {Second} 20", $"invoiced {Second}"], _store.Steps);
        Assert.Null((await ReadAsync()).PackageStepDue);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync()).InternalStatus);
    }

    /// <summary>
    /// The restaurant's own courier cannot leave while the platform still holds the new package as a new order: it would
    /// refuse the step, and the recorded call would block the order. Moments later it can.
    /// </summary>
    [Fact]
    public async Task TheOwnCourier_LeavesOnlyAfterThePlatformKnowsOfThePackage()
    {
        await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.ReadyForPickup).SetProperty(o => o.FulfillmentMode, OrderFulfillmentMode.RestaurantCourier));
        _store.Change(Package, p => p["deliveryType"] = "STORE");
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersPlatformNotTold"), await PostAsync(client, token, "hand-to-courier"));
        var waiting = await ReadAsync();
        Assert.Equal((OrderStatus.ReadyForPickup, (OrderStatus?)null), (waiting.InternalStatus, waiting.ProviderCallTarget));
        Assert.DoesNotContain(_store.Writes, w => w.Path.EndsWith("/manual-shipped", StringComparison.Ordinal));

        _store.StepAnswer = CancelAnswer.Accept;
        await LaterAsync();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "hand-to-courier")).Status);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync()).InternalStatus);
    }

    /// <summary>The platform replaced the package between Wasla's accept and its local write: the new package needs one too.</summary>
    [Fact]
    public async Task AnOrderReplacedWhileItWasAccepted_IsAcceptedAgain()
    {
        await ImportAsync("Created");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.AfterStep = async () =>
        {
            _store.AfterStep = null;
            _store.CancelOnThePanel(Package, $"{Package}-u4");
            await PollAsync();
        };

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "approve")).Status);
        Assert.Equal((OrderStatus.Preparing, (OrderStatus?)OrderStatus.Preparing), ((await ReadAsync()).InternalStatus, (await ReadAsync()).PackageStepDue));

        await PollAsync();
        Assert.Equal([$"picked {Package} 20", $"picked {Second} 20"], _store.Steps);
        Assert.Null((await ReadAsync()).PackageStepDue);
    }

    /// <summary>A package accepted before the setting existed states no time: the new one is accepted with the setting (WAS-356).</summary>
    [Fact]
    public async Task ANewPackage_WhoseOldOneStatedNoTime_IsAcceptedWithTheRestaurantsTime()
    {
        _store.Add(Package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        await PollAsync();
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.TrendyolGoPreparationMinutes, (int?)35), Ct);
        _store.CancelOnThePanel(Package, $"{Package}-u4");

        await PollAsync();

        Assert.Equal([$"picked {Second} 35"], _store.Steps);
    }

    [Fact]
    public async Task AReadyOrderChangedOnThePanel_IsAcceptedAndReadyAgain()
    {
        await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.ReadyForPickup));
        _store.CancelOnThePanel(Package, $"{Package}-u4");

        await PollAsync();

        Assert.Equal([$"picked {Second} 20", $"invoiced {Second}"], _store.Steps);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync()).InternalStatus);
    }

    // --- Several at once ---

    /// <summary>A poll that was read before the platform changed the package leaves the open request alone.</summary>
    [Fact]
    public async Task APollDuringTheCall_WithTheOldPackage_ChangesNothing()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        OrderItemRemovalState? during = null;
        _store.DuringCancel = async () =>
        {
            await PollAsync();
            during = (await ReadAsync()).ItemRemovalState;
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        Assert.Equal(OrderItemRemovalState.Calling, during);
        Assert.Equal([("Lahmacun", 3), ("Ayran", 2)], Lines(await ReadAsync()));
    }

    /// <summary>
    /// Someone takes the product out on the platform's panel at the same moment, and a poll brings that first. The platform
    /// refuses the request for the closed package, but the product is out.
    /// </summary>
    [Fact]
    public async Task APollDuringTheCall_WithTheChangedPackage_IsNotUndoneByTheAnswer()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.DuringCancel = async () =>
        {
            _store.CancelOnThePanel(Package, $"{Package}-u4");
            await PollAsync();
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        var after = await ReadAsync();
        Assert.Null(after.ItemRemovalState);
        Assert.Equal([("Lahmacun", 3), ("Ayran", 2)], Lines(after));
    }

    /// <summary>
    /// WAS-404: an accepted order offers the action while something can go and something stays. A new order keeps the button
    /// for its last unit too, because the dialog leads to the rejection.
    /// </summary>
    [Theory]
    [InlineData("Created", true)]
    [InlineData("Picking", false)]
    public async Task TheLastUnit_HasTheButtonOnlyWhileTheOrderIsNew(string packageStatus, bool hasIt)
    {
        var order = await ImportAsync(packageStatus);
        var (client, token) = await SignInAsync(UserRole.Owner);
        async Task<bool> ButtonAsync() =>
            (await (await client.GetAsync($"/orders/{order.Id}/detail-panel?view=focus")).Content.ReadAsStringAsync(Ct)).Contains("data-order-remove-items", StringComparison.Ordinal);

        await RemoveAsync(client, token, order, (1, 1), (2, 2));
        Assert.Equal([("Lahmacun", 3)], Lines(await ReadAsync()));
        Assert.True(await ButtonAsync());

        await RemoveAsync(client, token, await ReadAsync(), (0, 2));
        Assert.Equal([("Lahmacun", 1)], Lines(await ReadAsync()));
        Assert.Equal(hasIt, await ButtonAsync());
    }

    [Fact]
    public async Task TwoPeopleAtOnce_AskThePlatformOnce()
    {
        var order = await ImportAsync("Picking");
        var (first, firstToken) = await SignInAsync(UserRole.Owner);
        var (second, secondToken) = await SignInAsync(UserRole.Kitchen);
        (HttpStatusCode, string?) late = default;
        _store.DuringCancel = async () =>
        {
            _store.DuringCancel = null;
            late = await RemoveAsync(second, secondToken, await ReadAsync(), (0, 2));
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(first, firstToken, order, (1, 1)));

        // SQLite has no order claim, so the recorded request refuses the second one here; on SQL Server the claim does.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), late);
        Assert.Single(_store.CancelRequests);
    }

    [Fact]
    public async Task AChoiceThatCannotBeSent_ReachesNobody()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal("ordersItemsLastProduct", (await RemoveAsync(client, token, order, (0, 3), (1, 1), (2, 2))).Message);
        Assert.Equal("ordersItemsNothingChosen", (await RemoveAsync(client, token, order)).Message);
        Assert.Equal("ordersItemsChanged", (await RemoveAsync(client, token, order, (0, 4))).Message);
        Assert.Equal("ordersItemsChanged", (await RemoveAsync(client, token, order, (0, 0))).Message);
        Assert.Equal("ordersItemsChanged", (await RemoveAsync(client, token, order, (3, 1))).Message);
        Assert.Equal("ordersItemsChanged", (await RemoveAsync(client, token, order, (0, 1), (0, 1))).Message);

        // Chosen on lines that somebody has changed since.
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();
        Assert.Equal("ordersItemsChanged", (await RemoveAsync(client, token, order, (1, 1))).Message);

        Assert.Empty(_store.CancelRequests);
        Assert.Null((await ReadAsync()).ItemRemovalState);
    }

    [Theory]
    [InlineData(OrderStatus.ReadyForPickup)]
    [InlineData(OrderStatus.OnTheWay)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task OnlyANewOrPreparingOrder_LetsAProductBeTakenOut(OrderStatus status)
    {
        var order = await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, status));
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/orders/{order.Id}/remove-items")).StatusCode);
        Assert.Empty(_store.CancelRequests);
    }

    /// <summary>
    /// "Yeniden dene" stands where the order can be asked for at all: not while its package is closed, and not while its
    /// automatic accept has no known result.
    /// </summary>
    [Fact]
    public async Task TheRepetition_IsOfferedOnlyWhereTheActionIs()
    {
        await ImportAsync("Picking");
        async Task<(bool, bool)> OfferedAsync()
        {
            var detail = await DetailAsync();
            return (detail.CanRemoveItems, detail.CanSendRemovalAgain);
        }

        DateTime? now = DateTime.UtcNow;
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.NotDone).SetProperty(o => o.ItemRemovalRequestedAt, now));
        Assert.Equal((true, true), await OfferedAsync());

        await SetAsync(s => s.SetProperty(o => o.PackageClosedAt, now));
        Assert.Equal((false, false), await OfferedAsync());

        await SetAsync(s => s.SetProperty(o => o.PackageClosedAt, (DateTime?)null).SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Unconfirmed));
        Assert.Equal((false, false), await OfferedAsync());
    }

    [Fact]
    public async Task OnlyWhoMayRejectOrders_MayTakeAProductOut_AndOnlyInTheirOwnRestaurant()
    {
        var order = await ImportAsync("Created");
        var (viewer, viewerToken) = await SignInAsync(UserRole.Viewer);
        Assert.NotEqual(HttpStatusCode.OK, (await RemoveAsync(viewer, viewerToken, order, (1, 1))).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await viewer.GetAsync($"/orders/{order.Id}/remove-items")).StatusCode);

        var (owner, _) = await SignInAsync(UserRole.Owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostFormAsync($"/orders/{order.Id}/remove-items", Form(order, (1, 1)))).StatusCode);

        var (stranger, strangerToken) = await SignInAsync(UserRole.Owner, _host.BetaId, TenantSessionWebHost.BetaHost);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await RemoveAsync(stranger, strangerToken, order, (1, 1)));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/orders/{order.Id}/remove-items")).StatusCode);

        Assert.Empty(_store.CancelRequests);
        Assert.Null((await ReadAsync()).ItemRemovalState);
    }

    [Fact]
    public async Task AnOrderOfAnotherStore_IsNotSent()
    {
        var order = await ImportAsync("Created");
        await SetAsync(s => s.SetProperty(o => o.StoreId, "store-previous"));
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersStoreNotConfirmed"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Empty(_store.CancelRequests);
        Assert.Null((await ReadAsync()).ItemRemovalState);
    }

    // --- Receipts ---

    [Fact]
    public async Task WithAutomaticReceipts_AChangedOrderPrintsANewReceipt_HeadedAsChanged()
    {
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_host, _host.AlphaId, on: true, Ct);
        var order = await ImportAsync("Picking");
        var first = Assert.Single(await JobsAsync());
        Assert.False(Payload(first).TryGetProperty("changed", out _));
        await MarkAsync(first.Id, PrintJobStatus.Printed);
        var (client, token) = await SignInAsync(UserRole.Owner);

        await RemoveAsync(client, token, order, (0, 1), (1, 1));

        var jobs = await JobsAsync();
        Assert.Equal(2, jobs.Count);
        var payload = Payload(jobs[1]);
        Assert.Equal(PrintJobStatus.Pending, jobs[1].Status);
        Assert.Equal(250m, payload.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(["Lahmacun", "Ayran"], payload.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("productName").GetString()));
        Assert.Equal(
            ["1 Lahmacun", "1 Künefe"],
            payload.GetProperty("changed").GetProperty("removedItems").EnumerateArray().Select(i => $"{i.GetProperty("quantity")} {i.GetProperty("productName")}"));
        Assert.False((await ReadAsync()).ChangedReceiptDue);
        Assert.False(await OutdatedAsync(client));

        // Nothing prints a third one.
        await PollAsync();
        Assert.Equal(2, (await JobsAsync()).Count);
    }

    [Fact]
    public async Task WithoutAutomaticReceipts_TheOrderOnlyAsksForANewOne_AndTheOperatorsPrintIsHeadedAsChanged()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        await PrintAsync(client, token, confirmed: false);
        await MarkAsync(Assert.Single(await JobsAsync()).Id, PrintJobStatus.Printed);
        Assert.False(await OutdatedAsync(client));

        await RemoveAsync(client, token, order, (1, 1));
        await PollAsync();

        Assert.Single(await JobsAsync());
        Assert.True(await OutdatedAsync(client));

        await PrintAsync(client, token, confirmed: true);
        Assert.True(Payload((await JobsAsync())[1]).TryGetProperty("changed", out _));
        Assert.False(await OutdatedAsync(client));
    }

    [Fact]
    public async Task AnOrderChangedBeforeItsFirstReceipt_PrintsAPlainOne()
    {
        var order = await ImportAsync("Created");
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        await PollAsync();

        Assert.False(await OutdatedAsync(client));
        await PrintAsync(client, token, confirmed: false);

        Assert.False(Payload(Assert.Single(await JobsAsync())).TryGetProperty("changed", out _));
    }

    [Fact]
    public async Task AnOldReceiptStillWaiting_IsReplaced_SoTheKitchenGetsOnePaper()
    {
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_host, _host.AlphaId, on: true, Ct);
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);

        await RemoveAsync(client, token, order, (1, 1));
        await PollAsync();

        var jobs = await JobsAsync();
        Assert.Equal([PrintJobStatus.Cancelled, PrintJobStatus.Pending], jobs.Select(j => j.Status));
        // The old paper never came out, so the new one replaces nothing.
        Assert.False(Payload(jobs[1]).TryGetProperty("changed", out _));
    }

    [Fact]
    public async Task AnOldReceiptBeingPrinted_IsFollowedByTheNewOne_InALaterPass()
    {
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_host, _host.AlphaId, on: true, Ct);
        var order = await ImportAsync("Picking");
        var old = Assert.Single(await JobsAsync()).Id;
        await MarkAsync(old, PrintJobStatus.Printing);
        var (client, token) = await SignInAsync(UserRole.Owner);

        await RemoveAsync(client, token, order, (1, 1));
        await PollAsync();
        Assert.Single(await JobsAsync());
        Assert.True((await ReadAsync()).ChangedReceiptDue);
        Assert.False(await OutdatedAsync(client));

        await MarkAsync(old, PrintJobStatus.Printed);
        await PollAsync();

        Assert.Equal(2, (await JobsAsync()).Count);
        Assert.False((await ReadAsync()).ChangedReceiptDue);
    }

    /// <summary>The kitchen needs to know whoever took the product out, so the platform's own panel counts too.</summary>
    [Fact]
    public async Task AProductTakenOutOnThePlatformsPanel_IsShownAndPrintedTheSameWay()
    {
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_host, _host.AlphaId, on: true, Ct);
        await ImportAsync("Picking");
        await MarkAsync(Assert.Single(await JobsAsync()).Id, PrintJobStatus.Printed);

        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();

        Assert.Equal(OrderItemChangeKind.Changed, (await DetailAsync()).ItemChange!.Kind);
        Assert.Equal(2, (await JobsAsync()).Count);
    }

    private async Task<Order> ImportAsync(string packageStatus)
    {
        _store.Add(Package, packageStatus, ("Lahmacun", 3, 90m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        _store.Change(Package, p => p["preparationTime"] = 20);
        await PollAsync();
        return await ReadAsync();
    }

    private Task PollAsync() => _store.PollAsync(_host, _host.AlphaId, Ct);

    /// <summary>The Worker's next pass, after the pause between two tries.</summary>
    private async Task LaterAsync()
    {
        var before = DateTime.UtcNow - OrderItemRemovals.PackageStepPause;
        await SetAsync(s => s.SetProperty(o => o.PackageStepTriedAt, o => o.PackageStepTriedAt == null ? null : before));
        await PollAsync();
    }

    private static IReadOnlyList<OrderRemovedItem> Removed(Order order) => OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson);

    private async Task<Order> ReadAsync()
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        return await db.Orders.AsNoTracking().Include(o => o.Items.OrderBy(i => i.Sequence)).ThenInclude(i => i.Options).SingleAsync(Ct);
    }

    private static IEnumerable<(string, int)> Lines(Order order) => order.Items.Select(i => (i.ProductName, i.Quantity));

    private async Task<OrderDetailResult> DetailAsync()
    {
        using var scope = _host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IOrderReadService>().GetByIdAsync(_host.AlphaId, (await ReadAsync()).Id, Ct))!;
    }

    private async Task SetAsync(System.Linq.Expressions.Expression<Func<Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<Order>, Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<Order>>> change)
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        await db.Orders.ExecuteUpdateAsync(change, Ct);
    }

    private async Task<IReadOnlyList<PrintJob>> JobsAsync()
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        return await db.PrintJobs.AsNoTracking().OrderBy(j => j.CreatedAt).ToListAsync(Ct);
    }

    private async Task MarkAsync(Guid jobId, PrintJobStatus status)
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        await db.PrintJobs.Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, status).SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1), Ct);
    }

    private static JsonElement Payload(PrintJob job) => JsonDocument.Parse(job.PayloadJson).RootElement;

    private async Task<bool> OutdatedAsync(TenantSessionClient client) =>
        (await (await client.GetAsync($"/orders/{(await ReadAsync()).Id}/print-state")).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outdated").GetBoolean();

    private async Task PrintAsync(TenantSessionClient client, string token, bool confirmed)
    {
        var response = await client.SendAsync(
            HttpMethod.Post,
            $"/orders/{(await ReadAsync()).Id}/print",
            new FormUrlEncodedContent([new("reprintConfirmed", confirmed ? "true" : "false")]),
            Headers(token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<(TenantSessionClient Client, string Token)> SignInAsync(UserRole role, Guid? tenantId = null, string host = TenantSessionWebHost.AlphaHost)
    {
        var user = _host.SeedUser(tenantId ?? _host.AlphaId, $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@test.local", role);
        var client = _host.Client(host);
        _clients.Add(client);
        await client.LoginAsync(user.Email);
        return (client, await client.AntiforgeryTokenAsync("/orders/live-display"));
    }

    /// <summary>As the dialog sends it: the lines, the units and the fingerprint of the lines it was drawn with.</summary>
    private static List<KeyValuePair<string, string>> Form(Order order, params (int Line, int Quantity)[] choices) =>
    [
        new("itemsToken", OrderItemRemovals.TokenFor(order.Items.Select(i => (i.ProductName, i.Quantity, i.Options.Select(o => o.Name))))),
        .. choices.SelectMany(c => new KeyValuePair<string, string>[] { new("lines", c.Line.ToString()), new("quantities", c.Quantity.ToString()) })
    ];

    private static async Task<(HttpStatusCode Status, string? Message)> RemoveAsync(
        TenantSessionClient client, string token, Order order, params (int Line, int Quantity)[] choices) =>
        await AnswerAsync(await client.SendAsync(
            HttpMethod.Post, $"/orders/{order.Id}/remove-items", new FormUrlEncodedContent(Form(order, choices)), Headers(token)));

    private async Task<(HttpStatusCode Status, string? Message)> PostAsync(TenantSessionClient client, string token, string action) =>
        await AnswerAsync(await client.SendAsync(HttpMethod.Post, $"/orders/{(await ReadAsync()).Id}/{action}", new FormUrlEncodedContent([]), Headers(token)));

    private static async Task<(HttpStatusCode Status, string? Message)> AnswerAsync(HttpResponseMessage response)
    {
        var isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        return (response.StatusCode, isJson ? (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString() : null);
    }

    private static KeyValuePair<string, string>[] Headers(string token) =>
        [new("RequestVerificationToken", token), new("X-Requested-With", "XMLHttpRequest")];
}
