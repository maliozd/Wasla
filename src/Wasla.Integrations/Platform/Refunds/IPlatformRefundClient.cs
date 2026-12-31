using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Refunds;

/// <summary>
/// Reads the refund requests customers opened on a platform and answers them (WAS-379). An optional capability, like <see cref="IPlatformStoreClient"/>: a platform has it when a client is
/// registered. Every answer is classified (<see cref="PlatformCallResult"/>) and never thrown; a client throws only before
/// anything is sent, also when an answer would have to wait too long for its turn, or when <c>ct</c> is cancelled.
/// </summary>
public interface IPlatformRefundClient
{
    ProviderPlatform Platform { get; }

    /// <summary>
    /// The requests of the connection's store that <paramref name="query"/> asks for. A failed page fails the whole read, so
    /// a success never leaves out a request the platform listed, except as <see cref="PlatformRefundRequests.Complete"/> says.
    /// </summary>
    Task<PlatformCallResult<PlatformRefundRequests>> ReadAsync(ProviderConnectionContext connection, PlatformRefundQuery query, CancellationToken ct);

    /// <summary>
    /// Accepts the named products of a request, which pays the customer back. Only the named ones are answered. Sent once and
    /// never repeated; a success is not proof, only a later read is.
    /// </summary>
    Task<PlatformCallResult> AcceptAsync(ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, CancellationToken ct);

    /// <summary>
    /// Rejects the named products of a request for one reason (<see cref="ProviderRefundRejectReasons"/>). As
    /// <see cref="AcceptAsync"/> otherwise.
    /// </summary>
    /// <param name="note">The restaurant's explanation; without one the platform gets the reason's own words.</param>
    Task<PlatformCallResult> RejectAsync(
        ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, int reasonId, string? note, CancellationToken ct);

    /// <summary>
    /// The product names in an order as this platform's order client stored it (<c>ExternalOrderDto.RawPayloadJson</c>), by
    /// <see cref="PlatformRefundItem.LineItemId"/>. Empty when the text is empty or unreadable: a name is never guessed.
    /// </summary>
    IReadOnlyDictionary<string, string> ProductNames(string storedOrderJson);
}

/// <summary>What one read asks for: exactly one of the three.</summary>
public sealed record PlatformRefundQuery
{
    private PlatformRefundQuery()
    {
    }

    /// <summary>Every request with a product that waits for the restaurant's answer, however old.</summary>
    public static PlatformRefundQuery Waiting { get; } = new() { OnlyWaiting = true };

    /// <summary>Every request opened since then, whatever became of it.</summary>
    public static PlatformRefundQuery OpenedSince(DateTime utc) => new() { SinceUtc = utc };

    /// <summary>Every request of one order, by the platform's order number.</summary>
    public static PlatformRefundQuery OfOrder(string orderNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderNumber);
        return new() { OrderNumber = orderNumber };
    }

    public bool OnlyWaiting { get; private init; }

    public DateTime? SinceUtc { get; private init; }

    public string? OrderNumber { get; private init; }
}

/// <param name="Complete">False when the platform listed more pages than one read takes.</param>
public sealed record PlatformRefundRequests(IReadOnlyList<PlatformRefundRequest> Requests, bool Complete = true);

/// <summary>One refund request as the platform reports it. A value it left out or sent in another shape is null.</summary>
public sealed record PlatformRefundRequest(string Id, IReadOnlyList<PlatformRefundItem> Items)
{
    /// <summary>The order's id on the platform (<c>ExternalOrderDto.ExternalOrderId</c>); null while the platform has not set it yet.</summary>
    public string? ExternalOrderId { get; init; }

    public string? OrderNumber { get; init; }

    public string? StoreId { get; init; }

    public DateTime? OpenedAtUtc { get; init; }

    public decimal? TotalAmount { get; init; }

    public PlatformRefundSettlement Settlement { get; init; }
}

/// <summary>What the customer gets when the request is accepted.</summary>
public enum PlatformRefundSettlement
{
    Unknown = 0,
    Money = 1,

    /// <summary>The product is sent again and no money goes back.</summary>
    ProductSentAgain = 2
}

/// <summary>One piece of a product in a refund request. The platform keeps the state here, not on the request.</summary>
public sealed record PlatformRefundItem(string Id, PlatformRefundItemState State)
{
    /// <summary>The platform's own word for the state, also when Wasla does not know it.</summary>
    public string? PlatformState { get; init; }

    public string? LineItemId { get; init; }

    public decimal? Amount { get; init; }

    /// <summary>The number of the reason the customer chose, and the platform's own text for it.</summary>
    public int? ReasonCode { get; init; }

    public string? ReasonText { get; init; }

    public string? CustomerNote { get; init; }

    /// <summary>The links of the customer's photos, https only.</summary>
    public IReadOnlyList<string> PhotoUrls { get; init; } = [];

    /// <summary>The platform named photos by something else than a whole https address. They exist, and nobody may guess where.</summary>
    public bool HasPhotosWithoutLink { get; init; }

    /// <summary>When it was accepted or rejected.</summary>
    public DateTime? CompletedAtUtc { get; init; }

    /// <summary>Whether the restaurant pays an accepted refund; null until the platform says so.</summary>
    public bool? PaidByRestaurant { get; init; }
}

public enum PlatformRefundItemState
{
    /// <summary>A state Wasla does not know; <see cref="PlatformRefundItem.PlatformState"/> names it.</summary>
    Unknown = 0,

    /// <summary>The restaurant has to answer.</summary>
    WaitingForRestaurant = 1,

    /// <summary>It was not accepted, by an answer or because none came, and the platform decides.</summary>
    UnderReview = 2,

    Accepted = 3,
    Rejected = 4
}
