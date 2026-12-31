using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// Cancelling an order the restaurant has already accepted (WAS-302) from the form post to the next poll: the real Web
/// pipeline, order action service, Trendyol GO client and synchronization over <see cref="FakeTrendyolGoStore"/>. It proves
/// what Wasla sends and what it does with each answer, not that Trendyol GO behaves like the fake.
/// </summary>
public sealed class OrderCancelAcceptedTests : IAsyncLifetime
{
    private const string Package = "pkg-cancel";
    private const string AllUnits = $"\"{Package}-u1\",\"{Package}-u2\",\"{Package}-u3\",\"{Package}-u4\"";
    private static readonly (HttpStatusCode, string?) Cancelled = (HttpStatusCode.OK, "ordersCancelSuccess");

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
    [InlineData("Picking", OrderStatus.Preparing, 621)]
    [InlineData("Invoiced", OrderStatus.ReadyForPickup, 627)]
    public async Task EveryUnitIsCancelled_AndTheOrderKeepsWhoDidItAndWhy(string packageStatus, OrderStatus status, int reason)
    {
        var order = await ImportAsync(packageStatus);
        Assert.Equal(status, order.InternalStatus);
        var (client, token) = await SignInAsync(UserRole.Kitchen);
        Assert.True((await DetailAsync()).CanCancel);

        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id, reason));

        Assert.Equal([$$"""{"packageId":"{{Package}}","itemIdList":[{{AllUnits}}],"reasonId":{{reason}}}"""], _store.CancelRequests);
        var cancelled = await ReadAsync();
        AssertCancelledByTheOperator(cancelled, reason);
        Assert.Equal((order.Id, order.CreatedAt), (cancelled.Id, cancelled.CreatedAt));
        Assert.NotNull(cancelled.CancelledAt);
        Assert.False((await DetailAsync()).CanCancel);

        // The platform's own report of it changes nothing, and nothing more is sent.
        await PollAsync();
        var version = (await ReadAsync()).ChangeVersion;
        await PollAsync();
        AssertCancelledByTheOperator(await ReadAsync(), reason);
        Assert.Equal((version, cancelled.CancelledAt), ((await ReadAsync()).ChangeVersion, (await ReadAsync()).CancelledAt));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), await CancelAsync(client, token, order.Id, reason));
        Assert.Single(_store.Writes);
    }

    [Theory]
    [InlineData(null, "ordersCancelReasonRequired")]
    [InlineData("624", "ordersRejectReasonNotSupported")]
    [InlineData("abc", "ordersRejectReasonNotSupported")]
    public async Task WithoutAReasonOfTheRestaurant_NothingIsSent(string? reason, string message)
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, message), await PostAsync(client, token, order.Id, reason));

        await AssertUntouchedAsync(order);
    }

    [Theory]
    [InlineData(OrderStatus.New)]
    [InlineData(OrderStatus.OnTheWay)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task OnlyAPreparingOrReadyOrder_CanBeCancelled(OrderStatus status)
    {
        await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, status));
        var (client, token) = await SignInAsync(UserRole.Owner);

        await AssertRefusedAsync(client, token, "ordersInvalidStatusForAction");
    }

    /// <summary>Yemeksepeti takes no reason of a kitchen after the accept, so its orders have no such action at all.</summary>
    [Fact]
    public async Task AnOrderOfAnotherPlatform_CannotBeCancelled()
    {
        await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.Platform, FoodPlatform.Yemeksepeti));
        var (client, token) = await SignInAsync(UserRole.Owner);

        await AssertRefusedAsync(client, token, "ordersActionFailed");
        Assert.DoesNotContain("data-order-action=\"cancel\"", await HtmlAsync(client, "page"), StringComparison.Ordinal);
    }

    /// <summary>
    /// While nobody knows which package the order has (WAS-375), or whether it has already left (WAS-320), it is not
    /// cancelled.
    /// </summary>
    [Fact]
    public async Task AnOrderWithAnOpenStep_WaitsForItsEnd()
    {
        await ImportAsync("Invoiced");
        var (client, token) = await SignInAsync(UserRole.Owner);
        DateTime? now = DateTime.UtcNow;

        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Unconfirmed));
        await AssertRefusedAsync(client, token, "ordersItemsUnconfirmed");

        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, (OrderItemRemovalState?)null).SetProperty(o => o.PackageClosedAt, now));
        await AssertRefusedAsync(client, token, "ordersItemsUnconfirmed");

        await SetAsync(s => s.SetProperty(o => o.PackageClosedAt, (DateTime?)null).SetProperty(o => o.ProviderCallTarget, OrderStatus.OnTheWay));
        await AssertRefusedAsync(client, token, "ordersProviderStepUnconfirmed");
    }

    [Fact]
    public async Task ARefusal_LeavesTheOrderAsItIs_AndItCanBeTriedAgain()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.Refuse;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersCancelFailed"), await CancelAsync(client, token, order.Id));

        Assert.Empty(_store.Pauses.Asked);
        await AssertUntouchedAsync(order, requests: 1);

        _store.Answer = CancelAnswer.Accept;
        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id));
    }

    // --- No usable answer: the order is looked at, and the request is never sent again by itself ---

    [Fact]
    public async Task ALostAnswer_IsLookedUp()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.AcceptButLoseTheAnswer;

        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id, 622));

        Assert.Single(_store.CancelRequests);
        AssertCancelledByTheOperator(await ReadAsync(), 622);
    }

    [Fact]
    public async Task ALostRequest_IsNotCalledACancellation()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.LoseTheRequest;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersCancelFailed"), await CancelAsync(client, token, order.Id));

        Assert.Equal([2, 3], _store.Pauses.Asked.Select(p => p.TotalSeconds));
        await AssertUntouchedAsync(order, requests: 1);

        _store.Answer = CancelAnswer.Accept;
        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id));
        Assert.Equal(2, _store.CancelRequests.Count);
    }

    /// <summary>Neither an answer nor a look at the order: the screen says that it is not known, and the next poll shows what is true.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheOrderCannotBeReadEither_ThePollDecides(bool itWorked)
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = itWorked ? CancelAnswer.AcceptButLoseTheAnswer : CancelAnswer.LoseTheRequest;
        _store.ReadsFail = true;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersCancelUnconfirmed"), await CancelAsync(client, token, order.Id));
        await AssertUntouchedAsync(order, requests: 1);

        _store.ReadsFail = false;
        await PollAsync();

        var after = await ReadAsync();
        // Wasla does not know that it was this press, only that the restaurant's side cancelled.
        Assert.Equal(
            itWorked ? (OrderStatus.Cancelled, OrderCancellationOrigin.RestaurantOnPlatform) : (OrderStatus.Preparing, (OrderCancellationOrigin?)null),
            (after.InternalStatus, after.CancellationOrigin));
        Assert.Equal(!itWorked, (await DetailAsync()).CanCancel);
        Assert.Single(_store.CancelRequests);
    }

    // --- What happens meanwhile ---

    [Fact]
    public async Task APollThatBringsTheCancellationFirst_DoesNotReplaceTheOperatorsReason()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        OrderCancellationOrigin? polled = null;
        _store.AfterCancel = async () =>
        {
            await PollAsync();
            polled = (await ReadAsync()).CancellationOrigin;
        };

        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id, 623));

        Assert.Equal(OrderCancellationOrigin.RestaurantOnPlatform, polled);
        AssertCancelledByTheOperator(await ReadAsync(), 623);
    }

    /// <summary>The customer or the platform was faster: the order is cancelled, but not by this press.</summary>
    [Fact]
    public async Task ACancellationThatIsNotTheRestaurants_KeepsItsOrigin()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.DuringCancel = async () =>
        {
            _store.Change(Package, p => p["packageStatus"] = "Cancelled");
            await PollAsync();
        };

        Assert.Equal(HttpStatusCode.BadRequest, (await CancelAsync(client, token, order.Id)).Status);

        var after = await ReadAsync();
        Assert.Equal((OrderStatus.Cancelled, OrderCancellationOrigin.ProviderOrCustomer), (after.InternalStatus, after.CancellationOrigin));
        Assert.Null(after.CancellationReasonCode);
    }

    [Fact]
    public async Task AnOrderThatBecomesReadyMeanwhile_IsStillCancelled()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        OrderStatus? during = null;
        _store.DuringCancel = async () =>
        {
            _store.Change(Package, p => p["packageStatus"] = "Invoiced");
            await PollAsync();
            during = (await ReadAsync()).InternalStatus;
        };

        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id));

        Assert.Equal(OrderStatus.ReadyForPickup, during);
        AssertCancelledByTheOperator(await ReadAsync(), 621);
    }

    /// <summary>After a removal the platform's new package still waits for its accept: a cancelled order is not accepted any more.</summary>
    [Fact]
    public async Task AnOwedAccept_IsNotSentAfterTheCancellation()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await PollAsync();
        var waiting = await ReadAsync();
        Assert.Equal(($"{Package}--2", OrderStatus.Preparing), (waiting.ExternalOrderId, waiting.PackageStepDue));
        var steps = _store.Steps.Count;

        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id));

        Assert.Equal([$$"""{"packageId":"{{Package}}--2","itemIdList":["{{Package}}--2-u1","{{Package}}--2-u2","{{Package}}--2-u3"],"reasonId":621}"""], _store.CancelRequests);
        Assert.Null((await ReadAsync()).PackageStepDue);
        _store.StepAnswer = CancelAnswer.Accept;
        var before = DateTime.UtcNow - OrderItemRemovals.PackageStepPause;
        await SetAsync(s => s.SetProperty(o => o.PackageStepTriedAt, (DateTime?)before));
        await PollAsync();
        Assert.Equal(steps, _store.Steps.Count);
        AssertCancelledByTheOperator(await ReadAsync(), 621);
    }

    /// <summary>Wasla Kurye (WAS-373): a package that was given to a courier and has not left ends with the order.</summary>
    [Fact]
    public async Task ACouriersOpenDelivery_EndsWithTheOrder()
    {
        var order = await ImportAsync("Invoiced");
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
        {
            var courier = new Courier { Name = "Emre Örnek" };
            db.Couriers.Add(courier);
            db.Deliveries.Add(new Delivery { OrderId = order.Id, CourierId = courier.Id, Attempt = 1, Status = DeliveryStatus.Assigned, AssignedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var (client, token) = await SignInAsync(UserRole.Owner);
        Assert.Equal(Cancelled, await CancelAsync(client, token, order.Id));

        await using var after = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        Assert.Equal(DeliveryStatus.Cancelled, (await after.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
    }

    // --- Who may, and for which order ---

    [Fact]
    public async Task OnlyWhoMayRejectOrders_MayCancel_AndOnlyInTheirOwnRestaurant()
    {
        var order = await ImportAsync("Picking");
        var (viewer, viewerToken) = await SignInAsync(UserRole.Viewer);
        Assert.NotEqual(HttpStatusCode.OK, (await CancelAsync(viewer, viewerToken, order.Id)).Status);

        var (owner, _) = await SignInAsync(UserRole.Owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostFormAsync($"/orders/{order.Id}/cancel", [new("reasonId", "621")])).StatusCode);

        var (stranger, strangerToken) = await SignInAsync(UserRole.Owner, _host.BetaId, TenantSessionWebHost.BetaHost);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await CancelAsync(stranger, strangerToken, order.Id));

        await AssertUntouchedAsync(order);
    }

    [Fact]
    public async Task AnOrderOfAnotherStore_IsNotSent()
    {
        var order = await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.StoreId, "store-previous"));
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersStoreNotConfirmed"), await CancelAsync(client, token, order.Id));

        await AssertUntouchedAsync(order);
    }

    /// <summary>
    /// One quiet button under the products, on every screen that shows the order's details. The order page has a layout for
    /// a wide screen and one for a phone, and shows one of them.
    /// </summary>
    [Theory]
    [InlineData("focus", 1)]
    [InlineData("window", 1)]
    [InlineData("page", 2)]
    public async Task TheButton_StandsUnderTheProducts_WhileTheOrderCanBeCancelled(string place, int layouts)
    {
        await ImportAsync("Created");
        var (kitchen, _) = await SignInAsync(UserRole.Kitchen);
        var (viewer, _) = await SignInAsync(UserRole.Viewer);
        async Task<int> ButtonsAsync(TenantSessionClient client) =>
            Regex.Count(await HtmlAsync(client, place), "<div class=\"wasla-item-removal\" data-order-items-actions>\\s*<button type=\"button\" class=\"wasla-item-removal__cancel\"\\s+data-order-action=\"cancel\"");

        // A new order is rejected.
        Assert.Equal(0, await ButtonsAsync(kitchen));

        foreach (var status in new[] { "Picking", "Invoiced" })
        {
            _store.Change(Package, p => p["packageStatus"] = status);
            await PollAsync();
            Assert.Equal(layouts, await ButtonsAsync(kitchen));
            Assert.Equal(0, await ButtonsAsync(viewer));
        }

        _store.Change(Package, p => p["packageStatus"] = "Shipped");
        await PollAsync();
        Assert.Equal(0, await ButtonsAsync(kitchen));
    }

    /// <summary>The dialog and every answer have their words on each page that opens the order.</summary>
    [Fact]
    public async Task EveryPageWithTheButton_HasTheDialogAndTheAnswers()
    {
        var order = await ImportAsync("Picking");
        var (client, _) = await SignInAsync(UserRole.Kitchen);

        foreach (var page in new[] { "/orders", "/orders/live-display", $"/orders/details/{order.Id}" })
        {
            var html = WebUtility.HtmlDecode(await (await client.GetAsync(page)).Content.ReadAsStringAsync(Ct));
            Assert.Contains("data-cancel-text=\"Cancel this order?\">", html, StringComparison.Ordinal);
            Assert.Contains("data-cancel-text=\"The customer's order is cancelled at Trendyol Go by Uber Eats, and this cannot be undone.\">", html, StringComparison.Ordinal);
            foreach (var key in new[] { "ordersCancelSuccess", "ordersCancelFailed", "ordersCancelUnconfirmed", "ordersCancelReasonRequired", "ordersCancelling" })
                Assert.True(html.Contains($"\"{key}\":", StringComparison.Ordinal), $"{page} has no text for {key}.");
            Assert.DoesNotContain("Orders.Cancel", html, StringComparison.Ordinal);
        }
    }

    private static void AssertCancelledByTheOperator(Order order, int reason) => Assert.Equal(
        (OrderStatus.Cancelled, OrderCancellationOrigin.OperatorCancelled, FoodPlatform.TrendyolYemek, reason),
        (order.InternalStatus, order.CancellationOrigin, order.CancellationReasonPlatform, order.CancellationReasonCode));

    private async Task AssertRefusedAsync(TenantSessionClient client, string token, string message)
    {
        var before = await ReadAsync();
        Assert.False((await DetailAsync()).CanCancel);
        Assert.Equal((HttpStatusCode.BadRequest, message), await CancelAsync(client, token, before.Id));
        await AssertUntouchedAsync(before);
    }

    private async Task AssertUntouchedAsync(Order before, int requests = 0)
    {
        Assert.Equal(requests, _store.CancelRequests.Count);
        var after = await ReadAsync();
        Assert.Equal(before.InternalStatus, after.InternalStatus);
        Assert.Null(after.CancellationOrigin);
        Assert.Null(after.CancellationReasonCode);
        Assert.Null(after.CancelledAt);
    }

    private async Task<Order> ImportAsync(string packageStatus)
    {
        _store.Add(Package, packageStatus, ("Lahmacun", 3, 90m), ("Künefe", 1, 120m));
        await PollAsync();
        return await ReadAsync();
    }

    private Task PollAsync() => _store.PollAsync(_host, _host.AlphaId, Ct);

    private async Task<Order> ReadAsync()
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        return await db.Orders.AsNoTracking().SingleAsync(Ct);
    }

    private async Task<OrderDetailResult> DetailAsync()
    {
        using var scope = _host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IOrderReadService>().GetByIdAsync(_host.AlphaId, (await ReadAsync()).Id, Ct))!;
    }

    private async Task<string> HtmlAsync(TenantSessionClient client, string place)
    {
        var id = (await ReadAsync()).Id;
        var response = await client.GetAsync(place switch
        {
            "focus" => $"/orders/{id}/detail-panel?view=focus",
            "window" => $"/orders/{id}/detail-panel?view=window",
            _ => $"/orders/details/{id}"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task SetAsync(System.Linq.Expressions.Expression<Func<Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<Order>, Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<Order>>> change)
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        await db.Orders.ExecuteUpdateAsync(change, Ct);
    }

    private async Task<(TenantSessionClient Client, string Token)> SignInAsync(UserRole role, Guid? tenantId = null, string host = TenantSessionWebHost.AlphaHost)
    {
        var user = _host.SeedUser(tenantId ?? _host.AlphaId, $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@test.local", role);
        var client = _host.Client(host);
        _clients.Add(client);
        await client.LoginAsync(user.Email);
        return (client, await client.AntiforgeryTokenAsync("/orders/live-display"));
    }

    private static Task<(HttpStatusCode Status, string? Message)> CancelAsync(TenantSessionClient client, string token, Guid orderId, int reason = 621) =>
        PostAsync(client, token, orderId, reason.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static async Task<(HttpStatusCode Status, string? Message)> PostAsync(TenantSessionClient client, string token, Guid orderId, string? reason)
    {
        var response = await client.SendAsync(
            HttpMethod.Post,
            $"/orders/{orderId}/cancel",
            new FormUrlEncodedContent(reason is null ? [] : [new("reasonId", reason)]),
            [new("RequestVerificationToken", token), new("X-Requested-With", "XMLHttpRequest")]);
        var isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        return (response.StatusCode, isJson ? (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString() : null);
    }
}
