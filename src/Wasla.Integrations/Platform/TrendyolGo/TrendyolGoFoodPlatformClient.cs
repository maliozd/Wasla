using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Diagnostics;

namespace Wasla.Integrations.Platform.TrendyolGo;

public sealed class TrendyolGoFoodPlatformClient : IFoodPlatformClient
{
    /// <summary>Provider page size. Matches the historical packages request.</summary>
    internal const int FetchPageSize = 50;

    /// <summary>
    /// Defensive cap per fetch window. Twenty pages cover 1,000 packages modified within one window.
    /// </summary>
    internal const int MaxFetchPages = 20;

    /// <summary>
    /// Longest modification-time window one fetch requests. The official "Sipariş Paketlerini Çekme" documentation
    /// gives no maximum range, so a longer interval is split into consecutive windows of the one-hour span this
    /// client has always queried (see <c>OrderFetchWindowPlanner</c>).
    /// </summary>
    internal static readonly TimeSpan FetchWindowLength = TimeSpan.FromHours(1);

    /// <summary>
    /// Every <c>packageStatuses</c> value the official documentation lists, with its casing and in its order
    /// (<see cref="TrendyolGoPackageStatus.Documented"/>). The terminal statuses (Cancelled, UnSupplied, Delivered) are
    /// required: without them a cancellation or a delivery reported by Trendyol GO never reaches Wasla.
    /// </summary>
    internal static readonly string PackageStatusesFilter = string.Join(',', TrendyolGoPackageStatus.Documented);

    /// <summary>
    /// Retries of the same page after HTTP 429. A page gets at most three attempts; the third 429 fails the window.
    /// </summary>
    internal const int MaxThrottledRetries = 2;

    /// <summary>Wait after a 429 without a usable <c>Retry-After</c>.</summary>
    internal static readonly TimeSpan DefaultThrottleDelay = TimeSpan.FromSeconds(10);

    /// <summary>Longest wait honoured from <c>Retry-After</c>; a longer value is shortened to this.</summary>
    internal static readonly TimeSpan MaxThrottleDelay = TimeSpan.FromSeconds(60);

    /// <summary>What Orders stores for an item option: a name of 200 characters and a decimal(18,2) price.</summary>
    internal const int MaxOptionNameLength = 200;
    internal const decimal MaxOptionPrice = 9999999999999999.99m;

    /// <summary>Longer than any documented payment type or state; a longer value is cut in the log.</summary>
    private const int MaxLoggedValueLength = 40;

    private const string RemovedMark = " (çıkarıldı)";

    /// <summary>The name of a line the package sends without one.</summary>
    internal const string UnnamedProduct = "Item";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<TrendyolGoOptions> _options;
    private readonly ITrendyolGoApiRouter _apiRouter;
    private readonly ILogger<TrendyolGoFoodPlatformClient> _logger;
    private readonly TrendyolRequestRateLimiter _requestLimiter;
    private readonly TimeProvider _time;

    /// <param name="apiRouter">
    /// The host's rule for the API each connection talks to instead of <see cref="TrendyolGoOptions.BaseUrl"/> (Orders
    /// routes the webhook pilot's one connection to the stage API); asked before every request.
    /// </param>
    /// <param name="requestLimiter">
    /// The process-wide singleton. Required: a client with its own limiter would have its own budget.
    /// </param>
    public TrendyolGoFoodPlatformClient(
        HttpClient httpClient,
        IOptions<TrendyolGoOptions> options,
        ITrendyolGoApiRouter apiRouter,
        ILogger<TrendyolGoFoodPlatformClient> logger,
        TrendyolRequestRateLimiter requestLimiter,
        TimeProvider time)
    {
        _httpClient = httpClient;
        _options = options;
        _apiRouter = apiRouter;
        _logger = logger;
        _requestLimiter = requestLimiter;
        _time = time;
    }

    internal TrendyolRequestRateLimiter RequestLimiter => _requestLimiter;

    /// <summary>Named HttpClient key used during DI registration.</summary>
    public const string TrendyolGoHttpClientName = "TrendyolGo";

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public TimeSpan? MaxFetchWindow => FetchWindowLength;

    public async Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(
        ProviderConnectionContext connection,
        OrderFetchWindow window,
        CancellationToken ct)
    {
        var supplierId = TrendyolGoRequests.ResolveSupplierId(connection);
        if (string.IsNullOrWhiteSpace(supplierId))
            throw new InvalidOperationException("SupplierId could not be resolved (SupplierId and StoreId are empty)");

        if (window.EndUtc < window.StartUtc || window.EndUtc - window.StartUtc > FetchWindowLength)
            throw new ArgumentOutOfRangeException(nameof(window), "The fetch window must be ordered and at most FetchWindowLength long.");

        var startMs = ToUnixMilliseconds(window.StartUtc);
        var endMs = ToUnixMilliseconds(window.EndUtc);
        var collected = new List<ExternalOrderDto>();
        var seenPackages = new Dictionary<string, string>(StringComparer.Ordinal);
        int? previousTotalPages = null;
        var pagesFetched = 0;
        var swAll = Stopwatch.StartNew();

        for (var pageIndex = 0; pageIndex < MaxFetchPages; pageIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await FetchPackagePageAsync(connection, supplierId, startMs, endMs, pageIndex, ct);
            pagesFetched++;

            if (page.TotalPages is < 0 || page.TotalCount is < 0 || page.Page is < 0)
                throw PaginationFault("invalid pagination metadata", pagesFetched, collected.Count, page.TotalPages);

            if (page.Page is int echoedPage && echoedPage != pageIndex)
                throw PaginationFault("response page did not advance", pagesFetched, collected.Count, page.TotalPages);

            var content = page.Content ?? [];
            _logger.LogDebug(
                "Provider page fetched. Provider={Provider} Operation={Operation} Page={Page} PageCount={PageCount} PageSize={PageSize} ReportedTotalPages={ReportedTotalPages}",
                "TrendyolGo",
                "FetchOrders",
                pageIndex,
                content.Count,
                FetchPageSize,
                page.TotalPages);

            if (content.Count == 0)
            {
                if (ClaimsFurtherPages(page.TotalPages, previousTotalPages, pageIndex))
                    throw PaginationFault("empty page while more pages were reported", pagesFetched, collected.Count, page.TotalPages ?? previousTotalPages);

                break;
            }

            AddPackages(content, collected, seenPackages, pagesFetched);

            if (!HasAnotherPage(page.TotalPages, pageIndex, content.Count, FetchPageSize))
                break;

            if (pageIndex + 1 >= MaxFetchPages)
                throw PaginationFault("page cap reached while more pages were reported", pagesFetched, collected.Count, page.TotalPages ?? previousTotalPages);

            previousTotalPages = page.TotalPages ?? previousTotalPages;
        }

        swAll.Stop();
        _logger.LogDebug(
            "Provider fetch completed. Provider={Provider} Operation={Operation} WindowStartUtc={WindowStartUtc:O} WindowEndUtc={WindowEndUtc:O} PagesFetched={PagesFetched} OrdersFetched={OrdersFetched} ElapsedMs={ElapsedMs}",
            "TrendyolGo",
            "FetchOrders",
            window.StartUtc,
            window.EndUtc,
            pagesFetched,
            collected.Count,
            swAll.ElapsedMilliseconds);

        return collected;
    }

    private async Task<TrendyolGoPackagesResponse> FetchPackagePageAsync(
        ProviderConnectionContext connection,
        string supplierId,
        long startMs,
        long endMs,
        int pageIndex,
        CancellationToken ct)
    {
        var query = new List<string>
        {
            $"packageStatuses={PackageStatusesFilter}",
            $"size={FetchPageSize}",
            $"page={pageIndex}"
        };

        if (!string.IsNullOrWhiteSpace(connection.StoreId))
            query.Add($"storeId={Uri.EscapeDataString(connection.StoreId)}");

        query.Add($"packageModificationStartDate={startMs}");
        query.Add($"packageModificationEndDate={endMs}");

        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages?{string.Join("&", query)}";

        // Every attempt, including a 429 retry, takes a permit first. A 429 retries this same page.
        for (var attempt = 0; ; attempt++)
        {
            await _requestLimiter.AcquireAsync(ct);

            using var req = await BuildRequestAsync(HttpMethod.Get, path, connection, supplierId, ct);
            var sw = Stopwatch.StartNew();
            using var resp = await _httpClient.SendAsync(req, ct);
            sw.Stop();

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxThrottledRetries)
            {
                var (delay, source) = TrendyolGoRequests.ThrottleDelay(resp.Headers.RetryAfter, _time);
                _logger.LogWarning(
                    "Provider throttled the request; retrying the same page. Provider={Provider} Operation={Operation} StatusCode={StatusCode} Page={Page} Attempt={Attempt} RetryDelayMs={RetryDelayMs} RetryDelaySource={RetryDelaySource}",
                    "TrendyolGo",
                    "FetchOrders",
                    (int)resp.StatusCode,
                    pageIndex,
                    attempt + 1,
                    (long)delay.TotalMilliseconds,
                    source);
                _requestLimiter.Defer(delay);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                throw ProviderFailure("TrendyolGo", "FetchOrders", resp, sw.ElapsedMilliseconds, externalOrderId: null);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<TrendyolGoPackagesResponse>(stream, JsonOptions, ct)
                ?? new TrendyolGoPackagesResponse();
        }
    }

    private void AddPackages(
        List<TrendyolGoPackage> content,
        List<ExternalOrderDto> collected,
        Dictionary<string, string> seenPackages,
        int pagesFetched)
    {
        foreach (var package in content)
        {
            var dto = MapToExternalOrderDto(package);
            if (string.IsNullOrWhiteSpace(dto.ExternalOrderId))
            {
                collected.Add(dto);
                continue;
            }

            var signature = PackageSignature(dto);
            if (seenPackages.TryGetValue(dto.ExternalOrderId, out var existing))
            {
                if (!string.Equals(existing, signature, StringComparison.Ordinal))
                {
                    throw PaginationFault(
                        "conflicting duplicate package",
                        pagesFetched,
                        ordersFetched: collected.Count,
                        reportedTotalPages: null);
                }

                _logger.LogDebug(
                    "Duplicate package skipped. Provider={Provider} Operation={Operation} ExternalOrderId={ExternalOrderId}",
                    "TrendyolGo",
                    "FetchOrders",
                    dto.ExternalOrderId);
                continue;
            }

            seenPackages[dto.ExternalOrderId] = signature;
            collected.Add(dto);
        }
    }

    private static long ToUnixMilliseconds(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string PackageSignature(ExternalOrderDto dto) =>
        string.Join('\u001f', dto.ExternalStatus, dto.Total.ToString(System.Globalization.CultureInfo.InvariantCulture), dto.CustomerNote, dto.Items.Count);

    private static bool HasAnotherPage(int? totalPages, int pageIndex, int count, int pageSize)
    {
        if (totalPages is > 0)
            return pageIndex + 1 < totalPages.Value;

        return count >= pageSize;
    }

    private static bool ClaimsFurtherPages(int? totalPages, int? previousTotalPages, int pageIndex)
    {
        if (totalPages is > 0)
            return pageIndex + 1 < totalPages.Value;

        return previousTotalPages is > 0 && pageIndex + 1 < previousTotalPages.Value;
    }

    private InvalidOperationException PaginationFault(string reason, int pagesFetched, int ordersFetched, int? reportedTotalPages)
    {
        _logger.LogWarning(
            "Provider pagination failed. Provider={Provider} Operation={Operation} Reason={Reason} PagesFetched={PagesFetched} OrdersFetched={OrdersFetched} ReportedTotalPages={ReportedTotalPages}",
            "TrendyolGo",
            "FetchOrders",
            reason,
            pagesFetched,
            ordersFetched,
            reportedTotalPages);
        return new InvalidOperationException(
            $"TrendyolGo FetchOrders pagination failed: {reason}. PagesFetched={pagesFetched}.");
    }

    public async Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
    {
        var supplierId = EnsureSupplierAndExecutor(connection);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/picked";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(new { packageId = externalOrderId, preparationTime = preparationMinutes }, options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "AcceptOrder", externalOrderId, ct);
    }

    /// <summary>
    /// The time a step is reported with, in Unix milliseconds: a little in the past. Trendyol GO refuses a time ahead of its
    /// own clock (HTTP 400 <c>actualDate.invalid</c>, stage API, 2026-12-28, with a clock 0.45 s ahead), so the exact time
    /// fails whenever this server's clock runs slightly ahead. It took a time before the accept.
    /// </summary>
    private long ActualDate() => (_time.GetUtcNow() - ActualDateMargin).ToUnixTimeMilliseconds();

    /// <summary>How far this server's clock may run ahead without a step being refused.</summary>
    internal static readonly TimeSpan ActualDateMargin = TimeSpan.FromSeconds(2);

    public async Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        var supplierId = EnsureSupplierAndExecutor(connection);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/invoiced";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(new { packageId = externalOrderId, actualDate = ActualDate() }, options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "MarkInvoiced", externalOrderId, ct);
    }

    public async Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        var supplierId = EnsureSupplierAndExecutor(connection);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/{externalOrderId}/manual-shipped";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(new { actualDate = ActualDate() }, options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "MarkShipped", externalOrderId, ct);
    }

    public async Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
    {
        var supplierId = EnsureSupplierAndExecutor(connection);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/{externalOrderId}/manual-delivered";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(new { actualDate = ActualDate() }, options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "MarkDelivered", externalOrderId, ct);
    }

    /// <summary>
    /// Full cancellation through the documented "Sipariş İptali" (unsupplied) call: every item id of the package, with
    /// the operator's <paramref name="reasonId"/>. The provider refuses the request without item ids or with a reason
    /// outside its restaurant reasons (HTTP 400 on its stage API, 2026-11-03). A missing or unsupported reason, or a
    /// stored package that cannot supply a complete item id list, throws before any request.
    /// </summary>
    public async Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct)
    {
        if (reasonId is not { } reason || !ProviderRejectReasons.TrendyolGo.Contains(reason))
            throw new InvalidOperationException("TrendyolGo RejectOrder: the reason is missing or not a supported restaurant reason.");

        var supplierId = EnsureSupplierAndExecutor(connection);
        var itemIdList = PackageItemIdsToReject(order);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/unsupplied";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(new { packageId = order.ExternalOrderId, itemIdList, reasonId = reason }, options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "RejectOrder", order.ExternalOrderId, ct);
    }

    /// <summary>
    /// Every <c>lines[].items[].packageItemId</c> of the package this client returned for the order at its last sync, as
    /// the caller stored it (<see cref="ProviderOrderReference.StoredPayloadJson"/>; Wasla keeps no provider item id on
    /// its order items). Never <c>lineItemId</c>,
    /// a product id or a Wasla row id. The documentation defines a full cancellation as all the package item ids the
    /// packages call returned, so an item already reported as cancelled is listed too; a subset is a partial
    /// cancellation. Throws, so no request is sent, when the stored package is missing, unreadable or another package,
    /// or when any line has no items, any item is null, or any item has no id: sending the ids that remain would cancel
    /// only part of the order while Wasla records the whole order as cancelled.
    /// </summary>
    private static List<string> PackageItemIdsToReject(ProviderOrderReference order)
    {
        var package = StoredPackage(order);
        if (package is null)
            throw new InvalidOperationException("TrendyolGo RejectOrder: the order has no stored package to reject.");

        var lines = package.Lines;
        if (lines is not { Count: > 0 } || lines.Any(line => line?.Items is not { Count: > 0 }))
            throw IncompletePackage();

        var items = lines.SelectMany(line => line!.Items!).ToList();
        if (items.Any(item => item is null || string.IsNullOrWhiteSpace(item.PackageItemId)))
            throw IncompletePackage();

        return items.Select(item => item!.PackageItemId!).ToList();

        static InvalidOperationException IncompletePackage() =>
            new("TrendyolGo RejectOrder: the stored package has no complete item id list.");
    }

    /// <summary>The package stored for the order; null when it is unreadable or another package.</summary>
    private static TrendyolGoPackage? StoredPackage(ProviderOrderReference order)
    {
        try
        {
            var package = JsonSerializer.Deserialize<TrendyolGoPackage>(order.StoredPayloadJson, JsonOptions);
            return string.Equals(package?.Id, order.ExternalOrderId, StringComparison.Ordinal) ? package : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Partial cancellation (WAS-375) through the call of <see cref="RejectOrderAsync"/>: the documentation defines it as a
    /// subset of the package item ids, one id for one unit. The stage API took it for a Created, a Picking and an Invoiced
    /// package (2026-12-27) and then replaced the package (<see cref="TrendyolGoReplacedPackages"/>).
    /// </summary>
    public async Task RemoveItemsAsync(ProviderConnectionContext connection, ProviderOrderReference order, IReadOnlyList<ProviderItemRemoval> removals, CancellationToken ct)
    {
        var supplierId = EnsureSupplierAndExecutor(connection);
        var itemIdList = PackageItemIdsToRemove(order, removals);
        var path = $"/integrator/order/meal/suppliers/{supplierId}/packages/unsupplied";
        using var req = await BuildRequestAsync(HttpMethod.Put, path, connection, supplierId, ct);
        req.Content = JsonContent.Create(
            new { packageId = order.ExternalOrderId, itemIdList, reasonId = ProviderRejectReasons.TrendyolGoSoldOut },
            options: JsonOptions);
        await SendAndEnsureSuccessAsync(req, "RemoveItems", order.ExternalOrderId, ct);
    }

    /// <summary>
    /// The <c>packageItemId</c> of each unit to take out, read from the stored package like
    /// <see cref="PackageItemIdsToReject"/>. A line is counted as <see cref="MapToExternalOrderDto"/> returns it: only lines
    /// with a unit that is not cancelled. The line's last units go; its units are the same product with the same choices.
    /// Throws, so no request is sent, when a line, its name or its quantity is not the stored package's, when a unit has no
    /// id, and when nothing would be left: listing every id is a full cancellation.
    /// </summary>
    private static List<string> PackageItemIdsToRemove(ProviderOrderReference order, IReadOnlyList<ProviderItemRemoval> removals)
    {
        var lines = (StoredPackage(order)?.Lines ?? [])
            .Where(line => line is not null)
            .Select(line => (line.Name, Units: (line.Items ?? []).Where(item => item is { IsCancelled: false }).ToList()))
            .Where(line => line.Units.Count > 0)
            .ToList();

        var ids = new List<string>();
        foreach (var removal in removals)
        {
            if (removal.Line < 0 || removal.Line >= lines.Count || removals.Count(other => other.Line == removal.Line) > 1)
                throw new InvalidOperationException("TrendyolGo RemoveItems: the line is not in the stored package.");

            var (name, units) = lines[removal.Line];
            if (!string.Equals(name ?? UnnamedProduct, removal.ProductName, StringComparison.Ordinal) || units.Count != removal.CurrentQuantity)
                throw new InvalidOperationException("TrendyolGo RemoveItems: the line is not the one that was chosen.");
            if (removal.Quantity < 1 || removal.Quantity > units.Count)
                throw new InvalidOperationException("TrendyolGo RemoveItems: the quantity is not in the line.");

            foreach (var unit in units.TakeLast(removal.Quantity))
            {
                if (string.IsNullOrWhiteSpace(unit.PackageItemId))
                    throw new InvalidOperationException("TrendyolGo RemoveItems: the stored package has no complete item id list.");
                ids.Add(unit.PackageItemId);
            }
        }

        if (ids.Count == 0 || ids.Count >= lines.Sum(line => line.Units.Count))
            throw new InvalidOperationException("TrendyolGo RemoveItems: at least one unit goes and one stays.");

        return ids;
    }

    private static IEnumerable<TrendyolGoLineItem> Units(TrendyolGoPackage package) =>
        (package.Lines ?? []).SelectMany(line => line.Items ?? []).Where(unit => unit is not null);

    private Task<HttpRequestMessage> BuildRequestAsync(HttpMethod method, string path, ProviderConnectionContext connection, string supplierId, CancellationToken ct) =>
        TrendyolGoRequests.BuildAsync(method, path, connection, supplierId, _apiRouter, _options.Value.AgentName, ct);

    private static string EnsureSupplierAndExecutor(ProviderConnectionContext connection) =>
        TrendyolGoRequests.EnsureSupplierAndExecutor(connection);

    private ExternalOrderDto MapToExternalOrderDto(TrendyolGoPackage package)
    {
        var customerName = $"{package.Customer?.FirstName} {package.Customer?.LastName}".Trim();
        if (string.IsNullOrWhiteSpace(customerName)) customerName = "Customer";

        // The phone is Trendyol GO's call-centre or pool number, never the customer's own: the customer is reached by
        // dialling it and entering the pin code (Uber Eats transition, WAS-330).
        var phone = WithoutPlaceholder(package.Address?.Phone) ?? string.Empty;
        var callCode = WithoutPlaceholder(package.Address?.PinCode);
        // A Model 2 package (deliveryType GO) is delivered by the platform's courier and carries no delivery address:
        // nothing from its address fields is stored, whatever text they hold.
        var platformCourier = string.Equals(package.DeliveryType?.Trim(), PlatformCourierDeliveryType, StringComparison.OrdinalIgnoreCase);
        var fulfillmentMode = FulfillmentMode(package);
        var address = platformCourier ? string.Empty : BuildAddress(package.Address, withWorkplace: fulfillmentMode != ProviderFulfillmentMode.CustomerPickup);
        // Directions belong to an address: a package without one has none to show.
        var directions = address.Length == 0 ? null : WithoutPlaceholder(package.Address?.AddressDescription);
        // So do the parts and the location (WAS-365), and a pickup has none whatever its address fields hold.
        var addressParts = address.Length == 0 || fulfillmentMode == ProviderFulfillmentMode.CustomerPickup ? null : package.Address?.Parts();

        // packageCreationDate and packageModificationDate: epoch milliseconds in the official package model. A missing
        // or non-positive value stays null; Wasla does not substitute its own clock (WAS-125).
        var orderedAtUtc = FromEpochMilliseconds(package.PackageCreationDate);
        var modifiedAtUtc = FromEpochMilliseconds(package.PackageModificationDate);

        WarnIfUnknownPackageStatus(package.PackageStatus);

        var (paymentMethod, paymentStatus, mealCard) = MapPayment(package.Payment);

        var items = (package.Lines ?? new List<TrendyolGoLine>())
            .Select((line, idx) => MapLine(package.Id, line, idx))
            .Where(i => i.Quantity > 0)
            .ToList();

        var subtotal = items.Sum(i => i.TotalPrice);

        return new ExternalOrderDto(
            Platform: ProviderPlatform.TrendyolYemek,
            ExternalOrderId: package.Id ?? string.Empty,
            ExternalOrderCode: package.OrderNumber ?? package.OrderCode ?? package.Id ?? string.Empty,
            OrderedAtUtc: orderedAtUtc,
            CustomerName: customerName,
            CustomerPhone: phone,
            CustomerAddress: address,
            Subtotal: subtotal,
            DeliveryFee: AmountOrNull(package.TotalDeliveryPrice) ?? 0m,
            ServiceFee: 0m,
            Total: package.TotalPrice,
            PaymentMethod: paymentMethod,
            PaymentStatus: paymentStatus,
            ExternalStatus: package.PackageStatus ?? string.Empty,
            RawPayloadJson: JsonSerializer.Serialize(package, JsonOptions),
            Items: items,
            CustomerNote: package.CustomerNote,
            ModifiedAtUtc: modifiedAtUtc)
        {
            ShortOrderCode = ShortOrderCode(package),
            ProviderSupplierId = package.SupplierId,
            ProviderStoreId = package.StoreId,
            ProviderCancellationReasonCode = package.CancellationReasonCode,
            CustomerAddressDirections = directions,
            CustomerCallCode = callCode,
            AddressParts = addressParts,
            FulfillmentMode = fulfillmentMode,
            CourierArrival = CourierArrival(package, fulfillmentMode),
            MealCard = mealCard,
            DiscountAmount = Discount(package),
            ProviderOrderNumber = string.IsNullOrWhiteSpace(package.OrderNumber) ? null : package.OrderNumber.Trim(),
            IsReplacedPackage = TrendyolGoReplacedPackages.IsReplaced(
                package.PackageStatus,
                cancelledUnits: Units(package).Count(unit => unit.IsCancelled),
                otherUnits: Units(package).Count(unit => !unit.IsCancelled))
        };
    }

    /// <summary>
    /// The package's short <c>orderCode</c> (WAS-353: 3 characters, 5 after the Uber Eats transition), as sent apart from
    /// surrounding spaces. A code too long to be one is logged and left out, never cut.
    /// </summary>
    private string? ShortOrderCode(TrendyolGoPackage package)
    {
        var code = package.OrderCode?.Trim();
        if (string.IsNullOrEmpty(code))
            return null;
        if (code.Length <= ExternalOrderDto.ShortOrderCodeMaxLength)
            return code;

        _logger.LogWarning(
            "Trendyol order code ignored: it is longer than a short code. ExternalOrderId={ExternalOrderId}, Length={Length}",
            package.Id,
            code.Length);
        return null;
    }

    /// <summary>
    /// Who takes the package to the customer (WAS-318). An in-store pickup (<c>storePickupSelected</c> true) is the
    /// customer's, whatever <c>deliveryType</c> says: Trendyol GO shows a pickup as <c>STORE</c>, even for a seller that
    /// asked for <c>GO</c> (stage check of 2026-12-19, WAS-315). Otherwise <c>deliveryType</c> <c>GO</c> is the platform's
    /// courier (Model 2) and <c>STORE</c> the restaurant's (Model 1). Any other value, or none, is unknown.
    /// </summary>
    private static ProviderFulfillmentMode? FulfillmentMode(TrendyolGoPackage package)
    {
        if (package.StorePickupSelected == true)
            return ProviderFulfillmentMode.CustomerPickup;

        return package.DeliveryType?.Trim().ToUpperInvariant() switch
        {
            "GO" => ProviderFulfillmentMode.PlatformCourier,
            "STORE" => ProviderFulfillmentMode.RestaurantCourier,
            _ => null
        };
    }

    /// <summary>
    /// Logs a package status that <see cref="TrendyolGoPackageStatus"/> does not recognize as a warning, so an unknown
    /// status that ingestion stores as New leaves a trace. A missing or blank status logs nothing. The level and message
    /// template are the ones this client logged through the Orders status mapper before WAS-232 (decision R5(a));
    /// ingestion still logs its own warning for the same status. The client maps no status.
    /// </summary>
    private void WarnIfUnknownPackageStatus(string? packageStatus)
    {
        var status = TrendyolGoPackageStatus.Normalize(packageStatus);
        if (status.Length == 0 || TrendyolGoPackageStatus.Recognize(status) is not null)
            return;

        _logger.LogWarning("Unknown Trendyol status '{ExternalStatus}', defaulting to New", status);
    }

    /// <summary>
    /// When the platform's courier is expected at the restaurant (WAS-357), only for an order that courier collects. The
    /// documentation gives <c>pickupEtaState</c> three values: <c>SUCCESS</c> with the two times, <c>FAILED</c> when no
    /// courier was assigned within 23 minutes, which a later assignment replaces, and empty. An empty or unknown state, a
    /// missing or 0 time and a latest time before the earliest are no estimate. An unknown state is logged by itself.
    /// <c>isCourierNearby</c> true replaces all of it (WAS-376).
    /// </summary>
    private ProviderCourierArrival? CourierArrival(TrendyolGoPackage package, ProviderFulfillmentMode? fulfillmentMode)
    {
        if (fulfillmentMode != ProviderFulfillmentMode.PlatformCourier)
            return null;

        if (package.IsCourierNearby == true)
            return new ProviderCourierArrival(ProviderCourierArrivalState.Nearby);

        var state = package.PickupEtaState?.Trim() ?? string.Empty;
        switch (state.ToUpperInvariant())
        {
            case "":
                return null;

            case "FAILED":
                return new ProviderCourierArrival(ProviderCourierArrivalState.NotAssigned);

            case "SUCCESS":
                var earliest = FromEpochMilliseconds(package.EstimatedPickupTimeMin);
                var latest = FromEpochMilliseconds(package.EstimatedPickupTimeMax);
                return earliest is not null && latest >= earliest
                    ? new ProviderCourierArrival(ProviderCourierArrivalState.Estimated, earliest, latest)
                    : null;

            default:
                _logger.LogWarning("Unknown Trendyol GO courier assignment state. State={PickupEtaState}", Cut(state, MaxLoggedValueLength));
                return null;
        }
    }

    private static DateTime? FromEpochMilliseconds(long? value)
    {
        if (value is not > 0 || value.Value > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            return null;

        return DateTimeOffset.FromUnixTimeMilliseconds(value.Value).UtcDateTime;
    }

    private ExternalOrderItemDto MapLine(string? packageId, TrendyolGoLine line, int idx)
    {
        var items = line.Items ?? new List<TrendyolGoLineItem>();
        var qty = items.Count(i => i is { IsCancelled: false });

        var options = new List<ExternalOrderItemOptionDto>();
        AddLineIngredients(packageId, line, options);
        if (line.ModifierProducts is { Count: > 0 })
        {
            foreach (var mod in line.ModifierProducts)
            {
                FlattenModifier(mod, prefix: string.Empty, options);
            }
        }

        var extId = $"{packageId}-line-{idx + 1}";
        var unit = line.UnitSellingPrice;
        var total = unit * qty;

        return new ExternalOrderItemDto(
            ExternalItemId: extId,
            ProductName: line.Name ?? UnnamedProduct,
            Quantity: qty,
            UnitPrice: unit,
            TotalPrice: total,
            Notes: null,
            Options: options);
    }

    /// <summary>
    /// The product's own extra and removed ingredients (WAS-352), before its modifier choices and worded like the
    /// modifier-level ones in <see cref="FlattenModifier"/>, without a modifier name in front. An extra's price is shown
    /// only: whether <c>unitSellingPrice</c> already includes it is not documented, so no total changes. An entry without
    /// a readable name is left out with a warning. A name is cut to what an option can store, the removed mark kept whole,
    /// so a long one cannot fail the order's save.
    /// </summary>
    private void AddLineIngredients(string? packageId, TrendyolGoLine line, List<ExternalOrderItemOptionDto> options)
    {
        var unreadable = 0;
        foreach (var (name, price) in ReadIngredients(line.ExtraIngredients, ref unreadable))
            options.Add(new ExternalOrderItemOptionDto(Cut(name, MaxOptionNameLength), price));

        foreach (var (name, _) in ReadIngredients(line.RemovedIngredients, ref unreadable))
            options.Add(new ExternalOrderItemOptionDto(Cut(name, MaxOptionNameLength - RemovedMark.Length) + RemovedMark, 0m));

        if (unreadable > 0)
        {
            _logger.LogWarning(
                "Trendyol GO line ingredients without a readable name were left out. PackageId={PackageId}, Count={Count}",
                packageId,
                unreadable);
        }
    }

    /// <summary>The first <paramref name="max"/> characters at most, never half of a surrogate pair.</summary>
    private static string Cut(string value, int max)
    {
        if (value.Length <= max)
            return value;

        return value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
    }

    private static List<(string Name, decimal Price)> ReadIngredients(JsonElement? list, ref int unreadable)
    {
        var ingredients = new List<(string Name, decimal Price)>();
        if (list is not { } value)
            return ingredients;

        if (value.ValueKind != JsonValueKind.Array)
        {
            unreadable++;
            return ingredients;
        }

        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("name", out var nameValue)
                && nameValue.ValueKind == JsonValueKind.String
                && nameValue.GetString() is { } name
                && !string.IsNullOrWhiteSpace(name))
            {
                var price = entry.TryGetProperty("price", out var priceValue)
                    && priceValue.ValueKind == JsonValueKind.Number
                    && priceValue.TryGetDecimal(out var amount)
                    && Math.Abs(amount) <= MaxOptionPrice
                        ? amount
                        : 0m;
                ingredients.Add((name.Trim(), price));
            }
            else
            {
                unreadable++;
            }
        }

        return ingredients;
    }

    private static void FlattenModifier(TrendyolGoModifierProduct mod, string prefix, List<ExternalOrderItemOptionDto> options)
    {
        var name = mod.Name ?? "Modifier";
        var current = string.IsNullOrWhiteSpace(prefix) ? name : $"{prefix} > {name}";

        if (mod.ModifierProducts is { Count: > 0 })
        {
            foreach (var child in mod.ModifierProducts.OfType<TrendyolGoModifierProduct>())
                FlattenModifier(child, current, options);
        }
        else
        {
            // leaf
            options.Add(new ExternalOrderItemOptionDto(current, mod.Price));
        }

        if (mod.ExtraIngredients is { Count: > 0 })
        {
            foreach (var x in mod.ExtraIngredients.OfType<TrendyolGoIngredient>())
                options.Add(new ExternalOrderItemOptionDto($"{current} > {x.Name}", x.Price));
        }

        if (mod.RemovedIngredients is { Count: > 0 })
        {
            foreach (var r in mod.RemovedIngredients.OfType<TrendyolGoIngredient>())
                options.Add(new ExternalOrderItemOptionDto($"{current} > {r.Name}{RemovedMark}", 0m));
        }
    }

    private static decimal? Discount(TrendyolGoPackage package) => TrendyolGoDiscounts.Read(
        package.Coupon,
        package.Promotions,
        (package.Lines ?? []).OfType<TrendyolGoLine>()
            .SelectMany(line => (line.Items ?? []).OfType<TrendyolGoLineItem>())
            .Select(item => new TrendyolGoDiscounts.Unit(item.IsCancelled, item.Coupon, item.Promotions))
            .ToList());

    /// <summary>An amount an order can store: a JSON number from 0 to what a decimal(18,2) column holds; anything else is null.</summary>
    internal static decimal? AmountOrNull(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } number && number.TryGetDecimal(out var amount) && amount is >= 0m and <= MaxOptionPrice
            ? amount
            : null;

    /// <summary>A null or an empty list as no value, so a stored raw payload without the field stays as it was.</summary>
    private static JsonElement? NullWhenEmpty(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Null } || value is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() == 0
            ? null
            : value;

    /// <summary>
    /// How the order is paid. A meal card paid online stays an online payment and may name its brand; one used at the door
    /// is a payment method of its own, not paid yet, with its brand and form (WAS-354). A value Trendyol GO does not
    /// document leaves the method, or the brand, unknown and is logged by itself, without the order: it never fails the
    /// import.
    /// </summary>
    private (ProviderPaymentMethod Method, ProviderPaymentStatus Status, ProviderMealCard? MealCard) MapPayment(TrendyolGoPayment? payment)
    {
        var type = payment?.PaymentType?.Trim() ?? string.Empty;
        switch (type.ToUpperInvariant())
        {
            case "":
                return (ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Unknown, null);

            case "PAY_WITH_CARD":
                return (ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid, null);

            case "PAY_WITH_MEAL_CARD":
                var source = payment?.MealCard?.CardSourceType?.Trim() ?? string.Empty;
                var onlineCard = TrendyolGoMealCards.Online(source);
                if (onlineCard is null)
                    WarnIfStated("mealCard.cardSourceType", source);
                return (ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid, onlineCard);

            case "PAY_WITH_ON_DELIVERY":
                var onDeliveryType = payment?.OnDelivery?.PaymentType?.Trim() ?? string.Empty;
                if (string.Equals(onDeliveryType, "CASH", StringComparison.OrdinalIgnoreCase))
                    return (ProviderPaymentMethod.Cash, ProviderPaymentStatus.Pending, null);
                if (string.Equals(onDeliveryType, "CARD", StringComparison.OrdinalIgnoreCase))
                    return (ProviderPaymentMethod.CreditCard, ProviderPaymentStatus.Pending, null);
                if (TrendyolGoMealCards.OnDelivery(onDeliveryType) is { } card)
                    return (ProviderPaymentMethod.MealCard, ProviderPaymentStatus.Pending, card);
                WarnIfStated("onDelivery.paymentType", onDeliveryType);
                return (ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Pending, null);

            default:
                WarnIfStated("paymentType", type);
                return (ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Unknown, null);
        }

        void WarnIfStated(string field, string value)
        {
            if (value.Length > 0)
                _logger.LogWarning("Unknown Trendyol GO payment value. Field={PaymentField}, Value={PaymentValue}", field, Cut(value, MaxLoggedValueLength));
        }
    }

    /// <summary>
    /// Texts Trendyol GO writes into the address fields instead of a delivery address (Get Order Packages, checked
    /// 2026-12-07): a Model 2 package (<c>deliveryType</c> <c>GO</c>, the platform's courier) carries "TGO Yemek", an
    /// in-store pickup (<c>storePickupSelected</c>) "Uber Eats Trendyol Go - Yemek"; "Trendyol Yemek" is the earlier
    /// text. A Model 1 package has a real street, with "TGO Yemek" only in its building, floor and flat fields (WAS-313). The
    /// documentation's text calls the Model 2 value "Uber Eats Trendyol Go - Meal" (checked 2026-12-21, WAS-330).
    /// </summary>
    private static readonly string[] AddressPlaceholders =
        ["Trendyol Yemek", "TGO Yemek", "Uber Eats Trendyol Go - Yemek", "Uber Eats Trendyol Go - Meal"];

    /// <summary><c>deliveryType</c> of a Model 2 package, delivered by the platform's courier; Model 1 is <c>STORE</c>.</summary>
    private const string PlatformCourierDeliveryType = "GO";

    /// <summary>The trimmed value, or null when it is blank or a provider placeholder text.</summary>
    private static string? WithoutPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsAddressPlaceholder(value) ? null : value.Trim();

    private static bool IsAddressPlaceholder(string value) =>
        AddressPlaceholders.Any(placeholder => string.Equals(value.Trim(), placeholder, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The address as one text: the full address, the workplace the customer named (WAS-377; nothing is delivered on a
    /// pickup, so it has none), the neighbourhood and the city.
    /// </summary>
    private static string BuildAddress(TrendyolGoAddress? a, bool withWorkplace)
    {
        if (a is null) return string.Empty;
        // A placeholder street means the package has no delivery address: a neighbourhood or city alone is not one.
        if (a.Address1 is not null && IsAddressPlaceholder(a.Address1)) return string.Empty;

        var parts = new List<string>();
        foreach (var part in new[] { a.Address1, withWorkplace ? a.Workplace() : null, a.Neighborhood, a.City })
        {
            if (!string.IsNullOrWhiteSpace(part) && !IsAddressPlaceholder(part))
                parts.Add(part);
        }

        return string.Join(", ", parts);
    }

    private async Task SendAndEnsureSuccessAsync(
        HttpRequestMessage request,
        string operation,
        string? externalOrderId,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var resp = await _httpClient.SendAsync(request, ct);
        sw.Stop();
        if (resp.IsSuccessStatusCode)
            return;

        throw ProviderFailure("TrendyolGo", operation, resp, sw.ElapsedMilliseconds, externalOrderId);
    }

    private ProviderRequestException ProviderFailure(
        string provider,
        string operation,
        HttpResponseMessage response,
        long elapsedMs,
        string? externalOrderId)
    {
        var statusCode = (int)response.StatusCode;
        _logger.LogWarning(
            "Provider request failed. Provider={Provider} Operation={Operation} StatusCode={StatusCode} ElapsedMs={ElapsedMs} ExternalOrderId={ExternalOrderId}",
            provider,
            operation,
            statusCode,
            elapsedMs,
            externalOrderId);
        return new ProviderRequestException(provider, operation, statusCode);
    }

    // ---- internal DTOs (minimal) ----

    private sealed class TrendyolGoPackagesResponse
    {
        public int? Page { get; set; }
        public int? Size { get; set; }
        public int? TotalPages { get; set; }
        public int? TotalCount { get; set; }
        public List<TrendyolGoPackage>? Content { get; set; }
    }

    private sealed class TrendyolGoPackage
    {
        private string? _pickupEtaState;
        private JsonElement? _totalDeliveryPrice;
        private JsonElement? _coupon;
        private JsonElement? _promotions;

        public string? Id { get; set; }

        /// <summary>
        /// A JSON number in the documented package model. Read as text, and a value of any other shape reads as null, so
        /// a change of its JSON type cannot fail the whole page (compare <see cref="TrendyolGoLineItem.LineItemId"/>,
        /// WAS-126). Optional: ingestion only refuses a value that contradicts the connection.
        /// </summary>
        [JsonConverter(typeof(IdentifierAsTextConverter))]
        public string? SupplierId { get; set; }

        /// <summary>The package's store, read like <see cref="SupplierId"/>.</summary>
        [JsonConverter(typeof(IdentifierAsTextConverter))]
        public string? StoreId { get; set; }

        public string? OrderCode { get; set; }
        public string? OrderNumber { get; set; }
        public long? PackageCreationDate { get; set; }
        public long? PackageModificationDate { get; set; }
        public string? PackageStatus { get; set; }
        public decimal TotalPrice { get; set; }

        /// <summary>
        /// The minutes the package was accepted with. Kept for the package that replaces this one, which is accepted with the
        /// same (<see cref="TrendyolGoReplacedPackages.PreparationMinutes"/>); the empty value 0 is not written.
        /// </summary>
        [JsonConverter(typeof(EpochOrNullConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? PreparationTime { get; set; }

        public TrendyolGoCustomer? Customer { get; set; }
        public TrendyolGoAddress? Address { get; set; }
        public List<TrendyolGoLine>? Lines { get; set; }
        public TrendyolGoPayment? Payment { get; set; }
        public string? CustomerNote { get; set; }

        /// <summary>
        /// The delivery fee of an order the restaurant's own courier delivers (WAS-355); null when none was charged. Kept as
        /// sent, like the discounts below: another shape cannot fail the whole page, and the stored raw payload shows what
        /// came, because no order with a fee or a discount has been seen.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? TotalDeliveryPrice
        {
            get => _totalDeliveryPrice;
            set => _totalDeliveryPrice = NullWhenEmpty(value);
        }

        /// <summary>The package's coupon; <see cref="TrendyolGoDiscounts"/> reads it. Always empty after the Uber Eats transition.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Coupon
        {
            get => _coupon;
            set => _coupon = NullWhenEmpty(value);
        }

        /// <summary>The package's promotions, read like <see cref="Coupon"/>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Promotions
        {
            get => _promotions;
            set => _promotions = NullWhenEmpty(value);
        }

        /// <summary><c>deliveryType</c>: <c>GO</c> (the platform's courier) or <c>STORE</c> (the restaurant's), WAS-318.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DeliveryType { get; set; }

        /// <summary><c>storePickupSelected</c>: true for an in-store pickup ("Gel Al"), WAS-318.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? StorePickupSelected { get; set; }

        /// <summary>
        /// <c>pickupEtaState</c> and the courier's earliest and latest expected arrival in epoch milliseconds (WAS-357). When
        /// they are filled has not been seen, so a value of another JSON type reads as none and cannot fail the page. The
        /// documented empty values, "" and 0, read as none too and are not written to the stored raw payload.
        /// </summary>
        [JsonConverter(typeof(TextOrNumberConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PickupEtaState
        {
            get => _pickupEtaState;
            set => _pickupEtaState = string.IsNullOrWhiteSpace(value) ? null : value;
        }

        [JsonConverter(typeof(EpochOrNullConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? EstimatedPickupTimeMin { get; set; }

        [JsonConverter(typeof(EpochOrNullConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? EstimatedPickupTimeMax { get; set; }

        /// <summary>
        /// <c>isCourierNearby</c> (WAS-376). The packages page shows it without a description; the webhook event
        /// <c>courierNearby</c> is documented as the courier approaching the restaurant. Only a JSON <c>true</c> counts.
        /// </summary>
        [JsonConverter(typeof(TrueOrNullConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IsCourierNearby { get; set; }

        /// <summary>
        /// <c>cancelInfo.reasonCode</c>, the only part of that object read. The Meal packages documentation has the field
        /// and shows it as <c>null</c>; the object's contents are documented on the Meal webhook payloads. Only this code
        /// is written back to the stored raw payload.
        /// </summary>
        [JsonPropertyName("cancelInfo")]
        [JsonConverter(typeof(CancelInfoReasonCodeConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int? CancellationReasonCode { get; set; }
    }

    /// <summary>
    /// Passes over a value that a tolerant converter does not read. <c>Skip</c> must not be used in a converter: it throws,
    /// also for a plain <c>false</c>, while a page larger than the first buffer is still arriving, and that fails every order
    /// on the page (seen on the stage API, 2026-12-28). A converter always gets its value whole, so <c>TrySkip</c> succeeds.
    /// </summary>
    private static void PassOver(ref Utf8JsonReader reader)
    {
        if (!reader.TrySkip())
            throw new JsonException("A value of the page is incomplete.");
    }

    /// <summary>A JSON <c>true</c>; anything else, <c>false</c> included, reads as null.</summary>
    private sealed class TrueOrNullConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.True)
                return true;

            PassOver(ref reader);
            return null;
        }

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) => writer.WriteBooleanValue(value == true);
    }

    /// <summary>A whole JSON number above 0; anything else, the documented empty 0 included, reads as null.</summary>
    private sealed class EpochOrNullConverter : JsonConverter<long?>
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
                return reader.TryGetInt64(out var value) && value > 0 ? value : null;

            PassOver(ref reader);
            return null;
        }

        public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
        {
            if (value is { } epoch)
                writer.WriteNumberValue(epoch);
            else
                writer.WriteNullValue();
        }
    }

    private sealed class CancelInfoReasonCodeConverter : JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return TrendyolGoCancelInfo.ReasonCode(document.RootElement);
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("reasonCode", value.GetValueOrDefault());
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Reads an identifier given as a JSON number or string as its text; null, an object or an array reads as null.
    /// Writes a canonical integer (digits without a leading zero, or "0") back as a number, so the stored raw payload
    /// keeps the documented shape; anything else, such as "00123", is written as a string, because it is not a valid
    /// JSON number and writing it raw would fail the whole page.
    /// </summary>
    private sealed class IdentifierAsTextConverter : JsonConverter<string?>
    {
        public override bool HandleNull => true;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Number:
                    return Encoding.UTF8.GetString(reader.HasValueSequence ? System.Buffers.BuffersExtensions.ToArray(reader.ValueSequence) : reader.ValueSpan);
                case JsonTokenType.String:
                    var text = reader.GetString();
                    return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                default:
                    PassOver(ref reader);
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null)
                writer.WriteNullValue();
            else if (value.Length > 0 && value.All(char.IsAsciiDigit) && (value.Length == 1 || value[0] != '0'))
                writer.WriteRawValue(value);
            else
                writer.WriteStringValue(value);
        }
    }

    private sealed class TrendyolGoCustomer
    {
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    private sealed class TrendyolGoAddress
    {
        private string? _apartmentNumber;
        private string? _floor;
        private string? _doorNumber;
        private string? _district;
        private string? _postalCode;
        private string? _latitude;
        private string? _longitude;
        private string? _company;

        public string? Phone { get; set; }
        public string? Address1 { get; set; }
        public string? City { get; set; }
        public string? Neighborhood { get; set; }

        /// <summary>Directions to the address, such as "Kadıköy - ISA2"; a placeholder text on Model 2 packages.</summary>
        public string? AddressDescription { get; set; }

        /// <summary>
        /// The code the caller enters after dialling <see cref="Phone"/>: the Uber pin code for Uber orders, the TGO
        /// order number for TGO orders. A string in the documented examples; a number is read as its digits.
        /// </summary>
        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? PinCode { get; set; }

        // Read for Parts and Workplace only. They have no getter, so they are never written to the stored raw payload: the
        // location of a placeholder address must not be stored there either (WAS-365).

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? ApartmentNumber { set => _apartmentNumber = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? Floor { set => _floor = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? DoorNumber { set => _doorNumber = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? District { set => _district = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? PostalCode { set => _postalCode = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? Latitude { set => _latitude = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? Longitude { set => _longitude = value; }

        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? Company { set => _company = value; }

        /// <summary>
        /// The workplace the customer named (<c>company</c>, WAS-377); null for a blank or placeholder text and when another
        /// part of the address, or a piece of <see cref="Address1"/> between commas, already says the same.
        /// </summary>
        public string? Workplace()
        {
            if (string.IsNullOrWhiteSpace(_company) || Part(_company) is not { } name)
                return null;

            name = Cut(name.Trim(), MaxWorkplaceLength);
            return (Address1 ?? string.Empty).Split(',').Append(Neighborhood).Append(_district).Append(City).Any(part => SameText(part, name)) ? null : name;
        }

        /// <summary>A longer name is cut: the address column holds 1000 characters, and a name never refuses an order.</summary>
        private const int MaxWorkplaceLength = 200;

        /// <summary>The same words whatever their case, with the Turkish i and ı.</summary>
        private static bool SameText(string? left, string right) =>
            string.Compare(left?.Trim(), right, CultureInfo.GetCultureInfo("tr-TR"), CompareOptions.IgnoreCase) == 0;

        /// <summary>
        /// The address parts and the location (WAS-365). <see cref="Address1"/> is the whole address as one text that the
        /// documentation forbids to split, so there is no street or house number. For orders the restaurant delivers the
        /// documentation (checked 2026-12-27) announces a placeholder in <c>apartmentNumber</c>, <c>floor</c> and
        /// <c>doorNumber</c>, with "2TGO Yemek" as an example floor, so a part that only contains one is dropped too.
        /// </summary>
        public ExternalAddressParts? Parts() => ExternalAddressParts.From(
            building: Part(_apartmentNumber),
            floor: Part(_floor),
            flat: Part(_doorNumber),
            area: Part(Neighborhood),
            mainArea: Part(_district),
            city: Part(City),
            postcode: Part(_postalCode),
            latitude: _latitude,
            longitude: _longitude);

        private static string? Part(string? value) =>
            value is null || AddressPlaceholders.Any(placeholder => value.Contains(placeholder, StringComparison.OrdinalIgnoreCase)) ? null : value;
    }

    /// <summary>
    /// Reads a JSON string or number as text, anything else as null, and writes the text back as a JSON string, so a
    /// code with a leading zero keeps its digits in the stored raw payload. A string that is not valid Unicode (an
    /// unpaired surrogate escape) reads as null: an optional field never fails the page.
    /// </summary>
    private sealed class TextOrNumberConverter : JsonConverter<string?>
    {
        public override bool HandleNull => true;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Number:
                    return Encoding.UTF8.GetString(reader.HasValueSequence ? System.Buffers.BuffersExtensions.ToArray(reader.ValueSequence) : reader.ValueSpan);
                case JsonTokenType.String:
                    try
                    {
                        return reader.GetString();
                    }
                    catch (InvalidOperationException)
                    {
                        return null;
                    }
                default:
                    PassOver(ref reader);
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(value);
        }
    }

    private sealed class TrendyolGoLine
    {
        private JsonElement? _extraIngredients;
        private JsonElement? _removedIngredients;

        public string? Name { get; set; }
        public decimal UnitSellingPrice { get; set; }
        public List<TrendyolGoLineItem>? Items { get; set; }
        public List<TrendyolGoModifierProduct>? ModifierProducts { get; set; }

        /// <summary>
        /// The product's own extra ingredients (WAS-352). The packages documentation shows these lists only empty, on the
        /// line and on its modifier choices, never an entry's shape. This one is kept as sent: an unexpected shape cannot
        /// fail the whole page, and the stored raw payload shows what came. An empty list reads as null and is not written, so a package without any is stored as before.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? ExtraIngredients
        {
            get => _extraIngredients;
            set => _extraIngredients = NullWhenEmpty(value);
        }

        /// <summary>The ingredients the customer removed from the product, read like <see cref="ExtraIngredients"/>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? RemovedIngredients
        {
            get => _removedIngredients;
            set => _removedIngredients = NullWhenEmpty(value);
        }
    }

    private sealed class TrendyolGoLineItem
    {
        private JsonElement? _coupon;
        private JsonElement? _promotions;

        public bool IsCancelled { get; set; }
        public string? PackageItemId { get; set; }

        /// <summary>A JSON number in the documented package model (<c>packageItemId</c> is a string).</summary>
        public long? LineItemId { get; set; }

        /// <summary>The unit's discounts (WAS-355), kept as sent like the package's (<see cref="TrendyolGoPackage.Coupon"/>).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Coupon
        {
            get => _coupon;
            set => _coupon = NullWhenEmpty(value);
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Promotions
        {
            get => _promotions;
            set => _promotions = NullWhenEmpty(value);
        }
    }

    private sealed class TrendyolGoModifierProduct
    {
        public string? Name { get; set; }

        [JsonConverter(typeof(PriceOrZeroConverter))]
        public decimal Price { get; set; }

        public List<TrendyolGoModifierProduct?>? ModifierProducts { get; set; }
        public List<TrendyolGoIngredient?>? ExtraIngredients { get; set; }
        public List<TrendyolGoIngredient?>? RemovedIngredients { get; set; }
    }

    private sealed class TrendyolGoIngredient
    {
        public string Name { get; set; } = string.Empty;

        [JsonConverter(typeof(PriceOrZeroConverter))]
        public decimal Price { get; set; }
    }

    /// <summary>
    /// The price of a modifier choice or of one of its ingredients: 0 when it is null, not a JSON number, or more than an
    /// option can store, like a line's own ingredients (<see cref="ReadIngredients"/>). The price is only shown, so an
    /// unreadable one must not fail the page and hold back every other order on it.
    /// </summary>
    private sealed class PriceOrZeroConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
                return reader.TryGetDecimal(out var amount) && Math.Abs(amount) <= MaxOptionPrice ? amount : 0m;

            PassOver(ref reader);
            return 0m;
        }

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }

    private sealed class TrendyolGoPayment
    {
        public string? PaymentType { get; set; }
        public TrendyolGoOnDelivery? OnDelivery { get; set; }
        public TrendyolGoMealCard? MealCard { get; set; }
    }

    private sealed class TrendyolGoOnDelivery
    {
        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? PaymentType { get; set; }
    }

    private sealed class TrendyolGoMealCard
    {
        /// <summary>The documentation names the field but no value, so another JSON type must not fail the page.</summary>
        [JsonConverter(typeof(TextOrNumberConverter))]
        public string? CardSourceType { get; set; }
    }
}

