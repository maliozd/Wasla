using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-411: the panel's existing order actions on an order of the restaurant's own channel, through the real Web pipeline
/// (<see cref="TenantSessionWebHost"/>) and the real <c>OrderActionService</c>. The restaurant has no platform connection,
/// and both provider clients only record, so any provider call fails the test. The order rows are seeded: creating one is
/// WAS-413.
/// </summary>
public sealed class OwnChannelOrderWebTests : IAsyncLifetime
{
    private readonly ScriptedPlatformClient _trendyol = new(FoodPlatform.TrendyolYemek);
    private readonly ScriptedPlatformClient _yemeksepeti = new(FoodPlatform.Yemeksepeti);
    private readonly List<TenantSessionClient> _clients = [];
    private TenantSessionWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _host = await TenantSessionWebHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<IFoodPlatformClient>();
            services.AddSingleton<IFoodPlatformClient>(_trendyol);
            services.AddSingleton<IFoodPlatformClient>(_yemeksepeti);
        });

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            client.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task APickupOrder_IsApproved_MarkedReady_AndDelivered_WithoutAConnectionOrAProviderCall()
    {
        var orderId = SeedNewOrder(_host.AlphaId);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await AssertNoConnectionAsync();
        var before = await ReadAsync(_host.AlphaId, orderId);

        // Each step is pressed with the button the Orders page offers for the order's status, and only those are offered.
        Assert.Equal(["approve", "reject"], await OfferedActionsAsync(client, orderId));
        Assert.Equal((HttpStatusCode.OK, "ordersApproveSuccess"), await PressAsync(client, token, orderId, "approve"));
        var accepted = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal(OrderStatus.Preparing, accepted.InternalStatus);
        Assert.NotNull(accepted.AcceptedAt);
        Assert.Equal(OrderMilestoneSource.OperatorAction, accepted.AcceptedAtSource);

        Assert.Equal(["mark-ready"], await OfferedActionsAsync(client, orderId));
        Assert.Equal((HttpStatusCode.OK, "ordersMarkReadySuccess"), await PressAsync(client, token, orderId, "mark-ready"));
        var ready = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal(OrderStatus.ReadyForPickup, ready.InternalStatus);
        Assert.NotNull(ready.ReadyAt);

        Assert.Equal(["mark-delivered"], await OfferedActionsAsync(client, orderId));
        Assert.Equal((HttpStatusCode.OK, "ordersMarkDeliveredSuccess"), await PressAsync(client, token, orderId, "mark-delivered"));
        var delivered = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal(OrderStatus.Delivered, delivered.InternalStatus);
        Assert.NotNull(delivered.DeliveredAt);
        Assert.Equal(OrderMilestoneSource.OperatorAction, delivered.DeliveredAtSource);
        Assert.Null(delivered.CancelledAt);

        // One version per step, so open screens read the order again after each.
        Assert.Equal(before.ChangeVersion + 3, delivered.ChangeVersion);
        Assert.Empty(await OfferedActionsAsync(client, orderId));
        AssertNoProviderCall();
    }

    /// <summary>A delivery by the restaurant's own courier (WAS-420) has the step on the way, also without a provider call.</summary>
    [Fact]
    public async Task ADelivery_LeavesWithTheRestaurantsCourier_AndIsDelivered_WithoutAProviderCall()
    {
        var orderId = SeedNewOrder(_host.AlphaId, OrderStatus.ReadyForPickup, mode: OrderFulfillmentMode.RestaurantCourier);
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), await PressAsync(client, token, orderId, "mark-delivered"));
        Assert.Equal(["hand-to-courier"], await OfferedActionsAsync(client, orderId));
        Assert.Equal((HttpStatusCode.OK, "ordersHandToCourierSuccess"), await PressAsync(client, token, orderId, "hand-to-courier"));
        var left = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal(OrderStatus.OnTheWay, left.InternalStatus);
        Assert.NotNull(left.OnTheWayAt);
        Assert.Null(left.ProviderCallTarget);

        Assert.Equal(["mark-delivered"], await OfferedActionsAsync(client, orderId));
        Assert.Equal((HttpStatusCode.OK, "ordersMarkDeliveredSuccess"), await PressAsync(client, token, orderId, "mark-delivered"));
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(_host.AlphaId, orderId)).InternalStatus);
        AssertNoProviderCall();
    }

    [Fact]
    public async Task ANewOrder_IsRejected_WithoutAProviderCall_AndStaysRejected()
    {
        var orderId = SeedNewOrder(_host.AlphaId);
        var (client, token) = await SignInAsync(UserRole.Kitchen);
        await AssertNoConnectionAsync();

        // WAS-419: a reason is needed, and it must be one of the channel's own.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersRejectReasonRequired"), await PressAsync(client, token, orderId, "reject"));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersRejectReasonNotSupported"), await PressAsync(client, token, orderId, "reject", reasonId: 623));
        var untouched = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal((OrderStatus.New, 0L), (untouched.InternalStatus, untouched.ChangeVersion));

        Assert.Equal((HttpStatusCode.OK, "ordersRejectSuccess"), await PressAsync(client, token, orderId, "reject", reasonId: 1));
        var rejected = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal(OrderStatus.Cancelled, rejected.InternalStatus);
        Assert.NotNull(rejected.CancelledAt);
        Assert.Equal(OrderCancellationOrigin.OperatorRejected, rejected.CancellationOrigin);
        Assert.Equal((FoodPlatform.OwnChannel, 1), (rejected.CancellationReasonPlatform, rejected.CancellationReasonCode));
        Assert.Null(rejected.AcceptedAt);

        foreach (var action in new[] { "approve", "reject", "mark-ready", "mark-delivered", "cancel" })
            Assert.Equal((action, (HttpStatusCode.BadRequest, "ordersInvalidStatusForAction")), (action, await PressAsync(client, token, orderId, action)));
        Assert.Equal(rejected.ChangeVersion, (await ReadAsync(_host.AlphaId, orderId)).ChangeVersion);
        AssertNoProviderCall();
    }

    /// <summary>
    /// WAS-417: an accepted order is cancelled from the order's details with one of the same reasons, by the write alone.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.ReadyForPickup)]
    public async Task AnAcceptedOrder_IsCancelled_WithAReason_WithoutAConnectionOrAProviderCall(OrderStatus status)
    {
        var orderId = SeedNewOrder(_host.AlphaId, status);
        var (client, token) = await SignInAsync(UserRole.Kitchen);
        await AssertNoConnectionAsync();

        var details = await (await client.GetAsync($"/orders/details/{orderId}")).Content.ReadAsStringAsync(Ct);
        Assert.Matches($"data-order-action=\"cancel\"\\s+data-order-id=\"{orderId}\"\\s+data-order-platform=\"OwnChannel\"", details);
        Assert.Contains("data-order-reject-reasons=\"OwnChannel\"", details, StringComparison.Ordinal);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersCancelReasonRequired"), await PressAsync(client, token, orderId, "cancel"));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersRejectReasonNotSupported"), await PressAsync(client, token, orderId, "cancel", reasonId: 5));
        Assert.Equal(status, (await ReadAsync(_host.AlphaId, orderId)).InternalStatus);

        Assert.Equal((HttpStatusCode.OK, "ordersCancelSuccess"), await PressAsync(client, token, orderId, "cancel", reasonId: 2));
        var cancelled = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal((OrderStatus.Cancelled, 1L), (cancelled.InternalStatus, cancelled.ChangeVersion));
        Assert.NotNull(cancelled.CancelledAt);
        Assert.Equal(
            (OrderCancellationOrigin.OperatorCancelled, FoodPlatform.OwnChannel, 2),
            (cancelled.CancellationOrigin, cancelled.CancellationReasonPlatform, cancelled.CancellationReasonCode));

        // A second press changes nothing, and the action is no longer offered.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), await PressAsync(client, token, orderId, "cancel", reasonId: 2));
        Assert.Equal(1L, (await ReadAsync(_host.AlphaId, orderId)).ChangeVersion);
        Assert.DoesNotContain("data-order-action=\"cancel\"", await (await client.GetAsync($"/orders/details/{orderId}")).Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        AssertNoProviderCall();
    }

    /// <summary>WAS-417: an order that ended because nobody answered it says so, in its steps, its history and its action bar.</summary>
    [Fact]
    public async Task AnUnansweredOrder_SaysWhyItEnded_AndARejectedOneDoesNot()
    {
        var unanswered = SeedNewOrder(_host.AlphaId, OrderStatus.Cancelled, endedBy: OrderCancellationOrigin.NotAnswered);
        var rejected = SeedNewOrder(_host.AlphaId, OrderStatus.Cancelled, endedBy: OrderCancellationOrigin.OperatorRejected);
        var (client, _) = await SignInAsync(UserRole.Owner);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] = CookieRequestCultureProvider.MakeCookieValue(new RequestCulture("tr-TR"));

        foreach (var (page, isPanel) in new[] { ("/orders/details/{0}", false), ("/orders/{0}/detail-panel?view=window", false), ("/orders/{0}/detail-panel?view=focus", true) })
        {
            var html = WebUtility.HtmlDecode(await (await client.GetAsync(string.Format(page, unanswered))).Content.ReadAsStringAsync(Ct));
            Assert.Contains("Cevaplanmadığı için iptal edildi", html, StringComparison.Ordinal);
            if (!isPanel)
                Assert.Contains("İşlem yok · sipariş cevaplanmadığı için iptal edildi", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Platformda oluşturuldu", html, StringComparison.Ordinal);

            html = WebUtility.HtmlDecode(await (await client.GetAsync(string.Format(page, rejected))).Content.ReadAsStringAsync(Ct));
            Assert.DoesNotContain("evaplanmadığı", html, StringComparison.Ordinal);
        }
    }

    /// <summary>A step out of order, a courier step on a pickup and cancelling an order that is not accepted change nothing.</summary>
    [Theory]
    [InlineData(OrderStatus.New, "mark-ready")]
    [InlineData(OrderStatus.New, "mark-delivered")]
    [InlineData(OrderStatus.Preparing, "approve")]
    [InlineData(OrderStatus.Preparing, "reject")]
    [InlineData(OrderStatus.Preparing, "mark-delivered")]
    [InlineData(OrderStatus.New, "cancel")]
    [InlineData(OrderStatus.OnTheWay, "cancel")]
    [InlineData(OrderStatus.ReadyForPickup, "hand-to-courier")]
    [InlineData(OrderStatus.Delivered, "mark-delivered")]
    public async Task AStepTheOrderDoesNotAllow_ChangesNothing(OrderStatus status, string action)
    {
        var orderId = SeedNewOrder(_host.AlphaId, status);
        var (client, token) = await SignInAsync(UserRole.Owner);

        var (code, message) = await PressAsync(client, token, orderId, action, action is "cancel" or "reject" ? 1 : null);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), (code, message));
        var after = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal((status, 0L), (after.InternalStatus, after.ChangeVersion));
        AssertNoProviderCall();
    }

    [Fact]
    public async Task AnotherRestaurantsOrder_AndAViewersPress_ChangeNothing()
    {
        var betaOrderId = SeedNewOrder(_host.BetaId);
        var orderId = SeedNewOrder(_host.AlphaId);
        var (owner, ownerToken) = await SignInAsync(UserRole.Owner);
        var (viewer, viewerToken) = await SignInAsync(UserRole.Viewer);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await PressAsync(owner, ownerToken, betaOrderId, "approve"));
        var refused = await SendAsync(viewer, viewerToken, orderId, "approve", reasonId: null);

        Assert.NotEqual(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal(OrderStatus.New, (await ReadAsync(_host.BetaId, betaOrderId)).InternalStatus);
        Assert.Equal(OrderStatus.New, (await ReadAsync(_host.AlphaId, orderId)).InternalStatus);
    }

    /// <summary>
    /// Automatic approval has no rule for the own channel yet (WAS-413): an order marked for it stays New for the operator,
    /// who can still approve it.
    /// </summary>
    [Fact]
    public async Task AutomaticApproval_LeavesTheOrderToTheOperator()
    {
        var orderId = SeedNewOrder(_host.AlphaId, autoApprove: OrderAutoApproveState.Due);
        var (client, token) = await SignInAsync(UserRole.Owner);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<IOrderActionService>().TryAutoApproveAsync(_host.AlphaId, orderId, Ct);
            Assert.False(result.Succeeded);
        }

        var left = await ReadAsync(_host.AlphaId, orderId);
        Assert.Equal((OrderStatus.New, (OrderAutoApproveState?)null), (left.InternalStatus, left.AutoApproveState));
        Assert.Equal((HttpStatusCode.OK, "ordersApproveSuccess"), await PressAsync(client, token, orderId, "approve"));
        AssertNoProviderCall();
    }

    /// <summary>
    /// The same restaurant's platform orders keep their rule: without an active connection nothing is recorded as done, and
    /// with one the provider is called for each step.
    /// </summary>
    [Fact]
    public async Task APlatformOrder_StillNeedsItsConnection_AndStillCallsItsProvider()
    {
        var orderId = SeedNewOrder(_host.AlphaId, platform: FoodPlatform.TrendyolYemek);
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await PressAsync(client, token, orderId, "approve"));
        Assert.Equal(OrderStatus.New, (await ReadAsync(_host.AlphaId, orderId)).InternalStatus);
        AssertNoProviderCall();

        OrderChangeFixtures.SeedSyncableTenant(_host.Tenants, _host.AlphaId);
        Assert.Equal((HttpStatusCode.OK, "ordersApproveSuccess"), await PressAsync(client, token, orderId, "approve"));
        Assert.Equal((HttpStatusCode.OK, "ordersMarkReadySuccess"), await PressAsync(client, token, orderId, "mark-ready"));
        Assert.Equal((HttpStatusCode.OK, "ordersMarkDeliveredSuccess"), await PressAsync(client, token, orderId, "mark-delivered"));
        Assert.Equal(["accept", "invoiced", "delivered"], _trendyol.Actions);
        Assert.Empty(_yemeksepeti.Actions);
    }

    /// <summary>
    /// WAS-414: every screen names the channel in the page's language, never with the enum name, and the filters of Orders
    /// and Reports offer it.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "Kendi Kanalı")]
    [InlineData("en-US", "Own channel")]
    [InlineData("ar-SA", "القناة الخاصة")]
    [InlineData("ru-RU", "Свой канал")]
    public async Task EveryScreen_NamesTheOwnChannel(string culture, string name)
    {
        var orderId = SeedNewOrder(_host.AlphaId, orderedAtUtc: DateTime.UtcNow);
        var (owner, _) = await SignInAsync(UserRole.Owner);
        owner.Cookies[CookieRequestCultureProvider.DefaultCookieName] = CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture));
        var badge = $"<span class=\"platform-badge platform-badge--own *\" role=\"img\" aria-label=\"{name}\" title=\"{name}\">";

        // The report's own figures need SQL Server, so of that page only the filter is read here.
        foreach (var (page, drawn, offered) in new[]
                 {
                     ("/orders?platform=OwnChannel", true, true), ("/reports?platform=OwnChannel", false, true), ("/dashboard", true, false),
                     ($"/orders/details/{orderId}", true, false), ($"/orders/{orderId}/detail-panel?view=window", true, false),
                     ($"/orders/{orderId}/detail-panel?view=focus", true, false)
                 })
        {
            var response = await owner.GetAsync(page);
            Assert.Equal((page, HttpStatusCode.OK), (page, response.StatusCode));
            var html = Regex.Replace(WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)), "\\s+", " ");
            Assert.True(!drawn || Regex.IsMatch(html, badge), $"{page} does not show the badge. ");
            Assert.DoesNotContain(">OwnChannel<", html, StringComparison.Ordinal);
            if (offered)
                Assert.Matches($"<option value=\"OwnChannel\" selected(=\"selected\")?>{name}</option>", html);
        }
    }

    /// <summary>The own channel cannot be connected as a platform: no page about connections offers it.</summary>
    [Fact]
    public async Task TheOwnChannel_IsNotOfferedAsAPlatform_AndCannotBeConnected()
    {
        var (owner, _) = await SignInAsync(UserRole.Owner);

        foreach (var page in new[] { "/platform-connections", "/platform-connections/create?platform=OwnChannel" })
        {
            var response = await owner.GetAsync(page);
            Assert.Equal((page, HttpStatusCode.OK), (page, response.StatusCode));
            var html = await response.Content.ReadAsStringAsync(Ct);
            // The language menu carries the page's own address, query included; nothing else may name the channel.
            Assert.DoesNotContain("OwnChannel", html.Replace("platform%3DOwnChannel", "", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        var form = new Dictionary<string, string>
        {
            ["Platform"] = nameof(FoodPlatform.OwnChannel),
            ["StoreId"] = "STORE-OWN",
            ["ApiKey"] = "fake-key",
            ["ApiSecret"] = "fake-secret",
            ["__RequestVerificationToken"] = await owner.AntiforgeryTokenAsync("/platform-connections/create")
        };
        var created = await owner.PostFormAsync("/platform-connections/create", form);

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        await AssertNoConnectionAsync();
    }

    private void AssertNoProviderCall()
    {
        Assert.Empty(_trendyol.Actions);
        Assert.Empty(_yemeksepeti.Actions);
    }

    private async Task AssertNoConnectionAsync()
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        Assert.False(await db.PlatformConnections.AnyAsync(Ct));
    }

    private Guid SeedNewOrder(
        Guid tenantId,
        OrderStatus status = OrderStatus.New,
        FoodPlatform platform = FoodPlatform.OwnChannel,
        OrderAutoApproveState? autoApprove = null,
        OrderFulfillmentMode mode = OrderFulfillmentMode.CustomerPickup,
        DateTime? orderedAtUtc = null,
        OrderCancellationOrigin? endedBy = null)
    {
        var orderId = Guid.NewGuid();
        var order = PrintServices.Order(orderId, tenantId, $"OWN-{orderId:N}");
        order.Platform = platform;
        order.IdempotencyKey = $"{platform}:{order.ExternalOrderId}:{tenantId:N}";
        order.FulfillmentMode = mode;
        order.InternalStatus = status;
        order.AutoApproveState = autoApprove;
        order.CancellationOrigin = endedBy;
        order.CancelledAt = endedBy is null ? null : DateTime.UtcNow;
        if (orderedAtUtc is { } orderedAt)
            (order.CreatedAtPlatform, order.ReceivedAt) = (orderedAt, orderedAt);
        // An own-channel order belongs to no provider store.
        order.StoreId = platform == FoodPlatform.OwnChannel ? null : OrderChangeFixtures.StoreIdOf(tenantId);
        _host.Tenants.Seed(tenantId, db => db.Orders.Add(order));
        return orderId;
    }

    private async Task<Order> ReadAsync(Guid tenantId, Guid orderId)
    {
        await using var db = await _host.Tenants.CreateAsync(tenantId, Ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
    }

    private async Task<(TenantSessionClient Client, string Token)> SignInAsync(UserRole role)
    {
        var user = _host.SeedUser(_host.AlphaId, $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@test.local", role);
        var client = _host.Client(TenantSessionWebHost.AlphaHost);
        _clients.Add(client);
        await client.LoginAsync(user.Email);
        return (client, await client.AntiforgeryTokenAsync("/orders/live-display"));
    }

    private static async Task<List<string>> OfferedActionsAsync(TenantSessionClient client, Guid orderId)
    {
        var html = await (await client.GetAsync("/orders")).Content.ReadAsStringAsync(Ct);
        Assert.Contains(orderId.ToString(), html, StringComparison.OrdinalIgnoreCase);
        return Regex.Matches(html, $"data-order-action=\"([a-z-]+)\"[^>]*?\\sdata-order-id=\"{orderId}\"", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();
    }

    private static async Task<(HttpStatusCode Status, string? Message)> PressAsync(
        TenantSessionClient client, string token, Guid orderId, string action, int? reasonId = null)
    {
        var response = await SendAsync(client, token, orderId, action, reasonId);
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString());
    }

    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, string token, Guid orderId, string action, int? reasonId) =>
        client.SendAsync(
            HttpMethod.Post,
            $"/orders/{orderId}/{action}",
            new FormUrlEncodedContent(reasonId is null ? [] : [new("reasonId", reasonId.Value.ToString())]),
            [new("RequestVerificationToken", token), new("X-Requested-With", "XMLHttpRequest")]);
}
