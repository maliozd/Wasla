using System.Collections.Concurrent;
using System.Text.Json;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock refund requests for Trendyol GO (WAS-379), for the orders the mock order client delivered in this process: the
/// connection's first one and every fifth after it. A request waits for four hours and is then accepted, as if someone had
/// answered it in the platform's panel. It sends nothing and resolves no credentials; mock tests prove nothing about the
/// provider's contract.
/// </summary>
public sealed class MockTrendyolYemekRefundClient(TimeProvider time) : IPlatformRefundClient
{
    internal static readonly TimeSpan AnsweredAfter = TimeSpan.FromHours(4);
    private const int OneIn = 5;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>What the mock order client delivered, by connection. Kept for the process like the mock order ids.</summary>
    private static readonly ConcurrentDictionary<Guid, ConcurrentQueue<Refunded>> Delivered = new();

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    /// <summary>Called by the mock order client with the orders it is about to return.</summary>
    internal static void Remember(Guid connectionId, IEnumerable<ExternalOrderDto> orders, DateTime nowUtc)
    {
        var known = Delivered.GetOrAdd(connectionId, _ => new ConcurrentQueue<Refunded>());
        foreach (var order in orders)
        {
            if (order.ExternalStatus == "Delivered" && order.Items.Count > 0 && known.All(k => k.OrderId != order.ExternalOrderId))
                known.Enqueue(new Refunded(order.ExternalOrderId, order.ExternalOrderCode, order.Items.First(), nowUtc));
        }
    }

    public Task<PlatformCallResult<PlatformRefundRequests>> ReadAsync(ProviderConnectionContext connection, PlatformRefundQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var now = time.GetUtcNow().UtcDateTime;
        var requests = (Delivered.TryGetValue(key.ConnectionId, out var delivered) ? delivered.ToArray() : [])
            .Where((_, index) => index % OneIn == 0)
            .Select(order => RequestFor(order, key.StoreId, now))
            .Where(request => query switch
            {
                { SinceUtc: { } since } => request.OpenedAtUtc >= since,
                { OrderNumber: { } number } => request.OrderNumber == number,
                _ => request.Items.Any(item => item.State == PlatformRefundItemState.WaitingForRestaurant)
            })
            .ToList();
        return Task.FromResult(PlatformCallResult<PlatformRefundRequests>.Success(new PlatformRefundRequests(requests)));
    }

    /// <summary>A mock order stores its products under their item id, which the mock request uses as the line id.</summary>
    public IReadOnlyDictionary<string, string> ProductNames(string storedOrderJson)
    {
        try
        {
            return JsonSerializer.Deserialize<StoredOrder>(string.IsNullOrWhiteSpace(storedOrderJson) ? "{}" : storedOrderJson, JsonOptions)?.Items?
                .Where(item => !string.IsNullOrWhiteSpace(item.ExternalItemId) && !string.IsNullOrWhiteSpace(item.ProductName))
                .DistinctBy(item => item.ExternalItemId)
                .ToDictionary(item => item.ExternalItemId!, item => item.ProductName!) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static PlatformRefundRequest RequestFor(Refunded order, string storeId, DateTime nowUtc)
    {
        var answeredAt = order.At + AnsweredAfter;
        var waiting = nowUtc < answeredAt;
        var item = new PlatformRefundItem($"mock-refund-item-{order.OrderId}", waiting ? PlatformRefundItemState.WaitingForRestaurant : PlatformRefundItemState.Accepted)
        {
            PlatformState = waiting ? "WaitingInAction" : "Accepted",
            LineItemId = order.Item.ExternalItemId,
            Amount = order.Item.UnitPrice,
            ReasonCode = 4005,
            ReasonText = "Eksik ürün",
            CustomerNote = "Paketten çıkmadı.",
            CompletedAtUtc = waiting ? null : answeredAt,
            PaidByRestaurant = waiting ? null : true
        };
        return new PlatformRefundRequest($"mock-refund-{order.OrderId}", [item])
        {
            ExternalOrderId = order.OrderId,
            OrderNumber = order.OrderNumber,
            StoreId = storeId,
            OpenedAtUtc = order.At,
            TotalAmount = order.Item.UnitPrice,
            Settlement = PlatformRefundSettlement.Money
        };
    }

    private sealed record Refunded(string OrderId, string OrderNumber, ExternalOrderItemDto Item, DateTime At);

    private sealed record StoredOrder(List<StoredItem>? Items);

    private sealed record StoredItem(string? ExternalItemId, string? ProductName);
}
