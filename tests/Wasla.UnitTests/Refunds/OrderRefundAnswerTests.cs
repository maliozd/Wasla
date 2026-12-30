using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit.FakePlatform;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// WAS-379: answering a refund request, against a scripted platform that behaves as Trendyol GO's Stage did on 2026-12-29. SQLite
/// has no application lock; two people at once are in <see cref="OrderRefundSqlServerTests"/>.
/// </summary>
public sealed class OrderRefundAnswerTests : IDisposable
{
    private readonly OrderRefundTestKit _kit = new();
    private Guid _tenant;
    private Guid _order;

    public void Dispose() => _kit.Dispose();

    /// <summary>The rejection first, a read, the rest, a read. The platform's list has another order each time.</summary>
    [Fact]
    public async Task TheRejectionGoesFirst_AndTheRestIsAcceptedAfterARead()
    {
        var request = await WaitingAsync();

        var outcome = await AnswerAsync(request, Accept(request, "piece-1"), Reject(request, "piece-2", 5003), Accept(request, "piece-3"));

        Assert.Equal(OrderRefundAnswerOutcome.Done, outcome);
        Assert.Equal(["read", "reject 5003 piece-2: İki kişi kontrol etti.", "read", "accept piece-1,piece-3", "read"], _kit.Platform.Log);
        var stored = await StoredAsync();
        Assert.Equal(
            [("piece-1", OrderRefundItemState.Accepted, OrderRefundAnswer.Accept, null), ("piece-2", OrderRefundItemState.Rejected, OrderRefundAnswer.Reject, 5003), ("piece-3", OrderRefundItemState.Accepted, OrderRefundAnswer.Accept, null)],
            stored.Items.Select(i => (i.ExternalItemId, i.State, i.Answer!.Value, i.AnswerReasonCode)));
        Assert.All(stored.Items, i => Assert.Equal((OrderRefundAnswerState.Given, Cashier, _kit.Now), (i.AnswerState, i.AnsweredByUserId, i.AnswerSentAt)));
    }

    /// <summary>Without an order number it is found by its time; the list of waiting requests loses it once it is answered.</summary>
    [Fact]
    public async Task ARequestWithoutAnOrderNumber_IsReadBackToo()
    {
        var request = await WaitingAsync(r => r with { OrderNumber = null });

        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, AcceptAll(request)));
    }

    /// <summary>One call takes one reason.</summary>
    [Fact]
    public async Task EachReason_IsACallOfItsOwn()
    {
        var request = await WaitingAsync();

        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, Reject(request, "piece-1", 5005), Reject(request, "piece-2", 5000), Reject(request, "piece-3", 5005)));

        Assert.Equal(["read", "reject 5000 piece-2: İki kişi kontrol etti.", "read", "reject 5005 piece-1,piece-3: İki kişi kontrol etti.", "read"], _kit.Platform.Log);
    }

    /// <summary>A stopped process leaves "unclear" and who sent it, never an answer nobody knows of.</summary>
    [Fact]
    public async Task WhatIsSent_IsStoredBeforeItLeaves()
    {
        var request = await WaitingAsync();
        OrderRefundItem? before = null;
        _kit.Platform.OnAnswer = call =>
        {
            before = StoredAsync().GetAwaiter().GetResult().Items.Single(i => i.ExternalItemId == "piece-1");
            _kit.Platform.Apply(call);
            return PlatformCallResult.Success(200);
        };

        await AnswerAsync(request, AcceptAll(request));

        Assert.Equal((OrderRefundAnswer.Accept, OrderRefundAnswerState.Unclear, Cashier), (before!.Answer, before.AnswerState, before.AnsweredByUserId));
    }

    /// <summary>A refused rejection stops the rest: no money is given away while something is odd.</summary>
    [Theory]
    [InlineData(PlatformCallOutcome.Rejected, 400)]
    [InlineData(PlatformCallOutcome.AuthFailed, 401)]
    [InlineData(PlatformCallOutcome.Throttled, 429)]
    public async Task ARefusedRejection_StopsTheRest_AndCanBeAnsweredAgain(PlatformCallOutcome refusal, int status)
    {
        var request = await WaitingAsync();
        var works = _kit.Platform.OnAnswer;
        _kit.Platform.OnAnswer = _ => PlatformCallResult.Failed(refusal, PlatformCallFailure.Status, status);

        Assert.Equal(OrderRefundAnswerOutcome.Refused, await AnswerAsync(request, Reject(request, "piece-2", 5003), Accept(request, "piece-1"), Accept(request, "piece-3")));
        Assert.DoesNotContain(_kit.Platform.Log, line => line.StartsWith("accept", StringComparison.Ordinal));
        Assert.Equal([null, OrderRefundAnswerState.NotGiven, null], (await StoredAsync()).Items.Select(i => i.AnswerState));
        Assert.True((await ShownAsync()).CanBeAnswered);

        _kit.Platform.OnAnswer = works;
        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, AcceptAll(request)));
    }

    /// <summary>If one call closed the whole request, nothing more is sent, and only what was answered is on record.</summary>
    [Fact]
    public async Task ARejectionThatClosesEverything_LeadsToNoAcceptance()
    {
        var request = await WaitingAsync();
        _kit.Platform.OnAnswer = _ =>
        {
            _kit.Platform.Decide(["piece-1", "piece-2", "piece-3"], PlatformRefundItemState.Rejected);
            return PlatformCallResult.Success(200);
        };

        Assert.Equal(OrderRefundAnswerOutcome.Partly, await AnswerAsync(request, Reject(request, "piece-2", 5003), Accept(request, "piece-1"), Accept(request, "piece-3")));

        Assert.DoesNotContain(_kit.Platform.Log, line => line.StartsWith("accept", StringComparison.Ordinal));
        Assert.Equal([null, OrderRefundAnswerState.Given, null], (await StoredAsync()).Items.Select(i => i.AnswerState));
    }

    /// <summary>The call got no answer but took effect: the read says so, and nothing is sent twice.</summary>
    [Fact]
    public async Task ALostResult_IsSettledByReading()
    {
        var request = await WaitingAsync();
        _kit.Platform.OnAnswer = call =>
        {
            _kit.Platform.Apply(call);
            return PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);
        };

        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, AcceptAll(request)));
        Assert.Single(_kit.Platform.Log, line => line.StartsWith("accept", StringComparison.Ordinal));
    }

    /// <summary>
    /// Nobody knows whether the answer arrived: it is not repeated, a second press sends nothing, and an early read of the
    /// Worker gives nothing up. A later one shows that the request is still open, and then it can be answered again.
    /// </summary>
    [Fact]
    public async Task AnAnswerWithoutAResult_IsNeverRepeated_UntilALaterReadGivesItBack()
    {
        var request = await WaitingAsync();
        var works = _kit.Platform.OnAnswer;
        _kit.Platform.OnAnswer = _ => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);

        Assert.Equal(OrderRefundAnswerOutcome.Unclear, await AnswerAsync(request, AcceptAll(request)));
        Assert.Equal((OrderRefundState.AnswerUnclear, false), await StateAsync());
        Assert.Equal(OrderRefundAnswerOutcome.Unclear, await AnswerAsync(request, AcceptAll(request)));
        _kit.Clock.Now += OrderRefundRules.AnswerSettlesAfter - TimeSpan.FromSeconds(1);
        await _kit.RunAsync(_tenant);
        Assert.Equal((OrderRefundState.AnswerUnclear, false), await StateAsync());
        Assert.Single(_kit.Platform.Log, line => line.StartsWith("accept", StringComparison.Ordinal));

        _kit.Clock.Now += TimeSpan.FromSeconds(1);
        await _kit.RunAsync(_tenant);
        Assert.Equal((OrderRefundState.Waiting, true), await StateAsync());
        _kit.Platform.OnAnswer = works;
        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, AcceptAll(request)));

        async Task<(OrderRefundState, bool)> StateAsync() => await ShownAsync() is var shown ? (shown.State, shown.CanBeAnswered) : default;
    }

    /// <summary>The rejection arrived and the acceptance has no result: both are shown as they are.</summary>
    [Fact]
    public async Task APartOfTheAnswer_IsShownAsItIs()
    {
        var request = await WaitingAsync();
        _kit.Platform.OnAnswer = call =>
        {
            if (call.ReasonId is null)
                return PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.ConnectionFailed);
            _kit.Platform.Apply(call);
            return PlatformCallResult.Success(200);
        };

        Assert.Equal(OrderRefundAnswerOutcome.Unclear, await AnswerAsync(request, Reject(request, "piece-2", 5003), Accept(request, "piece-1"), Accept(request, "piece-3")));

        Assert.Equal(
            [(OrderRefundItemState.WaitingForRestaurant, OrderRefundAnswerState.Unclear), (OrderRefundItemState.Rejected, OrderRefundAnswerState.Given), (OrderRefundItemState.WaitingForRestaurant, OrderRefundAnswerState.Unclear)],
            (await StoredAsync()).Items.Select(i => (i.State, i.AnswerState!.Value)));
    }

    /// <summary>Answered in the panel, or rejected by the platform itself: nothing is sent and Wasla claims nothing.</summary>
    [Fact]
    public async Task ARequestAnsweredElsewhere_GetsNoAnswer_AndNoRecord()
    {
        var request = await WaitingAsync();
        _kit.Platform.Decide(["piece-1", "piece-2", "piece-3"], PlatformRefundItemState.Rejected);

        Assert.Equal(OrderRefundAnswerOutcome.AlreadyAnswered, await AnswerAsync(request, AcceptAll(request)));

        Assert.Equal(["read"], _kit.Platform.Log);
        Assert.All((await StoredAsync()).Items, i => Assert.Equal((OrderRefundItemState.Rejected, null, null), (i.State, i.Answer, i.AnsweredByUserId)));
    }

    /// <summary>What the person saw is not what would be answered: another amount, a product decided since, or one left out.</summary>
    [Fact]
    public async Task AChangedRequest_GetsNoAnswer()
    {
        var request = await WaitingAsync();

        Assert.Equal(OrderRefundAnswerOutcome.Changed, await AnswerAsync(request, 154m, AcceptAll(request)));
        Assert.Equal(OrderRefundAnswerOutcome.Changed, await AnswerAsync(request, null, AcceptAll(request)));
        Assert.Equal(OrderRefundAnswerOutcome.Changed, await AnswerAsync(request, Accept(request, "piece-1"), Accept(request, "piece-2")));
        _kit.Platform.Decide(["piece-3"], PlatformRefundItemState.Rejected);
        Assert.Equal(OrderRefundAnswerOutcome.Changed, await AnswerAsync(request, AcceptAll(request)));

        Assert.All(_kit.Platform.Log, line => Assert.Equal("read", line));
    }

    [Fact]
    public async Task AfterTheTime_NothingIsReadOrSent()
    {
        var request = await WaitingAsync();
        _kit.Clock.Now = new DateTimeOffset(request.OpenedAt.AddHours(4), TimeSpan.Zero);

        Assert.Equal(OrderRefundAnswerOutcome.TimeIsUp, await AnswerAsync(request, AcceptAll(request)));

        Assert.Empty(_kit.Platform.Log);
    }

    /// <summary>The time ends while the platform is being read.</summary>
    [Fact]
    public async Task ATimeThatEndsDuringTheRead_StopsTheAnswer()
    {
        var request = await WaitingAsync();
        var read = _kit.Platform.Answer;
        _kit.Clock.Now = new DateTimeOffset(request.OpenedAt.AddHours(4).AddSeconds(-5), TimeSpan.Zero);
        _kit.Platform.Answer = (connection, query) =>
        {
            _kit.Clock.Now += TimeSpan.FromSeconds(10);
            return read(connection, query);
        };

        Assert.Equal(OrderRefundAnswerOutcome.TimeIsUp, await AnswerAsync(request, AcceptAll(request)));
        Assert.Equal(["read"], _kit.Platform.Log);
    }

    /// <summary>Without a fresh look nothing is sent: a failed read, a request that is not listed, or one of another store.</summary>
    [Fact]
    public async Task ARequestThatCannotBeRead_GetsNoAnswer()
    {
        var request = await WaitingAsync();
        foreach (var answer in new[]
                 {
                     PlatformCallResult<PlatformRefundRequests>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout),
                     Of(),
                     Of(_kit.Request("request-1", store: "900009", items: Pieces()))
                 })
        {
            _kit.Platform.Answer = (_, _) => answer;
            Assert.Equal(OrderRefundAnswerOutcome.NotReached, await AnswerAsync(request, AcceptAll(request)));
        }

        Assert.All(_kit.Platform.Log, line => Assert.Equal("read", line));
    }

    /// <summary>A store that moved to Uber Eats: the platform's plain 404 ends the answers for the request.</summary>
    [Fact]
    public async Task AMovedStore_IsOfferedNoAnswerAgain()
    {
        var request = await WaitingAsync();
        _kit.Platform.OnAnswer = _ => PlatformCallResult.Failed(PlatformCallOutcome.NotSupported, PlatformCallFailure.Status, 404);

        Assert.Equal(OrderRefundAnswerOutcome.StoreMoved, await AnswerAsync(request, AcceptAll(request)));
        Assert.False((await ShownAsync()).CanBeAnswered);
        Assert.Equal(OrderRefundAnswerOutcome.StoreMoved, await AnswerAsync(request, AcceptAll(request)));

        Assert.Single(_kit.Platform.Log, line => line.StartsWith("accept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhileItIsOff_OrTheTenantIsNotServed_OrTheConnectionIsPaused_NothingIsAsked()
    {
        var request = await WaitingAsync();
        var command = Command(request, 275m, AcceptAll(request));

        Assert.Equal(OrderRefundAnswerOutcome.NotOffered, await _kit.Answers(enabled: false).AnswerAsync(_tenant, command, Ct));
        Assert.Equal(OrderRefundAnswerOutcome.NotOffered, await _kit.Answers(isOrdersTenant: false).AnswerAsync(_tenant, command, Ct));
        Assert.Equal(OrderRefundAnswerOutcome.NotOffered, await _kit.Answers().AnswerAsync(_tenant, command with { OrderId = Guid.NewGuid() }, Ct));
        Assert.Equal(OrderRefundAnswerOutcome.NotOffered, await _kit.Answers().AnswerAsync(await _kit.AddTenantAsync("second"), command, Ct));
        Assert.False(Assert.Single((await _kit.Reader(enabled: false).GetForOrderAsync(_tenant, _order, Ct))!).CanBeAnswered);
        await using (var db = await _kit.Databases.CreateAsync(_tenant, Ct))
            await db.PlatformConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false), Ct);
        Assert.Equal(OrderRefundAnswerOutcome.NotOffered, await _kit.Answers().AnswerAsync(_tenant, command, Ct));
        Assert.False((await ShownAsync()).CanBeAnswered);

        Assert.Empty(_kit.Platform.Log);
    }

    [Fact]
    public async Task AnAnswerThatIsNotWhole_IsRefusedBeforeAnythingIsAsked()
    {
        var request = await WaitingAsync();
        var piece = request.Items[0].Id;
        foreach (var items in new OrderRefundItemAnswer[][]
                 {
                     [],
                     [new(piece, OrderRefundAnswer.Reject)],
                     [new(piece, OrderRefundAnswer.Reject, 4005)],
                     [new(piece, OrderRefundAnswer.Accept, 5003)],
                     [new(piece, OrderRefundAnswer.Accept), new(piece, OrderRefundAnswer.Reject, 5003)],
                     [new(piece, (OrderRefundAnswer)9)]
                 })
        {
            Assert.Equal(OrderRefundAnswerOutcome.Invalid, await AnswerAsync(request, items));
        }
        Assert.Equal(OrderRefundAnswerOutcome.Invalid, await _kit.Answers().AnswerAsync(_tenant, Command(request, 275m, AcceptAll(request)) with { Note = new string('n', 501) }, Ct));

        Assert.Empty(_kit.Platform.Log);
    }

    /// <summary>No money goes back, so none was shown.</summary>
    [Fact]
    public async Task AProductThatIsSentAgain_IsAcceptedWithoutAnAmount()
    {
        var request = await WaitingAsync(r => r with { Settlement = PlatformRefundSettlement.ProductSentAgain });

        Assert.Equal(OrderRefundAnswerOutcome.Changed, await AnswerAsync(request, 275m, AcceptAll(request)));
        Assert.Equal(OrderRefundAnswerOutcome.Done, await AnswerAsync(request, null, AcceptAll(request)));
    }

    /// <summary>A round of the Worker that began before the answer ends after it: it must not bring the buttons back.</summary>
    [Fact]
    public async Task AnOlderRead_TakesNoAnswerBack()
    {
        var request = await WaitingAsync();
        var before = _kit.Platform.Answer(null!, PlatformRefundQuery.Waiting);
        await AnswerAsync(request, AcceptAll(request));

        _kit.Platform.Answer = (_, _) => before;
        await _kit.RunAsync(_tenant);
        Assert.All((await StoredAsync()).Items, i => Assert.Equal((OrderRefundItemState.Accepted, OrderRefundAnswerState.Given), (i.State, i.AnswerState)));

        // The platform's word wins in the end, also when it opens the request again.
        _kit.Clock.Now += OrderRefundRules.AnswerSettlesAfter;
        await _kit.RunAsync(_tenant);
        Assert.Equal((OrderRefundState.Waiting, true), await ShownAsync() is var shown ? (shown.State, shown.CanBeAnswered) : default);
    }

    /// <summary>The rejection got lost and the platform rejected by itself after the time: Wasla does not say that it was the restaurant.</summary>
    [Fact]
    public async Task ALostRejection_IsNotClaimed_WhenThePlatformDecidedAfterTheTime()
    {
        var request = await WaitingAsync();
        _kit.Platform.OnAnswer = _ => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);
        await AnswerAsync(request, [.. request.Items.Select(i => new OrderRefundItemAnswer(i.Id, OrderRefundAnswer.Reject, 5003))]);

        _kit.Clock.Now = new DateTimeOffset(request.OpenedAt.AddHours(4).AddMinutes(1), TimeSpan.Zero);
        _kit.Platform.Decide(["piece-1", "piece-2", "piece-3"], PlatformRefundItemState.Rejected);
        await _kit.RunAsync(_tenant);

        var shown = await ShownAsync();
        Assert.Equal(OrderRefundState.Rejected, shown.State);
        Assert.All(shown.Items, i => Assert.NotEqual(OrderRefundAnswerState.Given, i.Answer!.State));
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static PlatformRefundItem[] Pieces() => [Piece("piece-1", line: "1"), Piece("piece-2", line: "2") with { Amount = 35m }, Piece("piece-3", line: "3") with { Amount = 120m }];

    /// <summary>A restaurant with a waiting request for three products (120, 35 and 120), as the Worker stored it.</summary>
    private async Task<OrderRefundRequest> WaitingAsync(Func<PlatformRefundRequest, PlatformRefundRequest>? change = null)
    {
        _tenant = await _kit.AddTenantAsync();
        _order = await _kit.AddOrderAsync(_tenant);
        var request = _kit.Request(items: Pieces());
        _kit.Platform.Hold(change?.Invoke(request) ?? request, () => _kit.Now);
        await _kit.RunAsync(_tenant);
        _kit.Platform.Forget();
        return await StoredAsync();
    }

    private static OrderRefundItemAnswer Accept(OrderRefundRequest request, string piece) => new(request.Items.Single(i => i.ExternalItemId == piece).Id, OrderRefundAnswer.Accept);

    private static OrderRefundItemAnswer Reject(OrderRefundRequest request, string piece, int reason) => new(request.Items.Single(i => i.ExternalItemId == piece).Id, OrderRefundAnswer.Reject, reason);

    private static OrderRefundItemAnswer[] AcceptAll(OrderRefundRequest request) => [.. request.Items.Select(i => new OrderRefundItemAnswer(i.Id, OrderRefundAnswer.Accept))];

    /// <summary>With the amount the screen would show.</summary>
    private Task<OrderRefundAnswerOutcome> AnswerAsync(OrderRefundRequest request, params OrderRefundItemAnswer[] items) =>
        AnswerAsync(request, OrderRefundRules.AmountOf(items.Where(i => i.Answer == OrderRefundAnswer.Accept).Select(i => request.Items.Single(p => p.Id == i.ItemId).Amount)), items);

    private Task<OrderRefundAnswerOutcome> AnswerAsync(OrderRefundRequest request, decimal? amount, params OrderRefundItemAnswer[] items) =>
        _kit.Answers().AnswerAsync(_tenant, Command(request, amount, items), Ct);

    private OrderRefundAnswerCommand Command(OrderRefundRequest request, decimal? amount, IReadOnlyList<OrderRefundItemAnswer> items) =>
        new(_order, request.Id, items, "İki kişi kontrol etti.", amount, Cashier);

    private async Task<OrderRefundRequest> StoredAsync() => Assert.Single(await _kit.StoredAsync(_tenant));

    private async Task<OrderRefundRequestResult> ShownAsync() => Assert.Single((await _kit.Reader().GetForOrderAsync(_tenant, _order, Ct))!);
}
