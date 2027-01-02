using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// A normalized order, aggregated from a specific food-delivery platform.
/// Exactly one of these exists per (Platform, ExternalOrderId) tuple, enforced
/// by a unique index on IdempotencyKey.
/// </summary>
public class Order : BaseEntity
{
    public FoodPlatform Platform { get; set; }

    /// <summary>
    /// The order's ID in the external platform's system.
    /// </summary>
    public string ExternalOrderId { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable order code the restaurant sees (e.g. "YS-12345").
    /// </summary>
    public string ExternalOrderCode { get; set; } = string.Empty;

    /// <summary>
    /// The platform's short code for the order (WAS-353, Trendyol GO <c>orderCode</c>, e.g. "1E1" or "047", and Yemeksepeti
    /// <c>shortCode</c>), kept as text exactly as sent, beside the long number in <see cref="ExternalOrderCode"/>. Null when the platform sends none and
    /// for orders stored before Wasla recorded it. Codes repeat over time: never an identity or an idempotency key.
    /// </summary>
    public string? ShortOrderCode { get; set; }

    /// <summary>
    /// The restaurant's own number for the order (WAS-358), shared by all its platforms and shown above the platform's
    /// codes. Given once, in the transaction that first stores the order, and never changed afterwards. Null for orders
    /// stored before Wasla gave numbers: never backfilled. For people only, never an identity: provider calls, links and
    /// idempotency use <see cref="ExternalOrderId"/>, <see cref="IdempotencyKey"/> and the order's Id.
    /// </summary>
    public int? WaslaOrderNumber { get; set; }

    /// <summary>
    /// The sequence <see cref="WaslaOrderNumber"/> was given in, set together with it: 0 for counting on, otherwise the
    /// numbering day as yyyyMMdd. A number is unique within its sequence; the same daily number comes back another day.
    /// </summary>
    public int? WaslaOrderNumberSequence { get; set; }

    /// <summary>
    /// SHA-256 hash of "{Platform}:{ExternalOrderId}".
    /// Enforces idempotency on upsert.
    /// </summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    // --- The provider store the order was imported under (WAS-241) ---

    /// <summary>
    /// The <see cref="PlatformConnection.StoreId"/> of the connection this order was imported under, as that connection
    /// had it when it fetched the order. Written once, when the order is first stored, and never changed afterwards:
    /// an order action is sent to the provider only while the platform's connection still has this store and
    /// <see cref="SupplierId"/>. Null for orders stored before Wasla recorded it.
    /// </summary>
    public string? StoreId { get; set; }

    /// <summary>
    /// The <see cref="PlatformConnection.SupplierId"/> of the connection this order was imported under, recorded with
    /// <see cref="StoreId"/>. Null when that connection had none, and for orders stored before Wasla recorded it
    /// (then <see cref="StoreId"/> is null too).
    /// </summary>
    public string? SupplierId { get; set; }

    public OrderStatus InternalStatus { get; set; } = OrderStatus.New;

    /// <summary>
    /// Who takes the order to the order customer, as the provider stated it (WAS-318): the platform's courier, the
    /// restaurant's courier, or the customer at the restaurant ("Gel Al"). Set when the order is stored and from every
    /// later full observation that states it; an observation that does not state it keeps the stored value, so a known
    /// mode is never replaced by an unknown one. Null means unknown, as for every order stored before it was recorded.
    /// </summary>
    public OrderFulfillmentMode? FulfillmentMode { get; set; }

    /// <summary>
    /// The code the customer gives at the restaurant to collect a pickup order, as the provider sent it (WAS-320,
    /// Yemeksepeti <c>pickup.pickupCode</c>). Null when the provider sent none or an empty one. Shown on the order detail.
    /// </summary>
    public string? PickupCode { get; set; }

    /// <summary>
    /// When the customer is expected to collect a pickup order, as the provider stated it (WAS-320, Yemeksepeti
    /// <c>pickup.pickupTime</c>). Null when none was sent: the order is then to be prepared as soon as possible.
    /// </summary>
    public DateTime? PickupAt { get; set; }

    /// <summary>
    /// The customer ordered for a later time, as the platform stated it (Yemeksepeti <c>preOrder</c>). The time itself is
    /// <see cref="CourierPickupAt"/>, <see cref="ExpectedDeliveryAt"/> or <see cref="PickupAt"/>
    /// (<c>OrderRequestedTime</c>). False when the platform did not say so, and for every order stored before Wasla
    /// recorded it. Shown to people only: no automation reads it.
    /// </summary>
    public bool IsPreOrder { get; set; }

    /// <summary>
    /// When the customer expects the delivery (UTC), as the platform stated it (Yemeksepeti
    /// <c>delivery.expectedDeliveryTime</c>), for a pre-order and a normal order alike. Null when none was sent.
    /// </summary>
    public DateTime? ExpectedDeliveryAt { get; set; }

    /// <summary>
    /// When the platform's courier collects the order at the restaurant (UTC), as the platform stated it (Yemeksepeti
    /// <c>delivery.riderPickupTime</c>). Null when none was sent, as for an order the restaurant delivers itself.
    /// </summary>
    public DateTime? CourierPickupAt { get; set; }

    /// <summary>
    /// What the platform last said about its courier's way to the restaurant (WAS-357, Trendyol GO <c>pickupEtaState</c>;
    /// WAS-376, <c>isCourierNearby</c> and Yemeksepeti's courier notices).
    /// Null when it said nothing usable, and for an order the platform's courier does not collect. An estimate only: shown
    /// to people through <c>OrderCourierArrival</c>, and no status, sound, receipt or automation reads it.
    /// </summary>
    public OrderCourierArrivalState? CourierArrivalState { get; set; }

    /// <summary>
    /// The earliest expected arrival (UTC), set exactly with <see cref="OrderCourierArrivalState.Estimated"/>. It may lie up
    /// to a minute from the platform's newest estimate, because smaller shifts are not written.
    /// </summary>
    public DateTime? CourierArrivalEarliestAt { get; set; }

    /// <summary>The latest expected arrival (UTC), set with <see cref="CourierArrivalEarliestAt"/>.</summary>
    public DateTime? CourierArrivalLatestAt { get; set; }

    /// <summary>
    /// When the newest applied notice about the waiting courier happened (UTC, WAS-376, Yemeksepeti <c>occurredAt</c>), so an
    /// older one that arrives late does not undo it. Null when none stated its time.
    /// </summary>
    public DateTime? CourierWaitingNoticeAt { get; set; }

    /// <summary>
    /// The status an operator's lifecycle step was moving the order to when its provider call started, while the call's
    /// result is not recorded (WAS-320). Written, and committed on its own, before the call; cleared by the write that
    /// records the step, and when the call certainly did not reach the provider. While it names the step the order is
    /// waiting for, the step is never sent again: its result is unknown, and only a provider status settles the order.
    /// </summary>
    public OrderStatus? ProviderCallTarget { get; set; }

    /// <summary>When the provider call of <see cref="ProviderCallTarget"/> started.</summary>
    public DateTime? ProviderCallStartedAt { get; set; }

    /// <summary>
    /// Raw status string from the platform, kept for debugging and audit.
    /// </summary>
    public string PlatformStatus { get; set; } = string.Empty;

    // --- End-customer (food orderer) data ---
    // CustomerName, CustomerPhone, and CustomerAddress refer to the restaurant's own
    // end customer who placed the order, not the SaaS tenant/business using Wasla.

    /// <summary>
    /// Name of the end customer who placed the food order (not the restaurant tenant).
    /// Keep Customer terminology for order-level recipient fields.
    /// </summary>
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>
    /// Phone number of the end customer who placed the food order (not the restaurant tenant).
    /// Keep Customer terminology for order-level recipient fields.
    /// </summary>
    public string CustomerPhone { get; set; } = string.Empty;

    /// <summary>
    /// Delivery or contact address of the end customer who placed the food order (not the restaurant tenant).
    /// Keep Customer terminology for order-level recipient fields.
    /// </summary>
    public string CustomerAddress { get; set; } = string.Empty;

    /// <summary>
    /// Directions to the end customer's delivery address as the platform sent them, such as "back entrance, 3rd floor"
    /// (Trendyol GO <c>address.addressDescription</c>, Yemeksepeti <c>delivery.address.deliveryInstructions</c>, WAS-330).
    /// Null when the platform sent none, and for every order stored before Wasla recorded it: never backfilled.
    /// </summary>
    public string? CustomerAddressDirections { get; set; }

    // The parts of CustomerAddress and its location as the platform sent them (WAS-365), for an order the restaurant
    // delivers. Each is null when the platform sent none, and for every order stored before Wasla recorded them: never
    // backfilled, and never read out of a free text. No screen, receipt or API shows them yet. Personal data like the
    // address: never logged.

    /// <summary>The street name (Yemeksepeti <c>street</c>). Trendyol GO sends its address as one text, so it has none.</summary>
    public string? CustomerAddressStreet { get; set; }

    /// <summary>The house number on the street (Yemeksepeti <c>number</c>).</summary>
    public string? CustomerAddressHouseNumber { get; set; }

    /// <summary>The building's name or number (Yemeksepeti <c>building</c>, Trendyol GO <c>apartmentNumber</c>).</summary>
    public string? CustomerAddressBuilding { get; set; }

    public string? CustomerAddressEntrance { get; set; }
    public string? CustomerAddressFloor { get; set; }

    /// <summary>The flat (Yemeksepeti <c>flatNumber</c>, Trendyol GO <c>doorNumber</c>).</summary>
    public string? CustomerAddressFlat { get; set; }

    /// <summary>The neighbourhood or delivery area (Yemeksepeti <c>deliveryArea</c>, Trendyol GO <c>neighborhood</c>).</summary>
    public string? CustomerAddressArea { get; set; }

    /// <summary>The wider area (Yemeksepeti <c>deliveryMainArea</c>, Trendyol GO <c>district</c>).</summary>
    public string? CustomerAddressMainArea { get; set; }

    public string? CustomerAddressCity { get; set; }
    public string? CustomerAddressPostcode { get; set; }

    /// <summary>The latitude of the address in degrees, set exactly when <see cref="CustomerAddressLongitude"/> is.</summary>
    public decimal? CustomerAddressLatitude { get; set; }

    public decimal? CustomerAddressLongitude { get; set; }

    /// <summary>An https link to the address on a map. No platform sends one today, so it is always null.</summary>
    public string? CustomerAddressMapUrl { get; set; }

    /// <summary>
    /// The code to enter after dialling <see cref="CustomerPhone"/> to reach the end customer (Trendyol GO
    /// <c>address.pinCode</c>, WAS-330). There <see cref="CustomerPhone"/> is the platform's call-centre or pool number,
    /// never the customer's own. Null when the platform sent none.
    /// </summary>
    public string? CustomerCallCode { get; set; }

    /// <summary>
    /// The code to type or the name to ring at the end customer's door, as the platform sent it and without a label
    /// (Yemeksepeti <c>delivery.address.intercom</c>). Null when the platform sent none, and for every order stored before
    /// Wasla recorded it.
    /// </summary>
    public string? CustomerDoorCode { get; set; }

    /// <summary>
    /// Order-level instruction from the end customer, such as a delivery or preparation request.
    /// This is not an item note. Item instructions stay on <see cref="OrderItem.Notes"/>.
    /// </summary>
    public string? CustomerNote { get; set; }

    /// <summary>
    /// When Wasla removed the order's personal data for good (WAS-369): the fields above, the pickup code, the item notes,
    /// <see cref="RawPayloadJson"/> and the same data in the order's stored receipts. Null while the order still has what
    /// the platform sent. Once set it stays: no later observation of the platform brings the data back, and the screens say
    /// that it was removed instead of showing an order without a customer.
    /// </summary>
    public DateTime? CustomerDataRemovedAt { get; set; }

    // --- Money ---

    public decimal TotalAmount { get; set; }

    /// <summary>
    /// The delivery fee as the platform stated it (Trendyol GO <c>totalDeliveryPrice</c>), 0 when none. Whether
    /// <see cref="TotalAmount"/> includes it differs by platform; the screens find it out from the amounts
    /// (<c>OrderTotalRows</c>).
    /// </summary>
    public decimal DeliveryFee { get; set; }
    public decimal ServiceFee { get; set; }

    /// <summary>
    /// The order's VAT as the platform stated it (Yemeksepeti <c>price.vatTotal</c>). Whether the item prices include it
    /// differs by order, so it is shown only where it explains the total (<c>OrderTotalRows</c>) and never added to
    /// <see cref="TotalAmount"/>, which stays the platform's amount. Null when the platform sent none.
    /// </summary>
    public decimal? VatAmount { get; set; }

    /// <summary>
    /// The discounts on the whole order as the platform stated them (Yemeksepeti <c>discounts</c>, Trendyol GO <c>coupon</c>
    /// and <c>promotions</c>), as a positive sum.
    /// Shown like <see cref="VatAmount"/>, only where it explains the total, and never taken off <see cref="TotalAmount"/>.
    /// Null when the platform stated none.
    /// </summary>
    public decimal? DiscountAmount { get; set; }

    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.Unknown;
    public PaymentStatus PaymentStatus { get; set; } = PaymentStatus.Unknown;

    /// <summary>
    /// Whose meal card pays the order (WAS-354): with <see cref="PaymentMethod.MealCard"/> at the door, or with
    /// <see cref="PaymentMethod.OnlinePayment"/> when the platform named it. Null when no known card is named, and for every
    /// order stored before Wasla recorded it.
    /// </summary>
    public MealCardBrand? MealCardBrand { get; set; }

    /// <summary>What the customer shows at the door, beside <see cref="MealCardBrand"/>; null for an online payment and when the platform did not say.</summary>
    public MealCardForm? MealCardForm { get; set; }

    /// <summary>
    /// The cash the customer said they will hand over, so that change is brought along; null when they said nothing. Only an
    /// order of the restaurant's own page has it. The change is not stored (<c>CashHandover</c>).
    /// </summary>
    public decimal? CashGiven { get; set; }

    // --- Timestamps (all UTC) ---

    /// <summary>
    /// When the order was created on the platform, as the provider reported it (Trendyol GO <c>packageCreationDate</c>).
    /// Null when the provider sent no plausible creation time: Wasla never fills it from its own clock.
    /// </summary>
    public DateTime? CreatedAtPlatform { get; set; }

    /// <summary>
    /// The provider's latest modification time for the order (Trendyol GO <c>packageModificationDate</c>), when it sends one.
    /// </summary>
    public DateTime? PlatformModifiedAt { get; set; }

    /// <summary>
    /// When Wasla first stored this order. Set once on insert; later synchronization never changes it.
    /// </summary>
    public DateTime ReceivedAt { get; set; }

    /// <summary>
    /// The operational order time (WAS-125): <see cref="CreatedAtPlatform"/> when the provider supplied it, otherwise
    /// <see cref="ReceivedAt"/>. Computed and stored by the database; Orders, Dashboard and Live Screen sort, filter
    /// and count by it. Read <see cref="CreatedAtPlatform"/> to know whether it is the provider's time.
    /// </summary>
    public DateTime OrderedAt { get; private set; }

    // Milestones: each is set once, with its source in the same write (WAS-201). A null source means unknown: the time
    // was stored before sources were recorded. Nothing is inferred or backfilled.

    public DateTime? AcceptedAt { get; set; }
    public OrderMilestoneSource? AcceptedAtSource { get; set; }

    /// <summary>When the order became <see cref="OrderStatus.ReadyForPickup"/>. Null when it skipped that status or the time is unknown.</summary>
    public DateTime? ReadyAt { get; set; }
    public OrderMilestoneSource? ReadyAtSource { get; set; }

    /// <summary>
    /// When the order left the restaurant with a courier (<see cref="OrderStatus.OnTheWay"/>). Null when it skipped that
    /// status or the time is unknown. An order the customer collects has none: its handover is <see cref="DeliveredAt"/>.
    /// </summary>
    public DateTime? OnTheWayAt { get; set; }
    public OrderMilestoneSource? OnTheWayAtSource { get; set; }

    public DateTime? DeliveredAt { get; set; }
    public OrderMilestoneSource? DeliveredAtSource { get; set; }

    public DateTime? CancelledAt { get; set; }
    public OrderMilestoneSource? CancelledAtSource { get; set; }

    // --- How a cancelled order ended (WAS-200). All null means unknown; never inferred or backfilled. ---

    /// <summary>
    /// Who initiated the cancellation, as far as Wasla knows. Written once, in the write that makes the order
    /// <see cref="OrderStatus.Cancelled"/>. Null means unknown. <see cref="InternalStatus"/> remains the outcome.
    /// </summary>
    public OrderCancellationOrigin? CancellationOrigin { get; set; }

    /// <summary>The platform whose list <see cref="CancellationReasonCode"/> belongs to; set exactly when the code is.</summary>
    public FoodPlatform? CancellationReasonPlatform { get; set; }

    /// <summary>
    /// The platform's own reason code, for example Trendyol GO 621, or Wasla's for an order of the restaurant's own channel.
    /// With <see cref="OrderCancellationOrigin.OperatorRejected"/> and <see cref="OrderCancellationOrigin.OperatorCancelled"/>
    /// it is the reason the operator chose; with any other origin it is the reason the provider reported. A number on
    /// purpose: free-text reasons and customer data have no place here. Null when no reason is known.
    /// </summary>
    public int? CancellationReasonCode { get; set; }

    // --- Sold-out products taken out of the order (WAS-375) ---

    /// <summary>The restaurant's open request to take products out of the order; null when there is none.</summary>
    public OrderItemRemovalState? ItemRemovalState { get; set; }

    /// <summary>When the provider was asked; set with <see cref="ItemRemovalState"/>.</summary>
    public DateTime? ItemRemovalRequestedAt { get; set; }

    /// <summary>When the request was last sent: an order read later than this shows its result.</summary>
    public DateTime? ItemRemovalSentAt { get; set; }

    /// <summary>The lines and units of the open request, as JSON (<c>OrderItemRemovals</c>): product names and counts only.</summary>
    public string? ItemRemovalRequestJson { get; set; }

    /// <summary>
    /// The units taken out of the order since it was placed, as JSON (<c>OrderItemRemovals</c>), whoever took them out.
    /// <see cref="Items"/> holds only what is left. Null when there are none.
    /// </summary>
    public string? RemovedItemsJson { get; set; }

    /// <summary>When Wasla last saw the provider report fewer units of an order it already had; null when it never did.</summary>
    public DateTime? ItemsChangedAt { get; set; }

    /// <summary><see cref="TotalAmount"/> before the first such change; set with <see cref="ItemsChangedAt"/>.</summary>
    public decimal? TotalBeforeItemsChanged { get; set; }

    /// <summary>
    /// The provider closed the order's package because products were taken out, and the package that goes on with the rest has
    /// not been seen yet. The order is not cancelled; cleared when it moves to the new package.
    /// </summary>
    public DateTime? PackageClosedAt { get; set; }

    /// <summary>
    /// When the order last moved to a new package of the provider: <see cref="ExternalOrderId"/> is then not the id the order
    /// came with (<see cref="OrderPreviousPackage"/>), and <see cref="CreatedAtPlatform"/> stays the first package's time.
    /// </summary>
    public DateTime? PackageReplacedAt { get; set; }

    /// <summary>
    /// A new package starts as a new order on the platform. The step Wasla still has to report for it so that the platform
    /// knows what the restaurant has already done: <see cref="OrderStatus.Preparing"/> (accepted) or
    /// <see cref="OrderStatus.ReadyForPickup"/>; null when nothing is owed.
    /// </summary>
    public OrderStatus? PackageStepDue { get; set; }

    /// <summary>How often <see cref="PackageStepDue"/> was sent, counted before each call, so a restart does not begin again.</summary>
    public int PackageStepTries { get; set; }

    /// <summary>When it was last sent.</summary>
    public DateTime? PackageStepTriedAt { get; set; }

    /// <summary>
    /// A new receipt is owed because the printed one shows products that were taken out. Set in the write that changes the
    /// items, when automatic receipts are on and the order already has a receipt; cleared like <see cref="FirstReceiptDue"/>.
    /// </summary>
    public bool ChangedReceiptDue { get; set; }

    /// <summary>
    /// Raw JSON payload from the platform. Priceless when debugging weird cases
    /// or when a platform silently changes their API.
    /// </summary>
    public string RawPayloadJson { get; set; } = string.Empty;

    /// <summary>
    /// Per-order change sequence for live Live Screen invalidation (WAS-24). 1 when the order is stored; every later
    /// write that changes the order adds one with an atomic <c>ChangeVersion + 1</c> in the same transaction as the
    /// change, so it only grows, two changes never share a value, and a snapshot that shows version N includes every
    /// change up to N. Orders stored before it existed have 0 until their next change.
    /// </summary>
    public long ChangeVersion { get; set; }

    // --- New-order automation that must survive a stopped process (WAS-178) ---

    /// <summary>
    /// The automatic approval still pending for this order, or null when none is. Written with the order when it is
    /// stored, only for a Live tenant with Auto Approve on and a New order, so an order that arrived during Setup is
    /// never approved automatically later. Cleared by every write that moves the order out of New.
    /// </summary>
    public OrderAutoApproveState? AutoApproveState { get; set; }

    /// <summary>When the provider accept call of the automatic approval started; set with <see cref="OrderAutoApproveState.Calling"/>.</summary>
    public DateTime? AutoApproveCallStartedAt { get; set; }

    /// <summary>
    /// The first automatic receipt is owed once the order is accepted. Set in the write that stores or accepts the order,
    /// when the tenant is Live with automatic receipts on. Cleared in the transaction that creates the first receipt or
    /// finds that the order already has one, or when the order ends without being accepted.
    /// </summary>
    public bool FirstReceiptDue { get; set; }

    // --- Relations ---

    public List<OrderItem> Items { get; set; } = new();
}
