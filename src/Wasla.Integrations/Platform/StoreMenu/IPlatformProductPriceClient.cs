namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// A platform's price calls for one product of the connection's own branch (WAS-295). An optional capability, apart
/// from <see cref="IPlatformMenuClient"/>: a platform supports it when a client for it is registered. The price a
/// product shows is read through <see cref="IPlatformMenuClient.ReadMenuAsync"/> (<see cref="PlatformMenuProduct.Price"/>).
/// </summary>
/// <remarks>
/// The write is asynchronous at the provider: an accepted request is queued, and the provider reports its outcome under
/// the request id it answered with. A client classifies every answer and never throws for one. It throws only before
/// anything is sent: for a connection or product it cannot address (missing supplier, executor or store, an id the
/// platform cannot take), a price it cannot send, when credentials cannot be resolved, or when <c>ct</c> is cancelled
/// before sending.
/// </remarks>
public interface IPlatformProductPriceClient
{
    ProviderPlatform Platform { get; }

    /// <summary>
    /// Sends one request that sets the selling price of product <paramref name="productId"/> (an id from the menu read)
    /// on the connection's own branch only. Never repeated. Success means only that the provider accepted the request:
    /// <see cref="PlatformPriceSubmission.RequestId"/> is the reference its outcome is read under, and the caller reads
    /// the menu to verify the price. <paramref name="ct"/> stops only the wait before sending.
    /// </summary>
    /// <param name="price">Greater than 0 with at most two decimals; anything else throws before sending.</param>
    Task<PlatformPriceSubmission> SubmitProductPriceAsync(
        ProviderConnectionContext connection,
        string productId,
        decimal price,
        CancellationToken ct);

    /// <summary>
    /// Reads the outcome of an accepted request (<paramref name="requestId"/>) for product <paramref name="productId"/>
    /// on the connection's own branch. Only reads: it never sends a write.
    /// </summary>
    Task<PlatformCallResult<PlatformPriceRequestState>> ReadPriceRequestAsync(
        ProviderConnectionContext connection,
        string requestId,
        string productId,
        CancellationToken ct);
}

/// <summary>
/// The answer to a price write: its classification and, for an accepted request, the provider's reference. A success
/// without a <see cref="RequestId"/> is an accepted request whose outcome cannot be read.
/// </summary>
public sealed record PlatformPriceSubmission(PlatformCallResult Call, string? RequestId)
{
    /// <summary>Longest request id kept; a longer one is treated as missing (<c>PlatformCommands.ProviderRequestId</c>).</summary>
    public const int RequestIdMaxLength = 128;
}

/// <summary>How far the provider got with a whole request.</summary>
public enum PlatformPriceRequestProgress
{
    /// <summary>A value the client does not recognize, or none. Never read as finished.</summary>
    Unknown = 0,

    /// <summary>The provider is still working on the request.</summary>
    InProgress,

    /// <summary>The provider finished the request; the item says how it went.</summary>
    Completed
}

/// <summary>How the provider handled the request's item for this product on this branch.</summary>
public enum PlatformPriceItemOutcome
{
    /// <summary>A value the client does not recognize. Neither success nor refusal.</summary>
    Unknown = 0,

    /// <summary>The request has no item for this product and branch (yet).</summary>
    Missing,

    /// <summary>The provider applied the item. Not proof that the menu shows it: only a menu read is.</summary>
    Succeeded,

    /// <summary>The provider refused the item: it was not applied.</summary>
    Failed
}

/// <summary>
/// The provider's report on one accepted price request, for one product and branch. It carries no provider text: a
/// failure reason is counted, never kept.
/// </summary>
public sealed record PlatformPriceRequestState(
    PlatformPriceRequestProgress Progress,
    PlatformPriceItemOutcome Item,
    int FailureReasonCount);
