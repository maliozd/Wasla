using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// Trendyol GO price calls for one product of the connection's own branch (WAS-295), sent through
/// <see cref="TrendyolGoStoreMenuTransport"/> on the <c>/product/meal</c> family limiter. Documented calls
/// (developers.tgoapps.com, "Ürün Fiyat Güncellenmesi" and "Toplu İşlem Kontrolü", read 2026-12-12):
/// <list type="bullet">
/// <item>Write: <c>POST /integrator/product/meal/suppliers/{supplierId}/products/price</c> with
/// <c>{"items":[{"restaurantId":…,"productId":…,"sellingPrice":…}]}</c>. The answer carries <c>batchRequestId</c>; the
/// change is queued, not applied.</item>
/// <item>Outcome: <c>GET /integrator/product/meal/suppliers/{supplierId}/batch-requests/{batchRequestId}</c>, readable
/// for four hours: the request's <c>status</c> and, per item, its <c>status</c> and <c>failureReasons</c>.</item>
/// </list>
/// Without <c>restaurantId</c> the provider applies the price to every restaurant of the supplier. This client therefore
/// builds no body without it: the item always carries the connection's own <c>StoreId</c>, as a JSON number made of its
/// digits, and a connection whose store or supplier is missing, or whose store id is not all digits, sends nothing.
/// Stage S-P1 (2026-12-13) showed this mapping applied the price on that store; that no other store changes is unproven
/// (the Stage supplier has one store). Registered only in Real mode.
/// </summary>
internal sealed class TrendyolGoPriceClient : IPlatformProductPriceClient
{
    internal const string SubmitPriceOperation = "SubmitProductPrice";
    internal const string ReadPriceRequestOperation = "ReadPriceRequest";

    /// <summary>Most digits an id may have and still be sent as a JSON number (a signed 64-bit integer).</summary>
    private const int MaxIdDigits = 18;

    private readonly TrendyolGoStoreMenuTransport _transport;
    private readonly ILogger<TrendyolGoPriceClient> _logger;

    public TrendyolGoPriceClient(TrendyolGoStoreMenuTransport transport, ILogger<TrendyolGoPriceClient> logger)
    {
        _transport = transport;
        _logger = logger;
    }

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public async Task<PlatformPriceSubmission> SubmitProductPriceAsync(
        ProviderConnectionContext connection,
        string productId,
        decimal price,
        CancellationToken ct)
    {
        var body = BuildBody(connection, productId, price);
        var path = $"{SupplierPath(connection)}/products/price";
        var (call, answer) = await _transport.WriteAndReadAsync<TrendyolGoPriceAnswer>(connection, SubmitPriceOperation, HttpMethod.Post, path, body, ct);
        if (!call.IsSuccess)
            return new PlatformPriceSubmission(call, null);

        var requestId = answer?.BatchRequestId?.Trim();
        if (!IsUsableRequestId(requestId))
        {
            _logger.LogWarning(
                "Provider accepted the price request without a usable request id; its outcome cannot be read. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode}",
                "TrendyolGo",
                SubmitPriceOperation,
                connection.ConnectionId,
                call.StatusCode);
            return new PlatformPriceSubmission(call, null);
        }

        return new PlatformPriceSubmission(call, requestId);
    }

    public async Task<PlatformCallResult<PlatformPriceRequestState>> ReadPriceRequestAsync(
        ProviderConnectionContext connection,
        string requestId,
        string productId,
        CancellationToken ct)
    {
        var supplierPath = SupplierPath(connection);
        var storeId = StoreDigits(connection);
        if (!IsUsableRequestId(requestId))
            throw new ArgumentException("The request id cannot be read.", nameof(requestId));
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);

        var path = $"{supplierPath}/batch-requests/{Uri.EscapeDataString(requestId)}";
        var read = await _transport.ReadAsync<TrendyolGoBatchRequestResponse>(connection, ReadPriceRequestOperation, path, ct);
        if (!read.IsSuccess)
            return PlatformCallResult<PlatformPriceRequestState>.Failed(read.Call);

        var state = Map(read.Value, productId.Trim(), storeId);
        if (state.Progress == PlatformPriceRequestProgress.Unknown || state.Item == PlatformPriceItemOutcome.Unknown)
        {
            _logger.LogWarning(
                "Provider price request reports a status Wasla does not recognize; it is neither success nor refusal. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Progress={Progress} Item={Item} RequestStatus={RequestStatus} ItemStatus={ItemStatus}",
                "TrendyolGo",
                ReadPriceRequestOperation,
                connection.ConnectionId,
                state.Progress,
                state.Item,
                LoggableValue(read.Value.Status),
                LoggableValue(ItemOf(read.Value, productId.Trim(), storeId)?.Status));
        }

        return PlatformCallResult<PlatformPriceRequestState>.Success(state, read.StatusCode);
    }

    /// <summary>
    /// The request body: one item, always with the connection's own store as <c>restaurantId</c>. Throws before anything
    /// is sent for a store, supplier, product or price it cannot send.
    /// </summary>
    internal static object BuildBody(ProviderConnectionContext connection, string productId, decimal price)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var restaurantId = long.Parse(StoreDigits(connection), NumberStyles.None, CultureInfo.InvariantCulture);
        var product = Digits(productId, nameof(productId), "The product id");
        if (price <= 0m || decimal.Round(price, 2) != price)
            throw new ArgumentOutOfRangeException(nameof(price), price, "A price must be greater than 0 with at most two decimals.");

        // Two decimals, as the documentation shows and Stage S-P1 sent (261.00): the parsed text keeps its scale.
        var sellingPrice = decimal.Parse(price.ToString("F2", CultureInfo.InvariantCulture), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return new
        {
            items = new[]
            {
                new
                {
                    restaurantId,
                    productId = long.Parse(product, NumberStyles.None, CultureInfo.InvariantCulture),
                    sellingPrice
                }
            }
        };
    }

    /// <summary>The item of the request that belongs to this product, and to this store when the item names one.</summary>
    private static TrendyolGoBatchItem? ItemOf(TrendyolGoBatchRequestResponse response, string productId, string storeId) =>
        response.Items?.FirstOrDefault(item =>
            item?.RequestItem is { } request
            && Same(request.ProductId ?? request.Request?.ProductId, productId)
            && (request.RestaurantId ?? request.Request?.RestaurantId) is var restaurant
            && (restaurant is null || Same(restaurant, storeId)));

    private static PlatformPriceRequestState Map(TrendyolGoBatchRequestResponse response, string productId, string storeId)
    {
        var progress = response.Status?.Trim().ToUpperInvariant() switch
        {
            "COMPLETED" => PlatformPriceRequestProgress.Completed,
            "IN_PROGRESS" => PlatformPriceRequestProgress.InProgress,
            _ => PlatformPriceRequestProgress.Unknown
        };

        var item = ItemOf(response, productId, storeId);
        if (item is null)
            return new PlatformPriceRequestState(progress, PlatformPriceItemOutcome.Missing, 0);

        var outcome = item.Status?.Trim().ToUpperInvariant() switch
        {
            "SUCCESS" => PlatformPriceItemOutcome.Succeeded,
            "FAILED" => PlatformPriceItemOutcome.Failed,
            _ => PlatformPriceItemOutcome.Unknown
        };
        return new PlatformPriceRequestState(progress, outcome, item.FailureReasons?.Count ?? 0);
    }

    private static bool Same(TrendyolGoId? id, string value) =>
        id is { Value: var raw } && string.Equals(raw.Trim(), value, StringComparison.Ordinal);

    private string SupplierPath(ProviderConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Platform != Platform)
            throw new ArgumentException($"The connection is not a {Platform} connection.", nameof(connection));

        // The supplier is the connection's own; no fallback to the store id for a price.
        if (string.IsNullOrWhiteSpace(connection.SupplierId))
            throw new InvalidOperationException("SupplierId not set on PlatformConnection");
        var supplierId = TrendyolGoRequests.EnsureSupplierAndExecutor(connection);
        return $"{TrendyolGoStoreMenuTransport.ProductPathPrefix}suppliers/{Uri.EscapeDataString(supplierId)}";
    }

    /// <summary>The connection's store id as the digits <c>restaurantId</c> is written from; throws when it has none.</summary>
    private static string StoreDigits(ProviderConnectionContext connection) =>
        Digits(connection.StoreId, nameof(connection), "The connection's StoreId");

    private static string Digits(string? value, string parameter, string what)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxIdDigits || !trimmed.All(char.IsAsciiDigit))
            throw new ArgumentException($"{what} must be a whole number of at most {MaxIdDigits} digits.", parameter);
        return trimmed;
    }

    private static bool IsUsableRequestId(string? requestId) =>
        !string.IsNullOrWhiteSpace(requestId)
        && requestId.Length <= PlatformPriceSubmission.RequestIdMaxLength
        && requestId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>A status value as it came, when it looks like an enum name; anything else is not written to the log.</summary>
    private static string LoggableValue(string? raw) =>
        raw is null ? "(none)"
        : raw.Length is > 0 and <= 32 && raw.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_') ? raw : "(other)";
}

/// <summary>The answer of the price write: only the request id is used.</summary>
internal sealed class TrendyolGoPriceAnswer
{
    public string? BatchRequestId { get; set; }
}

/// <summary>
/// The answer of the batch request read, as far as Wasla reads it. Stage S-P1 read <c>status</c> COMPLETED and an item
/// whose <c>status</c> was SUCCESS with no <c>failureReasons</c>. The item names its product and restaurant in
/// <c>requestItem</c>, directly or under <c>requestItem.request</c>; both shapes are read.
/// </summary>
internal sealed class TrendyolGoBatchRequestResponse
{
    public string? Status { get; set; }

    public List<TrendyolGoBatchItem?>? Items { get; set; }
}

internal sealed class TrendyolGoBatchItem
{
    public TrendyolGoBatchRequestItem? RequestItem { get; set; }

    public string? Status { get; set; }

    /// <summary>Counted, never kept or logged: it is provider text.</summary>
    public List<JsonElement>? FailureReasons { get; set; }
}

internal sealed class TrendyolGoBatchRequestItem
{
    public TrendyolGoId? ProductId { get; set; }

    public TrendyolGoId? RestaurantId { get; set; }

    public TrendyolGoBatchRequestItem? Request { get; set; }
}
