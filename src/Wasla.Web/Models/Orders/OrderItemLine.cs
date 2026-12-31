using Wasla.Application.Orders;

namespace Wasla.Web.Models.Orders;

/// <summary>
/// One line of an order's products as every detail screen shows it (WAS-375). <paramref name="IsOut"/>: the product is no
/// longer in the order and stands struck through; its quantity is what was taken out.
/// </summary>
public sealed record OrderItemLine(OrderDetailViewModel.ItemRow Item, bool IsOut, IReadOnlyList<OrderItemMark> Marks)
{
    public static IReadOnlyList<OrderItemLine> For(OrderDetailViewModel order)
    {
        var lines = new List<OrderItemLine>(order.Items.Count + order.RemovedItems.Count);
        for (var i = 0; i <= order.Items.Count; i++)
        {
            // Whatever position it names, a product that is gone is never left out.
            var last = i == order.Items.Count;
            foreach (var gone in order.RemovedItems.Where(r => r.IsWholeLine && (r.Line == i || last && r.Line > i)))
                lines.Add(new OrderItemLine(OutRow(gone), IsOut: true, [new OrderItemMark("Orders.ItemChange.ItemOut", null, "out")]));
            if (last)
                break;

            var item = order.Items[i];
            var marks = order.RemovedItems.Where(r => !r.IsWholeLine && r.Line == i)
                .Select(r => new OrderItemMark("Orders.ItemChange.UnitsOut", r.Quantity, "out"))
                .Concat(order.ItemChange is { } change
                    ? change.Asked.Where(a => a.Line == i && a.ProductName == item.ProductName).Select(a => MarkOf(change.Kind, a)).OfType<OrderItemMark>()
                    : [])
                .ToList();
            lines.Add(new OrderItemLine(item, IsOut: false, marks));
        }

        return lines;
    }

    private static OrderItemMark? MarkOf(OrderItemChangeKind kind, OrderItemRemovalLine asked)
    {
        int? units = asked.Quantity < asked.Of ? asked.Quantity : null;
        var part = units is null ? "Item" : "Units";
        return kind switch
        {
            OrderItemChangeKind.Waiting => new OrderItemMark($"Orders.ItemChange.{part}Waiting", units, "wait"),
            OrderItemChangeKind.Checking => new OrderItemMark($"Orders.ItemChange.{part}Checking", units, "wait"),
            OrderItemChangeKind.Accepted => new OrderItemMark($"Orders.ItemChange.{part}Leaving", units, "wait"),
            OrderItemChangeKind.Unknown => new OrderItemMark($"Orders.ItemChange.{part}Unknown", units, "unknown"),
            _ => null
        };
    }

    private static OrderDetailViewModel.ItemRow OutRow(OrderRemovedItem gone) => new()
    {
        ProductName = gone.ProductName,
        Quantity = gone.Quantity,
        UnitPrice = gone.UnitPrice,
        TotalPrice = gone.UnitPrice * gone.Quantity
    };
}

/// <summary>The line under the products (<c>_OrderItemRemovalOpen.cshtml</c>).</summary>
public sealed record OrderItemRemovalOpenModel(OrderDetailViewModel Order, bool CanManageOrders)
{
    public bool Offered => CanManageOrders && Order.CanRemoveItems;

    public bool OffersCancel => CanManageOrders && Order.CanCancel;
}

/// <summary>A word about the units of a line: a resource key, the number it names when it is only a part, and its tone.</summary>
public sealed record OrderItemMark(string Key, int? Units, string Tone);
