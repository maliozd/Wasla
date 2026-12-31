using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// A refund request a customer opened on the platform (WAS-379), as Wasla last read it. The state is kept per product
/// (<see cref="OrderRefundItem.State"/>), because the platform decides each one on its own, and so is the restaurant's answer
/// when it was given from Wasla.
/// </summary>
public class OrderRefundRequest : BaseEntity
{
    public FoodPlatform Platform { get; set; }

    /// <summary>The request's id on the platform; unique per platform.</summary>
    public string ExternalRequestId { get; set; } = string.Empty;

    /// <summary>The order it is about. Null while Wasla does not have that order; looked up again on every read.</summary>
    public Guid? OrderId { get; set; }

    /// <summary>The platform's order number: the only name of an order Wasla does not have.</summary>
    public string? OrderNumber { get; set; }

    /// <summary>When the customer opened it, by the platform's clock; Wasla's first read when the platform sent no time.</summary>
    public DateTime OpenedAt { get; set; }

    public decimal? TotalAmount { get; set; }

    public OrderRefundSettlement Settlement { get; set; }

    public List<OrderRefundItem> Items { get; set; } = [];
}

/// <summary>One piece of a product in an <see cref="OrderRefundRequest"/>.</summary>
public class OrderRefundItem : BaseEntity
{
    public Guid RequestId { get; set; }

    /// <summary>The piece's id in the request on the platform; an answer names it.</summary>
    public string ExternalItemId { get; set; } = string.Empty;

    /// <summary>From the stored order, by the platform's line id. Null when it does not name one: never a guess.</summary>
    public string? ProductName { get; set; }

    public OrderRefundItemState State { get; set; }

    public decimal? Amount { get; set; }

    /// <summary>The number of the reason the customer chose and the platform's own words for it.</summary>
    public int? ReasonCode { get; set; }

    public string? ReasonText { get; set; }

    /// <summary>What the customer wrote. Goes with the order's customer data 30 days after the order ended (WAS-369).</summary>
    public string? CustomerNote { get; set; }

    /// <summary>The links of the customer's photos on the platform, as a JSON list; goes like <see cref="CustomerNote"/>.</summary>
    public string? CustomerPhotosJson { get; set; }

    /// <summary>Photos were sent that Wasla has no usable link for; the screens send the reader to the platform's panel. Goes like <see cref="CustomerNote"/>.</summary>
    public bool HasPhotosWithoutLink { get; set; }

    /// <summary>When the platform accepted or rejected it.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Whether the restaurant pays the accepted refund; null until the platform says so.</summary>
    public bool? PaidByRestaurant { get; set; }

    /// <summary>
    /// The answer last sent from Wasla; null when none was. An answer given in the platform's panel is not here, and the
    /// platform rejects by itself when nobody answers, with the same data: only this says that the restaurant did.
    /// </summary>
    public OrderRefundAnswer? Answer { get; set; }

    public OrderRefundAnswerState? AnswerState { get; set; }

    /// <summary>The platform's number of the reason, for a rejection.</summary>
    public int? AnswerReasonCode { get; set; }

    /// <summary>Written before the answer leaves. A concurrency token: a reader never settles an answer newer than the one it saw.</summary>
    public DateTime? AnswerSentAt { get; set; }

    /// <summary>Who answered. No foreign key: the record outlives the user.</summary>
    public Guid? AnsweredByUserId { get; set; }
}
