using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.Refunds;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit.FakePlatform;

namespace Wasla.UnitTests.Refunds;

/// <summary>WAS-379: what the screens get about refund requests.</summary>
public sealed class OrderRefundReaderTests : IDisposable
{
    private readonly OrderRefundTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    [Fact]
    public async Task ANotice_NamesTheOrder_AndGoesWhenTheTimeIsUp()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        var opened = _kit.Now.AddMinutes(-10);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request());
        await _kit.RunAsync(tenant);

        var notice = Assert.Single((await _kit.Reader().GetWaitingAsync(tenant, Ct))!);
        Assert.Equal((order, "100", 120m, FoodPlatform.TrendyolYemek), (notice.OrderId, notice.OrderCode, notice.Amount, notice.Platform));
        Assert.Equal((opened.AddHours(4), opened.AddHours(3), DateTimeKind.Utc), (notice.AnswerByUtc, notice.RemindAtUtc, notice.AnswerByUtc.Kind));

        _kit.Clock.Now = new DateTimeOffset(opened.AddHours(4), TimeSpan.Zero);
        Assert.Empty((await _kit.Reader().GetWaitingAsync(tenant, Ct))!);
        Assert.Equal(OrderRefundState.TimeIsUp, (await _kit.Reader().GetStatesAsync(tenant, [order], Ct))![order]);
    }

    /// <summary>An order Wasla does not have is named by the platform's number, and there is nothing to open.</summary>
    [Fact]
    public async Task ANoticeWithoutAnOrder_HasThePlatformsNumber()
    {
        var tenant = await _kit.AddTenantAsync();
        _kit.Platform.Answer = (_, _) => Of(_kit.Request());
        await _kit.RunAsync(tenant);

        var notice = Assert.Single((await _kit.Reader().GetWaitingAsync(tenant, Ct))!);

        Assert.Equal((null, "98765001"), (notice.OrderId, notice.OrderCode));
    }

    [Fact]
    public async Task TheLeastTimeComesFirst_AndTheMostPressingStateSpeaksForAnOrder()
    {
        var tenant = await _kit.AddTenantAsync();
        var first = await _kit.AddOrderAsync(tenant);
        var second = await _kit.AddOrderAsync(tenant, "package-2", "98765002");
        var without = await _kit.AddOrderAsync(tenant, "package-3", "98765003");
        _kit.Platform.Answer = (_, _) => Of(
            _kit.Request("later"),
            _kit.Request("decided", items: [Piece(state: PlatformRefundItemState.Rejected)]),
            _kit.Request("sooner", "package-2", "98765002") with { OpenedAtUtc = _kit.Now.AddHours(-3) });
        await _kit.RunAsync(tenant);

        Assert.Equal([second, first], (await _kit.Reader().GetWaitingAsync(tenant, Ct))!.Select(n => n.OrderId!.Value));
        var states = (await _kit.Reader().GetStatesAsync(tenant, [first, second, without], Ct))!;
        Assert.Equal((OrderRefundState.Waiting, OrderRefundState.Waiting, false), (states[first], states[second], states.ContainsKey(without)));
        Assert.Equal([OrderRefundState.Waiting, OrderRefundState.Rejected], (await _kit.Reader().GetForOrderAsync(tenant, first, Ct))!.Select(r => r.State));
    }

    [Fact]
    public async Task TheOrdersRequest_HasItsProducts_AndHowManyWereOrdered()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request(items: [Piece("piece-1", line: "1"), Piece("piece-2", line: "2") with { Amount = 35m }, Piece("piece-3", line: "77")]) with { TotalAmount = null });
        await _kit.RunAsync(tenant);

        var request = Assert.Single((await _kit.Reader().GetForOrderAsync(tenant, order, Ct))!);

        Assert.Equal([("Künefe", 1), ("Ayran", 2), (null, (int?)null)], request.Items.Select(i => (i.ProductName, i.OrderedQuantity)));
        Assert.Equal((275m, false), (request.Amount, request.ProductIsSentAgain));
        Assert.Equal(["https://photos.example.invalid/1.jpeg"], request.Items[0].CustomerPhotos);
    }

    /// <summary>No money goes back, so no notice names an amount.</summary>
    [Fact]
    public async Task AProductThatIsSentAgain_HasNoAmountInItsNotice()
    {
        var tenant = await _kit.AddTenantAsync();
        await _kit.AddOrderAsync(tenant);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request() with { Settlement = PlatformRefundSettlement.ProductSentAgain });
        await _kit.RunAsync(tenant);

        Assert.Null(Assert.Single((await _kit.Reader().GetWaitingAsync(tenant, Ct))!).Amount);
    }

    /// <summary>A database without the new tables, or any other fault: the screens go on without refund requests.</summary>
    [Fact]
    public async Task AFailedRead_IsNull_NeverAnError()
    {
        var tenant = await _kit.AddTenantAsync();
        var order = await _kit.AddOrderAsync(tenant);
        await using (var db = await _kit.Databases.CreateAsync(tenant, Ct))
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database, "DROP TABLE OrderRefundItems; DROP TABLE OrderRefundRequests;", Ct);

        Assert.Null(await _kit.Reader().GetWaitingAsync(tenant, Ct));
        Assert.Null(await _kit.Reader().GetStatesAsync(tenant, [order], Ct));
        Assert.Null(await _kit.Reader().GetForOrderAsync(tenant, order, Ct));
    }

    [Fact]
    public async Task EachRestaurant_SeesOnlyItsOwn()
    {
        var first = await _kit.AddTenantAsync("first");
        var second = await _kit.AddTenantAsync("second");
        var order = await _kit.AddOrderAsync(first);
        _kit.Platform.Answer = (_, _) => Of(_kit.Request());
        await _kit.RunAsync(first);

        Assert.Empty((await _kit.Reader().GetWaitingAsync(second, Ct))!);
        Assert.Empty((await _kit.Reader().GetForOrderAsync(second, order, Ct))!);
    }
}
