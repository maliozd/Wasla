using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Taking a sold-out product out of a Yemeksepeti order (WAS-375) from the dispatched order to the platform's notice: the
/// restaurant's press through the real Web pipeline, the notices through the real Wasla.Api pipeline, and the Worker's pass,
/// over the same tenant database and <see cref="FakeYemeksepetiMiddleware"/>. It proves what Wasla sends and what it does
/// with each answer and notice, not that Yemeksepeti behaves like the fake.
/// </summary>
public sealed class YemeksepetiItemRemovalTests : IAsyncLifetime
{
    private const string Token = "tok-375";
    private const string Secret = "synthetic-plugin-secret-for-tests-0123456789";
    private const string TakenOut = "PRODUCT_ORDER_MODIFICATION_SUCCESSFUL";
    private const string NotTakenOut = "PRODUCT_ORDER_MODIFICATION_FAILED";

    private static readonly YsProduct Burger = new("p1", "Hardal Burger", 2, 100m, Extra: 10m);
    private static readonly YsProduct Ayran = new("p2", "Ayran", 1, 50m);
    private static readonly YsProduct Kunefe = new("p3", "Künefe", 1, 120m);

    private readonly FakeYemeksepetiMiddleware _middleware = new();
    private readonly List<TenantSessionClient> _clients = [];
    private DirectoryInfo _keys = null!;
    private TenantSessionWebHost _web = null!;
    private TenantSessionApiHost _api = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RemoteId => OrderChangeFixtures.StoreIdOf(_web.AlphaId);

    public ValueTask InitializeAsync()
    {
        _keys = Directory.CreateTempSubdirectory("wasla-ys-removal-keys-");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            client.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
        if (_web is not null)
            await _web.DisposeAsync();
        try { _keys.Delete(recursive: true); } catch (IOException) { }
    }

    private async Task StartAsync(bool reducesQuantity = false)
    {
        _web = await TenantSessionWebHost.StartAsync(
            _keys,
            // As in production, the switch is not in the configuration at all while it is off.
            new Dictionary<string, string?> { ["Platform:Yemeksepeti:ReduceQuantityEnabled"] = reducesQuantity ? "true" : null },
            _middleware.Register);
        OrderChangeFixtures.SeedSyncableTenant(_web.Tenants, _web.AlphaId, FoodPlatform.Yemeksepeti);
        OrderChangeFixtures.SeedSyncableTenant(_web.Tenants, _web.BetaId, FoodPlatform.Yemeksepeti);
        await using (var central = _web.Central.CreateContext())
        {
            var now = DateTime.UtcNow;
            central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(), TenantId = _web.AlphaId, RemoteId = RemoteId, RestaurantReference = "ab12", VendorCode = "ab12",
                Status = YemeksepetiLinkStatus.Connected, RequestedAtUtc = now, UpdatedAtUtc = now
            });
            await central.SaveChangesAsync(Ct);
        }

        _api = await TenantSessionApiHost.StartAsync(_web, _keys, new Dictionary<string, string?>
        {
            ["YemeksepetiDirect:Enabled"] = "true",
            ["YemeksepetiDirect:PluginSecret"] = Secret
        });
    }

    // --- The result comes as a notice ---

    /// <summary>
    /// The whole way: dispatched, accepted, one product taken out, and the notice while the press still waits. The notice's
    /// order has only its products and amounts here: what it leaves out stays as it was, the callback addresses too.
    /// </summary>
    [Fact]
    public async Task AProductIsTakenOut_AndTheOrderInTheNoticeDecides()
    {
        await StartAsync();
        var order = await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, discount: 25m, Burger, Ayran, Kunefe));
        var (client, token) = await SignInAsync(UserRole.Kitchen);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "approve")).Status);
        order = await ReadAsync();
        _middleware.Pauses.Meanwhile = async () =>
        {
            _middleware.Pauses.Meanwhile = null;
            var updated = JsonNode.Parse(FakeYemeksepetiMiddleware.Order(Token, Burger, Kunefe))!.AsObject();
            foreach (var part in new[] { "customer", "delivery", "callbackUrls", "comments", "payment" })
                updated.Remove(part);
            Assert.Equal(HttpStatusCode.OK, await NoticeAsync(TakenOut, updated.ToJsonString()));
        };

        var answer = await RemoveAsync(client, token, order, (1, 1));

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), answer);
        Assert.Equal(["""{"modifications":{"products":[{"id":"p2","remoteCode":"pos-p2","modification":{"type":"REMOVAL"}}]}}"""], _middleware.Modifications);
        var changed = await ReadAsync();
        Assert.Equal(
            (order.Id, order.CreatedAt, order.ReceivedAt, order.WaslaOrderNumber, order.ExternalOrderId, order.AcceptedAt),
            (changed.Id, changed.CreatedAt, changed.ReceivedAt, changed.WaslaOrderNumber, changed.ExternalOrderId, changed.AcceptedAt));
        Assert.Equal(OrderStatus.Preparing, changed.InternalStatus);
        Assert.Equal([("Hardal Burger", 2), ("Künefe", 1)], Lines(changed));
        // 340 and the VAT; the discount is gone with the product, because the updated order states none.
        Assert.Equal((374m, 34m, (decimal?)null), (changed.TotalAmount, changed.VatAmount, changed.DiscountAmount));
        Assert.Equal(404m, changed.TotalBeforeItemsChanged);
        Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 1, true)], Removed(changed));
        Assert.NotNull(changed.ItemsChangedAt);
        Assert.Equal((null, null, null), (changed.ItemRemovalState, changed.ItemRemovalRequestJson, changed.ItemRemovalSentAt));
        Assert.Equal(("Deneme Müşteri", "+905550000000", "Zile basmayın"), (changed.CustomerName, changed.CustomerPhone, changed.CustomerNote));
        Assert.Equal(order.CustomerAddress, changed.CustomerAddress);
        Assert.Equal(PaymentStatus.Paid, changed.PaymentStatus);

        // The next steps still find their addresses, and another product can go.
        Assert.Equal(OrderItemChangeKind.Changed, (await DetailAsync()).ItemChange!.Kind);
        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, changed, (1, 1)));
        Assert.Contains("\"id\":\"p3\"", _middleware.Modifications[1], StringComparison.Ordinal);
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        Assert.Equal([new("Ayran", 1, 50m, 1, true), new OrderRemovedItem("Künefe", 1, 120m, 1, true)], Removed(await ReadAsync()));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "mark-ready")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "hand-to-courier")).Status);
        Assert.Equal("""{"status":"order_picked_up"}""", _middleware.Statuses[^1]);
    }

    /// <summary>
    /// The notice is faster than the answer to the request. It has decided already, so no answer takes that back, and nothing
    /// is sent again.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(null)]
    public async Task ANoticeBeforeTheAnswer_Decides(HttpStatusCode? answer)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        (_middleware.Answer, _middleware.LosesTheAnswer) = (answer ?? HttpStatusCode.Accepted, answer is null);
        OrderItemRemovalState? atTheNotice = null;
        _middleware.DuringModification = async () =>
        {
            atTheNotice = (await ReadAsync()).ItemRemovalState;
            Assert.Equal(HttpStatusCode.OK, await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger)));
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));
        await LaterAsync();

        Assert.Equal(OrderItemRemovalState.Calling, atTheNotice);
        var changed = await ReadAsync();
        Assert.Equal([("Hardal Burger", 2)], Lines(changed));
        Assert.Equal((null, null, 242m), (changed.ItemRemovalState, changed.ItemRemovalRequestJson, changed.TotalAmount));
        Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 1, true)], Removed(changed));
        Assert.Single(_middleware.Modifications);
    }

    /// <summary>
    /// A notice about another product, for example one somebody took out on Yemeksepeti's own screen. The order changes, and
    /// the request stays open for the product that is still there, at its new place: the Worker repeats it for that product
    /// alone, and a later notice without an order takes that one out. The same when the notice comes before the answer.
    /// </summary>
    [Theory]
    [InlineData("later")]
    [InlineData("before the answer")]
    [InlineData("before an answer that is lost")]
    public async Task ANoticeAboutAnotherProduct_LeavesTheRequestOpen(string when)
    {
        await StartAsync();
        var order = await AcceptedAsync(Ayran, Burger, Kunefe);
        var (client, token) = await SignInAsync(UserRole.Owner);
        Task<HttpStatusCode> AnotherOneAsync() => NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger, Kunefe));
        _middleware.LosesTheAnswer = when == "before an answer that is lost";
        if (when != "later")
            _middleware.DuringModification = AnotherOneAsync;

        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (2, 1)));
        _middleware.DuringModification = null;
        _middleware.LosesTheAnswer = false;
        if (when == "later")
            await AnotherOneAsync();

        var changed = await ReadAsync();
        Assert.Equal([("Hardal Burger", 2), ("Künefe", 1)], Lines(changed));
        Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 0, true)], Removed(changed));
        Assert.Equal(OrderItemRemovalState.Calling, changed.ItemRemovalState);
        var shown = (await DetailAsync()).ItemChange!;
        Assert.Equal((OrderItemChangeKind.Waiting, new OrderItemRemovalLine(1, "Künefe", 1, 1)), (shown.Kind, Assert.Single(shown.Asked)));

        await LaterAsync();
        Assert.Equal(2, _middleware.Modifications.Count);
        Assert.Contains("\"id\":\"p3\"", Assert.Single(_middleware.Modifications.Distinct()), StringComparison.Ordinal);
        await NoticeAsync(TakenOut, null);
        Assert.Equal([("Hardal Burger", 2)], Lines(await ReadAsync()));
    }

    /// <summary>Of two products that were asked for one is out: the request goes on for the other one. Once both are out it ends.</summary>
    [Fact]
    public async Task WhenOnlySomeOfTheAskedProductsAreOut_TheRequestGoesOnForTheRest()
    {
        await StartAsync();
        var order = await AcceptedAsync(Ayran, Burger, Kunefe);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (0, 1), (2, 1));

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger, Kunefe));
        Assert.Equal([new OrderItemRemovalLine(1, "Künefe", 1, 1)], (await DetailAsync()).ItemChange!.Asked);
        Assert.False((await DetailAsync()).CanRemoveItems);

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        var changed = await ReadAsync();
        Assert.Equal((null, null), (changed.ItemRemovalState, changed.ItemRemovalRequestJson));
        Assert.Equal(["Ayran", "Künefe"], Removed(changed).Select(r => r.ProductName));
    }

    /// <summary>A 202, no answer and a server error say the same: nothing. The order waits, and the notice still decides.</summary>
    [Theory]
    [InlineData("202")]
    [InlineData("lost")]
    [InlineData("500")]
    public async Task WithoutTheNotice_TheOrderWaits(string answer)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        _middleware.LosesTheAnswer = answer == "lost";
        if (answer == "500")
            _middleware.Answer = HttpStatusCode.InternalServerError;

        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (1, 1)));

        var waiting = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.Calling, waiting.ItemRemovalState);
        Assert.Equal([("Hardal Burger", 2), ("Ayran", 1)], Lines(waiting));
        Assert.Equal(order.TotalAmount, waiting.TotalAmount);
        var detail = await DetailAsync();
        Assert.Equal((OrderItemChangeKind.Waiting, false, false), (detail.ItemChange!.Kind, detail.CanRemoveItems, detail.CanSendRemovalAgain));
        Assert.Equal("Ayran", Assert.Single(detail.ItemChange.Asked).ProductName);

        // Somebody who had the dialog open, and a repeat nobody offers.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsWaiting"), await PostAsync(client, token, "remove-items/retry"));
        Assert.Single(_middleware.Modifications);

        Assert.Equal(HttpStatusCode.OK, await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger)));
        Assert.Equal([("Hardal Burger", 2)], Lines(await ReadAsync()));
        Assert.Null((await ReadAsync()).ItemRemovalState);
    }

    // --- No notice: once more by itself, then a person (owner) ---

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    // "Being worked on, or not allowed": to a repeated request that says nothing about the first one.
    [InlineData(HttpStatusCode.Conflict)]
    public async Task WithoutANotice_WaslaAsksOnceMore_AndThenThePersonDecides(HttpStatusCode answerToTheRepeated)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        await WorkerPassAsync();
        Assert.Single(_middleware.Modifications);

        _middleware.Answer = answerToTheRepeated;
        await LaterAsync();
        Assert.Equal(2, _middleware.Modifications.Count);
        Assert.Single(_middleware.Modifications.Distinct());
        Assert.Equal(OrderItemRemovalState.Checking, (await ReadAsync()).ItemRemovalState);
        Assert.Equal(OrderItemChangeKind.Waiting, (await DetailAsync()).ItemChange!.Kind);
        await WorkerPassAsync();
        Assert.Equal(2, _middleware.Modifications.Count);

        await LaterAsync();
        await LaterAsync();
        Assert.Equal(2, _middleware.Modifications.Count);
        Assert.Equal(OrderItemRemovalState.Unconfirmed, (await ReadAsync()).ItemRemovalState);
        var detail = await DetailAsync();
        Assert.Equal((OrderItemChangeKind.Unknown, false, true), (detail.ItemChange!.Kind, detail.CanRemoveItems, detail.CanSendRemovalAgain));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await RemoveAsync(client, token, order, (1, 1)));

        // "Yeniden dene": the same request, and from now on only a person sends one.
        _middleware.Answer = HttpStatusCode.Accepted;
        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await PostAsync(client, token, "remove-items/retry"));
        await LaterAsync();
        await LaterAsync();
        Assert.Equal(3, _middleware.Modifications.Count);
        Assert.Single(_middleware.Modifications.Distinct());
        Assert.Equal(OrderItemRemovalState.Unconfirmed, (await ReadAsync()).ItemRemovalState);

        // However late: the notice is the result.
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        Assert.Equal([("Hardal Burger", 2)], Lines(await ReadAsync()));
    }

    /// <summary>The process stopped after it had recorded the request: the Worker sends it once, and not after a long stop.</summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(30, 0)]
    public async Task AfterAStop_TheRequestIsSentOnceAtMost_AndOnlySoonAfter(int minutes, int requests)
    {
        await StartAsync();
        await AcceptedAsync(Burger, Ayran);
        var at = DateTime.UtcNow.AddMinutes(-minutes);
        var asked = OrderItemRemovals.Write<OrderItemRemovalLine>([new OrderItemRemovalLine(1, "Ayran", 1, 1)]);
        await SetAsync(s => s
            .SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Calling)
            .SetProperty(o => o.ItemRemovalRequestedAt, at)
            .SetProperty(o => o.ItemRemovalSentAt, at)
            .SetProperty(o => o.ItemRemovalRequestJson, asked));

        await WorkerPassAsync();
        await LaterAsync();
        await LaterAsync();

        Assert.Equal(requests, _middleware.Modifications.Count);
        Assert.Equal(OrderItemRemovalState.Unconfirmed, (await ReadAsync()).ItemRemovalState);
    }

    /// <summary>
    /// The kitchen has finished meanwhile. The order goes on, nothing is sent again, and a late notice changes the products
    /// and not the status.
    /// </summary>
    [Fact]
    public async Task AnOrderThatIsReady_IsNotAskedForAgain_AndStaysReady()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "mark-ready")).Status);

        await LaterAsync();
        Assert.Single(_middleware.Modifications);
        Assert.Equal((OrderItemChangeKind.Unknown, false), ((await DetailAsync()).ItemChange!.Kind, (await DetailAsync()).CanSendRemovalAgain));

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        var ready = await ReadAsync();
        Assert.Equal((OrderStatus.ReadyForPickup, 242m), (ready.InternalStatus, ready.TotalAmount));
    }

    // --- No ---

    [Fact]
    public async Task ANoticeThatItFailed_IsARefusal_ButNotAfterARepeatedRequest()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        _middleware.Pauses.Meanwhile = () => NoticeAsync(NotTakenOut, message: "INVALID_TOTAL_PRICE_CHANGE");

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsRefused"), await RemoveAsync(client, token, order, (1, 1)));

        var detail = await DetailAsync();
        Assert.Equal((OrderItemChangeKind.Refused, true), (detail.ItemChange!.Kind, detail.CanRemoveItems));
        Assert.Equal([("Hardal Burger", 2), ("Ayran", 1)], Lines(await ReadAsync()));
        Assert.Contains(_api.Logs.Entries, e => e.Contains("INVALID_TOTAL_PRICE_CHANGE", StringComparison.Ordinal));

        // "Done" without its order may now be about any product, so the refused one stays.
        await NoticeAsync(TakenOut, null);
        Assert.Equal(OrderItemRemovalState.Refused, (await ReadAsync()).ItemRemovalState);
        Assert.Equal([("Hardal Burger", 2), ("Ayran", 1)], Lines(await ReadAsync()));

        // A new request that nobody answers is repeated. The failure may then be about the second one because the first worked.
        _middleware.Pauses.Meanwhile = null;
        await RemoveAsync(client, token, await ReadAsync(), (1, 1));
        await LaterAsync();
        await NoticeAsync(NotTakenOut, message: "UNKNOWN_PRODUCT_ID Ayran");
        Assert.Equal(OrderItemRemovalState.Unconfirmed, (await ReadAsync()).ItemRemovalState);
        // A text that is no code is not logged.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Contains("Ayran", StringComparison.Ordinal));
    }

    /// <summary>A refused first request, a conflict too, is not repeated by itself.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task ARefusedRequest_IsNotSentAgainByItself(HttpStatusCode status)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        _middleware.Answer = status;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsRefused"), await RemoveAsync(client, token, order, (1, 1)));
        await LaterAsync();

        Assert.Single(_middleware.Modifications);
        Assert.Equal(OrderItemRemovalState.Refused, (await ReadAsync()).ItemRemovalState);
    }

    [Fact]
    public async Task ARequestThatWasNeverSent_LeavesNoTrace()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        _middleware.RefusesTheLogin = true;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotSent"), await RemoveAsync(client, token, order, (1, 1)));

        Assert.Empty(_middleware.Modifications);
        Assert.Null((await ReadAsync()).ItemRemovalState);
        Assert.True((await DetailAsync()).CanRemoveItems);
    }

    // --- The updated order is missing or cannot be read ---

    public static TheoryData<string> UnreadableOrders =>
        ["missing", "null", "a text", "no total", "no products", "a product without a quantity", "a product without its price", "another order's"];

    /// <summary>
    /// The products are out, and no amount is guessed: the screens say that the total is not known, the receipt has none, and
    /// the order goes on. When a notice with a readable order follows after all, its amounts are used.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableOrders))]
    public async Task WithoutAReadableOrder_TheProductIsOut_AndTheTotalIsNotKnown(string what)
    {
        await StartAsync();
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_web, _web.AlphaId, on: true, Ct);
        var order = await AcceptedAsync(Burger, Ayran);
        await PrintedReceiptAsync(order.Id);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        var updated = JsonNode.Parse(FakeYemeksepetiMiddleware.Order(Token, Burger))!.AsObject();
        switch (what)
        {
            case "no total": updated["price"]!.AsObject().Remove("grandTotal"); break;
            case "no products": updated["products"] = new JsonArray(); break;
            case "a product without a quantity": updated["products"]![0]!.AsObject().Remove("quantity"); break;
            case "a product without its price": updated["products"]![0]!["paidPrice"] = "çok"; break;
            case "another order's": updated["token"] = "tok-other"; break;
        }

        Assert.Equal(HttpStatusCode.OK, await NoticeAsync(TakenOut, what switch { "missing" => null, "null" => "null", "a text" => "\"Sipariş\"", _ => updated.ToJsonString() }));

        var changed = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.AmountsUnknown, changed.ItemRemovalState);
        Assert.Equal([("Hardal Burger", 2)], Lines(changed));
        Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 1, true)], Removed(changed));
        Assert.Equal(order.TotalAmount, changed.TotalAmount);
        var detail = await DetailAsync();
        Assert.Equal(
            (OrderItemChangeKind.ChangedWithoutAmounts, true, false, (decimal?)null),
            (detail.ItemChange!.Kind, detail.TotalIsUnknown, detail.CanRemoveItems, detail.PreviousTotalAmount));
        var receipt = Payload((await JobsAsync())[^1]);
        Assert.Equal("Ayran", receipt.GetProperty("changed").GetProperty("removedItems")[0].GetProperty("productName").GetString());
        Assert.Equal("Hardal Burger", Assert.Single(receipt.GetProperty("items").EnumerateArray()).GetProperty("productName").GetString());
        Assert.Equal(0m, receipt.GetProperty("totalAmount").GetDecimal());
        foreach (var amount in new[] { "subtotal", "vatAmount", "discountAmount", "deliveryFee", "deliveryFeeOutsideTotal" })
            Assert.False(receipt.TryGetProperty(amount, out _), amount);
        var page = await (await client.GetAsync($"/orders/details/{order.Id}")).Content.ReadAsStringAsync(Ct);
        Assert.Contains("Belli değil", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.DoesNotContain("₺297,00", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        var panel = WebUtility.HtmlDecode(await (await client.GetAsync("/dashboard")).Content.ReadAsStringAsync(Ct));
        Assert.Contains("<td role=\"cell\" class=\"wasla-dash-orders__end\"><bdi>Belli değil</bdi></td>", panel, StringComparison.Ordinal);

        // The same again changes nothing; one that can be read brings the amounts.
        await NoticeAsync(TakenOut, null);
        Assert.Equal(changed.ChangeVersion, (await ReadAsync()).ChangeVersion);
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        var known = await ReadAsync();
        Assert.Equal((null, 242m, 297m), (known.ItemRemovalState, known.TotalAmount, known.TotalBeforeItemsChanged));
        Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 1, true)], Removed(known));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, "mark-ready")).Status);
    }

    /// <summary>Nobody asked, and the notice does not say what changed: nothing is guessed. With an order in it, it is applied.</summary>
    [Fact]
    public async Task ANoticeNobodyAskedFor_CountsOnlyWithItsOrder()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);

        Assert.Equal(HttpStatusCode.OK, await NoticeAsync(TakenOut, null));
        Assert.Equal(HttpStatusCode.OK, await NoticeAsync(NotTakenOut, message: "ERROR"));
        Assert.Equal(order.ChangeVersion, (await ReadAsync()).ChangeVersion);

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        Assert.Equal([("Hardal Burger", 2)], Lines(await ReadAsync()));
    }

    // --- Late, repeated and in between ---

    /// <summary>
    /// A notice that comes again changes nothing and does not end a newer request. One that is older than the order, and the
    /// order delivered again as it was placed, never bring a product back.
    /// </summary>
    [Fact]
    public async Task ALateOrRepeatedMessage_NeverBringsAProductBack()
    {
        await StartAsync();
        var placed = FakeYemeksepetiMiddleware.Order(Token, Burger, Ayran, Kunefe);
        var order = await AcceptedAsync(Burger, Ayran, Kunefe);
        var (client, token) = await SignInAsync(UserRole.Owner);
        var withoutAyran = FakeYemeksepetiMiddleware.Order(Token, Burger, Kunefe);
        await RemoveAsync(client, token, order, (1, 1));
        await NoticeAsync(TakenOut, withoutAyran);
        var version = (await ReadAsync()).ChangeVersion;
        await NoticeAsync(TakenOut, withoutAyran);
        Assert.Equal(version, (await ReadAsync()).ChangeVersion);

        await RemoveAsync(client, token, await ReadAsync(), (1, 1));
        await NoticeAsync(TakenOut, withoutAyran);
        Assert.Equal(OrderItemRemovalState.Calling, (await ReadAsync()).ItemRemovalState);

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        await NoticeAsync(TakenOut, withoutAyran);
        await NoticeAsync(NotTakenOut, message: "ERROR");
        await SendAsync(HttpMethod.Post, $"/webhooks/yemeksepeti/order/{RemoteId}", placed);

        var after = await ReadAsync();
        Assert.Equal([("Hardal Burger", 2)], Lines(after));
        Assert.Equal((242m, null, OrderStatus.Preparing), (after.TotalAmount, after.ItemRemovalState, after.InternalStatus));
        Assert.Equal([new("Ayran", 1, 50m, 1, true), new OrderRemovedItem("Künefe", 1, 120m, 1, true)], Removed(after));
    }

    [Fact]
    public async Task ACancellationInBetween_Stays()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        Assert.Equal(HttpStatusCode.OK, await NoticeAsync("ORDER_CANCELLED"));

        await LaterAsync();
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));

        Assert.Single(_middleware.Modifications);
        var cancelled = await ReadAsync();
        Assert.Equal(OrderStatus.Cancelled, cancelled.InternalStatus);
        Assert.Equal([("Hardal Burger", 2), ("Ayran", 1)], Lines(cancelled));
        Assert.Null((await DetailAsync()).ItemChange);
    }

    [Fact]
    public async Task TwoPeopleAtOnce_AskThePlatformOnce()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran, Kunefe);
        var (first, firstToken) = await SignInAsync(UserRole.Owner);
        var (second, secondToken) = await SignInAsync(UserRole.Kitchen);
        (HttpStatusCode, string?) late = default;
        _middleware.DuringModification = async () =>
        {
            _middleware.DuringModification = null;
            late = await RemoveAsync(second, secondToken, order, (2, 1));
        };

        await RemoveAsync(first, firstToken, order, (1, 1));

        // SQLite has no order claim, so the recorded request refuses the second one here; on SQL Server the claim does.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsWaiting"), late);
        Assert.Single(_middleware.Modifications);
    }

    // --- What may go ---

    /// <summary>
    /// Each choice of the customer, with and without the tick "I spoke to the customer", as the server sees it. In the order:
    /// remove (one, two), as many as there are, call me, cancel the order, a word Wasla does not know and none at all.
    /// </summary>
    [Theory]
    [InlineData(0, 1, false, null)]
    [InlineData(0, 1, true, null)]
    [InlineData(1, 2, false, null)]
    [InlineData(1, 1, true, "ordersItemsNotAllowed")]
    [InlineData(2, 1, true, "ordersItemsNotAllowed")]
    [InlineData(2, 3, true, "ordersItemsNotAllowed")]
    [InlineData(3, 1, false, "ordersItemsCallFirst")]
    [InlineData(3, 1, true, null)]
    [InlineData(4, 1, false, "ordersItemsCallFirst")]
    [InlineData(4, 1, true, null)]
    [InlineData(5, 1, false, "ordersItemsCallFirst")]
    [InlineData(5, 1, true, null)]
    [InlineData(6, 1, false, "ordersItemsCallFirst")]
    [InlineData(6, 1, true, null)]
    public async Task TheCustomersChoice_DecidesWhatTheServerAsksFor(int line, int quantity, bool customerAgreed, string? refusal)
    {
        await StartAsync();
        var order = await AcceptedAsync(EveryWish);
        var (client, token) = await SignInAsync(UserRole.Owner);

        var answer = await RemoveAsync(client, token, order, customerAgreed, (line, quantity));

        Assert.Equal(refusal is null ? (HttpStatusCode.OK, "ordersItemsWaiting") : (HttpStatusCode.BadRequest, refusal), answer);
        Assert.Equal(refusal is null ? 1 : 0, _middleware.Modifications.Count);
        Assert.Equal(refusal is null ? OrderItemRemovalState.Calling : null, (await ReadAsync()).ItemRemovalState);
    }

    private static readonly YsProduct[] EveryWish =
    [
        new("w1", "Ayran", 1, 50m), new("w2", "Lahmacun", 2, 90m), new("w3", "Çıtır Tavuk", 3, 80m, "REDUCE_QUANTITY"),
        new("w4", "Künefe", 1, 120m, "CALL_CUSTOMER_AND_REPLACE"), new("w5", "Kola", 1, 60m, "CANCEL_ORDER"), new("w6", "Su", 1, 20m, "SOMETHING_NEW"),
        new("w7", "Baklava", 1, 150m, null)
    ];

    /// <summary>
    /// One tick covers several products when any of them needs it, and nobody ticks again for a repetition: neither the Worker
    /// nor the person who presses "Yeniden dene".
    /// </summary>
    [Fact]
    public async Task OneTick_CoversTheWholeRequest_AndItsRepetitions()
    {
        await StartAsync();
        var order = await AcceptedAsync(EveryWish);
        var (client, token) = await SignInAsync(UserRole.Kitchen);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsCallFirst"), await RemoveAsync(client, token, order, (0, 1), (3, 1)));
        Assert.Empty(_middleware.Modifications);

        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, customerAgreed: true, (0, 1), (3, 1), (4, 1)));
        await LaterAsync();
        await LaterAsync();
        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await PostAsync(client, token, "remove-items/retry"));
        Assert.Equal(3, _middleware.Modifications.Count);
        Assert.Equal(
            """{"modifications":{"products":[{"id":"w1","remoteCode":"pos-w1","modification":{"type":"REMOVAL"}},{"id":"w4","remoteCode":"pos-w4","modification":{"type":"REMOVAL"}},{"id":"w5","remoteCode":"pos-w5","modification":{"type":"REMOVAL"}}]}}""",
            Assert.Single(_middleware.Modifications.Distinct()));
    }

    /// <summary>
    /// The middleware wants the product's own code. Without one nothing is sent, no code is made up, and the dialog says it;
    /// the other products of the order can go. No switch changes that.
    /// </summary>
    [Fact]
    public async Task AProductWithoutItsCode_StaysInTheOrder_AndTheDialogSaysWhy()
    {
        await StartAsync(reducesQuantity: true);
        var order = await AcceptedAsync(Ayran with { HasCode = false }, Kunefe, Burger with { HasCode = false, Wish = "CANCEL_ORDER" });
        var (client, token) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);
        Assert.Equal(2, dialog.Split("Wasla'dan çıkarılamaz: Yemeksepeti bu ürünün kodunu göndermedi.").Length - 1);
        // What the customer wants still stands beside it.
        Assert.Contains("Wasla'dan çıkarılamaz: Yemeksepeti bu ürünün kodunu göndermedi. Yemeksepeti'ne göre bu ürün yoksa müşteri siparişi istemiyor.", dialog, StringComparison.Ordinal);
        // They have no box to tick, only a sign in its place.
        Assert.Equal((1, 2), (dialog.Split("data-removal-pick").Length - 1, dialog.Split("wasla-removal__stays").Length - 1));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotAllowed"), await RemoveAsync(client, token, order, customerAgreed: true, (0, 1)));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotAllowed"), await RemoveAsync(client, token, order, customerAgreed: true, (1, 1), (2, 2)));
        Assert.Empty(_middleware.Modifications);
        Assert.Null((await ReadAsync()).ItemRemovalState);

        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (1, 1)));
        // A notice without a readable order takes only the products that were asked for.
        await NoticeAsync(TakenOut, null);
        Assert.Equal([("Ayran", 1), ("Hardal Burger", 2)], Lines(await ReadAsync()));
    }

    /// <summary>
    /// The same product twice, under one id: a request could not say which line it means, so none is sent, and the dialog says
    /// that and not that a code is missing. The other products can go.
    /// </summary>
    [Fact]
    public async Task TheSameProductOnTwoLines_StaysInTheOrder_ForItsOwnReason()
    {
        await StartAsync();
        var order = await AcceptedAsync(Ayran, Ayran, Kunefe);
        var (client, token) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);
        Assert.Equal(2, dialog.Split("Wasla'dan çıkarılamaz: bu ürün siparişte birden çok satırda, hangisinin çıkacağı Yemeksepeti'ne bildirilemiyor.").Length - 1);
        Assert.DoesNotContain("kodunu göndermedi", dialog, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotAllowed"), await RemoveAsync(client, token, order, customerAgreed: true, (0, 1)));
        Assert.Empty(_middleware.Modifications);

        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (2, 1)));
    }

    /// <summary>The switch lets some units go, and only of a product whose customer chose that: the request names what is left.</summary>
    [Fact]
    public async Task WithTheSwitch_FewerOfAProductCanBeSent()
    {
        await StartAsync(reducesQuantity: true);
        var order = await AcceptedAsync(EveryWish);
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotAllowed"), await RemoveAsync(client, token, order, (2, 3)));
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsNotAllowed"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Equal((HttpStatusCode.OK, "ordersItemsWaiting"), await RemoveAsync(client, token, order, (2, 2)));

        Assert.Equal(
            ["""{"modifications":{"products":[{"id":"w3","remoteCode":"pos-w3","quantity":"1","modification":{"type":"CHANGE","properties":["quantity"]}}]}}"""],
            _middleware.Modifications);
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, [.. EveryWish.Select(p => p.Id == "w3" ? p with { Quantity = 1 } : p)]));
        var changed = await ReadAsync();
        Assert.Equal(("Çıtır Tavuk", 1), Lines(changed).ElementAt(2));
        Assert.Equal([new OrderRemovedItem("Çıtır Tavuk", 2, 80m, 2, false)], Removed(changed));
    }

    [Fact]
    public async Task ANewOrder_HasToBeAcceptedFirst_AndNotEverythingCanGo()
    {
        await StartAsync();
        var order = await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, Burger, Ayran));
        var (client, token) = await SignInAsync(UserRole.Owner);

        // The button is there, and its dialog says it.
        Assert.True((await DetailAsync()).CanRemoveItems);
        var dialog = await DialogAsync(client, order.Id);
        Assert.Contains("Önce siparişi onaylayın", dialog, StringComparison.Ordinal);
        Assert.Contains("Yemeksepeti siparişinden ürün, sipariş onaylandıktan sonra çıkarılır.", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("data-removal-continue", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("data-removal-reject", dialog, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsAcceptFirst"), await RemoveAsync(client, token, order, (1, 1)));

        await PostAsync(client, token, "approve");
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsLastProduct"), await RemoveAsync(client, token, order, (0, 2), (1, 1)));
        Assert.Empty(_middleware.Modifications);
    }

    /// <summary>
    /// WAS-404: a product goes as a whole, so the only one of an accepted order has no button, whatever its number, unless some
    /// of it may go. While the order is new the button leads to the rejection.
    /// </summary>
    [Theory]
    [InlineData("REMOVE", false, false)]
    [InlineData("REDUCE_QUANTITY", false, false)]
    [InlineData("REDUCE_QUANTITY", true, true)]
    public async Task TheOnlyProductOfAnAcceptedOrder_HasTheButtonOnlyWhenSomeOfItMayGo(string wish, bool reducesQuantity, bool hasIt)
    {
        await StartAsync(reducesQuantity);
        await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, Burger with { Wish = wish }));
        var (client, token) = await SignInAsync(UserRole.Owner);
        Assert.True((await DetailAsync()).OffersItemRemoval);

        await PostAsync(client, token, "approve");

        Assert.Equal(hasIt, (await DetailAsync()).OffersItemRemoval);
        Assert.True((await DetailAsync()).CanRemoveItems);
    }

    public static TheoryData<string> NewOrdersThatKeepEverything =>
        ["one product", "one product, two of it", "no codes", "as many as there are", "the same product twice"];

    /// <summary>
    /// A new order out of which nothing can be taken after the accept either, when Wasla cannot cancel it any more. The dialog
    /// sends nobody to the accept: it says so and leads to the rejection, whose reasons have "the product is not there".
    /// </summary>
    [Theory]
    [MemberData(nameof(NewOrdersThatKeepEverything))]
    public async Task ANewOrderThatKeepsEverything_IsRejectedInstead(string what)
    {
        await StartAsync();
        var order = await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, what switch
        {
            "one product" => [Ayran],
            "one product, two of it" => [Burger],
            "no codes" => [Ayran with { HasCode = false }, Kunefe with { HasCode = false }],
            "as many as there are" => [Burger with { Wish = "REDUCE_QUANTITY" }, Ayran with { Wish = "REDUCE_QUANTITY" }],
            _ => [Ayran, Ayran]
        }));
        var (client, token) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);

        Assert.Contains("Bu siparişten ürün çıkarılamaz", dialog, StringComparison.Ordinal);
        Assert.Contains(
            "Onaylasanız da bu siparişten ürün çıkarılamaz. Ürün bittiyse onaylamayın, siparişi reddedin (neden: Ürün mevcut değil).", dialog, StringComparison.Ordinal);
        Assert.Contains("data-removal-reject>Siparişi reddet</button>", dialog, StringComparison.Ordinal);
        foreach (var wrong in new[] { "Önce siparişi onaylayın", "yeniden açın", "data-removal-continue", "data-removal-call" })
            Assert.DoesNotContain(wrong, dialog, StringComparison.Ordinal);

        // Once it is accepted there is no rejection to lead to.
        await PostAsync(client, token, "approve");
        Assert.DoesNotContain("data-removal-reject", await DialogAsync(client, order.Id), StringComparison.Ordinal);
        Assert.Empty(_middleware.Modifications);
    }

    /// <summary>
    /// The dialog says for each product what the customer wants, and that Yemeksepeti sent no wish where it did not. It has the
    /// customer's phone and the tick for the products that need a call, and says that an accepted order is not cancelled here.
    /// </summary>
    [Fact]
    public async Task TheDialog_SaysWhatTheCustomerWants_AndAsksForTheCall()
    {
        await StartAsync();
        var order = await AcceptedAsync(EveryWish);
        var (client, _) = await SignInAsync(UserRole.Kitchen);

        var dialog = await DialogAsync(client, order.Id);

        foreach (var text in new[]
                 {
                     "2 adedin hepsi çıkar.",
                     "Yemeksepeti'ne göre müşteri, ürün yoksa çıkarılmasını istiyor.",
                     "Buradan çıkarılamaz, müşteriyi arayın. Yemeksepeti'ne göre müşteri, eksikse olan kadarını istiyor.",
                     "Yemeksepeti'ne göre müşteri aranmak istiyor.",
                     "Yemeksepeti'ne göre bu ürün yoksa müşteri siparişi istemiyor.",
                     "Yemeksepeti müşterinin isteğini bildirmedi.",
                     "Çıkarmadan önce müşteriyi arayın.",
                     "href=\"tel:+905550000000\"",
                     "Müşteriyle konuştum, ürünü çıkarıyorum",
                     "Onaylanan siparişin tamamı Wasla'dan iptal edilemez, bunun için Yemeksepeti ile görüşün."
                 })
            Assert.Contains(text, dialog, StringComparison.Ordinal);
        Assert.Equal(1, dialog.Split("is-blocked").Length - 1);
        Assert.Equal(EveryWish.Length - 1, dialog.Split("data-removal-pick").Length - 1);
        Assert.Equal(4, dialog.Split("data-needs-call=\"true\"").Length - 1);
        Assert.Equal(1, dialog.Split("data-wants-cancel=\"true\"").Length - 1);
        Assert.DoesNotContain("data-removal-count", dialog, StringComparison.Ordinal);
        Assert.Contains("data-removal-continue", dialog, StringComparison.Ordinal);

        // Without a number there is no row for it, and the tick stays.
        await SetAsync(s => s.SetProperty(o => o.CustomerPhone, " "));
        var withoutPhone = await DialogAsync(client, order.Id);
        Assert.DoesNotContain("data-removal-phone", withoutPhone, StringComparison.Ordinal);
        Assert.Contains("data-removal-called", withoutPhone, StringComparison.Ordinal);
    }

    /// <summary>
    /// The lines of every screen come to the total: a line has its paid extras in it, one that was taken out too. "2 × 215"
    /// beside a line agrees with it. An order stored before WAS-408 has no amount for what went and shows its unit price.
    /// </summary>
    [Fact]
    public async Task OnEveryScreen_ALineShowsWhatItAddsToTheTotal()
    {
        await StartAsync();
        YsProduct first = new("m1", "Deneme Menü", 1, 300m, Extra: 80m), second = new("m2", "Örnek Menü", 2, 200m, Extra: 15m);
        await DispatchAsync(FakeYemeksepetiMiddleware.OrderWithVatInItsPrices(Token, first, second, Ayran));
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing));
        var order = await ReadAsync();
        Assert.Equal(860m, order.TotalAmount);
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal(["380.00", "430.00", "50.00"], await FocusAmountsAsync());
        Assert.Equal(["₺380,00", "₺430,00", "₺50,00"], await AmountsAsync("detail-panel?view=window"));
        Assert.Equal(["₺380,00", "₺430,00 2 × ₺215,00", "₺50,00"], await AmountsAsync("detail-panel"));
        // The page has the order twice, for a wide screen and for a phone.
        Assert.Equal(["₺380,00", "₺430,00", "₺50,00", "₺380,00", "₺430,00", "₺50,00"], await AmountsAsync(null));

        await RemoveAsync(client, token, order, (0, 1));
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.OrderWithVatInItsPrices(Token, second, Ayran));
        Assert.Equal([new OrderRemovedItem("Deneme Menü", 1, 300m, 0, true, 380m)], Removed(await ReadAsync()));
        Assert.Equal(["380.00", "430.00", "50.00"], await FocusAmountsAsync());
        Assert.Equal(["₺380,00", "₺430,00", "₺50,00"], await AmountsAsync("detail-panel?view=window"));

        await SetAsync(s => s.SetProperty(o => o.RemovedItemsJson, """[{"productName":"Deneme Menü","quantity":1,"unitPrice":300,"line":0,"isWholeLine":true}]"""));
        Assert.Equal(["₺300,00", "₺430,00", "₺50,00"], await AmountsAsync("detail-panel?view=window"));

        async Task<string> ReadPageAsync(string? part)
        {
            var response = await client.GetAsync(part is null ? $"/orders/details/{order.Id}" : $"/orders/{order.Id}/{part}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        }

        async Task<List<string>> FocusAmountsAsync() =>
            Regex.Matches(await ReadPageAsync("detail-panel?view=focus"), "class=\"wasla-focus-item__amount\" data-money=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();

        async Task<List<string>> AmountsAsync(string? part) =>
            Regex.Matches(await ReadPageAsync(part), "<span class=\"wasla-od-item__amount\">(.*?)</span>\\s*</li>", RegexOptions.Singleline)
                .Select(m => Regex.Replace(Regex.Replace(m.Groups[1].Value, "<[^>]*>", " "), "\\s+", " ").Trim()).ToList();
    }

    /// <summary>
    /// The choice for a missing product is said as what the customer wants, in every language and for every value. Shared by all
    /// products it stands once, right before the button; otherwise under each product.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "Müşteri:", "ürün yoksa çıkarılsın", "eksikse olan kadarı gönderilsin", "ürün yoksa aransın, yerine ne istediği sorulsun", "ürün yoksa sipariş iptal edilsin")]
    [InlineData("en-US", "Customer:", "if an item is missing, it should be left out", "if there are too few, what is there should be sent", "if an item is missing, they want a call about a replacement", "if an item is missing, the order should be cancelled")]
    [InlineData("ar-SA", "العميل:", "إذا لم يتوفر المنتج، يُحذف من الطلب", "إذا لم تكفِ الكمية، يُرسل المتوفر منها", "إذا لم يتوفر المنتج، يُتصل به للاتفاق على بديل", "إذا لم يتوفر المنتج، يُلغى الطلب")]
    [InlineData("ru-RU", "Клиент:", "если товара нет, убрать его из заказа", "если товара не хватает, отправить сколько есть", "если товара нет, позвонить и согласовать замену", "если товара нет, отменить заказ")]
    public async Task TheCustomersChoice_ReadsAsTheirWish(string culture, string customer, params string[] wishes)
    {
        await StartAsync();
        await AcceptedAsync([.. EveryWish.Where(p => p.Wish is not null)]);
        var (client, _) = await SignInAsync(UserRole.Owner);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] = $"c={culture}|uic={culture}";
        var id = (await ReadAsync()).Id;

        foreach (var view in new[] { "focus", "window" })
        {
            var mixed = await PanelAsync(view);
            foreach (var (name, wish) in new[] { "Remove", "ReduceQuantity", "CallCustomerAndReplace", "CancelOrder" }.Zip(wishes))
                Assert.Contains($"data-order-unavailable=\"{name}\"> <span class=\"wasla-order-unavailable__label\">{customer}</span> <span>{wish}</span> </p>", mixed, StringComparison.Ordinal);
        }

        await using (var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct))
            await db.OrderItems.ExecuteUpdateAsync(s => s.SetProperty(i => i.UnavailabilityHandling, OrderItemUnavailabilityHandling.Remove), Ct);
        foreach (var view in new[] { "focus", "window" })
            Assert.Matches($"<div class=\"wasla-item-removal\"[^>]*> <p class=\"wasla-order-unavailable\"[^>]*> <span[^>]*>{customer}</span> <span>{wishes[0]}</span> </p> <button [^>]*data-order-remove-items", await PanelAsync(view));

        async Task<string> PanelAsync(string view) =>
            Regex.Replace(WebUtility.HtmlDecode(await (await client.GetAsync($"/orders/{id}/detail-panel?view={view}")).Content.ReadAsStringAsync(Ct)), "\\s+", " ");
    }

    /// <summary>
    /// The first real order with the dialog (2026-12-31, amounts and texts invented): one menu twice, told apart only by its
    /// note and its paid extra. Each line stands with both, the lines add up to the total, and so the new total can be told.
    /// </summary>
    [Fact]
    public async Task OneMenuTwice_IsToldApartByItsNote_AndEachLineCostsWhatItAddsToTheTotal()
    {
        await StartAsync();
        await DispatchAsync(FakeYemeksepetiMiddleware.OrderWithVatInItsPrices(Token,
            new YsProduct("m1", "Deneme Menü", 1, 300m, Extra: 15m, Comment: "Turşu olmasın"),
            new YsProduct("m2", "Deneme Menü", 2, 300m, Extra: 40m, Comment: "Bol soslu <b>lütfen</b>"),
            Ayran));
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing));
        var order = await ReadAsync();
        var (client, _) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);

        Assert.Equal(["Turşu olmasın", "Bol soslu <b>lütfen</b>"], NotesOf(dialog));
        Assert.DoesNotContain("<b>", await RawDialogAsync(client, order.Id), StringComparison.Ordinal);
        // 300 + 15, 2 × (300 + 40) and the Ayran.
        Assert.Equal([("315.00", "315.00"), ("680.00", "340.00"), ("50.00", "50.00")], AmountsOf(dialog));
        Assert.Equal(["₺315,00", "₺680,00", "₺50,00"], PricesOf(dialog));
        Assert.Equal(1045m, order.TotalAmount);
        Assert.Contains("data-total=\"1045.00\"", dialog, StringComparison.Ordinal);
        Assert.Contains("data-removal-new-total", dialog, StringComparison.Ordinal);
    }

    /// <summary>
    /// With the VAT on top of the prices, or a discount, the lines do not reach the total. The price beside a product still has
    /// its paid extra, but nothing is said about what goes and what is left: the platform names the new total.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task WhereTheLinesDoNotReachTheTotal_NoNewTotalIsPromised(int discount)
    {
        await StartAsync();
        await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, discount, Burger, Ayran));
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing));
        var (client, _) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, (await ReadAsync()).Id);

        Assert.Equal(["₺220,00", "₺50,00"], PricesOf(dialog));
        Assert.DoesNotMatch("data-(total|line-price|unit-price)=\"[^\"]", dialog);
        Assert.DoesNotContain("data-removal-new-total", dialog, StringComparison.Ordinal);
    }

    /// <summary>The same menu twice under one id: nothing can go, so there is no box at all and the reason stands first.</summary>
    [Fact]
    public async Task WhereNothingCanBeTicked_ThereAreNoBoxes()
    {
        await StartAsync();
        var menu = new YsProduct("m1", "Deneme Menü", 1, 300m, "CALL_CUSTOMER_AND_REPLACE", Extra: 15m, Comment: "Turşu olmasın");
        var order = await AcceptedAsync(menu, menu with { Extra = 40m, Comment = "Bol soslu" });
        var (client, _) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);

        Assert.Contains("Bu siparişten ürün çıkarılamaz", dialog, StringComparison.Ordinal);
        Assert.Contains(
            "Wasla'dan çıkarılamaz: bu ürün siparişte birden çok satırda, hangisinin çıkacağı Yemeksepeti'ne bildirilemiyor. Yemeksepeti'ne göre müşteri aranmak istiyor.",
            dialog, StringComparison.Ordinal);
        foreach (var pressable in new[] { "type=\"checkbox\"", "<label", "wasla-removal__stays", "data-removal-continue" })
            Assert.DoesNotContain(pressable, dialog, StringComparison.Ordinal);
        Assert.Equal(["Turşu olmasın", "Bol soslu"], NotesOf(dialog));
        Assert.Equal(["₺315,00", "₺340,00"], PricesOf(dialog));
    }

    /// <summary>Where every product goes without a call, and where nothing can go, there is no phone and no tick.</summary>
    [Theory]
    [InlineData("REMOVE")]
    [InlineData("REDUCE_QUANTITY")]
    public async Task WithoutTheNeedOfACall_TheDialogHasNoPhone(string wish)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger with { Wish = wish }, Ayran with { Wish = wish });
        var (client, _) = await SignInAsync(UserRole.Owner);

        var dialog = await DialogAsync(client, order.Id);

        Assert.DoesNotContain("data-removal-call", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("5550000000", dialog, StringComparison.Ordinal);
        Assert.Equal(wish == "REMOVE", dialog.Contains("data-removal-continue", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(OrderStatus.ReadyForPickup)]
    [InlineData(OrderStatus.OnTheWay)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task OnlyAnOrderInPreparation_LetsAProductGo(OrderStatus status)
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, status));
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.Equal((HttpStatusCode.BadRequest, "ordersInvalidStatusForAction"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/orders/{order.Id}/remove-items")).StatusCode);
        Assert.Empty(_middleware.Modifications);
    }

    [Fact]
    public async Task OnlyWhoMayRejectOrders_MayDoIt_AndOnlyInTheirOwnRestaurant()
    {
        await StartAsync();
        var order = await AcceptedAsync(Burger, Ayran);
        var (viewer, viewerToken) = await SignInAsync(UserRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await RemoveAsync(viewer, viewerToken, order, (1, 1))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.SendAsync(HttpMethod.Get, $"/orders/{order.Id}/remove-items", null, Headers(viewerToken))).StatusCode);

        // The repetition sends the same request, so it is closed for a viewer too, also when it would be possible.
        var (owner, ownerToken) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(owner, ownerToken, order, (1, 1));
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Unconfirmed));
        Assert.True((await DetailAsync()).CanSendRemovalAgain);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(viewer, viewerToken, "remove-items/retry")).Status);
        Assert.Single(_middleware.Modifications);
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalState, (OrderItemRemovalState?)null));

        var (stranger, strangerToken) = await SignInAsync(UserRole.Owner, _web.BetaId, TenantSessionWebHost.BetaHost);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await RemoveAsync(stranger, strangerToken, order, (1, 1)));

        Assert.Single(_middleware.Modifications);
        // Nobody without the middleware's signature changes an order either.
        var forged = await SendAsync(HttpMethod.Put, NoticePath(order.Id), Notice(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger), null), "Bearer forged");
        Assert.Equal(HttpStatusCode.Unauthorized, forged);
        Assert.Null((await ReadAsync()).ItemsChangedAt);
    }

    /// <summary>
    /// The other form of real orders: the prices have the VAT in them, so there is no VAT row above the total. A paid extra
    /// counts for each unit of its product in both forms. The updated order decides here too.
    /// </summary>
    [Fact]
    public async Task WithTheVatInThePrices_TheTotalIsTheProductsAndTheirExtras()
    {
        await StartAsync();
        await DispatchAsync(FakeYemeksepetiMiddleware.OrderWithVatInItsPrices(Token, Burger, Ayran));
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing));
        var order = await ReadAsync();
        Assert.Equal(270m, order.TotalAmount);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.OrderWithVatInItsPrices(Token, Burger));

        var changed = await ReadAsync();
        Assert.Equal((220m, 20m, 270m), (changed.TotalAmount, changed.VatAmount, changed.TotalBeforeItemsChanged));
        var detail = await DetailAsync();
        Assert.Equal((null, null, false), (detail.VatRowAmount, detail.DiscountRowAmount, detail.TotalIsUnknown));
    }

    [Fact]
    public async Task WithAutomaticReceipts_AChangedOrderPrintsANewReceipt_WithTheNewTotal()
    {
        await StartAsync();
        await FakeTrendyolGoStore.SetAutomaticReceiptsAsync(_web, _web.AlphaId, on: true, Ct);
        var order = await AcceptedAsync(Burger, Ayran);
        await PrintedReceiptAsync(order.Id);
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, order, (1, 1));
        Assert.Single(await JobsAsync());

        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));
        await NoticeAsync(TakenOut, FakeYemeksepetiMiddleware.Order(Token, Burger));

        var jobs = await JobsAsync();
        Assert.Equal(2, jobs.Count);
        var receipt = Payload(jobs[1]);
        Assert.Equal("Ayran", Assert.Single(receipt.GetProperty("changed").GetProperty("removedItems").EnumerateArray()).GetProperty("productName").GetString());
        Assert.Equal((242m, 22m, 220m), (receipt.GetProperty("totalAmount").GetDecimal(), receipt.GetProperty("vatAmount").GetDecimal(), receipt.GetProperty("subtotal").GetDecimal()));
    }

    // --- Helpers ---

    private async Task<Order> DispatchAsync(string order)
    {
        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Post, $"/webhooks/yemeksepeti/order/{RemoteId}", order));
        return await ReadAsync();
    }

    /// <summary>An order that the restaurant has accepted, without going through the accept.</summary>
    private async Task<Order> AcceptedAsync(params YsProduct[] products)
    {
        await DispatchAsync(FakeYemeksepetiMiddleware.Order(Token, products));
        await SetAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing).SetProperty(o => o.AcceptedAt, DateTime.UtcNow));
        return await ReadAsync();
    }

    private Task WorkerPassAsync() => _middleware.WorkerPassAsync(_web.Services, _web.AlphaId, Ct);

    /// <summary>The Worker's next pass, once a notice is overdue.</summary>
    private async Task LaterAsync()
    {
        var overdue = DateTime.UtcNow - OrderItemRemovals.NoticeWaitsFor;
        await SetAsync(s => s.SetProperty(o => o.ItemRemovalSentAt, o => o.ItemRemovalSentAt > overdue ? overdue : o.ItemRemovalSentAt));
        await WorkerPassAsync();
    }

    private string NoticePath(Guid orderId) => $"/webhooks/yemeksepeti/remoteId/{RemoteId}/remoteOrder/{orderId:D}/posOrderStatus";

    private static string Notice(string status, string? updatedOrder, string? message)
    {
        var notice = new JsonObject { ["status"] = status, ["message"] = message ?? "synthetic" };
        var json = notice.ToJsonString();
        return updatedOrder is null ? json : $"{json[..^1]},\"updatedOrder\":{updatedOrder}}}";
    }

    private async Task<HttpStatusCode> NoticeAsync(string status, string? updatedOrder = null, string? message = null) =>
        await SendAsync(HttpMethod.Put, NoticePath((await ReadAsync()).Id), Notice(status, updatedOrder, message));

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string body, string? authorization = null)
    {
        using var client = new HttpClient { BaseAddress = _api.BaseAddress };
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Host = "api.wasla.test";
        request.Headers.TryAddWithoutValidation("Authorization", authorization ?? MiddlewareToken());
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static string MiddlewareToken()
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var signed = Encode("""{"typ":"JWT","alg":"HS512"}"""u8.ToArray()) + "." + Encode("""{"service":"middleware"}"""u8.ToArray());
        return $"Bearer {signed}.{Encode(HMACSHA512.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.ASCII.GetBytes(signed)))}";
    }

    private static IReadOnlyList<OrderRemovedItem> Removed(Order order) => OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson);

    private static IEnumerable<(string, int)> Lines(Order order) => order.Items.Select(i => (i.ProductName, i.Quantity));

    private async Task<Order> ReadAsync()
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        return await db.Orders.AsNoTracking().Include(o => o.Items.OrderBy(i => i.Sequence)).ThenInclude(i => i.Options).SingleAsync(Ct);
    }

    private async Task<OrderDetailResult> DetailAsync()
    {
        using var scope = _web.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IOrderReadService>().GetByIdAsync(_web.AlphaId, (await ReadAsync()).Id, Ct))!;
    }

    private async Task SetAsync(Expression<Func<SetPropertyCalls<Order>, SetPropertyCalls<Order>>> change)
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        await db.Orders.ExecuteUpdateAsync(change, Ct);
    }

    private async Task<IReadOnlyList<PrintJob>> JobsAsync()
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        return await db.PrintJobs.AsNoTracking().OrderBy(j => j.CreatedAt).ToListAsync(Ct);
    }

    private async Task PrintedReceiptAsync(Guid orderId)
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        var at = DateTime.UtcNow.AddSeconds(-5);
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}", StatusVersion = 3,
            CreatedAt = at, UpdatedAt = at, PrintedAt = at
        });
        await db.SaveChangesAsync(Ct);
    }

    private static JsonElement Payload(PrintJob job) => JsonDocument.Parse(job.PayloadJson).RootElement;

    private async Task<(TenantSessionClient Client, string Token)> SignInAsync(UserRole role, Guid? tenantId = null, string host = TenantSessionWebHost.AlphaHost)
    {
        var user = _web.SeedUser(tenantId ?? _web.AlphaId, $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@test.local", role);
        var client = _web.Client(host);
        _clients.Add(client);
        await client.LoginAsync(user.Email);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] = "c=tr-TR|uic=tr-TR";
        return (client, await client.AntiforgeryTokenAsync("/orders/live-display"));
    }

    private static async Task<string> DialogAsync(TenantSessionClient client, Guid orderId) => WebUtility.HtmlDecode(await RawDialogAsync(client, orderId));

    private static async Task<string> RawDialogAsync(TenantSessionClient client, Guid orderId)
    {
        var response = await client.GetAsync($"/orders/{orderId}/remove-items");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static List<string> NotesOf(string dialog) =>
        Regex.Matches(dialog, "<span class=\"wasla-od-item__note\"[^>]*>(.*?)</span>").Select(m => m.Groups[1].Value).ToList();

    /// <summary>What the script counts with: the whole line, and one of its units.</summary>
    private static List<(string Line, string Unit)> AmountsOf(string dialog) =>
        Regex.Matches(dialog, "data-line-price=\"([^\"]*)\" data-unit-price=\"([^\"]*)\"").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();

    private static List<string> PricesOf(string dialog) =>
        Regex.Matches(dialog, "<span class=\"wasla-removal__price\">(.*?)</span>").Select(m => m.Groups[1].Value).ToList();

    /// <summary>As the dialog sends it: the lines, the units and the fingerprint of the lines it was drawn with.</summary>
    private static Task<(HttpStatusCode Status, string? Message)> RemoveAsync(
        TenantSessionClient client, string token, Order order, params (int Line, int Quantity)[] choices) =>
        RemoveAsync(client, token, order, customerAgreed: false, choices);

    private static async Task<(HttpStatusCode Status, string? Message)> RemoveAsync(
        TenantSessionClient client, string token, Order order, bool customerAgreed, params (int Line, int Quantity)[] choices) =>
        await AnswerAsync(await client.SendAsync(HttpMethod.Post, $"/orders/{order.Id}/remove-items", new FormUrlEncodedContent(
            [
                new("itemsToken", OrderItemRemovals.TokenFor(order.Items.Select(i => (i.ProductName, i.Quantity, i.Options.Select(o => o.Name))))),
                .. customerAgreed ? new KeyValuePair<string, string>[] { new("customerAgreed", "true") } : [],
                .. choices.SelectMany(c => new KeyValuePair<string, string>[] { new("lines", c.Line.ToString()), new("quantities", c.Quantity.ToString()) })
            ]), Headers(token)));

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
