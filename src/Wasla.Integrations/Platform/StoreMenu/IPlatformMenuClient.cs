namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// A platform's menu calls (WAS-266): read a branch's menu, and set one product's sale status. An optional capability,
/// separate from <see cref="IFoodPlatformClient"/>: a platform supports it when a client for it is registered. Every call
/// gets the connection as a <see cref="ProviderConnectionContext"/> and works only on the connection's own store.
/// </summary>
/// <remarks>
/// A client classifies every provider answer (<see cref="PlatformCallResult"/>) and never throws for one. It throws only
/// before anything is sent: for a connection it cannot call (missing supplier or executor, a refused API route), when
/// credentials cannot be resolved, or when <c>ct</c> is cancelled before sending.
/// </remarks>
public interface IPlatformMenuClient
{
    ProviderPlatform Platform { get; }

    /// <summary>
    /// Reads the connection's menu: sections, products, ingredients and modifier groups with their status. Cancelling
    /// <paramref name="ct"/> stops the read with an <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct);

    /// <summary>
    /// Sends one request that sets product <paramref name="productId"/> (an id from <see cref="ReadMenuAsync"/>) to
    /// <paramref name="status"/> (<see cref="PlatformSaleStatus.Active"/> or <see cref="PlatformSaleStatus.Passive"/>;
    /// anything else throws). Never repeated. Success means only that the provider accepted the request: the caller reads
    /// the menu back to verify it. <paramref name="ct"/> stops only the wait before sending; once sent, the request runs
    /// until the provider answers or the client's request timeout.
    /// </summary>
    Task<PlatformCallResult> SetProductSaleStatusAsync(
        ProviderConnectionContext connection,
        string productId,
        PlatformSaleStatus status,
        CancellationToken ct);
}
