using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>Which texts and steps the customer's status page shows for an order (WAS-419).</summary>
public static class StorefrontStatusText
{
    private const string Prefix = "OwnChannel.Store.Status.";

    /// <summary>The part of the text keys that names the state; pickup and delivery have their own where they differ.</summary>
    public static string State(StorefrontOrderStatus order) => order.Status switch
    {
        OrderStatus.ReadyForPickup or OrderStatus.Delivered =>
            order.Status + (order.Mode == OrderFulfillmentMode.RestaurantCourier ? ".Delivery" : ".Pickup"),
        OrderStatus.Failed => OrderStatus.Cancelled.ToString(),
        _ => order.Status.ToString()
    };

    public static string TitleKey(StorefrontOrderStatus order) => Prefix + State(order);

    public static string StepKey(OrderStatus step, StorefrontOrderStatus order) => $"{Prefix}Step.{State(order with { Status = step })}";

    public static bool HasEnded(OrderStatus status) => status is OrderStatus.Delivered or OrderStatus.Cancelled or OrderStatus.Failed;

    /// <summary>The way of an order from the beginning to the end; empty for one that was cancelled.</summary>
    public static IReadOnlyList<OrderStatus> Steps(StorefrontOrderStatus order) => order switch
    {
        { Status: OrderStatus.Cancelled or OrderStatus.Failed } => [],
        { Mode: OrderFulfillmentMode.RestaurantCourier } =>
            [OrderStatus.New, OrderStatus.Preparing, OrderStatus.ReadyForPickup, OrderStatus.OnTheWay, OrderStatus.Delivered],
        _ => [OrderStatus.New, OrderStatus.Preparing, OrderStatus.ReadyForPickup, OrderStatus.Delivered]
    };
}
