using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-318: who reports an order's steps after it is ready is decided per order, from its platform and its fulfillment
/// mode. Wasla sends a pickup's completion on Yemeksepeti (<c>order_picked_up</c>, WAS-320) and Trendyol GO
/// (<c>manual-delivered</c>, WAS-315); every courier order keeps the behavior it had, the platform reporting the
/// courier's pickup and the delivery.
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
    public void OnlyAPickup_IsCompletedByTheRestaurant_FromReady(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        // WAS-315: Trendyol GO joins Yemeksepeti; every current platform completes its pickups.
        var completes = mode == OrderFulfillmentMode.CustomerPickup;

        Assert.True(OrderDeliveryPolicy.RestaurantCompletesPickup(platform));
        Assert.Equal(completes ? OrderStatus.ReadyForPickup : (OrderStatus?)null, OrderDeliveryPolicy.RestaurantCompletesFrom(platform, mode));
    }
}
