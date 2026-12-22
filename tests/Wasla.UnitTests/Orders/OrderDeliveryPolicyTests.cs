using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-318: who reports an order's steps after it is ready is decided per order, from its platform and its fulfillment
/// mode. Until a platform's pickup completion call exists in Wasla (Yemeksepeti WAS-320, Trendyol GO WAS-315), every
/// order keeps the behavior it had: the platform reports the courier's pickup and the delivery.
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
    public void TheCourierPickupCommand_IsRefused_OnEveryCurrentPlatform_WhateverTheMode(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        Assert.True(OrderDeliveryPolicy.IsReportedByPlatform(platform));
        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, OrderDeliveryPolicy.RefuseCourierPickup(platform, mode));
    }

    [Theory]
    [MemberData(nameof(EveryPlatformAndMode))]
    public void NoPlatform_CompletesAPickupYet_SoTheRestaurantCompletesNothing(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        Assert.False(OrderDeliveryPolicy.RestaurantCompletesPickup(platform));
        Assert.Null(OrderDeliveryPolicy.RestaurantCompletesFrom(platform, mode));
    }
}
