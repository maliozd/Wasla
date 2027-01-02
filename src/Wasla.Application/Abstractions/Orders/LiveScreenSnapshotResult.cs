using System.Text.Json.Serialization;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public sealed partial record LiveScreenSnapshotResult(
    DateTime ServerTimeUtc,
    IReadOnlyList<LiveScreenOrderDto> Orders,
    int TodayOrderCount,
    int CancelledOrderCount)
{
    /// <summary>
    /// The effective state of each automation for the Live Screen's status indicators, for every Live Screen user.
    /// Read-only operational status: no setting, credential or configuration value. Null, and serialized as null, only
    /// when the status could not be read; the page then keeps what it showed.
    /// </summary>
    public LiveScreenAutomationStatus? Automation { get; init; }

    /// <summary>
    /// Whether platform orders actually reach Wasla, from the tenant's platform connection records and, for Yemeksepeti,
    /// the evidence that its pushed orders arrive (see <see cref="LiveScreenSyncStatus"/>), for every Live Screen user. Null, and serialized as null, only when the
    /// status could not be read; the page then shows a connection issue rather than a "Live" it cannot back up.
    /// </summary>
    public LiveScreenSyncStatus? Sync { get; init; }

    /// <summary>
    /// The refund requests that wait for the restaurant's answer (WAS-379), for every Live Screen user; their orders have
    /// usually left the board. Empty for a trainee, like the real orders. Null, and serialized as null, only when they could
    /// not be read; the page then keeps what it showed.
    /// </summary>
    public IReadOnlyList<OrderRefundNotice>? Refunds { get; init; }

    /// <summary>
    /// Whether the restaurant's own order page is closed although it was public before (WAS-410), for every Live Screen user.
    /// Null, and serialized as null, only when it could not be read; the page then keeps what it showed.
    /// </summary>
    public bool? OwnPageStopped { get; init; }
}

/// <summary>
/// The Live Screen's connection indicator. An open page, a working poll or a successful request is never evidence: every
/// state comes from the tenant's platform connection records and, for Yemeksepeti, from the evidence that its pushed
/// orders arrive (see <c>LiveScreenSyncRules</c>).
/// </summary>
public enum LiveScreenSyncState
{
    /// <summary>The tenant has no platform connection.</summary>
    NotConnected = 0,

    /// <summary>
    /// Every connection's orders reach Wasla: a fetched platform completed a sync recently enough and did not fail its
    /// last attempt; Yemeksepeti's orders can arrive (WAS-344). Beside a live platform, a Yemeksepeti setup still under
    /// way (<see cref="SettingUp"/>) changes nothing.
    /// </summary>
    Live = 2,

    /// <summary>
    /// A connection is inactive (an internal state no restaurant switch sets, WAS-343), or an active connection failed
    /// its last attempt, is paused after repeated failures, has never completed a sync, or has not completed one for too
    /// long; for Yemeksepeti, orders cannot arrive or the last one was not taken (WAS-344). One such connection is
    /// enough: other healthy platforms do not hide it.
    /// </summary>
    Issue = 3,

    /// <summary>
    /// Yemeksepeti has not mapped the restaurant yet, so no order can arrive from it. The normal state of the first days,
    /// not an issue. The overall state only while no other platform is live.
    /// </summary>
    SettingUp = 4
}

/// <summary>
/// The connection indicator: the overall state, the oldest last successful sync of the active connections Wasla fetches
/// orders from (null when one has never completed a sync, or there is none; Yemeksepeti's orders are never fetched), and
/// each platform's own state. Read-only status: no store id, credential, failure count or error text.
/// </summary>
public sealed record LiveScreenSyncStatus(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LiveScreenSyncState State,
    DateTime? LastSuccessfulSyncUtc,
    IReadOnlyList<LiveScreenPlatformSync> Platforms)
{
    /// <summary>
    /// The time of the tenant's latest order from any platform, shown beside Live (WAS-344). Only for a tenant with a
    /// Yemeksepeti connection, and only while the state is Live; otherwise null.
    /// </summary>
    public DateTime? LastOrderUtc { get; init; }
}

public sealed record LiveScreenPlatformSync(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] FoodPlatform Platform,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LiveScreenSyncState State);

/// <summary>
/// What each automation does right now: Active or Off. Only the states are sent, not the settings themselves.
/// </summary>
public sealed record LiveScreenAutomationStatus(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] AutomationState AutoApprove,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] AutomationState AutoReceipt)
{
    public static LiveScreenAutomationStatus From(TenantAutomationStatus status) =>
        new(status.AutoApprove, status.AutoReceipt);
}

public sealed partial record LiveScreenOrderDto(
    Guid Id,
    string DisplayNumber,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] FoodPlatform Platform,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] OrderStatus Status,
    DateTime ReceivedAtUtc,
    DateTime? DeliveredAtUtc,
    string CustomerName,
    string CustomerAddress,
    string? CustomerNote,
    decimal TotalAmount,
    IReadOnlyList<LiveScreenLineItemDto> Items)
{
    /// <summary>
    /// The order's <c>ChangeVersion</c> when this snapshot was read. A live
    /// <c>OrderChanged</c> whose version is not higher than this is already shown by the snapshot.
    /// </summary>
    public long ChangeVersion { get; init; }

    /// <summary>
    /// The platform's short order code (WAS-353, Trendyol GO), or null when there is none apart from
    /// <see cref="DisplayNumber"/>, which stays the order number.
    /// </summary>
    public string? ShortOrderCode { get; init; }

    /// <summary>
    /// The restaurant's own number (WAS-358), shown large with <see cref="DisplayNumber"/> and <see cref="ShortOrderCode"/>
    /// below it; null for an order stored without one, which shows <see cref="DisplayNumber"/> alone.
    /// </summary>
    public int? WaslaOrderNumber { get; init; }

    /// <summary>
    /// When the order was placed on the platform, as the provider reported it (WAS-125); null when it sent no creation
    /// time. The Live Screen shows and counts from it, and falls back to
    /// <see cref="ReceivedAtUtc"/> under the "received in Wasla" label when it is null.
    /// </summary>
    public DateTime? PlacedAtUtc { get; init; }

    /// <summary>The operational order time: <see cref="PlacedAtUtc"/>, otherwise <see cref="ReceivedAtUtc"/>.</summary>
    [JsonIgnore]
    public DateTime OrderedAtUtc => PlacedAtUtc ?? ReceivedAtUtc;

    /// <summary>
    /// The automatic accept's result is unknown (WAS-178): the card shows the operator notice instead of Approve and
    /// Reject, because Wasla sends nothing more for the order until a provider status settles it.
    /// </summary>
    public bool AutoApproveUnconfirmed { get; init; }

    /// <summary>
    /// Directions to the delivery address as the platform sent them (WAS-330); null when it sent none. The List card
    /// shows them under the address.
    /// </summary>
    public string? CustomerAddressDirections { get; init; }

    /// <summary>
    /// Who takes the order to the customer (WAS-318): <c>PlatformCourier</c>, <c>RestaurantCourier</c> or
    /// <c>CustomerPickup</c>, or null when unknown. The Live Screen marks a pickup ("Gel Al").
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public OrderFulfillmentMode? FulfillmentMode { get; init; }

    /// <summary>
    /// A customer pickup the restaurant completes on this platform (WAS-320, <c>OrderDeliveryPolicy</c>): when the order is
    /// ready, the card offers "Picked up by customer". Decided on the server; the Live Screen only shows it.
    /// </summary>
    public bool RestaurantCompletesPickup { get; init; }

    /// <summary>
    /// The restaurant's own courier takes the order (WAS-319, <c>OrderDeliveryPolicy</c>): when the order is ready, the
    /// screen offers "Courier left". Decided on the server, like the two below.
    /// </summary>
    public bool RestaurantReportsCourierSteps { get; init; }

    /// <summary>The restaurant completes the order once it is on the way (WAS-319): the screen then offers "Mark delivered".</summary>
    public bool RestaurantCompletesDelivery { get; init; }

    /// <summary>
    /// The platform takes no delivered report for this order (WAS-319): completing it ends it in Wasla alone, and the
    /// confirmation says so.
    /// </summary>
    public bool DeliveryIsKnownOnlyToWasla { get; init; }

    /// <summary>The customer ordered for a later time; the Live Screen marks the order with <see cref="RequestedTime"/>.</summary>
    public bool IsPreOrder { get; init; }

    /// <summary>The time the platform stated for the order, of a pre-order and a normal order alike; null when none.</summary>
    public OrderRequestedTime? RequestedTime { get; init; }

    /// <summary>The code to type or the name to ring at the customer's door; null when none. The List card shows it under the address.</summary>
    public string? CustomerDoorCode { get; init; }

    /// <summary>
    /// The platform courier's expected arrival (WAS-357, <see cref="OrderCourierArrival"/>); null when there is none to show.
    /// The page counts its minutes down by itself.
    /// </summary>
    public OrderCourierArrival? CourierArrival { get; init; }

    /// <summary>
    /// When the platform cancels this New order because nobody accepted it, with the moments the screen warns and rings
    /// (WAS-367, <see cref="OrderAcceptDeadline"/>); null for any other order.
    /// </summary>
    public OrderAcceptDeadline? AcceptDeadline { get; init; }

    /// <summary>The notice about products taken out of the order (WAS-375, <see cref="OrderItemChange"/>); null when there is none.</summary>
    public OrderItemChange? ItemChange { get; init; }

    /// <summary>The products the platform lists as taken out, shown struck through among <see cref="Items"/>; null when there are none.</summary>
    public IReadOnlyList<OrderRemovedItem>? RemovedItems { get; init; }

    /// <summary>The platform changed the order without saying what it costs now (WAS-375): the screens show no total.</summary>
    public bool TotalIsUnknown { get; init; }
}

public sealed record LiveScreenLineItemDto(
    string ProductName,
    int Quantity,
    string? Notes)
{
    /// <summary>
    /// The names of the item's options in the provider's order (<c>OrderItemOrdering</c>), shown under the product on
    /// the Board card. Names only: the surcharges stay in the order's details. Empty for an item without options.
    /// </summary>
    public IReadOnlyList<string> Options { get; init; } = [];
}
