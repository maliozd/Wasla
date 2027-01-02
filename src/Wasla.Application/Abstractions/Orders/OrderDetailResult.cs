using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public sealed class OrderDetailResult
{
    public required Guid Id { get; init; }
    public required FoodPlatform Platform { get; init; }
    public required string ExternalOrderId { get; init; }
    public required string ExternalOrderCode { get; init; }

    /// <summary>
    /// The platform's short order code (WAS-353); null when there is none apart from <see cref="ExternalOrderCode"/>.
    /// </summary>
    public string? ShortOrderCode { get; init; }

    /// <summary>The restaurant's own number (WAS-358); null for an order stored without one.</summary>
    public int? WaslaOrderNumber { get; init; }

    public required string CustomerName { get; init; }
    public required string CustomerPhone { get; init; }
    public required string CustomerAddress { get; init; }

    /// <summary>Directions to the delivery address as the platform sent them; null when it sent none (WAS-330).</summary>
    public string? CustomerAddressDirections { get; init; }

    /// <summary>
    /// The code to enter after dialling <see cref="CustomerPhone"/> (Trendyol GO pin code); null when the platform sent
    /// none (WAS-330).
    /// </summary>
    public string? CustomerCallCode { get; init; }

    /// <summary>The code to type or the name to ring at the customer's door, without a label; null when the platform sent none.</summary>
    public string? CustomerDoorCode { get; init; }

    public string? CustomerNote { get; init; }

    /// <summary>
    /// Wasla removed the order's customer data (WAS-369): the customer fields above are empty, and the screens say so
    /// instead of showing an order without a customer.
    /// </summary>
    public bool CustomerDataRemoved { get; init; }

    public required decimal TotalAmount { get; init; }
    public required decimal DeliveryFee { get; init; }

    /// <summary>
    /// The platform took products out without saying what the order costs now (WAS-375): <see cref="TotalAmount"/> and the
    /// fees are the earlier ones, and the screens show no total.
    /// </summary>
    public bool TotalIsUnknown { get; init; }
    public required decimal ServiceFee { get; init; }

    /// <summary>
    /// The discount and the VAT to show as rows of their own above the total, each null when there is none to show
    /// (<see cref="OrderTotalRows"/>). The discount is positive and stands with a minus.
    /// </summary>
    public decimal? DiscountRowAmount { get; init; }
    public decimal? VatRowAmount { get; init; }

    /// <summary><see cref="TotalAmount"/> does not contain <see cref="DeliveryFee"/>, whose row says so (<see cref="OrderTotalRows"/>).</summary>
    public bool DeliveryFeeOutsideTotal { get; init; }

    public required PaymentMethod PaymentMethod { get; init; }
    public required PaymentStatus PaymentStatus { get; init; }

    /// <summary>The meal card <see cref="PaymentMethod"/> is about, when one is known (WAS-354).</summary>
    public MealCardBrand? MealCardBrand { get; init; }
    public MealCardForm? MealCardForm { get; init; }

    /// <summary>What the customer said they will hand over in cash, with the change; null when there is nothing to say (WAS-410).</summary>
    public CashHandover? Cash { get; init; }

    public required OrderStatus Status { get; init; }
    public required string PlatformStatus { get; init; }

    /// <summary>
    /// The automatic accept's result is unknown (WAS-178): Wasla sends no accept or reject for the order, and the
    /// operator checks it on the provider's panel.
    /// </summary>
    public bool AutoApproveUnconfirmed { get; init; }

    /// <summary>Who takes the order to the customer (WAS-318); null when unknown.</summary>
    public OrderFulfillmentMode? FulfillmentMode { get; init; }

    /// <summary>The code the customer gives to collect a pickup order (WAS-320); null when none was sent.</summary>
    public string? PickupCode { get; init; }

    /// <summary>When the customer is expected to collect a pickup order (WAS-320); null when not stated.</summary>
    public DateTime? PickupAtUtc { get; init; }

    /// <summary>The customer ordered for a later time, <see cref="RequestedTime"/>.</summary>
    public bool IsPreOrder { get; init; }

    /// <summary>The time the platform stated for the order, of a pre-order and a normal order alike; null when none.</summary>
    public OrderRequestedTime? RequestedTime { get; init; }

    /// <summary>The platform courier's expected arrival (WAS-357); null when there is none to show.</summary>
    public OrderCourierArrival? CourierArrival { get; init; }

    /// <summary>The provider's creation time; null when it sent none (WAS-125).</summary>
    public required DateTime? CreatedAtPlatformUtc { get; init; }

    /// <summary>The provider's latest modification time, when it sends one.</summary>
    public required DateTime? PlatformModifiedAtUtc { get; init; }

    /// <summary>Operational order time: <see cref="CreatedAtPlatformUtc"/>, otherwise <see cref="ReceivedAtUtc"/>.</summary>
    public required DateTime OrderedAtUtc { get; init; }

    /// <summary>When Wasla first stored the order.</summary>
    public required DateTime ReceivedAtUtc { get; init; }

    /// <summary>When Wasla last wrote a change to the order, from synchronization or an operator.</summary>
    public required DateTime LastChangedAtUtc { get; init; }
    public required DateTime? AcceptedAtUtc { get; init; }
    public required DateTime? DeliveredAtUtc { get; init; }
    public required DateTime? CancelledAtUtc { get; init; }

    /// <summary>Who ended a cancelled order, as far as Wasla knows (WAS-200); null when unknown or not cancelled.</summary>
    public OrderCancellationOrigin? CancellationOrigin { get; init; }

    public required IReadOnlyList<ItemResult> Items { get; init; }

    /// <summary>What the platform lists as taken out of the order (WAS-375); <see cref="Items"/> holds only what is left.</summary>
    public IReadOnlyList<OrderRemovedItem> RemovedItems { get; init; } = [];

    /// <summary>The notice about products taken out of the order; null when there is none to show.</summary>
    public OrderItemChange? ItemChange { get; init; }

    /// <summary>The total before products were taken out, when it was another one.</summary>
    public decimal? PreviousTotalAmount { get; init; }

    /// <summary>The order's platform and state let the restaurant take a sold-out product out (<see cref="OrderItemRemovals.IsOffered"/>).</summary>
    public bool CanRemoveItems { get; init; }

    /// <summary>
    /// Whether the order shows the button for it. An accepted order does not once its last product is all there is and has to
    /// stay (WAS-404): the dialog could only say no. A new order does, because its dialog leads to the rejection.
    /// </summary>
    public bool OffersItemRemoval =>
        CanRemoveItems
        && (Status == OrderStatus.New || Items.Count > 1 || Items.Any(i => i.Removable.Any && i.Removable.Least < i.Quantity));

    /// <summary>The order has to be accepted before a product can be taken out (<see cref="OrderItemRemovals.HasToBeAcceptedFirst"/>).</summary>
    public bool RemovalNeedsAcceptance { get; init; }

    /// <summary>The last request may be sent again by a person (<see cref="OrderItemRemovals.CanBeSentAgain"/>).</summary>
    public bool CanSendRemovalAgain { get; init; }

    /// <summary>The restaurant can cancel the accepted order now (<see cref="OrderCancellations.Refusal"/>).</summary>
    public bool CanCancel { get; init; }

    /// <summary><see cref="OrderItemRemovals.TokenFor"/> of <see cref="Items"/>.</summary>
    public string ItemsToken { get; init; } = string.Empty;

    public sealed record ItemResult(
        Guid Id,
        string ProductName,
        int Quantity,
        decimal UnitPrice,
        decimal TotalPrice,
        string? Notes,
        IReadOnlyList<OptionResult> Options,
        OrderItemUnavailabilityHandling? UnavailabilityHandling = null)
    {
        /// <summary>
        /// How many units of the line the restaurant may take out (<see cref="OrderItemRemovals.UnitsFor"/>); none while
        /// <see cref="CanRemoveItems"/> is false.
        /// </summary>
        public OrderItemRemovalUnits Removable { get; init; }

        /// <summary>
        /// What the line adds to the order's total. <see cref="TotalPrice"/> is the platform's amount beside the product,
        /// which on Yemeksepeti leaves the paid extras out.
        /// </summary>
        public OrderLineAmount Amount { get; init; }
    }

    public sealed record OptionResult(Guid Id, string Name, decimal Price);
}

