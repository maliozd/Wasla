using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// Reads and answers the refund requests of a Trendyol GO Meal store (WAS-379):
/// <c>GET /integrator/claim/meal/suppliers/{supplierId}/claims</c>, and <c>PUT …/claims/{claimId}/accept</c> or
/// <c>…/unresolve</c> with the products it is about, through <see cref="TrendyolGoStoreMenuTransport"/> and that address's own
/// limiter.
/// </summary>
/// <remarks>
/// <para>Tried on the platform's Stage on 2026-12-29: a call decides only the products it names, a success has an empty body,
/// and the order of the products differs between two reads.</para>
/// <para>Every value is read by hand from its JSON (<see cref="JsonElement"/>), so one
/// with another type is missing and never costs the page its other requests, however large the page is.</para>
/// <para><c>createdDate</c> and <c>completionDate</c> are epoch milliseconds, read as UTC like the package times.</para>
/// </remarks>
internal sealed class TrendyolGoRefundClient(TrendyolGoStoreMenuTransport transport, ILogger<TrendyolGoRefundClient> logger, TimeProvider? time = null)
    : IPlatformRefundClient
{
    /// <summary>What the service returns when no size is asked for; no maximum is documented.</summary>
    internal const int PageSize = 50;

    internal const int MaxPages = 20;

    /// <summary>
    /// How long an answer waits for its turn after a throttled call; then it is given up unsent. With the call's own timeout it
    /// must end well before a read may settle the answer (<c>OrderRefundRules.AnswerSettlesAfter</c>), which counts from before the wait.
    /// </summary>
    internal static readonly TimeSpan LongestWaitToAnswer = TimeSpan.FromSeconds(30);

    internal const string Operation = "ReadRefundRequests";
    internal const string AcceptOperation = "AcceptRefundRequest";
    internal const string RejectOperation = "RejectRefundRequest";

    /// <summary><c>packageId</c> is this until the platform has made it.</summary>
    private const string NoPackageYet = "0";

    /// <summary>More states than the platform can have; a stream of odd ones must not fill the memory.</summary>
    private const int MaxKnownStates = 50;

    private readonly ConcurrentDictionary<string, byte> _reportedStates = new(StringComparer.Ordinal);

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public async Task<PlatformCallResult<PlatformRefundRequests>> ReadAsync(ProviderConnectionContext connection, PlatformRefundQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var supplierId = TrendyolGoRequests.EnsureSupplierAndExecutor(connection);

        var requests = new List<PlatformRefundRequest>();
        int? statusCode = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var read = await transport.ReadAsync<TrendyolGoClaimsPage>(connection, Operation, PathOf(supplierId, connection.StoreId, query, page), ct);
            if (!read.IsSuccess)
                return PlatformCallResult<PlatformRefundRequests>.Failed(read.Call);

            statusCode = read.StatusCode;
            if (read.Value.Content is not { ValueKind: JsonValueKind.Array } content)
            {
                logger.LogWarning(
                    "Provider refund list has no list; the read is unreadable. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Page={Page}",
                    "TrendyolGo", Operation, connection.ConnectionId, page);
                return PlatformCallResult<PlatformRefundRequests>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, statusCode);
            }

            requests.AddRange(content.EnumerateArray().Select(claim => RequestOf(connection, claim)).OfType<PlatformRefundRequest>());
            var listed = content.GetArrayLength();
            var another = Number(read.Value.TotalPages) is { } pages ? page + 1 < pages : listed >= PageSize;
            if (listed == 0 || !another)
                return Read(complete: true);
        }

        logger.LogWarning(
            "Provider refund list is longer than one read takes. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Pages={Pages}",
            "TrendyolGo", Operation, connection.ConnectionId, MaxPages);
        return Read(complete: false);

        PlatformCallResult<PlatformRefundRequests> Read(bool complete) =>
            PlatformCallResult<PlatformRefundRequests>.Success(new PlatformRefundRequests(requests, complete), statusCode);
    }

    public Task<PlatformCallResult> AcceptAsync(ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, CancellationToken ct) =>
        AnswerAsync(connection, AcceptOperation, AnswerPathOf(connection, requestId, itemIds, "accept"), new { claimItemIds = itemIds }, ct);

    public Task<PlatformCallResult> RejectAsync(
        ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, int reasonId, string? note, CancellationToken ct)
    {
        if (!ProviderRefundRejectReasons.TrendyolGo.TryGetValue(reasonId, out var words))
            throw new ArgumentOutOfRangeException(nameof(reasonId), reasonId, "Not a reason the platform documents.");

        // The documentation shows a note in every rejection and does not say that it may be missing.
        var body = new { claimItemIds = itemIds, reasonId, note = string.IsNullOrWhiteSpace(note) ? words : note.Trim() };
        return AnswerAsync(connection, RejectOperation, AnswerPathOf(connection, requestId, itemIds, "unresolve"), body, ct);
    }

    private async Task<PlatformCallResult> AnswerAsync(ProviderConnectionContext connection, string operation, string path, object body, CancellationToken ct)
    {
        // The transport follows this token only until the request leaves: it ends the wait and never cuts off an answer.
        using var limit = new CancellationTokenSource(LongestWaitToAnswer, time ?? TimeProvider.System);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var call = await transport.WriteAsync(connection, operation, HttpMethod.Put, path, body, wait.Token);
        // A 408 says that the platform stopped waiting, not that it did nothing.
        return call.StatusCode == (int)HttpStatusCode.RequestTimeout
            ? PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Status, call.StatusCode)
            : call;
    }

    public IReadOnlyDictionary<string, string> ProductNames(string storedOrderJson)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(storedOrderJson))
            return names;

        try
        {
            using var package = JsonDocument.Parse(storedOrderJson);
            foreach (var line in Entries(Member(package.RootElement, "lines")))
            {
                if (Text(Member(line, "name")) is not { } name)
                    continue;

                foreach (var unit in Entries(Member(line, "items")))
                {
                    if (Text(Member(unit, "lineItemId")) is { } lineItemId)
                        names.TryAdd(lineItemId, name);
                }
            }
        }
        catch (JsonException)
        {
            names.Clear();
        }

        return names;
    }

    internal static string PathOf(string supplierId, string? storeId, PlatformRefundQuery query, int page)
    {
        var filter = query switch
        {
            { SinceUtc: { } since } => $"createdStartDate={new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc)).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}",
            { OrderNumber: { } number } => $"orderNumber={Uri.EscapeDataString(number)}",
            _ => "itemStatuses=WaitingInAction"
        };
        var store = string.IsNullOrWhiteSpace(storeId) ? string.Empty : $"storeId={Uri.EscapeDataString(storeId.Trim())}&";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{TrendyolGoStoreMenuTransport.ClaimPathPrefix}suppliers/{Uri.EscapeDataString(supplierId)}/claims?{store}{filter}&page={page}&size={PageSize}");
    }

    private static string AnswerPathOf(ProviderConnectionContext connection, string requestId, IReadOnlyCollection<string> itemIds, string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (itemIds.Count == 0)
            throw new ArgumentException("An answer names the products it is about.", nameof(itemIds));

        var supplierId = TrendyolGoRequests.EnsureSupplierAndExecutor(connection);
        return $"{TrendyolGoStoreMenuTransport.ClaimPathPrefix}suppliers/{Uri.EscapeDataString(supplierId)}/claims/{Uri.EscapeDataString(requestId)}/{answer}";
    }

    /// <summary>Null for an entry without an id or without a product: there is nothing to keep apart or to show.</summary>
    private PlatformRefundRequest? RequestOf(ProviderConnectionContext connection, JsonElement claim)
    {
        var items = Entries(Member(claim, "claimItems")).Select(item => ItemOf(connection, item)).OfType<PlatformRefundItem>().ToList();
        if (Text(Member(claim, "id")) is not { } id || items.Count == 0)
        {
            logger.LogWarning(
                "Provider refund request has no id or no product and is passed over. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId}",
                "TrendyolGo", Operation, connection.ConnectionId);
            return null;
        }

        return new PlatformRefundRequest(id, items)
        {
            ExternalOrderId = Text(Member(claim, "packageId")) is { } package && package != NoPackageYet ? package : null,
            OrderNumber = Text(Member(claim, "orderNumber")),
            StoreId = Text(Member(claim, "storeId")),
            OpenedAtUtc = Time(Member(claim, "createdDate")),
            TotalAmount = TrendyolGoFoodPlatformClient.AmountOrNull(Member(claim, "totalPrice")),
            Settlement = Text(Member(claim, "sellerRefundType")) switch
            {
                "PAY_BACK" => PlatformRefundSettlement.Money,
                "PRODUCT_RESEND" => PlatformRefundSettlement.ProductSentAgain,
                _ => PlatformRefundSettlement.Unknown
            }
        };
    }

    private PlatformRefundItem? ItemOf(ProviderConnectionContext connection, JsonElement item)
    {
        if (Text(Member(item, "id")) is not { } id)
            return null;

        var reason = Member(item, "customerClaimItemReason");
        var status = Text(Member(item, "status"));
        var photos = Entries(Member(item, "imageUrls")).Where(IsNamed).Select(photo => Text(photo)).ToList();
        return new PlatformRefundItem(id, StateOf(connection, status))
        {
            PlatformState = status,
            LineItemId = Text(Member(item, "lineItemId")),
            Amount = TrendyolGoFoodPlatformClient.AmountOrNull(Member(item, "price")),
            ReasonCode = Number(Member(reason, "id")),
            ReasonText = Text(Member(reason, "name")),
            CustomerNote = Text(Member(item, "note")),
            PhotoUrls = photos.OfType<string>().Where(IsHttps).Distinct(StringComparer.Ordinal).ToList(),
            HasPhotosWithoutLink = photos.Any(photo => photo is null || !IsHttps(photo)),
            CompletedAtUtc = Time(Member(item, "completionDate")),
            PaidByRestaurant = Member(Member(item, "completionClaimItemReason"), "isSellerPaid")?.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
        };
    }

    /// <summary>
    /// The four documented states. The documentation's example of a product that is sent again shows a fifth,
    /// <c>WaitingForSellerRefund</c>, without saying who has to act; it stays unknown like any other word.
    /// </summary>
    private PlatformRefundItemState StateOf(ProviderConnectionContext connection, string? status)
    {
        switch (status)
        {
            case "WaitingInAction":
                return PlatformRefundItemState.WaitingForRestaurant;
            case "Unresolved":
                return PlatformRefundItemState.UnderReview;
            case "Accepted":
                return PlatformRefundItemState.Accepted;
            case "Rejected":
                return PlatformRefundItemState.Rejected;
        }

        // Once for each word: the same request is read every few minutes.
        if (_reportedStates.Count < MaxKnownStates && _reportedStates.TryAdd(status ?? string.Empty, 0))
        {
            logger.LogWarning(
                "Provider refund state is not known; it is shown as not decided. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} State={State}",
                "TrendyolGo", Operation, connection.ConnectionId, status is { Length: > 64 } ? status[..64] : status);
        }

        return PlatformRefundItemState.Unknown;
    }

    /// <summary>An entry that stands for a photo, whatever its shape; null and an empty text do not.</summary>
    private static bool IsNamed(JsonElement photo) =>
        photo.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) || Text(photo) is not null;

    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static JsonElement? Member(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value) ? value : null;

    private static IEnumerable<JsonElement> Entries(JsonElement? list) =>
        list is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    /// <summary>A filled text, or a number as its digits. A text that is not valid Unicode is missing.</summary>
    private static string? Text(JsonElement? value)
    {
        switch (value?.ValueKind)
        {
            case JsonValueKind.Number:
                return value.Value.GetRawText();
            case JsonValueKind.String:
                try
                {
                    return value.Value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    private static int? Number(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var whole) ? whole : null;

    private static DateTime? Time(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var epoch) && epoch > 0 && epoch <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(epoch).UtcDateTime
            : null;

    /// <summary>One page of the answer; <c>totalElements</c>, <c>page</c> and <c>size</c> are not used.</summary>
    private sealed class TrendyolGoClaimsPage
    {
        public JsonElement? TotalPages { get; set; }

        public JsonElement? Content { get; set; }
    }
}
