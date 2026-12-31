using System.Text.Json.Serialization;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// The refund requests Wasla has read from the platforms (WAS-379), for the screens. They stand beside the orders and never
/// hold one back: a read that fails is logged and answered with null.
/// </summary>
public interface IOrderRefundReader
{
    /// <summary>The requests that wait for the restaurant's answer and still can be answered, the least time first.</summary>
    Task<IReadOnlyList<OrderRefundNotice>?> GetWaitingAsync(Guid tenantId, CancellationToken ct);

    /// <summary>The most pressing state of each of these orders that has a refund request.</summary>
    Task<IReadOnlyDictionary<Guid, OrderRefundState>?> GetStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct);

    /// <summary>The order's refund requests, the most pressing first and then the newest.</summary>
    Task<IReadOnlyList<OrderRefundRequestResult>?> GetForOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct);
}

/// <summary>A refund request that waits for an answer, as a notice names it.</summary>
/// <param name="OrderId">Null when Wasla does not have the order; <paramref name="OrderCode"/> is then the platform's number.</param>
/// <param name="RemindAtUtc">From here on the notice comes back and stands out.</param>
public sealed record OrderRefundNotice(
    Guid Id,
    Guid? OrderId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] FoodPlatform Platform,
    string OrderCode,
    decimal? Amount,
    DateTime AnswerByUtc,
    DateTime RemindAtUtc);

/// <param name="CanBeAnswered">Whether Wasla offers to answer it now. Who may is the caller's to check.</param>
public sealed record OrderRefundRequestResult(
    Guid Id,
    FoodPlatform Platform,
    OrderRefundState State,
    DateTime OpenedAtUtc,
    DateTime? AnswerByUtc,
    decimal? Amount,
    bool ProductIsSentAgain,
    bool CanBeAnswered,
    IReadOnlyList<OrderRefundItemResult> Items);

/// <param name="ProductName">Null when the stored order does not name the product.</param>
/// <param name="OrderedQuantity">How many of the product the order has; null when the order does not say.</param>
/// <param name="HasPhotosWithoutLink">The customer sent photos that only the platform's panel can show.</param>
/// <param name="Answer">What was answered from Wasla; null when nothing was.</param>
public sealed record OrderRefundItemResult(
    Guid Id,
    string? ProductName,
    int? OrderedQuantity,
    OrderRefundItemState State,
    decimal? Amount,
    int? ReasonCode,
    string? ReasonText,
    string? CustomerNote,
    IReadOnlyList<string> CustomerPhotos,
    bool HasPhotosWithoutLink,
    DateTime? CompletedAtUtc,
    bool? PaidByRestaurant,
    OrderRefundItemAnswerResult? Answer);

/// <param name="By">The name of the user who answered; null when the user no longer exists.</param>
public sealed record OrderRefundItemAnswerResult(OrderRefundAnswer Answer, OrderRefundAnswerState State, int? ReasonCode, DateTime SentAtUtc, string? By);
