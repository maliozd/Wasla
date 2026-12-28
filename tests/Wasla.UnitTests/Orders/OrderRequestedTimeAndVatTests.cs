using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>Which stated time an order shows, and when its discount and its VAT have rows of their own.</summary>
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
    // Something else is part of the difference.
    [InlineData(36.0, 380.0, 0.0, 0.0, null)]
    [InlineData(36.0, 350.0, 0.0, 0.0, null)]
    [InlineData(0.0, 360.0, 0.0, 0.0, null)]
    [InlineData(null, 396.0, 0.0, 0.0, null)]
    public void TheVatRow_OnlyExplainsTheDifference(double? vat, double total, double deliveryFee, double serviceFee, double? expected) =>
        Assert.Equal(new OrderTotalRows(null, (decimal?)expected), Rows((decimal?)vat, null, (decimal)total, (decimal)deliveryFee, (decimal)serviceFee));

    /// <summary>The lines are 360 throughout. The contract does not say whether they have the discount taken off.</summary>
    [Theory]
    // The prices include the VAT: the discount alone is what the lines have too much.
    [InlineData(28.18, 50.0, 310.0, 0.0, 50.0, null)]
    [InlineData(null, 50.0, 310.0, 0.0, 50.0, null)]
    [InlineData(28.18, 50.0, 325.0, 15.0, 50.0, null)]
    // Net prices: the discount off and the VAT on, whichever is larger.
    [InlineData(31.0, 50.0, 341.0, 0.0, 50.0, 31.0)]
    [InlineData(31.0, 50.0, 356.0, 15.0, 50.0, 31.0)]
    [InlineData(35.0, 10.0, 385.0, 0.0, 10.0, 35.0)]
    // The two lines are rounded one by one: up to two cents apart.
    [InlineData(31.0, 50.0, 341.02, 0.0, 50.0, 31.0)]
    [InlineData(31.0, 50.0, 341.03, 0.0, null, null)]
    [InlineData(null, 50.0, 309.97, 0.0, null, null)]
    // The lines already have the discount taken off.
    [InlineData(36.0, 50.0, 396.0, 0.0, null, 36.0)]
    [InlineData(36.0, 50.0, 360.0, 0.0, null, null)]
    // A discount as large as the VAT leaves the total where the lines are: nothing is left to explain.
    [InlineData(36.0, 36.0, 360.0, 0.0, null, null)]
    // Together they do not explain the total.
    [InlineData(31.0, 50.0, 300.0, 0.0, null, null)]
    [InlineData(null, 50.0, 341.0, 0.0, null, null)]
    // No discount, whatever a stored value says.
    [InlineData(null, 0.0, 310.0, 0.0, null, null)]
    [InlineData(null, -50.0, 410.0, 0.0, null, null)]
    // The whole order for free.
    [InlineData(null, 360.0, 0.0, 0.0, 360.0, null)]
    public void TheDiscountRow_OnlyExplainsTheDifference_AndBringsTheVatRowBack(
        double? vat, double? discount, double total, double deliveryFee, double? discountRow, double? vatRow) =>
        Assert.Equal(
            new OrderTotalRows((decimal?)discountRow, (decimal?)vatRow),
            Rows((decimal?)vat, (decimal?)discount, (decimal)total, (decimal)deliveryFee, 0m));

    /// <summary>
    /// The lines are 360 throughout. A total reached only without the delivery fee does not contain it (WAS-355); a total no
    /// combination reaches says nothing about the fee, which then stands as the platform stated it.
    /// </summary>
    [Theory]
    [InlineData(375.0, 15.0, null, null, null, null, false)]
    [InlineData(360.0, 15.0, null, null, null, null, true)]
    [InlineData(360.01, 15.99, null, null, null, null, true)]
    [InlineData(325.0, 15.0, 50.0, null, 50.0, null, false)]
    [InlineData(310.0, 15.0, 50.0, null, 50.0, null, true)]
    [InlineData(341.0, 15.0, 50.0, 31.0, 50.0, 31.0, true)]
    [InlineData(396.0, 15.0, null, 36.0, null, 36.0, true)]
    [InlineData(340.0, 15.0, null, null, null, null, false)]
    [InlineData(340.0, 15.0, 50.0, null, null, null, false)]
    // As large as the fee: the total has the fee in it and the discount taken off it.
    [InlineData(360.0, 15.0, 15.0, null, 15.0, null, false)]
    // No fee, nothing outside the total.
    [InlineData(360.0, 0.0, null, null, null, null, false)]
    public void ADeliveryFeeTheTotalDoesNotContain_IsKnownAsOutsideIt(
        double total, double deliveryFee, double? discount, double? vat, double? discountRow, double? vatRow, bool outside) =>
        Assert.Equal(
            new OrderTotalRows((decimal?)discountRow, (decimal?)vatRow) { DeliveryFeeOutsideTotal = outside },
            Rows((decimal?)vat, (decimal?)discount, (decimal)total, (decimal)deliveryFee, 0m));

    [Fact]
    public void AnOrderWithoutLines_HasNoRows() =>
        Assert.Equal(default, OrderTotalRows.For(new Order { VatAmount = 36m, DiscountAmount = 50m, TotalAmount = 396m }));

    private static OrderTotalRows Rows(decimal? vat, decimal? discount, decimal total, decimal deliveryFee, decimal serviceFee) => OrderTotalRows.For(new Order
    {
        VatAmount = vat,
        DiscountAmount = discount,
        TotalAmount = total,
        DeliveryFee = deliveryFee,
        ServiceFee = serviceFee,
        Items = [new OrderItem { TotalPrice = 280m }, new OrderItem { TotalPrice = 80m }]
    });
}
