using System.Net.Http;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.Integrations.Platform.Mock;

// EN: Mock echoes use Trendyol GO-style package statuses so they align with DefaultOrderStatusMapper and the real client contract.
// TR: Mock yanıtları Trendyol GO paket statüleriyle uyumludur; DefaultOrderStatusMapper ve gerçek istemci sözleşmesiyle hizalanır.
public sealed class MockTrendyolYemekFoodPlatformClient : IFoodPlatformClient, IMockFoodPlatformClient
{
    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    /// <summary>Mock orders are generated per run; the fetch window is not used.</summary>
    public TimeSpan? MaxFetchWindow => null;

    public async Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct)
    {
        await Task.Delay(Random.Shared.Next(300, 800), ct);

        if (Random.Shared.NextDouble() < 0.10)
        {
            throw new HttpRequestException("Mock transient failure");
        }

        _ = await connection.Credentials.GetCredentialsAsync(ct);

        var count = Random.Shared.Next(0, 4);
        var list = MockProviderOrderStatusStore.ApplyOverlays(Platform, MockOrders.CreateOrders(Platform, connection, count));
        MockTrendyolYemekRefundClient.Remember(connection.ConnectionId, list, DateTime.UtcNow);
        return list;
    }

    public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
    {
        MockProviderOrderStatusStore.Set(Platform, externalOrderId, "Picking");
        return Task.CompletedTask;
    }

    public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        MockProviderOrderStatusStore.Set(Platform, externalOrderId, "Invoiced");
        return Task.CompletedTask;
    }

    public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        MockProviderOrderStatusStore.Set(Platform, externalOrderId, "Shipped");
        return Task.CompletedTask;
    }

    public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        MockProviderOrderStatusStore.Set(Platform, externalOrderId, "Delivered");
        return Task.CompletedTask;
    }

    public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct)
    {
        MockProviderOrderStatusStore.Set(Platform, order.ExternalOrderId, "UnSupplied");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Accepted like by the provider, but no later mock fetch returns the order without the units: a mock update builds a
    /// new basket and only ends an order, so the order keeps waiting for its new content.
    /// </summary>
    public Task RemoveItemsAsync(ProviderConnectionContext connection, ProviderOrderReference order, IReadOnlyList<ProviderItemRemoval> removals, CancellationToken ct) =>
        Task.CompletedTask;
}
