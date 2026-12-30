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
        Assert.Equal(expected, OrderRefundRules.StateOf(items, Due, Opened));

    /// <summary>The time only matters while an answer is still awaited; the boundary itself is over.</summary>
    [Fact]
    public void AfterTheTime_AWaitingRequestIsNoLongerAnswerable()
    {
        Assert.Equal(OrderRefundState.Waiting, OrderRefundRules.StateOf([WaitingForRestaurant], Due, Due.AddTicks(-1)));
        Assert.Equal(OrderRefundState.TimeIsUp, OrderRefundRules.StateOf([WaitingForRestaurant], Due, Due));
        Assert.Equal(OrderRefundState.UnderReview, OrderRefundRules.StateOf([UnderReview], Due, Due.AddDays(2)));
    }
}
