using Wasla.Integrations.Platform.Dtos;

namespace Wasla.Integrations.Platform;

/// <summary>
/// One food-delivery platform's provider API. Every operation gets the connection as a
/// <see cref="ProviderConnectionContext"/>: its values as the caller loaded them, and a source the client asks for the
/// credentials when it is about to use them. No operation takes an Orders persistence entity.
/// </summary>
public interface IFoodPlatformClient
{
    ProviderPlatform Platform { get; }

    /// <summary>
    /// Longest <see cref="OrderFetchWindow"/> this client requests in one fetch, or null when the client does not
    /// filter by the window. Synchronization splits a longer interval into consecutive windows of at most this length.
    /// </summary>
    TimeSpan? MaxFetchWindow { get; }

    /// <summary>
    /// Returns the orders of one fetch across all pages, or throws; a partial result is never returned as success.
    /// A client with a <see cref="MaxFetchWindow"/> returns the orders the provider reports as modified within
    /// <paramref name="window"/>.
    /// </summary>
    Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(
        ProviderConnectionContext connection,
        OrderFetchWindow window,
        CancellationToken ct);

    Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct);

    /// <summary>
    /// Accepts <paramref name="order"/> on the provider. A client that needs the stored payload to accept (Yemeksepeti:
    /// the callback address and the expected times the middleware sent with the order) overrides this; every other
    /// client accepts by the provider's order id alone.
    /// </summary>
    Task AcceptOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int preparationMinutes, CancellationToken ct) =>
        AcceptOrderAsync(connection, order.ExternalOrderId, preparationMinutes, ct);
    Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct);

    /// <summary>
    /// Marks <paramref name="order"/> ready on the provider. A client that needs the stored payload (Yemeksepeti: the order
    /// type and the prepared callback address) overrides this; every other client marks it by the provider's order id
    /// alone. A client may complete without a request when the platform has nothing to be told for the order.
    /// </summary>
    Task MarkInvoicedAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct) =>
        MarkInvoicedAsync(connection, order.ExternalOrderId, ct);
    Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct);

    /// <summary>
    /// Reports that the restaurant's own courier left with the order (WAS-319). A client that needs the stored payload
    /// (Yemeksepeti: the callback address and the order type) overrides this; every other client reports it by the
    /// provider's order id alone.
    /// </summary>
    Task MarkShippedAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct) =>
        MarkShippedAsync(connection, order.ExternalOrderId, ct);
    Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct);

    /// <summary>
    /// Reports that the order was handed over: for a customer pickup, that the customer collected it (WAS-320); for the
    /// restaurant's own courier, that it was delivered (WAS-319, Trendyol GO only). A client that needs the stored payload
    /// (Yemeksepeti: the callback address and the order type) overrides this; every other client reports it by the
    /// provider's order id alone.
    /// </summary>
    Task MarkDeliveredAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct) =>
        MarkDeliveredAsync(connection, order.ExternalOrderId, ct);

    /// <summary>
    /// Rejects the whole order on the provider. <paramref name="reasonId"/> is the operator's reason, already checked by
    /// Orders against the platform's <see cref="ProviderRejectReasons"/> (null for a platform without reasons). The client
    /// derives the rest of its request (item ids) from <paramref name="order"/>'s stored payload and throws, before any
    /// request, when that payload cannot supply it.
    /// </summary>
    Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct);

    /// <summary>
    /// Takes sold-out products out of an order the provider keeps (WAS-375). <paramref name="removals"/> names lines of the
    /// order as the client last returned it; the client checks each one against <paramref name="order"/>'s stored payload
    /// and throws, before any request, when they differ or when nothing would be left in the order. Completing means the
    /// provider accepted the request; what the order then holds comes with its next observation. A client whose provider
    /// has no such request refuses it.
    /// </summary>
    Task RemoveItemsAsync(ProviderConnectionContext connection, ProviderOrderReference order, IReadOnlyList<ProviderItemRemoval> removals, CancellationToken ct) =>
        throw new NotSupportedException($"{Platform} orders cannot be changed by Wasla.");
}
