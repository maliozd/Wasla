using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Deliveries;

/// <summary>
/// What the restaurant's screens show about its couriers' deliveries (WAS-384). Reads only; every step is
/// <see cref="IDeliveryService"/>'s or the order's own. The caller authorizes the person.
/// </summary>
public interface IDeliveryReader
{
    /// <summary>The assignment page; null while the business has no courier package.</summary>
    Task<DeliveryBoard?> GetBoardAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// What an order's details say about its deliveries; null when there is nothing to say. Without a courier package only
    /// an order whose package came back and that nobody closed has something to say: it can still be closed.
    /// </summary>
    Task<OrderDeliveries?> GetForOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// The orders whose package came back, that no courier has and that nobody closed, oldest first, whether or not the
    /// business has a courier package now. Empty when they could not be read: the notice must not take its page down.
    /// </summary>
    Task<IReadOnlyList<UndeliveredOrder>> GetUndeliveredAsync(Guid tenantId, CancellationToken ct);

    /// <summary>The code people read for each order, for the answer to a step. An unknown order is left out.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetOrderCodesAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct);
}

/// <param name="Ready">Can be given now, oldest first.</param>
/// <param name="Preparing">Cannot be given yet, oldest first.</param>
/// <param name="CameBack">The package came back undelivered and no courier has it, oldest first. Can be given again.</param>
/// <param name="WaitingForPlatform">A courier took a step whose answer from the platform is missing or was no, oldest first.</param>
/// <param name="Couriers">Everybody who is not removed, by name.</param>
public sealed record DeliveryBoard(
    IReadOnlyList<DeliveryOrder> Ready,
    IReadOnlyList<DeliveryOrder> Preparing,
    IReadOnlyList<DeliveryOrder> CameBack,
    IReadOnlyList<DeliveryOrder> WaitingForPlatform,
    IReadOnlyList<DeliveryCourier> Couriers);

/// <summary>An order as the assignment page shows it.</summary>
/// <param name="Address">One line: street and number with the neighbourhood when the platform sent them apart, otherwise its text.</param>
/// <param name="Last">The order's latest delivery, or null when it was never given to a courier.</param>
/// <param name="Undelivered">The delivery that brought the package back, while it has not left again.</param>
public sealed record DeliveryOrder(
    Guid Id,
    string Code,
    FoodPlatform Platform,
    OrderStatus Status,
    DateTime OrderedAtUtc,
    string Address,
    string? CustomerPhone,
    string? CustomerCallCode,
    PaymentMethod PaymentMethod,
    PaymentStatus PaymentStatus,
    MealCardBrand? MealCardBrand,
    MealCardForm? MealCardForm,
    CashHandover? Cash,
    DeliveryRecord? Last,
    DeliveryRecord? Undelivered,
    PlatformGap Gap);

/// <param name="Stops">
/// While the courier is out: this round's packages in the order they left, the ones handed over included. Then, or alone,
/// the packages that wait for them. Wasla does not know which stop is next.
/// </param>
/// <param name="Waiting">Given to the courier and still at the restaurant, in the order they were given.</param>
public sealed record DeliveryCourier(Guid Id, string Name, bool IsOut, IReadOnlyList<DeliveryStop> Stops, IReadOnlyList<DeliveryStop> Waiting)
{
    public int StopsLeft => Stops.Count(s => s.Status == DeliveryStatus.OnTheWay);
}

/// <param name="HouseNumber">The number on the street, when the platform sent it on its own.</param>
/// <param name="PlatformRefused">The platform refused the departure; the package is still at the restaurant.</param>
/// <param name="CanWithdraw">False when the departure was sent and its answer is missing: the platform may have it.</param>
public sealed record DeliveryStop(
    Guid DeliveryId, Guid OrderId, string OrderCode, FoodPlatform Platform, string Address, string? HouseNumber,
    DeliveryStatus Status, bool PlatformRefused, bool CanWithdraw);

/// <summary>One delivery with its courier's name.</summary>
public sealed record DeliveryRecord(
    Guid Id,
    Guid OrderId,
    Guid CourierId,
    string CourierName,
    int Attempt,
    DeliveryStatus Status,
    DateTime? PlatformRefusedAtUtc,
    DateTime? DepartedAtUtc,
    DateTime? DeliveredAtUtc,
    DeliveryRecipient? Recipient,
    DateTime? UndeliveredAtUtc,
    UndeliveredReason? UndeliveredReason,
    DeliveryRefusalReason? RefusalReason);

/// <summary>What the platform still owes Wasla about an order a courier carried.</summary>
public enum PlatformGap
{
    None = 0,

    /// <summary>The courier left and the platform's answer is missing. Nothing is sent again.</summary>
    DepartureUnanswered = 1,

    /// <summary>The package was handed over and the platform's answer is missing. Nothing is sent again.</summary>
    DeliveryUnanswered = 2,

    /// <summary>
    /// The package was handed over and the platform did not take the report: "Delivered" on the order sends it again. Not
    /// while a courier's report only waits for its turn to be sent.
    /// </summary>
    DeliveryNotTaken = 3
}

/// <param name="PackageOpen">False while the business has no courier package: the order can only be closed.</param>
/// <param name="Current">The order's latest delivery.</param>
/// <param name="Undelivered">The delivery that brought the package back, while it has not left again and the order is open.</param>
/// <param name="History">What happened to the order's deliveries, oldest first.</param>
/// <param name="CanGive">The package came back and no courier has it.</param>
/// <param name="CanClose">As <paramref name="CanGive"/>: the restaurant may end the order as failed.</param>
/// <param name="CanWithdraw">The package is with a courier who has not left.</param>
/// <param name="CanLeaveAgain">The courier has not left, but the order did before: its own "on the way" step is over.</param>
/// <param name="CanReportUndelivered">The courier is on the way with the package.</param>
public sealed record OrderDeliveries(
    bool PackageOpen,
    DeliveryRecord Current,
    DeliveryRecord? Undelivered,
    PlatformGap Gap,
    IReadOnlyList<DeliveryHistoryEntry> History,
    bool CanGive,
    bool CanClose,
    bool CanWithdraw,
    bool CanLeaveAgain,
    bool CanReportUndelivered);

public sealed record DeliveryHistoryEntry(DeliveryEventKind Kind, DateTime AtUtc, string CourierName);

/// <summary>An order that waits for the restaurant's decision because its package came back.</summary>
public sealed record UndeliveredOrder(Guid OrderId, string Code, FoodPlatform Platform, DateTime UndeliveredAtUtc);
