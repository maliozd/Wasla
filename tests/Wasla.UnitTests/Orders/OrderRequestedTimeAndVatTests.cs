using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>Which stated time an order shows, and when its VAT has a row of its own.</summary>
public sealed class OrderRequestedTimeAndVatTests
{
    private static readonly DateTime Delivery = new(2026, 12, 27, 16, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Courier = new(2026, 12, 27, 16, 5, 0, DateTimeKind.Utc);
    private static readonly DateTime Pickup = new(2026, 12, 27, 15, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(OrderFulfillmentMode.CustomerPickup, OrderRequestedTimeKind.CustomerPickup)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderRequestedTimeKind.CourierPickup)]
    [InlineData(OrderFulfillmentMode.RestaurantCourier, OrderRequestedTimeKind.Delivery)]
    [InlineData(null, OrderRequestedTimeKind.CourierPickup)]
    public void TheTime_FollowsHowTheOrderLeaves(OrderFulfillmentMode? mode, OrderRequestedTimeKind expected)
    {
        var time = OrderRequestedTime.For(mode, Delivery, Courier, Pickup);

        Assert.Equal(expected, time!.Kind);
        Assert.Equal(expected switch { OrderRequestedTimeKind.CustomerPickup => Pickup, OrderRequestedTimeKind.CourierPickup => Courier, _ => Delivery }, time.AtUtc);
        Assert.Equal(DateTimeKind.Utc, time.AtUtc.Kind);
    }

    [Fact]
    public void AMissingTime_FallsBackToTheExpectedDelivery_NeverForAPickup()
    {
        Assert.Equal(OrderRequestedTimeKind.Delivery, OrderRequestedTime.For(OrderFulfillmentMode.PlatformCourier, Delivery, null, null)!.Kind);
        Assert.Null(OrderRequestedTime.For(OrderFulfillmentMode.CustomerPickup, Delivery, Courier, null));
        Assert.Null(OrderRequestedTime.For(null, null, null, null));
    }

    [Theory]
    // Net lines: the VAT is what is missing from the total.
    [InlineData(36.0, 396.0, 0.0, 0.0, 36.0)]
    [InlineData(36.0, 411.0, 10.0, 5.0, 36.0)]
    [InlineData(36.004, 396.0, 0.0, 0.0, 36.0)]
    // The two lines are rounded one by one: up to two cents apart.
    [InlineData(36.02, 396.0, 0.0, 0.0, 36.02)]
    [InlineData(36.03, 396.0, 0.0, 0.0, null)]
    // The lines already reach the total: their prices include the VAT.
    [InlineData(36.0, 360.0, 0.0, 0.0, null)]
    // Something else is part of the difference, such as a discount.
    [InlineData(36.0, 380.0, 0.0, 0.0, null)]
    [InlineData(36.0, 350.0, 0.0, 0.0, null)]
    [InlineData(0.0, 360.0, 0.0, 0.0, null)]
    [InlineData(null, 396.0, 0.0, 0.0, null)]
    public void TheVatRow_OnlyExplainsTheDifference(double? vat, double total, double deliveryFee, double serviceFee, double? expected) =>
        Assert.Equal((decimal?)expected, OrderVat.Row((decimal?)vat, (decimal)total, (decimal)deliveryFee, (decimal)serviceFee, [280m, 80m]));

    [Fact]
    public void AnOrderWithoutLines_HasNoVatRow() => Assert.Null(OrderVat.Row(36m, 396m, 0m, 0m, []));
}
