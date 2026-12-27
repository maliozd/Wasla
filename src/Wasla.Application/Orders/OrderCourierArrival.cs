using System.Text.Json.Serialization;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// Where the platform's courier is, as the kitchen sees it: an estimate of its arrival (WAS-357), or that it is near, has
/// arrived or waits (WAS-376). No status, sound, receipt or automation reads it.
/// </summary>
/// <param name="EarliestAtUtc">The earliest expected arrival; null for every state but an estimate.</param>
/// <param name="LatestAtUtc">The latest expected arrival; from here on nothing is shown.</param>
public sealed record OrderCourierArrival(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] OrderCourierArrivalState State,
    DateTime? EarliestAtUtc = null,
    DateTime? LatestAtUtc = null)
{
    /// <summary>
    /// Only for an order the platform's own courier collects, and only while the kitchen still has it: preparing or ready.
    /// Null for any other order, without a usable estimate, and once the latest time has passed.
    /// </summary>
    public static OrderCourierArrival? For(
        OrderFulfillmentMode? fulfillmentMode, OrderStatus status, OrderCourierArrivalState? state, DateTime? earliestAt, DateTime? latestAt, DateTime nowUtc)
    {
        if (fulfillmentMode != OrderFulfillmentMode.PlatformCourier || status is not (OrderStatus.Preparing or OrderStatus.ReadyForPickup))
            return null;

        return state switch
        {
            OrderCourierArrivalState.NotAssigned or OrderCourierArrivalState.Nearby or OrderCourierArrivalState.AtRestaurant or OrderCourierArrivalState.Waiting =>
                new OrderCourierArrival(state.Value),
            OrderCourierArrivalState.Estimated when earliestAt is { } earliest && latestAt is { } latest && latest > nowUtc =>
                new OrderCourierArrival(OrderCourierArrivalState.Estimated, Utc(earliest), Utc(latest)),
            _ => null
        };
    }

    /// <summary>
    /// Whole minutes until the earliest time, rounded up; 0 from then on, when the courier is about to arrive. The page's
    /// script counts on in the same way (<c>orders-courier-arrival.js</c>).
    /// </summary>
    public int MinutesLeft(DateTime nowUtc) =>
        EarliestAtUtc is { } earliest && earliest > nowUtc ? (int)Math.Ceiling((earliest - nowUtc).TotalMinutes) : 0;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
