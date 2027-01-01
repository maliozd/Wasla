using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Reads a connection's menu for the menu screen (WAS-274; decision record
/// <c>docs/integrations/platform-store-management.md</c>, "M1 scope" and "Screens and live updates"). The menu is read
/// live from the provider through the tenant's own connection; Wasla stores no catalog. A short in-memory cache, keyed by
/// tenant and connection, serves repeated opens and is cleared after every command on that connection.
/// </summary>
/// <remarks>
/// <para>
/// Every read is checked first, before any provider call: the tenant's Orders assignment
/// (<see cref="IPlatformManagementGate"/>), the connection (this tenant's, active) and the platform's menu capability.
/// The caller has already applied the <c>CanManagePlatformStoreAndMenu</c> policy.
/// </para>
/// <para>
/// A product's sale status comes only from a provider read, never from what a user asked for: the menu read
/// (<see cref="PlatformMenuOverview.ReadAt"/>), or a later read of a command's own. What Wasla stored about a product's
/// requests (<see cref="PlatformMenuProductOverview.Request"/>) is read for the whole menu together, never with a query per
/// product.
/// </para>
/// <para>
/// A fresh menu read is handed to <see cref="IPlatformTargetObservationRecorder"/>, the one place observations and drift
/// are recorded, which keeps it for the products that have a state row. A cached menu and a failed read record nothing.
/// </para>
/// <para>
/// When two reads of a connection overlap, the one that started later counts, whichever ends first: the other neither
/// replaces it in the stored state nor in the cache.
/// </para>
/// <para>
/// The provider's request budget is shared by every tenant (WAS-297). A process sends one menu read per tenant and
/// connection at a time: a read that comes while one is under way waits for it and shows its result. A Refresh reads the
/// provider again only when the last attempt started at least the configured refresh interval ago; before that it shows
/// the last read (<see cref="PlatformMenuReadResult.NextRefreshAt"/>). After a failed attempt every read waits the
/// interval and gets that failure. A command on the connection still makes the next read ask the provider.
/// </para>
/// </remarks>
public interface IPlatformMenuQuery
{
    Task<PlatformMenuReadResult> ReadMenuAsync(PlatformMenuReadRequest request, CancellationToken ct);

    /// <summary>
    /// What Wasla stored about one product of the connection's current store, without a provider call and without the
    /// cache (WAS-280): its last observation and its request state with the latest command. The menu screen follows a
    /// command under way with it. The checks of <see cref="ReadMenuAsync"/> come first, in the same order; a product Wasla
    /// never changed is answered as read, with nothing stored.
    /// </summary>
    Task<PlatformStoredProductResult> ReadStoredProductAsync(PlatformStoredProductRequest request, CancellationToken ct);

    /// <summary>
    /// What Wasla stored about one product's price on the connection's current store (WAS-295): its latest price command
    /// and the last price a provider read showed for it, without a provider call and without the cache. The menu screen
    /// follows a price request under way with it. The checks of <see cref="ReadMenuAsync"/> come first, in the same order.
    /// </summary>
    Task<PlatformStoredPriceResult> ReadStoredPriceAsync(PlatformStoredProductRequest request, CancellationToken ct);
}

/// <summary>
/// The answer to <see cref="IPlatformMenuQuery.ReadStoredPriceAsync"/>. When the answer is
/// <see cref="PlatformMenuReadAnswer.Read"/>, <see cref="Latest"/> is the product's latest price command of the current
/// store (null when it has none) and <see cref="Observed"/> the last price a provider read showed for it (null when none).
/// </summary>
public sealed record PlatformStoredPriceResult(
    PlatformMenuReadAnswer Answer,
    PlatformPriceObservation? Observed = null,
    PlatformPriceCommandSummary? Latest = null);

/// <summary>A request to read the menu of <paramref name="ConnectionId"/>.</summary>
/// <param name="TenantId">The tenant resolved on the server, never one from the request.</param>
/// <param name="Refresh">
/// True when the operator asked for a fresh read: the cached read is used only while it is younger than the refresh
/// interval, and a provider read replaces it.
/// </param>
public sealed record PlatformMenuReadRequest(Guid TenantId, Guid ConnectionId, bool Refresh = false);

/// <summary>A request to read what Wasla stored about <paramref name="ProductId"/> of <paramref name="ConnectionId"/>.</summary>
/// <param name="TenantId">The tenant resolved on the server, never one from the request.</param>
/// <param name="ProductId">The provider's product id, exactly as a sale status command takes it.</param>
public sealed record PlatformStoredProductRequest(Guid TenantId, Guid ConnectionId, string ProductId);

/// <summary>
/// The answer to <see cref="IPlatformMenuQuery.ReadStoredProductAsync"/>. <see cref="Request"/> is set exactly when the
/// answer is <see cref="PlatformMenuReadAnswer.Read"/>; <see cref="Observed"/> then holds the product's last provider read
/// under the current store, or null when there is none.
/// </summary>
public sealed record PlatformStoredProductResult(
    PlatformMenuReadAnswer Answer,
    PlatformTargetObservation? Observed = null,
    PlatformTargetRequestView? Request = null);

/// <summary>What became of a menu read.</summary>
public enum PlatformMenuReadAnswer
{
    /// <summary>
    /// The tenant is not an active Wasla Orders tenant. The default value, so an unset answer
    /// refuses. Web answers it as not found.
    /// </summary>
    NotAvailable = 0,

    /// <summary>No such connection for this tenant. Another tenant's connection id gets this same answer.</summary>
    ConnectionNotFound = 1,

    /// <summary>The connection is the tenant's, but it is not active. Nothing was read.</summary>
    ConnectionInactive = 2,

    /// <summary>The connection's platform does not offer menu management. Nothing was read.</summary>
    CapabilityNotSupported = 3,

    /// <summary>The provider read did not succeed: <see cref="PlatformMenuReadResult.Failure"/> says how.</summary>
    ReadFailed = 4,

    /// <summary>The menu was read: <see cref="PlatformMenuReadResult.Menu"/> holds it.</summary>
    Read = 5
}

/// <summary>Why a provider read of the menu did not succeed, without provider text.</summary>
public enum PlatformMenuReadFailure
{
    /// <summary>No usable answer: a timeout, a dropped connection, a 5xx or an answer that could not be read.</summary>
    Unknown = 0,

    /// <summary>The provider throttled the read (429), or Wasla's own limit for menu calls was reached.</summary>
    Throttled = 1,

    /// <summary>The provider refused the connection's credentials (401 or 403).</summary>
    AuthFailed = 2,

    /// <summary>The platform does not offer the menu call for this store (a plain-text 404).</summary>
    NotSupported = 3,

    /// <summary>The provider refused the request (another 4xx).</summary>
    Rejected = 4
}

/// <summary>The answer to a menu read. <see cref="Menu"/> is set exactly when <see cref="Answer"/> is <see cref="PlatformMenuReadAnswer.Read"/>.</summary>
public sealed record PlatformMenuReadResult(
    PlatformMenuReadAnswer Answer,
    FoodPlatform? Platform = null,
    PlatformMenuOverview? Menu = null,
    PlatformMenuReadFailure Failure = PlatformMenuReadFailure.Unknown)
{
    /// <summary>Whether the connection's platform offers one product's price change (<see cref="IPlatformProductPriceCommandService"/>).</summary>
    public bool SupportsPrice { get; init; }

    /// <summary>
    /// Set when the provider was not read because of the refresh interval (WAS-297): a Refresh that got the last read, or a
    /// read after a failed attempt that got that read or failure. When the provider is read again (UTC). Null otherwise.
    /// </summary>
    public DateTime? NextRefreshAt { get; init; }
}

/// <summary>
/// A connection's menu as one provider read reported it, grouped by section in the platform's order.
/// </summary>
/// <param name="ReadAt">When the provider read started (UTC). A cached menu keeps the time of its read.</param>
/// <param name="FromCache">True when the read came from the short cache rather than a request made now.</param>
/// <param name="Sections">The sections that list at least one product, in the platform's order.</param>
/// <param name="UnsectionedProducts">Products that no section lists, in the platform's order.</param>
public sealed record PlatformMenuOverview(
    DateTime ReadAt,
    bool FromCache,
    IReadOnlyList<PlatformMenuSectionOverview> Sections,
    IReadOnlyList<PlatformMenuProductOverview> UnsectionedProducts)
{
    /// <summary>Every product, once, whatever the number of sections that list it.</summary>
    public int ProductCount { get; init; }

    /// <summary>
    /// The option groups of the menu in the platform's order (WAS-425). A product names its own with
    /// <see cref="PlatformMenuProductOverview.OptionGroupIds"/>. Read only.
    /// </summary>
    public IReadOnlyList<PlatformMenuOptionGroupOverview> OptionGroups { get; init; } = [];
}

/// <summary>An option group (a choice offered with a product). A null minimum, maximum or price was not reported; it is never 0.</summary>
public sealed record PlatformMenuOptionGroupOverview(
    string Id,
    string Name,
    PlatformTargetStatus Status,
    int? Min,
    int? Max,
    IReadOnlyList<PlatformMenuOptionOverview> Options);

/// <param name="Name">Empty when the platform reports none.</param>
public sealed record PlatformMenuOptionOverview(string Name, PlatformTargetStatus Status, decimal? Price);

/// <summary>A section (category) and its products. Read only: M1 writes no section status.</summary>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
public sealed record PlatformMenuSectionOverview(string Id, string Name, IReadOnlyList<PlatformMenuProductOverview> Products)
{
    /// <summary>Whether the platform reports the whole section as off sale (WAS-425). A status it does not name counts as no.</summary>
    public bool IsOffSale { get; init; }
}

/// <summary>
/// One product of the menu. Only its sale status can be changed (<see cref="IPlatformCommandService.SetProductSaleStatusAsync"/>);
/// every other field is read only.
/// </summary>
/// <param name="Id">The provider's product id, the one a sale status command takes.</param>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
/// <param name="Description">The description the platform shows; null when it reports none.</param>
/// <param name="Price">The selling price the platform reports; null when it reports none, never 0 in its place.</param>
/// <param name="Status">
/// The sale status the newest provider read reported: <see cref="PlatformTargetStatus.Active"/>,
/// <see cref="PlatformTargetStatus.Passive"/>, or <see cref="PlatformTargetStatus.Unrecognized"/> for anything else.
/// </param>
/// <param name="RequiredFreeOptionGroups">
/// The names of the modifier groups with a minimum of at least one in which this product is the only active option
/// priced exactly 0 (a null price is not 0). Taking it off sale may break the platform's rule that such a group keeps one;
/// the warning only informs, and the provider's answer decides.
/// </param>
/// <param name="Request">
/// What Wasla stored about the product's requests under the connection's current store (its target row and latest
/// command), or null when Wasla never changed the product there. Shown beside the provider's status, never in its place.
/// </param>
public sealed record PlatformMenuProductOverview(
    string Id,
    string Name,
    string? Description,
    decimal? Price,
    PlatformTargetStatus Status,
    IReadOnlyList<string> RequiredFreeOptionGroups,
    PlatformTargetRequestView? Request)
{
    /// <summary>
    /// When <see cref="Status"/> was read, if a later provider read than the menu's gave it: a command read back, or another
    /// menu read made, while the menu was being read. Null when it is the menu read's.
    /// </summary>
    public DateTime? StatusReadAt { get; init; }

    /// <summary>
    /// The product's latest price command of the connection's current store (WAS-295), or null when Wasla never asked for
    /// a price there. Shown beside the platform's price, never in its place.
    /// </summary>
    public PlatformPriceCommandSummary? PriceRequest { get; init; }

    /// <summary>The ids of the product's option groups, in the platform's order (<see cref="PlatformMenuOverview.OptionGroups"/>).</summary>
    public IReadOnlyList<string> OptionGroupIds { get; init; } = [];

    /// <summary>Whether an option group offers this product as one of its options.</summary>
    public bool IsOption { get; init; }
}
