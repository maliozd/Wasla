using System.Text.Json.Serialization;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>What the kitchen is told about taking products out of an order (WAS-375).</summary>
public enum OrderItemChangeKind
{
    /// <summary>The platform was asked and has not answered.</summary>
    Waiting = 1,

    /// <summary>The platform accepted; the order's new content is on its way.</summary>
    Accepted = 2,

    /// <summary>The platform refused; nothing changed.</summary>
    Refused = 3,

    /// <summary>Whether the products are out is not known.</summary>
    Unknown = 4,

    /// <summary>The order has fewer products than when it came.</summary>
    Changed = 5,

    /// <summary>No answer came; Wasla looks at the order.</summary>
    Checking = 6,

    /// <summary>Wasla looked: the products are still in the order. It can be tried again.</summary>
    NotDone = 7,

    /// <summary>The order changed, and the platform still does not know that the restaurant makes it. It may cancel it.</summary>
    NotTold = 8,

    /// <summary>The platform took products out, but did not say what the order costs now.</summary>
    ChangedWithoutAmounts = 9
}

/// <summary>What is stored on an order about its products being taken out.</summary>
public readonly record struct OrderItemChangeFacts(
    FoodPlatform Platform,
    OrderStatus Status,
    OrderItemRemovalState? State,
    DateTime? RequestedAt,
    string? RequestJson,
    DateTime? ItemsChangedAt,
    DateTime? PackageClosedAt = null,
    OrderStatus? PackageStepDue = null,
    int PackageStepTries = 0);

/// <param name="AtUtc">When the platform was asked, or when the order changed.</param>
/// <param name="Asked">The products of an open request; empty when the notice is not about one.</param>
public sealed record OrderItemChange(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] OrderItemChangeKind Kind,
    DateTime AtUtc,
    IReadOnlyList<OrderItemRemovalLine> Asked)
{
    /// <summary>
    /// The one notice an order shows, or null. Only while the kitchen has the order. An order the platform may cancel comes
    /// first, then an open request, then the change itself. A refusal and a failed try end with the last moment in which the
    /// restaurant could ask again.
    /// </summary>
    public static OrderItemChange? For(OrderItemChangeFacts order, DateTime nowUtc)
    {
        if (order.Status is not (OrderStatus.New or OrderStatus.Preparing or OrderStatus.ReadyForPickup))
            return null;

        if (order.PackageStepDue is not null && order.PackageStepTries >= OrderItemRemovals.MaxPackageStepTries)
            return new OrderItemChange(OrderItemChangeKind.NotTold, Utc(order.ItemsChangedAt ?? nowUtc), []);

        if (order.State == OrderItemRemovalState.AmountsUnknown)
            return new OrderItemChange(OrderItemChangeKind.ChangedWithoutAmounts, Utc(order.ItemsChangedAt ?? nowUtc), []);

        if (order.RequestedAt is { } at && KindOf(order.Platform, order.Status, order.State, nowUtc - at) is { } kind)
            return new OrderItemChange(kind, Utc(at), OrderItemRemovals.Read<OrderItemRemovalLine>(order.RequestJson));

        if (order.PackageClosedAt is { } closed && nowUtc - closed > OrderItemRemovals.WaitsFor)
            return new OrderItemChange(OrderItemChangeKind.Unknown, Utc(closed), []);

        return order.ItemsChangedAt is { } changed ? new OrderItemChange(OrderItemChangeKind.Changed, Utc(changed), []) : null;
    }

    private static OrderItemChangeKind? KindOf(FoodPlatform platform, OrderStatus status, OrderItemRemovalState? state, TimeSpan since) => state switch
    {
        OrderItemRemovalState.Refused => OrderItemRemovals.IsAllowedIn(platform, status) ? OrderItemChangeKind.Refused : null,
        OrderItemRemovalState.NotDone => OrderItemRemovals.IsAllowedIn(platform, status) ? OrderItemChangeKind.NotDone : null,
        OrderItemRemovalState.Unconfirmed => OrderItemChangeKind.Unknown,
        not null when since > OrderItemRemovals.WaitsFor => OrderItemChangeKind.Unknown,
        OrderItemRemovalState.Calling => OrderItemChangeKind.Waiting,
        // Asked again, Yemeksepeti is still only waited for: there is no order Wasla could look at.
        OrderItemRemovalState.Checking => OrderItemRemovals.ResultComesAsANotice(platform) ? OrderItemChangeKind.Waiting : OrderItemChangeKind.Checking,
        OrderItemRemovalState.Accepted => OrderItemChangeKind.Accepted,
        _ => null
    };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
