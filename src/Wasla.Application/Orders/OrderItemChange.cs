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
    Changed = 5
}

/// <param name="AtUtc">When the platform was asked, or when the order changed.</param>
/// <param name="Asked">The products of an open request; empty for <see cref="OrderItemChangeKind.Changed"/>.</param>
public sealed record OrderItemChange(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] OrderItemChangeKind Kind,
    DateTime AtUtc,
    IReadOnlyList<OrderItemRemovalLine> Asked)
{
    /// <summary>
    /// The one notice an order shows, or null. Only while the kitchen has the order: an open request comes before an earlier
    /// change, and a refusal ends with the last moment in which the restaurant could ask again.
    /// </summary>
    public static OrderItemChange? For(
        OrderStatus status, OrderItemRemovalState? state, DateTime? requestedAt, string? requestJson, DateTime? itemsChangedAt, DateTime nowUtc)
    {
        if (status is not (OrderStatus.New or OrderStatus.Preparing or OrderStatus.ReadyForPickup))
            return null;

        if (requestedAt is { } at && KindOf(status, state, nowUtc - at) is { } kind)
            return new OrderItemChange(kind, Utc(at), OrderItemRemovals.Read<OrderItemRemovalLine>(requestJson));

        return itemsChangedAt is { } changed ? new OrderItemChange(OrderItemChangeKind.Changed, Utc(changed), []) : null;
    }

    private static OrderItemChangeKind? KindOf(OrderStatus status, OrderItemRemovalState? state, TimeSpan since) => state switch
    {
        OrderItemRemovalState.Refused => OrderItemRemovals.IsAllowedIn(status) ? OrderItemChangeKind.Refused : null,
        OrderItemRemovalState.Unconfirmed => OrderItemChangeKind.Unknown,
        OrderItemRemovalState.Calling or OrderItemRemovalState.Accepted when since > OrderItemRemovals.WaitsFor => OrderItemChangeKind.Unknown,
        OrderItemRemovalState.Calling => OrderItemChangeKind.Waiting,
        OrderItemRemovalState.Accepted => OrderItemChangeKind.Accepted,
        _ => null
    };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
