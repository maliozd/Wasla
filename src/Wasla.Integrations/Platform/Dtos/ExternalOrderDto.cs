namespace Wasla.Integrations.Platform.Dtos;

/// <param name="OrderedAtUtc">
/// The order's creation time on the platform, in UTC, exactly as the provider reported it. Null when the payload has
/// none or it cannot be read: a client must not substitute its own clock (WAS-125).
/// </param>
/// <param name="ModifiedAtUtc">The provider's latest modification time for the order, when the payload has one.</param>
/// <param name="DeliveryFee">
/// The delivery fee the platform states (Trendyol GO <c>totalDeliveryPrice</c>), 0 when none. Whether <paramref name="Total"/>
/// includes it differs by platform and is not decided here.
/// </param>
public sealed record ExternalOrderDto(
    ProviderPlatform Platform,
    string ExternalOrderId,
    string ExternalOrderCode,
    DateTime? OrderedAtUtc,
    string CustomerName,
    string CustomerPhone,
    string CustomerAddress,
    decimal Subtotal,
    decimal DeliveryFee,
    decimal ServiceFee,
    decimal Total,
    ProviderPaymentMethod PaymentMethod,
    ProviderPaymentStatus PaymentStatus,
    string ExternalStatus,
    string RawPayloadJson,
    IReadOnlyCollection<ExternalOrderItemDto> Items,
    string? CustomerNote = null,
    DateTime? ModifiedAtUtc = null)
{
    /// <summary>The longest <see cref="ShortOrderCode"/> a client passes on; a longer one is treated as absent.</summary>
    public const int ShortOrderCodeMaxLength = 32;

    /// <summary>
    /// The platform's short code for the order beside <see cref="ExternalOrderCode"/> (WAS-353, Trendyol GO
    /// <c>orderCode</c>, Yemeksepeti <c>shortCode</c>): trimmed text with its leading zeros, never blank and at most
    /// <see cref="ShortOrderCodeMaxLength"/> characters. Null when the payload has none; ingestion then keeps the stored
    /// one. Codes repeat over time, so it never identifies an order.
    /// </summary>
    public string? ShortOrderCode { get; init; }

    /// <summary>
    /// The provider account (Trendyol GO <c>supplierId</c>) the payload says the order belongs to, as text, when the
    /// payload has one. Ingestion compares it with the connection the order was fetched for and refuses a confirmed
    /// mismatch; a missing value is not a mismatch.
    /// </summary>
    public string? ProviderSupplierId { get; init; }

    /// <summary>
    /// The provider store (Trendyol GO <c>storeId</c>) the payload says the order belongs to, as text, when the payload
    /// has one. Compared like <see cref="ProviderSupplierId"/>.
    /// </summary>
    public string? ProviderStoreId { get; init; }

    /// <summary>
    /// The numeric cancellation reason the payload reports, as sent and not yet checked, when it has one (WAS-200).
    /// Ingestion decides whether it can be recorded.
    /// </summary>
    public int? ProviderCancellationReasonCode { get; init; }

    /// <summary>
    /// Directions to the delivery address as the platform sent them (Trendyol GO <c>address.addressDescription</c>,
    /// Yemeksepeti <c>delivery.address.deliveryInstructions</c>), when the order has a delivery address. Never a
    /// provider placeholder text.
    /// </summary>
    public string? CustomerAddressDirections { get; init; }

    /// <summary>
    /// The parts and the location of <see cref="CustomerAddress"/> as the platform sent them (WAS-365). Null when it sent
    /// none, and for an order a platform courier delivers or the customer collects. They follow the address text: an
    /// observation without them clears the stored ones.
    /// </summary>
    public ExternalAddressParts? AddressParts { get; init; }

    /// <summary>
    /// The code to enter after dialling <see cref="CustomerPhone"/> (Trendyol GO <c>address.pinCode</c>), when the
    /// payload has one.
    /// </summary>
    public string? CustomerCallCode { get; init; }

    /// <summary>
    /// The meal card <see cref="PaymentMethod"/> is about (WAS-354): always with <see cref="ProviderPaymentMethod.MealCard"/>
    /// from Trendyol GO, from Yemeksepeti only when its text names one brand (WAS-378), and with an online payment whose
    /// payload names a known brand. It belongs to the payment method: an
    /// observation without it clears the stored one.
    /// </summary>
    public ProviderMealCard? MealCard { get; init; }

    /// <summary>
    /// Who takes the order to the order customer, as the payload states it (WAS-318). Null when the payload does not say:
    /// ingestion then keeps the mode it has stored, and never replaces a known mode with an unknown one.
    /// </summary>
    public ProviderFulfillmentMode? FulfillmentMode { get; init; }

    /// <summary>
    /// When the platform's courier is expected at the restaurant, or that none is assigned (WAS-357), as the payload states
    /// it now: an observation without it clears the stored one. Null for every order another courier or the customer takes.
    /// </summary>
    public ProviderCourierArrival? CourierArrival { get; init; }

    /// <summary>
    /// The code the customer gives to collect a pickup order (WAS-320), when the payload has a non-empty one; at most 64
    /// characters. Null keeps the stored code.
    /// </summary>
    public string? PickupCode { get; init; }

    /// <summary>When the customer is expected to collect a pickup order, in UTC, when the payload states it. Null keeps the stored time.</summary>
    public DateTime? PickupAtUtc { get; init; }

    /// <summary>The longest <see cref="CustomerDoorCode"/> a client passes on; a longer one is treated as absent.</summary>
    public const int CustomerDoorCodeMaxLength = 255;

    /// <summary>
    /// Whether the customer ordered for a later time (Yemeksepeti <c>preOrder</c>). Null when the payload does not say:
    /// ingestion then keeps what it has stored.
    /// </summary>
    public bool? IsPreOrder { get; init; }

    /// <summary>
    /// When the customer expects the delivery, in UTC, when the payload states it (Yemeksepeti
    /// <c>delivery.expectedDeliveryTime</c>). Null keeps the stored time.
    /// </summary>
    public DateTime? ExpectedDeliveryAtUtc { get; init; }

    /// <summary>
    /// When the platform's courier collects the order at the restaurant, in UTC, when the payload states it (Yemeksepeti
    /// <c>delivery.riderPickupTime</c>). Null keeps the stored time.
    /// </summary>
    public DateTime? CourierPickupAtUtc { get; init; }

    /// <summary>
    /// The code to type or the name to ring at the customer's door (Yemeksepeti <c>delivery.address.intercom</c>), without
    /// a label: trimmed, never blank and at most <see cref="CustomerDoorCodeMaxLength"/> characters. Null keeps the stored
    /// one.
    /// </summary>
    public string? CustomerDoorCode { get; init; }

    /// <summary>
    /// The order's VAT as the provider states it (Yemeksepeti <c>price.vatTotal</c>), never negative. It says nothing
    /// about whether the item prices include it. Null keeps the stored amount.
    /// </summary>
    public decimal? VatAmount { get; init; }

    /// <summary>
    /// The sum of the discounts on the whole order (Yemeksepeti <c>discounts</c>, Trendyol GO <c>coupon</c> and
    /// <c>promotions</c>), always positive: an order without one has null, never 0. It says nothing about whether the item
    /// prices already have it taken off. Null keeps the stored amount.
    /// </summary>
    public decimal? DiscountAmount { get; init; }

    /// <summary>
    /// The number the platform gives the customer's order, when the payload states one. Trendyol GO keeps it when it
    /// replaces an order's package (<see cref="IsReplacedPackage"/>), so it finds the order a new package belongs to.
    /// </summary>
    public string? ProviderOrderNumber { get; init; }

    /// <summary>
    /// This package is closed because products were taken out of the order, and what is left goes on in a new package
    /// (<see cref="TrendyolGo.TrendyolGoReplacedPackages"/>). It is not a cancellation of the order.
    /// </summary>
    public bool IsReplacedPackage { get; init; }
}
