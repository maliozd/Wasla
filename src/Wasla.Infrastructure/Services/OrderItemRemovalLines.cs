using Microsoft.Extensions.Options;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Services;

/// <summary>What may be taken out of a stored order, line by line (<see cref="OrderItemRemovals.UnitsFor"/>, WAS-375).</summary>
internal static class OrderItemRemovalLines
{
    /// <param name="order">With its items in their order, which is the order of the products in its stored payload.</param>
    public static IReadOnlyList<OrderItemRemovalUnits> For(Order order, OrderItemRemovalSwitches yemeksepeti)
    {
        var known = order.Platform == FoodPlatform.Yemeksepeti ? YemeksepetiProducts.AreKnownByCode(order.RawPayloadJson) : null;
        return order.Items
            .Select((item, line) => OrderItemRemovals.UnitsFor(
                order.Platform, item.UnavailabilityHandling, item.Quantity, known is null || line < known.Count && known[line], yemeksepeti))
            .ToList();
    }

    /// <summary>All off without options (a service that a test builds by itself).</summary>
    public static OrderItemRemovalSwitches SwitchesOf(IOptions<YemeksepetiOptions>? options) =>
        options is null ? default : new OrderItemRemovalSwitches(options.Value.ReduceQuantityEnabled, options.Value.RemoveAfterCallEnabled);
}
