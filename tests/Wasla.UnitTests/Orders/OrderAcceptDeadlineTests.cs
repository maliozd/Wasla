using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// When a platform, or Wasla for the own channel, cancels a new order nobody accepted, and from when the Live Screen warns and rings (WAS-367). The
/// expected times are written out, so a changed value is a changed test.
/// </summary>
public sealed class OrderAcceptDeadlineTests
{
    private static readonly DateTime Placed = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Received = Placed.AddSeconds(3);

    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti)]
    [InlineData(FoodPlatform.OwnChannel)]
    public void AnOrder_WarnsAtTheSixthMinute_RingsAtTheEighth_AndIsLostAtTheTenth(FoodPlatform platform)
    {
        var deadline = For(platform: platform);

        Assert.Equal(new OrderAcceptDeadline(Placed.AddMinutes(10), Placed.AddMinutes(6), Placed.AddMinutes(8)), deadline);
        Assert.All([deadline!.DueAtUtc, deadline.WarnAtUtc, deadline.RingAtUtc], time => Assert.Equal(DateTimeKind.Utc, time.Kind));
    }

    [Fact]
    public void OnlyAPlatformWithAKnownLimit_HasADeadline()
    {
        Assert.Null(For(platform: FoodPlatform.TrendyolYemek));
        Assert.Equal([FoodPlatform.Yemeksepeti, FoodPlatform.OwnChannel], Enum.GetValues<FoodPlatform>().Where(p => OrderAcceptDeadline.TimeToAccept(p) is not null));
    }

    [Fact]
    public void OnlyAnOrderThatStillWaitsForAnAnswer_HasADeadline()
    {
        foreach (var status in Enum.GetValues<OrderStatus>())
            Assert.Equal(status == OrderStatus.New, For(status: status) is not null);

        // Wasla sent the automatic accept and does not know its result: the order may be accepted already.
        Assert.Null(For(autoApproveUnconfirmed: true));
    }

    [Fact]
    public void TheTimeRunsFromTheOrderTime_AlsoForAnOrderWaslaReceivedLate()
    {
        Assert.Equal(Placed.AddMinutes(10), For(received: Placed.AddMinutes(9))!.DueAtUtc);
        Assert.Equal(Received.AddMinutes(10), For(withoutOrderTime: true)!.DueAtUtc);
        // As the database gives it back.
        Assert.Equal(Placed.AddMinutes(10), For(placed: DateTime.SpecifyKind(Placed, DateTimeKind.Unspecified))!.DueAtUtc);
    }

    [Fact]
    public void APreOrdersTimeRunsFromItsArrival_BecauseItMayHaveBeenPlacedLongBefore() =>
        Assert.Equal(Received.AddMinutes(10), For(isPreOrder: true, placed: Placed.AddHours(-5))!.DueAtUtc);

    private static OrderAcceptDeadline? For(
        FoodPlatform platform = FoodPlatform.Yemeksepeti, OrderStatus status = OrderStatus.New, bool autoApproveUnconfirmed = false, bool isPreOrder = false,
        DateTime? placed = null, bool withoutOrderTime = false, DateTime? received = null) =>
        OrderAcceptDeadline.For(platform, status, autoApproveUnconfirmed, isPreOrder, withoutOrderTime ? null : placed ?? Placed, received ?? Received);
}
