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
    public static IReadOnlyList<OrderItemRemovalUnits> For(Order order, bool reducesYemeksepetiQuantity)
    {
        var codes = order.Platform == FoodPlatform.Yemeksepeti ? YemeksepetiProducts.CodesOf(order.RawPayloadJson) : null;
        return order.Items
            .Select((item, line) => OrderItemRemovals.UnitsFor(
                order.Platform, item.UnavailabilityHandling, item.Quantity, codes is null ? null : BlockOf(codes, line), reducesYemeksepetiQuantity))
            .ToList();
    }

    private static OrderItemRemovalBlock? BlockOf(IReadOnlyList<YemeksepetiProductCode> codes, int line) =>
        line >= codes.Count ? OrderItemRemovalBlock.NoCode : codes[line] switch
        {
            YemeksepetiProductCode.Known => null,
            YemeksepetiProductCode.OnTwoLines => OrderItemRemovalBlock.OnTwoLines,
            _ => OrderItemRemovalBlock.NoCode
        };

    /// <summary>The switch for fewer of a product; off without options (a service that a test builds by itself).</summary>
    public static bool ReducesQuantity(IOptions<YemeksepetiOptions>? options) => options?.Value.ReduceQuantityEnabled == true;
}
