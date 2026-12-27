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
    public async Task AnAcceptedRequest_SendsTheChosenUnits_AndTheOrderChangesOnlyWithTheNextPoll(string packageStatus, OrderStatus status)
    {
        var order = await ImportAsync(packageStatus);
        var (client, token) = await SignInAsync(UserRole.Kitchen);

        // One of three Lahmacun and the only Künefe.
        var answer = await RemoveAsync(client, token, order, (0, 1), (1, 1));

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), answer);
        Assert.Equal([$$"""{"packageId":"{{Package}}","itemIdList":["{{Package}}-u3","{{Package}}-u4"],"reasonId":621}"""], _store.CancelRequests);
        var asked = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.Accepted, asked.ItemRemovalState);
        Assert.Equal([("Lahmacun", 3), ("Künefe", 1), ("Ayran", 2)], Lines(asked));
        Assert.Equal(460m, asked.TotalAmount);
        Assert.Null(asked.ItemsChangedAt);
        Assert.True(asked.ChangeVersion > order.ChangeVersion);

        await _store.PollAsync(_host, _host.AlphaId, Ct);

        var changed = await ReadAsync();
        Assert.Equal(order.Id, changed.Id);
        Assert.Equal(status, changed.InternalStatus);
        Assert.Equal([("Lahmacun", 2), ("Ayran", 2)], Lines(changed));
        Assert.Equal(250m, changed.TotalAmount);
        Assert.Equal(460m, changed.TotalBeforeItemsChanged);
        Assert.NotNull(changed.ItemsChangedAt);
        Assert.Null(changed.ItemRemovalState);
        Assert.Null(changed.ItemRemovalRequestJson);
        Assert.Equal(
            [new OrderRemovedItem("Lahmacun", 1, 90m, 0, false), new OrderRemovedItem("Künefe", 1, 120m, 1, true)],
            OrderItemRemovals.Read<OrderRemovedItem>(changed.RemovedItemsJson));

        // The same package again is no change.
        await _store.PollAsync(_host, _host.AlphaId, Ct);
        Assert.Equal(changed.ChangeVersion, (await ReadAsync()).ChangeVersion);
    }

    [Fact]
    public async Task ASecondRequest_CountsTheLinesThatAreLeft()
    {
        await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        await RemoveAsync(client, token, await ReadAsync(), (0, 1), (1, 1));
        await _store.PollAsync(_host, _host.AlphaId, Ct);

        // Ayran is the second line now; its units are the package's fifth and sixth.
        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, await ReadAsync(), (1, 2)));
        await _store.PollAsync(_host, _host.AlphaId, Ct);

        Assert.Equal([$"{Package}-u1", $"{Package}-u2"], _store.UnitsLeft(Package));
        var order = await ReadAsync();
        Assert.Equal([("Lahmacun", 2)], Lines(order));
        Assert.Equal(460m, order.TotalBeforeItemsChanged);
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

        _store.Answer = CancelAnswer.Accept;
        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, refused, (1, 1)));
    }

    [Fact]
    public async Task ALostAnswer_IsNeverSentAgain_AndTheNextPollSettlesIt()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.Answer = CancelAnswer.AcceptButLoseTheAnswer;

        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await RemoveAsync(client, token, order, (1, 1)));
        var unknown = await ReadAsync();
        Assert.Equal(OrderItemRemovalState.Unconfirmed, unknown.ItemRemovalState);
        Assert.False((await DetailAsync()).CanRemoveItems);

        // Asking again for the same or for another product reaches nobody.
        Assert.Equal((HttpStatusCode.BadRequest, "ordersItemsUnconfirmed"), await RemoveAsync(client, token, unknown, (2, 1)));
        Assert.Single(_store.CancelRequests);

        await _store.PollAsync(_host, _host.AlphaId, Ct);
        var settled = await ReadAsync();
        Assert.Null(settled.ItemRemovalState);
        Assert.Equal([("Lahmacun", 3), ("Ayran", 2)], Lines(settled));
        Assert.True((await DetailAsync()).CanRemoveItems);
    }

    /// <summary>A poll that was read before the platform changed the package leaves the open request alone.</summary>
    [Fact]
    public async Task APollDuringTheCall_WithTheOldPackage_ChangesNothing()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        OrderItemRemovalState? during = null;
        _store.DuringCancel = async () =>
        {
            await _store.PollAsync(_host, _host.AlphaId, Ct);
            during = (await ReadAsync()).ItemRemovalState;
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        Assert.Equal(OrderItemRemovalState.Calling, during);
        Assert.Equal(OrderItemRemovalState.Accepted, (await ReadAsync()).ItemRemovalState);
    }

    /// <summary>A poll that already shows the change ends the request before its own answer is written, and that stands.</summary>
    [Fact]
    public async Task APollDuringTheCall_WithTheChangedPackage_IsNotUndoneByTheAnswer()
    {
        var order = await ImportAsync("Picking");
        var (client, token) = await SignInAsync(UserRole.Owner);
        _store.DuringCancel = async () =>
        {
            _store.CancelOnThePanel(Package, $"{Package}-u4");
            await _store.PollAsync(_host, _host.AlphaId, Ct);
        };

        Assert.Equal((HttpStatusCode.OK, "ordersItemsRemoved"), await RemoveAsync(client, token, order, (1, 1)));

        var after = await ReadAsync();
        Assert.Null(after.ItemRemovalState);
        Assert.Equal([("Lahmacun", 3), ("Ayran", 2)], Lines(after));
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
        await _store.PollAsync(_host, _host.AlphaId, Ct);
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

    /// <summary>Yemeksepeti documents such a call, but has not said that it is open to Wasla: no button and no request.</summary>
    [Fact]
    public async Task AYemeksepetiOrder_DoesNotOfferIt()
    {
        var order = await ImportAsync("Picking");
        await SetAsync(s => s.SetProperty(o => o.Platform, FoodPlatform.Yemeksepeti));
        var (client, token) = await SignInAsync(UserRole.Owner);

        Assert.False((await DetailAsync()).CanRemoveItems);
        Assert.Equal((HttpStatusCode.BadRequest, "ordersActionFailed"), await RemoveAsync(client, token, order, (1, 1)));
        Assert.Empty(_store.CancelRequests);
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
        Assert.Single(await JobsAsync());
        await _store.PollAsync(_host, _host.AlphaId, Ct);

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
        await _store.PollAsync(_host, _host.AlphaId, Ct);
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
        await _store.PollAsync(_host, _host.AlphaId, Ct);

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
        await _store.PollAsync(_host, _host.AlphaId, Ct);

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
        await _store.PollAsync(_host, _host.AlphaId, Ct);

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
        await _store.PollAsync(_host, _host.AlphaId, Ct);
        Assert.Single(await JobsAsync());
        Assert.True((await ReadAsync()).ChangedReceiptDue);
        Assert.False(await OutdatedAsync(client));

        await MarkAsync(old, PrintJobStatus.Printed);
        await _store.PollAsync(_host, _host.AlphaId, Ct);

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
        await _store.PollAsync(_host, _host.AlphaId, Ct);

        Assert.Equal(OrderItemChangeKind.Changed, (await DetailAsync()).ItemChange!.Kind);
        Assert.Equal(2, (await JobsAsync()).Count);
    }

    /// <summary>An order stored before Wasla kept the cancelled units gets the list once, without being called changed.</summary>
    [Fact]
    public async Task AnOrderFirstSeenWithCancelledUnits_HasNotChanged()
    {
        _store.Add(Package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        _store.CancelOnThePanel(Package, $"{Package}-u4");
        await _store.PollAsync(_host, _host.AlphaId, Ct);
        var stored = await ReadAsync();
        Assert.NotNull(stored.RemovedItemsJson);
        Assert.Null(stored.ItemsChangedAt);

        await SetAsync(s => s.SetProperty(o => o.RemovedItemsJson, (string?)null));
        await _store.PollAsync(_host, _host.AlphaId, Ct);

        var again = await ReadAsync();
        Assert.Equal(stored.RemovedItemsJson, again.RemovedItemsJson);
        Assert.Null(again.ItemsChangedAt);
        Assert.Null((await DetailAsync()).ItemChange);
    }

    private async Task<Order> ImportAsync(string packageStatus)
    {
        _store.Add(Package, packageStatus, ("Lahmacun", 3, 90m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        await _store.PollAsync(_host, _host.AlphaId, Ct);
        return await ReadAsync();
    }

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
        TenantSessionClient client, string token, Order order, params (int Line, int Quantity)[] choices)
    {
        var response = await client.SendAsync(
            HttpMethod.Post, $"/orders/{order.Id}/remove-items", new FormUrlEncodedContent(Form(order, choices)), Headers(token));
        var isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        return (response.StatusCode, isJson ? (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString() : null);
    }

    private static KeyValuePair<string, string>[] Headers(string token) =>
        [new("RequestVerificationToken", token), new("X-Requested-With", "XMLHttpRequest")];
}
