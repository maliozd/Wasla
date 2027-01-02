using Wasla.Application.Orders;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The customer's side of the own channel (WAS-416, WAS-418, WAS-419): the published menu, placing an order and following
/// it. Its callers are anonymous, so it checks everything itself; the tenant comes from the host name.
/// </summary>
public interface IOwnChannelStorefront
{
    /// <summary>
    /// Whether orders can arrive from the restaurant's own page: released, with the right, and published. The opening hours
    /// do not count, as for a platform. The panel asks it before it says that no order can arrive.
    /// </summary>
    Task<bool> TakesOrdersAsync(Guid tenantId, CancellationToken ct);

    /// <summary>The page as a customer may see it, or null when the restaurant has no published page.</summary>
    Task<StorefrontView?> ReadAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// The page as its customers would see it, for the restaurant itself: also before it is published, half filled, and outside
    /// the opening hours, when <see cref="StorefrontView.IsOpen"/> is true as well. The caller checks who asks.
    /// </summary>
    Task<StorefrontView> PreviewAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Places an order, priced and checked against the catalog and the settings as they are now. The same
    /// <see cref="StorefrontOrderRequest.SubmissionKey"/> always means the same order: sent again, it answers with the order
    /// that was stored, also after the page was closed.
    /// </summary>
    Task<StorefrontOrderResult> PlaceOrderAsync(Guid tenantId, StorefrontOrderRequest request, CancellationToken ct);

    /// <summary>
    /// The order behind a status key, or null for a key that is wrong, of another restaurant or too old. It needs neither
    /// the right nor a published page, so a customer can follow an order that was placed before the page closed.
    /// </summary>
    Task<StorefrontOrderStatus?> ReadOrderAsync(Guid tenantId, string? statusKey, CancellationToken ct);

    /// <summary>
    /// A product's photo (WAS-427), or null when the restaurant has no published page, or the product is hidden, gone or has
    /// no photo.
    /// </summary>
    /// <param name="large">For the product window; otherwise for a row of the menu.</param>
    Task<ProductPhotoContent?> ReadPhotoAsync(Guid tenantId, Guid productId, bool large, CancellationToken ct);
}

/// <param name="IsOpen">Within the opening hours; otherwise the menu is shown and no order is taken.</param>
/// <param name="Today">The opening hours of today, or null for a closed day.</param>
/// <param name="PrivacyNoticeUrl">Always there on a published page; a preview may be older than the notice.</param>
/// <param name="Photos">The photos of the menu's products.</param>
public sealed record StorefrontView(
    bool IsOpen,
    OwnChannelDayHours? Today,
    OwnChannelSettingsInput Settings,
    IReadOnlyList<CatalogCategoryView> Menu,
    string? PrivacyNoticeUrl,
    IReadOnlyList<StorefrontPhoto> Photos);

/// <param name="Version">Changes with the photo, so a browser may keep an address that holds it for good.</param>
public sealed record StorefrontPhoto(Guid ProductId, string Version);

/// <param name="MealCard">With <see cref="PaymentMethod.MealCard"/>, whose card; otherwise ignored.</param>
/// <param name="CashGiven">With <see cref="PaymentMethod.Cash"/>, what the customer will hand over, or null when they did not say; otherwise ignored.</param>
/// <param name="ShownTotal">What the customer saw as the total, fee included. Another total stores nothing.</param>
public sealed record StorefrontOrderRequest(
    string? SubmissionKey,
    OrderFulfillmentMode? Mode,
    PaymentMethod? Payment,
    MealCardBrand? MealCard,
    decimal? CashGiven,
    string? CustomerName,
    string? CustomerPhone,
    string? Area,
    string? Address,
    string? Directions,
    string? Note,
    decimal? ShownTotal,
    IReadOnlyList<OwnChannelCartLine>? Lines);

/// <param name="StatusKey">Opens the order's status page; only with <see cref="StorefrontOrderOutcome.Placed"/>.</param>
/// <param name="InvalidFields">With <see cref="StorefrontOrderOutcome.Invalid"/>, the fields to correct.</param>
public sealed record StorefrontOrderResult(
    StorefrontOrderOutcome Outcome,
    string? StatusKey = null,
    IReadOnlyList<StorefrontField>? InvalidFields = null);

public enum StorefrontOrderOutcome
{
    Placed = 1,

    /// <summary>The page takes no orders: the right ended, the restaurant stopped it or it was never published.</summary>
    Closed = 2,
    OutsideHours = 3,
    Invalid = 4,

    /// <summary>A product, an option, a price or the fee is not what the customer saw; the page reads the menu again.</summary>
    MenuChanged = 5,
    BelowMinimum = 6,

    /// <summary>The phone number or the restaurant has too many orders waiting for an answer.</summary>
    TooManyWaiting = 7
}

public enum StorefrontField
{
    Mode = 1,
    Payment = 2,
    CustomerName = 3,
    CustomerPhone = 4,
    Area = 5,
    Address = 6,
    Directions = 7,
    Note = 8,
    MealCard = 9,

    /// <summary>The cash the customer will hand over is less than the total, or no amount.</summary>
    CashGiven = 10
}

/// <summary>An order as its customer sees it. It carries no name, phone number or address of the customer.</summary>
/// <param name="AnswerDueAtUtc">While the order waits: until when the restaurant may answer.</param>
/// <param name="Photos">
/// The ordered products' photos as they are now, each once, in the order of the lines. A product without a photo, or one that
/// was hidden or removed since, has none, and so has every product once the page is closed: its photos are not served then.
/// </param>
public sealed record StorefrontOrderStatus(
    int? Number,
    DateTime PlacedAtUtc,
    OrderStatus Status,
    OrderFulfillmentMode? Mode,
    PaymentMethod Payment,
    MealCardBrand? MealCard,
    CashHandover? Cash,
    DateTime? AnswerDueAtUtc,
    OrderCancellationOrigin? CancellationOrigin,
    int? CancellationReasonCode,
    decimal DeliveryFee,
    decimal Total,
    string? RestaurantPhone,
    string? PickupAddress,
    IReadOnlyList<StorefrontOrderStatusLine> Lines,
    IReadOnlyList<StorefrontPhoto> Photos);

public sealed record StorefrontOrderStatusLine(string Name, int Quantity, decimal Total, IReadOnlyList<string> Options);
