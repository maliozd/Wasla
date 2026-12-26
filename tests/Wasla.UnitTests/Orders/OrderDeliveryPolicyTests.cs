using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-318: who reports an order's steps after it is ready is decided per order, from its platform and its fulfillment
/// mode. Wasla sends a pickup's completion on Yemeksepeti (<c>order_picked_up</c>, WAS-320) and Trendyol GO
/// (<c>manual-delivered</c>, WAS-315). The restaurant's own courier (WAS-319) gives the restaurant both steps; the
/// platform's courier and an unknown mode keep the platform's reports, except that no platform reports a Yemeksepeti
/// delivery, so the restaurant may complete it.
/// </summary>
public sealed class OrderDeliveryPolicyTests
{
    public static TheoryData<FoodPlatform, OrderFulfillmentMode?> EveryPlatformAndMode()
    {
        var data = new TheoryData<FoodPlatform, OrderFulfillmentMode?>();
        foreach (var platform in Enum.GetValues<FoodPlatform>())
        {
            data.Add(platform, null);
            foreach (var mode in Enum.GetValues<OrderFulfillmentMode>())
                data.Add(platform, mode);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPlatformAndMode))]
    public void TheOnTheWayCommand_IsAllowedOnlyForTheRestaurantsOwnCourier(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        var ownCourier = mode == OrderFulfillmentMode.RestaurantCourier;

        Assert.True(OrderDeliveryPolicy.IsReportedByPlatform(platform));
        Assert.Equal(ownCourier, OrderDeliveryPolicy.RestaurantReportsCourierSteps(platform, mode));
        Assert.Equal(ownCourier ? null : OrderDeliveryPolicy.UserPickupNotAllowedKey, OrderDeliveryPolicy.RefuseCourierPickup(platform, mode));
    }

    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.PlatformCourier, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.Yemeksepeti, null, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.PlatformCourier, null)]
    [InlineData(FoodPlatform.TrendyolYemek, null, null)]
    public void TheRestaurantCompletes_APickupFromReady_AndADeliveryItKnowsOnTheWay(
        FoodPlatform platform, OrderFulfillmentMode? mode, OrderStatus? from)
    {
        Assert.True(OrderDeliveryPolicy.RestaurantCompletesPickup(platform));
        Assert.Equal(from, OrderDeliveryPolicy.RestaurantCompletesFrom(platform, mode));
    }

    [Theory]
    [MemberData(nameof(EveryPlatformAndMode))]
    public void OnlyAYemeksepetiDelivery_IsKnownToWaslaAlone(FoodPlatform platform, OrderFulfillmentMode? mode) =>
        Assert.Equal(
            platform == FoodPlatform.Yemeksepeti && mode != OrderFulfillmentMode.CustomerPickup,
            OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla(platform, mode));
}
