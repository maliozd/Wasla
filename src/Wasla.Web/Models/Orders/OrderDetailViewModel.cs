using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

public sealed class OrderDetailViewModel
{
    public Guid Id { get; set; }
    public FoodPlatform Platform { get; set; }
    public string ExternalOrderId { get; set; } = string.Empty;
    public string ExternalOrderCode { get; set; } = string.Empty;

    /// <summary>The restaurant's own number for the order (WAS-358); null for an order stored without one.</summary>
    public int? WaslaOrderNumber { get; set; }

    /// <summary>The platform's short code for the order (WAS-353), when it sent one.</summary>
    public string? ShortOrderCode { get; set; }

    public OrderCodeDisplay Codes => OrderCodeDisplay.For(WaslaOrderNumber, ExternalOrderCode, ShortOrderCode);

    public OrderStatus Status { get; set; }

    /// <summary>The automatic accept's result is unknown (WAS-178): the operator notice replaces Approve and Reject.</summary>
    public bool AutoApproveUnconfirmed { get; set; }

    /// <summary>Who takes the order to the customer (WAS-318); a customer pickup is marked "Gel Al".</summary>
    public OrderFulfillmentMode? FulfillmentMode { get; set; }

    /// <summary>The code the customer gives to collect a pickup order (WAS-320), when the platform sent one.</summary>
    public string? PickupCode { get; set; }

    /// <summary>When the customer is expected to collect a pickup order (UTC), when the platform stated it.</summary>
    public DateTime? PickupAtUtc { get; set; }

    /// <summary>The customer ordered for a later time; the order is marked with <see cref="RequestedTime"/>.</summary>
    public bool IsPreOrder { get; set; }

    /// <summary>The time the platform stated for the order, of a pre-order and a normal order alike; null when none.</summary>
    public OrderRequestedTime? RequestedTime { get; set; }

    /// <summary>
    /// <see cref="RequestedTime"/> where it has its own line: a customer pickup's time stands beside the pickup code
    /// instead.
    /// </summary>
    public OrderRequestedTime? RequestedTimeLine => RequestedTime is { Kind: not OrderRequestedTimeKind.CustomerPickup } ? RequestedTime : null;

    public string CustomerName { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string CustomerAddress { get; set; } = string.Empty;

    /// <summary>Directions to the delivery address; shown under the address when the platform sent them (WAS-330).</summary>
    public string? CustomerAddressDirections { get; set; }

    /// <summary>The code to enter after dialling <see cref="CustomerPhone"/>; null when the platform sent none (WAS-330).</summary>
    public string? CustomerCallCode { get; set; }

    /// <summary>The code to type or the name to ring at the customer's door; shown under the address when the platform sent one.</summary>
    public string? CustomerDoorCode { get; set; }

    /// <summary>
    /// Trendyol GO never sends the customer's own number: <see cref="CustomerPhone"/> is its call-centre or pool number,
    /// reached with <see cref="CustomerCallCode"/>, so the screens show it as "Call: … · Code: …" (WAS-330).
    /// </summary>
    public bool PhoneIsPlatformCallLine => Platform == FoodPlatform.TrendyolYemek;

    public string? CustomerNote { get; set; }

    /// <summary>Wasla removed the customer's data 30 days after the order ended (WAS-369); a short text stands in its place.</summary>
    public bool CustomerDataRemoved { get; set; }

    public decimal TotalAmount { get; set; }

    /// <summary>The platform changed the order without saying what it costs now (WAS-375): the screens show no total.</summary>
    public bool TotalIsUnknown { get; set; }

    /// <summary>The total as the confirmation dialogs name the order by it; empty while it is not known.</summary>
    public string TotalForAQuestion => TotalIsUnknown ? string.Empty : Wasla.Web.Ui.OrderUiHelper.FormatMoney(TotalAmount);
    public decimal DeliveryFee { get; set; }
    public decimal ServiceFee { get; set; }

    /// <summary>The discount and VAT rows above the total, each null when there is none to show (<see cref="OrderTotalRows"/>).</summary>
    public decimal? DiscountRowAmount { get; set; }
    public decimal? VatRowAmount { get; set; }
    public bool DeliveryFeeOutsideTotal { get; set; }

    public PaymentMethod PaymentMethod { get; set; }
    public PaymentStatus PaymentStatus { get; set; }
    public MealCardBrand? MealCardBrand { get; set; }
    public MealCardForm? MealCardForm { get; set; }
    public CashHandover? Cash { get; set; }

    /// <summary>The provider's creation time; null when it sent none (WAS-125).</summary>
    public DateTime? CreatedAtPlatformUtc { get; set; }

    /// <summary>The provider's latest modification time, when it sends one.</summary>
    public DateTime? PlatformModifiedAtUtc { get; set; }

    /// <summary>The platform courier's expected arrival (WAS-357); null when there is none to show.</summary>
    public OrderCourierArrival? CourierArrival { get; set; }

    /// <summary>Operational order time: <see cref="CreatedAtPlatformUtc"/>, otherwise <see cref="ReceivedAtUtc"/>.</summary>
    public DateTime OrderedAtUtc { get; set; }

    /// <summary>When Wasla first stored the order.</summary>
    public DateTime ReceivedAtUtc { get; set; }
    public DateTime ReceivedAtLocal { get; set; }

    /// <summary>When Wasla last wrote a change to the order, from synchronization or an operator.</summary>
    public DateTime LastChangedAtUtc { get; set; }

    public bool OrderedAtIsFromPlatform => CreatedAtPlatformUtc.HasValue;
    public DateTime? AcceptedAtUtc { get; set; }
    public DateTime? AcceptedAtLocal { get; set; }

    /// <summary>When the order was delivered or collected, as stored on the order; null otherwise.</summary>
    public DateTime? DeliveredAtUtc { get; set; }

    /// <summary>When the order was cancelled, as stored on the order; null otherwise.</summary>
    public DateTime? CancelledAtUtc { get; set; }

    /// <summary>Who ended a cancelled order, as far as Wasla knows; null when unknown.</summary>
    public OrderCancellationOrigin? CancellationOrigin { get; set; }

    /// <summary>
    /// The order's newest receipt jobs, newest first, for the details page's history (WAS-348). Empty on the Live Screen
    /// panel and for a user who may not print, who does not see receipt history.
    /// </summary>
    public IReadOnlyList<Wasla.Application.Abstractions.Printing.OrderReceiptJobDto> ReceiptJobs { get; set; } = [];

    public string BackUrl { get; set; } = "/orders";

    /// <summary>A receipt job for this order is Pending or Printing, so manual printing is blocked.</summary>
    public bool ReceiptPrintInProgress { get; set; }

    /// <summary>A previous receipt job finished as Printed or Failed, so the action becomes a reprint.</summary>
    public bool ReceiptCanReprint { get; set; }

    /// <summary>Status of the order's newest receipt job, or null without one.</summary>
    public PrintJobStatus? ReceiptLatestStatus { get; set; }

    /// <summary>Why the newest receipt was cancelled, when its order had ended (WAS-341).</summary>
    public OrderStatus? ReceiptOrderEndedAs { get; set; }

    /// <summary>Order-scoped receipt version the print state was read at.</summary>
    public long ReceiptPrintVersion { get; set; }

    /// <summary>The order's deliveries by the restaurant's own couriers (WAS-384); null when there is nothing to show.</summary>
    public Wasla.Application.Abstractions.Deliveries.OrderDeliveries? Deliveries { get; set; }

    public List<ItemRow> Items { get; set; } = new();

    /// <summary>
    /// What the customer wants when an item is not available, when it is the same for every item; null when no item states
    /// it, or not all of them alike: each item then shows its own.
    /// </summary>
    public OrderItemUnavailabilityHandling? SharedUnavailabilityHandling =>
        Items.Count > 0 && Items.All(i => i.UnavailabilityHandling == Items[0].UnavailabilityHandling) ? Items[0].UnavailabilityHandling : null;

    /// <summary>The products the platform lists as taken out of the order (WAS-375).</summary>
    public IReadOnlyList<OrderRemovedItem> RemovedItems { get; set; } = [];

    /// <summary>The notice about products taken out of the order; null when there is none to show.</summary>
    public OrderItemChange? ItemChange { get; set; }

    /// <summary>The order's refund requests (WAS-379), the most pressing first; empty without one or when they could not be read.</summary>
    public IReadOnlyList<Wasla.Application.Abstractions.Orders.OrderRefundRequestResult> Refunds { get; set; } = [];

    /// <summary>The user may answer refund requests; set only beside one that can be answered.</summary>
    public bool CanAnswerRefunds { get; set; }

    /// <summary>
    /// The one refund request whose answer is sent from the order's action bar. With two of them each has its button in its
    /// own box.
    /// </summary>
    public Guid? RefundAnsweredInBar => CanAnswerRefunds && Refunds.Where(refund => refund.CanBeAnswered).ToList() is [{ } only] ? only.Id : null;

    /// <summary>The total before products were taken out, when it was another one.</summary>
    public decimal? PreviousTotalAmount { get; set; }

    /// <summary>The order offers to take a sold-out product out (<c>OrderDetailResult.OffersItemRemoval</c>); the user's role is asked apart.</summary>
    public bool CanRemoveItems { get; set; }

    /// <summary>The accepted order can be cancelled now (<c>OrderDetailResult.CanCancel</c>); the user's role is asked apart.</summary>
    public bool CanCancel { get; set; }

    /// <summary>The last request to take products out may be sent again ("Yeniden dene"); the user's role is asked apart.</summary>
    public bool CanSendRemovalAgain { get; set; }

    /// <summary>The newest receipt still shows products that were taken out: a new one is asked for.</summary>
    public bool ReceiptOutdated { get; set; }

    /// <summary>The order's lines as they are shown: what is left, and at its old place each product that is gone.</summary>
    public IReadOnlyList<OrderItemLine> ItemLines => OrderItemLine.For(this);

    public sealed class ItemRow
    {
        public string ProductName { get; set; } = string.Empty;
        public int Quantity { get; set; }

        /// <summary>One unit of the line, its paid extras included when they count for each.</summary>
        public decimal UnitPrice { get; set; }

        /// <summary>What the line adds to the order's total, its paid extras included (<see cref="OrderTotalRows.LineAmounts"/>).</summary>
        public decimal TotalPrice { get; set; }

        /// <summary>"2 × 340" may stand beside the amount. It does not when an extra counts once for the line.</summary>
        public bool IsUnitPriceTimesQuantity => UnitPrice * Quantity == TotalPrice;
        public string? Notes { get; set; }
        public OrderItemUnavailabilityHandling? UnavailabilityHandling { get; set; }
        public List<OptionRow> Options { get; set; } = new();
    }

    public sealed class OptionRow
    {
        public string Name { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }
}

