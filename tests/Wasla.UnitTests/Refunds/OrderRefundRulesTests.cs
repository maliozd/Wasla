using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using static Wasla.Domain.Enums.OrderRefundItemState;

namespace Wasla.UnitTests.Refunds;

/// <summary>WAS-379: until when a refund request can be answered, and what its products say together.</summary>
public sealed class OrderRefundRulesTests
{
    private static readonly DateTime Opened = new(2026, 12, 28, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Due = Opened.AddHours(4);

    [Fact]
    public void TheRestaurantHasFourHours_FromTheOpening()
    {
        Assert.Equal(Due, OrderRefundRules.AnswerBy(FoodPlatform.TrendyolYemek, Opened, Opened.AddMinutes(4)));
        Assert.Null(OrderRefundRules.AnswerBy(FoodPlatform.Yemeksepeti, Opened, Opened));
    }

    /// <summary>A platform time that lies in the future (another clock or time zone) never promises more than four hours.</summary>
    [Fact]
    public void AnOpeningAfterTheFirstRead_CountsFromTheFirstRead() =>
        Assert.Equal(Due, OrderRefundRules.AnswerBy(FoodPlatform.TrendyolYemek, Opened.AddHours(3), Opened));

    [Theory]
    [InlineData(OrderRefundState.Waiting, WaitingForRestaurant)]
    [InlineData(OrderRefundState.Waiting, Accepted, WaitingForRestaurant)]
    [InlineData(OrderRefundState.Waiting, UnderReview, WaitingForRestaurant)]
    [InlineData(OrderRefundState.UnderReview, UnderReview, Accepted)]
    [InlineData(OrderRefundState.UnderReview, UnderReview, Unknown)]
    [InlineData(OrderRefundState.NotDecided, Unknown, Accepted)]
    [InlineData(OrderRefundState.NotDecided)]
    [InlineData(OrderRefundState.Accepted, Accepted, Accepted)]
    [InlineData(OrderRefundState.Rejected, Rejected)]
    [InlineData(OrderRefundState.PartlyAccepted, Accepted, Rejected)]
    public void TheMostPressingProduct_DecidesTheState(OrderRefundState expected, params OrderRefundItemState[] items) =>
        Assert.Equal(expected, OrderRefundRules.StateOf(items, answerIsUnclear: false, Due, Opened));

    /// <summary>The time only matters while an answer is still awaited; the boundary itself is over.</summary>
    [Fact]
    public void AfterTheTime_AWaitingRequestIsNoLongerAnswerable()
    {
        Assert.Equal(OrderRefundState.Waiting, OrderRefundRules.StateOf([WaitingForRestaurant], false, Due, Due.AddTicks(-1)));
        Assert.Equal(OrderRefundState.TimeIsUp, OrderRefundRules.StateOf([WaitingForRestaurant], false, Due, Due));
        Assert.Equal(OrderRefundState.UnderReview, OrderRefundRules.StateOf([UnderReview], false, Due, Due.AddDays(2)));
    }

    /// <summary>An answer without a known result is told first, also after the time: nobody may think that nothing was sent.</summary>
    [Fact]
    public void AnAnswerWithoutAResult_IsAStateOfItsOwn()
    {
        Assert.Equal(OrderRefundState.AnswerUnclear, OrderRefundRules.StateOf([WaitingForRestaurant, Rejected], true, Due, Opened));
        Assert.Equal(OrderRefundState.AnswerUnclear, OrderRefundRules.StateOf([WaitingForRestaurant], true, Due, Due.AddHours(1)));
    }

    private static readonly DateTime Sent = Opened.AddMinutes(30);

    /// <summary>
    /// The minutes are from the sending: when the product was decided (null: the platform gave no time) and when the read began.
    /// The time to answer ends 210 minutes after the sending.
    /// </summary>
    [Theory]
    // The platform shows the answer.
    [InlineData(OrderRefundAnswer.Accept, Accepted, 0, 1, OrderRefundAnswerState.Given)]
    [InlineData(OrderRefundAnswer.Reject, Rejected, 0, 1, OrderRefundAnswerState.Given)]
    [InlineData(OrderRefundAnswer.Reject, UnderReview, null, 1, OrderRefundAnswerState.Given)]
    // Decided the other way: someone else was faster.
    [InlineData(OrderRefundAnswer.Accept, Rejected, 0, 1, OrderRefundAnswerState.NotGiven)]
    [InlineData(OrderRefundAnswer.Reject, Accepted, 0, 1, OrderRefundAnswerState.NotGiven)]
    // The platform rejects by itself when the time is over, and someone may have answered before: neither is Wasla's to claim.
    [InlineData(OrderRefundAnswer.Reject, Rejected, 210, 215, OrderRefundAnswerState.Unclear)]
    [InlineData(OrderRefundAnswer.Reject, Rejected, -20, 1, OrderRefundAnswerState.Unclear)]
    [InlineData(OrderRefundAnswer.Reject, Rejected, null, 215, OrderRefundAnswerState.Unclear)]
    // Still waiting: too early to say, and later it did not arrive.
    [InlineData(OrderRefundAnswer.Accept, WaitingForRestaurant, null, 1, OrderRefundAnswerState.Unclear)]
    [InlineData(OrderRefundAnswer.Accept, WaitingForRestaurant, null, 2, OrderRefundAnswerState.NotGiven)]
    [InlineData(OrderRefundAnswer.Accept, Unknown, null, 5, OrderRefundAnswerState.Unclear)]
    public void AnAnswerWithoutAResult_IsSettledByARead(OrderRefundAnswer answer, OrderRefundItemState reported, int? decidedAfter, int readAfter, OrderRefundAnswerState expected) =>
        Assert.Equal(expected, OrderRefundRules.SettleAnswer(
            answer, OrderRefundAnswerState.Unclear, Sent, reported, decidedAfter is { } minutes ? Sent.AddMinutes(minutes) : null, Sent.AddMinutes(readAfter), Due));

    /// <summary>The platform may decide against a rejection later: the record of the answer stays.</summary>
    [Fact]
    public void AGivenAnswer_StaysGiven_WhateverIsDecidedLater() =>
        Assert.Equal(OrderRefundAnswerState.Given, OrderRefundRules.SettleAnswer(OrderRefundAnswer.Reject, OrderRefundAnswerState.Given, Sent, Accepted, Sent.AddDays(1), Sent.AddDays(1), Due));

    [Fact]
    public void AnAmount_IsKnownOnlyWhole()
    {
        Assert.Equal(155.3m, OrderRefundRules.AmountOf([120.1m, 35.2m]));
        Assert.Null(OrderRefundRules.AmountOf([120m, null]));
        Assert.Null(OrderRefundRules.AmountOf([]));
    }

    [Fact]
    public void TheReasonsOnTheScreen_AreThePlatforms()
    {
        Assert.Equal(Wasla.Integrations.Platform.Refunds.ProviderRefundRejectReasons.TrendyolGo.Keys, OrderRefundRules.RejectReasons(FoodPlatform.TrendyolYemek));
        Assert.Empty(OrderRefundRules.RejectReasons(FoodPlatform.Yemeksepeti));
    }
}
