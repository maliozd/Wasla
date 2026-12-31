using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock refund requests for Trendyol GO (WAS-379), for the orders the mock order client delivered in this process: the
/// connection's first one and every fifth after it, each about its first two products. A product waits until it is answered
/// here; after four hours the mock rejects it by itself, as the platform does. It sends nothing and resolves no credentials;
/// mock tests prove nothing about the provider's contract.
/// </summary>
/// <remarks>
/// Wasla.Worker reads the requests and Wasla.Web answers them, so the requests and the answers are small files in the
/// machine's temporary folder: invented orders only, removed after a week. Two services with a temporary folder of their own
/// do not see each other's.
/// </remarks>
public sealed class MockTrendyolYemekRefundClient(TimeProvider time) : IPlatformRefundClient
{
    internal static readonly TimeSpan ClosedAfter = TimeSpan.FromHours(4);
    private static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);
    private const int OneIn = 5;
    private const string RequestFile = "request-";
    private const string AcceptedFile = ".accepted";
    private const string RejectedFile = ".rejected";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The delivered orders seen in this process, by connection: every fifth gets a request.</summary>
    private static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Delivered = new();

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    internal static string FolderOf(Guid connectionId) => Path.Combine(Path.GetTempPath(), "wasla-mock-refunds", connectionId.ToString("N"));

    /// <summary>Called by the mock order client with the orders it is about to return.</summary>
    internal static void Remember(Guid connectionId, IEnumerable<ExternalOrderDto> orders, DateTime nowUtc)
    {
        var known = Delivered.GetOrAdd(connectionId, _ => new ConcurrentQueue<string>());
        foreach (var order in orders)
        {
            if (order.ExternalStatus != "Delivered" || order.Items.Count == 0 || known.Contains(order.ExternalOrderId))
                continue;

            var index = known.Count;
            known.Enqueue(order.ExternalOrderId);
            if (index % OneIn == 0)
                Open(connectionId, order, nowUtc);
        }
    }

    public Task<PlatformCallResult<PlatformRefundRequests>> ReadAsync(ProviderConnectionContext connection, PlatformRefundQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var requests = RequestsOf(key)
            .Where(request => query switch
            {
                { SinceUtc: { } since } => request.OpenedAtUtc >= since,
                { OrderNumber: { } number } => request.OrderNumber == number,
                _ => request.Items.Any(item => item.State == PlatformRefundItemState.WaitingForRestaurant)
            })
            .ToList();
        return Task.FromResult(PlatformCallResult<PlatformRefundRequests>.Success(new PlatformRefundRequests(requests)));
    }

    public Task<PlatformCallResult> AcceptAsync(ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, CancellationToken ct) =>
        AnswerAsync(connection, requestId, itemIds, AcceptedFile, ct);

    public Task<PlatformCallResult> RejectAsync(
        ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, int reasonId, string? note, CancellationToken ct) =>
        ProviderRefundRejectReasons.TrendyolGo.ContainsKey(reasonId)
            ? AnswerAsync(connection, requestId, itemIds, RejectedFile, ct)
            : throw new ArgumentOutOfRangeException(nameof(reasonId), reasonId, "Not a reason the platform documents.");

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

    /// <summary>All the named products or none: one that no longer waits refuses the call.</summary>
    private Task<PlatformCallResult> AnswerAsync(ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, string answer, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var items = RequestsOf(key).FirstOrDefault(request => request.Id == requestId)?.Items ?? [];
        var named = items.Where(item => itemIds.Contains(item.Id) && item.State == PlatformRefundItemState.WaitingForRestaurant).ToList();
        if (itemIds.Count == 0 || named.Count != itemIds.Count)
            return Task.FromResult(PlatformCallResult.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status, 400));

        foreach (var item in named)
            File.WriteAllText(Path.Combine(FolderOf(key.ConnectionId), NameOf(item.Id) + answer), time.GetUtcNow().UtcDateTime.ToString("O"));
        return Task.FromResult(PlatformCallResult.Success(200));
    }

    private static void Open(Guid connectionId, ExternalOrderDto order, DateTime nowUtc)
    {
        try
        {
            var folder = Directory.CreateDirectory(FolderOf(connectionId));
            foreach (var old in folder.EnumerateFiles().Where(file => file.LastWriteTimeUtc < DateTime.UtcNow - KeptFor))
                old.Delete();

            var products = order.Items.Take(2).Select(item => new RefundedProduct(item.ExternalItemId, item.UnitPrice)).ToList();
            File.WriteAllText(
                Path.Combine(folder.FullName, RequestFile + NameOf(order.ExternalOrderId) + ".json"),
                JsonSerializer.Serialize(new Refunded(order.ExternalOrderId, order.ExternalOrderCode, products, nowUtc)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A mock order must not fail for its mock refund request.
        }
    }

    private List<PlatformRefundRequest> RequestsOf(MockStoreKey key)
    {
        var folder = new DirectoryInfo(FolderOf(key.ConnectionId));
        if (!folder.Exists)
            return [];

        var now = time.GetUtcNow().UtcDateTime;
        var requests = new List<PlatformRefundRequest>();
        foreach (var file in folder.EnumerateFiles(RequestFile + "*"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Refunded>(File.ReadAllText(file.FullName)) is { } order)
                    requests.Add(RequestFor(order, key.StoreId, folder.FullName, now));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // Being written by the other process; the next read has it.
            }
        }

        return requests;
    }

    private static PlatformRefundRequest RequestFor(Refunded order, string storeId, string folder, DateTime nowUtc)
    {
        var items = order.Products.Select((product, index) =>
        {
            var id = $"mock-refund-item-{order.OrderId}-{index + 1}";
            var closedAt = order.At + ClosedAfter;
            var (state, word, completedAt) =
                AnsweredAt(folder, id, AcceptedFile) is { } accepted ? (PlatformRefundItemState.Accepted, "Accepted", accepted)
                : AnsweredAt(folder, id, RejectedFile) is { } rejected ? (PlatformRefundItemState.Rejected, "Rejected", rejected)
                : nowUtc >= closedAt ? (PlatformRefundItemState.Rejected, "Rejected", closedAt)
                : (PlatformRefundItemState.WaitingForRestaurant, "WaitingInAction", (DateTime?)null);
            return new PlatformRefundItem(id, state)
            {
                PlatformState = word,
                LineItemId = product.ItemId,
                Amount = product.Price,
                ReasonCode = 4005,
                ReasonText = "Eksik ürün",
                CustomerNote = "Paketten çıkmadı.",
                CompletedAtUtc = completedAt,
                PaidByRestaurant = state == PlatformRefundItemState.Accepted ? true : null
            };
        }).ToList();
        return new PlatformRefundRequest($"mock-refund-{order.OrderId}", items)
        {
            ExternalOrderId = order.OrderId,
            OrderNumber = order.OrderNumber,
            StoreId = storeId,
            OpenedAtUtc = order.At,
            TotalAmount = order.Products.Sum(product => product.Price),
            Settlement = PlatformRefundSettlement.Money
        };
    }

    private static DateTime? AnsweredAt(string folder, string itemId, string answer)
    {
        var file = new FileInfo(Path.Combine(folder, NameOf(itemId) + answer));
        if (!file.Exists)
            return null;
        return DateTime.TryParse(File.ReadAllText(file.FullName), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : file.LastWriteTimeUtc;
    }

    /// <summary>An id as a file name.</summary>
    private static string NameOf(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..24];

    private sealed record Refunded(string OrderId, string OrderNumber, IReadOnlyList<RefundedProduct> Products, DateTime At);

    private sealed record RefundedProduct(string ItemId, decimal Price);

    private sealed record StoredOrder(List<StoredItem>? Items);

    private sealed record StoredItem(string? ExternalItemId, string? ProductName);
}
