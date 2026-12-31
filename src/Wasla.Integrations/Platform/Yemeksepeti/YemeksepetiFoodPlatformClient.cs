using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Diagnostics;

namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>
/// Yemeksepeti restaurants through the Delivery Hero POS Integration Middleware, Direct flow (WAS-306). Orders are
/// pushed to Wasla (the plugin endpoints in Wasla.Api), so there is nothing to poll: <see cref="FetchOrdersAsync"/>
/// returns no orders and makes no request. Accept and reject are status updates sent to the callback address the
/// middleware put into each order, authenticated with a bearer token from the middleware login. The connection's two
/// credentials are the plugin username and password. <c>order_picked_up</c> reports that the customer collected a pickup
/// order (WAS-320) or that the restaurant's own courier left with a vendor-delivery order (WAS-319); there is no
/// delivered report. Marking an order ready tells a Delivery Hero rider the food is prepared
/// (<c>preparation-completed</c>, WAS-338) and sends nothing for any other order. Sold-out products are taken out of an
/// accepted order through its <c>orderProductModificationUrl</c> (WAS-375).
/// </summary>
public sealed class YemeksepetiFoodPlatformClient : IFoodPlatformClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// The middleware refuses an acceptance time less than 2 minutes after the request; a time from the order that is
    /// closer than this is replaced by <see cref="DefaultAcceptanceLead"/>.
    /// </summary>
    internal static readonly TimeSpan MinimumAcceptanceLead = TimeSpan.FromMinutes(3);

    /// <summary>The acceptance time used when the order carries no usable one: the "meaningful default" of the contract.</summary>
    internal static readonly TimeSpan DefaultAcceptanceLead = TimeSpan.FromMinutes(20);

    private readonly HttpClient _httpClient;
    private readonly YemeksepetiOptions _options;
    private readonly ILogger<YemeksepetiFoodPlatformClient> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Upper bound on cached tokens. Once no acquisition is in progress, the cache holds only entries with a token and
    /// at most this many. While acquisitions run, each one adds at most one entry on top. A failed or cancelled
    /// acquisition leaves no entry. Expired entries are pruned whenever a token is acquired. Past this bound a new
    /// token is used for its own request only and is not cached.
    /// </summary>
    internal const int MaxCachedTokens = 4096;

    // Refreshed 5 minutes before it expires, so a token never runs out during a request.
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);

    // This client is a process-wide singleton shared by every tenant, so a cached token is bound to the platform
    // connection, the login endpoint and the exact credentials that obtained it (see TokenCacheKey). The key is an
    // HMAC under a random per-instance key: it holds no credential text and is useless outside this process.
    private readonly ConcurrentDictionary<string, TokenSlot> _tokenCache = new(StringComparer.Ordinal);
    private readonly byte[] _tokenCacheKeySecret = RandomNumberGenerator.GetBytes(32);

    public YemeksepetiFoodPlatformClient(
        IHttpClientFactory httpClientFactory,
        IOptions<YemeksepetiOptions> options,
        ILogger<YemeksepetiFoodPlatformClient> logger,
        TimeProvider? time = null)
    {
        _httpClient = httpClientFactory.CreateClient(YemeksepetiHttpClientName);
        _options = options.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Number of cached token entries, for tests of the cache bound.</summary>
    internal int CachedTokenCount => _tokenCache.Count;

    /// <summary>
    /// The operation of a <see cref="ProviderRequestException"/> for a login that was answered with an error: the request it
    /// was for was never sent.
    /// </summary>
    public const string LoginOperation = "Token";

    /// <summary>Named HttpClient key used during DI registration.</summary>
    public const string YemeksepetiHttpClientName = "Yemeksepeti";

    public ProviderPlatform Platform => ProviderPlatform.Yemeksepeti;

    /// <summary>Orders are pushed, never fetched.</summary>
    public TimeSpan? MaxFetchWindow => null;

    // ── Orders ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The middleware pushes every order to the plugin endpoint; there is no order list to poll in the Direct flow. No
    /// request is made and no credential is resolved.
    /// </summary>
    public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(
        ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>(Array.Empty<ExternalOrderDto>());

    /// <summary>Not usable for this provider: accepting needs the order's callback address, which only the stored order holds.</summary>
    public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) =>
        throw new NotSupportedException("Yemeksepeti orders are accepted with their stored order (callback address and times).");

    /// <summary>
    /// Sends <c>order_accepted</c> to the order's <c>callbackUrls.orderAcceptedUrl</c>. The acceptance time is the one the
    /// order states for its type (pickup time for pickup, expected delivery time otherwise) when it is at least
    /// <see cref="MinimumAcceptanceLead"/> away; otherwise now plus the preparation time, or <see cref="DefaultAcceptanceLead"/>.
    /// </summary>
    public async Task AcceptOrderAsync(
        ProviderConnectionContext connection, ProviderOrderReference order, int preparationMinutes, CancellationToken ct)
    {
        var stored = StoredOrder.Parse(order);
        var url = CallbackAddress(stored.AcceptedUrl, "orderAcceptedUrl", order);
        var body = new StatusUpdate
        {
            Status = "order_accepted",
            AcceptanceTime = AcceptanceTime(stored, preparationMinutes).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
        };
        await SendStatusAsync(connection, url, body, "AcceptOrder", ct);
    }

    /// <summary>
    /// Sends <c>order_rejected</c> with the reason's Delivery Hero code to the order's <c>callbackUrls.orderRejectedUrl</c>.
    /// A missing reason, or one Wasla does not offer, fails before any request.
    /// </summary>
    public async Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct)
    {
        if (reasonId is not { } id || ProviderRejectReasons.YemeksepetiReasonCode(id) is not { } code)
            throw new ArgumentException("A Yemeksepeti reject needs one of the documented reasons.", nameof(reasonId));

        var stored = StoredOrder.Parse(order);
        var url = CallbackAddress(stored.RejectedUrl, "orderRejectedUrl", order);
        await SendStatusAsync(connection, url, new StatusUpdate { Status = "order_rejected", Reason = code }, "RejectOrder", ct);
    }

    /// <summary>Not usable for this provider: marking ready needs the order's type and callback address, which only the stored order holds.</summary>
    public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
        => throw new NotSupportedException("Yemeksepeti orders are marked ready with their stored order (order type and callback address).");

    /// <summary>
    /// Marks the order ready (WAS-338). The middleware's "Mark an order as prepared" "should only be used when the order is
    /// delivered by Delivery Hero riders", so only an Own Delivery Order gets <c>POST</c> without a body to its
    /// <c>callbackUrls.orderPreparedUrl</c>, and none when the order carries no such address ("you should skip this event").
    /// A pickup and a vendor-delivery order send nothing: no rider is waiting. An order whose type the stored payload does
    /// not show fails before any request or credential.
    /// </summary>
    public async Task MarkInvoicedAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct)
    {
        var stored = StoredOrder.Parse(order);
        switch (stored.FulfillmentMode)
        {
            case ProviderFulfillmentMode.CustomerPickup or ProviderFulfillmentMode.RestaurantCourier:
                return;
            case ProviderFulfillmentMode.PlatformCourier when string.IsNullOrWhiteSpace(stored.PreparedUrl):
                _logger.LogInformation(
                    "Yemeksepeti order has no prepared callback; preparation-completed is skipped. ConnectionId={ConnectionId}",
                    connection.ConnectionId);
                return;
            case ProviderFulfillmentMode.PlatformCourier:
                var url = CallbackAddress(stored.PreparedUrl, "orderPreparedUrl", order);
                await SendStatusAsync(connection, url, body: null, "PreparationCompleted", ct);
                return;
            default:
                throw new InvalidOperationException(
                    $"The stored Yemeksepeti order {order.ExternalOrderId} shows no order type; it is not marked ready on the middleware.");
        }
    }

    /// <summary>Not usable for this provider: the step needs the order's callback address and type, which only the stored order holds.</summary>
    public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
        => throw new NotSupportedException("Yemeksepeti courier steps are reported with their stored order (callback address and order type).");

    /// <summary>
    /// Reports that the restaurant's own courier left with a vendor-delivery order (WAS-319): <c>order_picked_up</c>, sent
    /// when the courier takes the order (Yemeksepeti's answer of 2026-12-26). An order without the callback address sends
    /// nothing, because the contract says to skip the status then. Any other order fails before any request or credential:
    /// a Delivery Hero rider's pickup comes from the middleware, and a pickup order has no courier.
    /// </summary>
    public Task MarkShippedAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct)
    {
        var stored = StoredOrder.Parse(order);
        if (stored.FulfillmentMode == ProviderFulfillmentMode.RestaurantCourier && string.IsNullOrWhiteSpace(stored.PickedUpUrl))
        {
            _logger.LogInformation(
                "Yemeksepeti order has no picked-up callback; order_picked_up is skipped. ConnectionId={ConnectionId}",
                connection.ConnectionId);
            return Task.CompletedTask;
        }

        return SendPickedUpAsync(connection, order, stored, ProviderFulfillmentMode.RestaurantCourier, "vendor-delivery", ct);
    }

    /// <summary>Not usable for this provider: the handover needs the order's callback address, which only the stored order holds.</summary>
    public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
        => throw new NotSupportedException("Yemeksepeti handovers are reported with their stored order (callback address and order type).");

    /// <summary>
    /// Reports that the customer collected a pickup order (WAS-320): <c>order_picked_up</c>. Yemeksepeti has no delivered
    /// report, so a delivery order fails before any request or credential; Wasla completes it on its own (WAS-319).
    /// </summary>
    public Task MarkDeliveredAsync(ProviderConnectionContext connection, ProviderOrderReference order, CancellationToken ct) =>
        SendPickedUpAsync(connection, order, StoredOrder.Parse(order), ProviderFulfillmentMode.CustomerPickup, "pickup", ct);

    /// <summary>
    /// Sends <c>order_picked_up</c> to the order's <c>callbackUrls.orderPickedUpUrl</c> (Update Order Status). The contract
    /// allows it "only for vendor delivery and pickup orders", and each caller means one of them: an order of another type,
    /// or one whose type the stored payload does not show, fails before any request or credential.
    /// </summary>
    private async Task SendPickedUpAsync(
        ProviderConnectionContext connection,
        ProviderOrderReference order,
        StoredOrder stored,
        ProviderFulfillmentMode mode,
        string typeName,
        CancellationToken ct)
    {
        if (stored.FulfillmentMode != mode)
        {
            throw new InvalidOperationException(
                $"The stored Yemeksepeti order {order.ExternalOrderId} is not a {typeName} order; order_picked_up is not sent for this step.");
        }

        var url = CallbackAddress(stored.PickedUpUrl, "orderPickedUpUrl", order);
        await SendStatusAsync(connection, url, new StatusUpdate { Status = "order_picked_up" }, "OrderPickedUp", ct);
    }

    /// <summary>
    /// Takes products out of an accepted order (WAS-375, "Modify Order Products"): a whole line as <c>REMOVAL</c>, some of
    /// its units as <c>CHANGE</c> of <c>quantity</c> to the number that is left. Completing means only that the middleware
    /// took the request over (202): the platform decides afterwards, and the middleware reports it to the plugin endpoint as
    /// <c>PRODUCT_ORDER_MODIFICATION_SUCCESSFUL</c> with the updated order, or as <c>…_FAILED</c>. Lines that are not the
    /// stored order's, and a choice that leaves nothing in it, fail before any request or credential.
    /// </summary>
    public async Task RemoveItemsAsync(
        ProviderConnectionContext connection, ProviderOrderReference order, IReadOnlyList<ProviderItemRemoval> removals, CancellationToken ct)
    {
        var stored = StoredOrder.Parse(order);
        var url = CallbackAddress(stored.ProductModificationUrl, "orderProductModificationUrl", order);
        var body = new ProductModificationRequest { Modifications = new ProductModifications { Products = Modifications(order, stored.Products, removals) } };
        await SendStatusAsync(connection, url, body, "ModifyProducts", ct);
    }

    private static List<ProductModification> Modifications(
        ProviderOrderReference order, IReadOnlyList<StoredProduct> products, IReadOnlyList<ProviderItemRemoval> removals)
    {
        if (removals.Count == 0 || removals.Select(r => r.Line).Distinct().Count() != removals.Count)
            throw new ArgumentException("A change needs at least one product, and each only once.", nameof(removals));

        var modifications = new List<ProductModification>();
        foreach (var removal in removals)
        {
            var product = removal.Line >= 0 && removal.Line < products.Count ? products[removal.Line] : null;
            // The middleware wants both codes of a product, and Wasla makes none up. An id that names two lines cannot say
            // which one is meant.
            if (product is null || !YemeksepetiProducts.IsKnownByCode(product.Id, product.RemoteCode)
                || products.Count(p => p.Id == product.Id) > 1
                || product.Quantity != removal.CurrentQuantity
                || removal.Quantity < 1 || removal.Quantity > removal.CurrentQuantity
                || !IsNamed(product, removal.ProductName))
            {
                throw new InvalidOperationException(
                    $"The stored Yemeksepeti order {order.ExternalOrderId} does not have the chosen product at line {removal.Line}, or not its codes; nothing was sent.");
            }

            var left = removal.CurrentQuantity - removal.Quantity;
            modifications.Add(new ProductModification
            {
                Id = product.Id!,
                RemoteCode = product.RemoteCode!,
                Quantity = left == 0 ? null : left.ToString(CultureInfo.InvariantCulture),
                Modification = left == 0
                    ? new ModificationKind { Type = "REMOVAL" }
                    : new ModificationKind { Type = "CHANGE", Properties = ["quantity"] }
            });
        }

        if (removals.Sum(r => r.Quantity) >= products.Sum(p => p.Quantity))
            throw new InvalidOperationException($"Nothing would be left in Yemeksepeti order {order.ExternalOrderId}; nothing was sent.");
        return modifications;
    }

    /// <summary>Whether it is the product the host stored under this name; a very long name is stored cut.</summary>
    private static bool IsNamed(StoredProduct product, string name) =>
        product.Name?.Trim() is { } stored && (stored == name || name.Length >= 100 && stored.StartsWith(name, StringComparison.Ordinal));

    private DateTimeOffset AcceptanceTime(StoredOrder order, int preparationMinutes)
    {
        var now = _time.GetUtcNow();
        if (order.StatedTime is { } stated && stated >= now + MinimumAcceptanceLead)
            return stated.ToUniversalTime();
        var lead = preparationMinutes > 0 ? TimeSpan.FromMinutes(preparationMinutes) : DefaultAcceptanceLead;
        return (now + (lead < MinimumAcceptanceLead ? MinimumAcceptanceLead : lead)).ToUniversalTime();
    }

    /// <summary>
    /// The callback address, only when it is an absolute https address on the configured callback origin
    /// (<see cref="YemeksepetiOptions.CallbackBaseUrl"/>, else the middleware host). The bearer token is never sent
    /// anywhere else, whatever an order payload says.
    /// </summary>
    private Uri CallbackAddress(string? value, string field, ProviderOrderReference order)
    {
        var allowed = string.IsNullOrWhiteSpace(_options.CallbackBaseUrl)
            ? _httpClient.BaseAddress ?? throw new InvalidOperationException("The Yemeksepeti middleware base address is not configured.")
            : new Uri(_options.CallbackBaseUrl, UriKind.Absolute);
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(url.UserInfo)
            || !string.Equals(url.IdnHost, allowed.IdnHost, StringComparison.OrdinalIgnoreCase)
            || url.Port != allowed.Port)
        {
            throw new InvalidOperationException(
                $"The stored Yemeksepeti order {order.ExternalOrderId} has no {field} on the configured callback host.");
        }

        return url;
    }

    /// <summary>
    /// Sends one authenticated <c>POST</c> to <paramref name="url"/>: an order status update or a change of its products with
    /// <paramref name="body"/>, or, without one, a call whose contract has no request body (preparation-completed).
    /// </summary>
    private async Task SendStatusAsync(
        ProviderConnectionContext connection, Uri url, object? body, string operation, CancellationToken ct)
    {
        var access = await AuthorizeAsync(connection, ct);

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: JsonOptions)
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access.Token.AccessToken);

        var sw = Stopwatch.StartNew();
        using var response = await _httpClient.SendAsync(request, ct);
        sw.Stop();
        if (response.IsSuccessStatusCode)
            return;

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // A rejected token is not reused: the next action asks for a new one.
            Discard(access);
        }

        _logger.LogWarning(
            "Provider request failed. Provider={Provider} Operation={Operation} StatusCode={StatusCode} ElapsedMs={ElapsedMs} ConnectionId={ConnectionId}",
            "Yemeksepeti",
            operation,
            (int)response.StatusCode,
            sw.ElapsedMilliseconds,
            connection.ConnectionId);
        throw new ProviderRequestException("Yemeksepeti", operation, (int)response.StatusCode);
    }

    // ── Token handling ────────────────────────────────────────────────────────

    /// <summary>
    /// The connection's middleware bearer token, from its credentials and the token cache. Order status updates and the
    /// store calls (<see cref="YemeksepetiStoreClient"/>, WAS-334) both authorize here, so every change to where the
    /// plugin credentials come from applies to both. Throws <see cref="InvalidOperationException"/> before any request
    /// when the credentials are missing, and <see cref="ProviderRequestException"/> when the login is refused.
    /// </summary>
    internal async Task<MiddlewareAccess> AuthorizeAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var credentials = await connection.Credentials.GetCredentialsAsync(ct);
        var username = credentials.ApiKey;
        var password = credentials.ApiSecret;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException(
                $"Yemeksepeti plugin credentials (username/password) are missing for PlatformConnection {connection.ConnectionId}.");

        var cacheKey = TokenCacheKey(connection.ConnectionId, username, password);
        var token = await GetOrRefreshTokenAsync(connection.ConnectionId, cacheKey, username, password, ct);
        return new MiddlewareAccess(cacheKey, token);
    }

    /// <summary>Drops a token the middleware refused (401 or 403), so the next request logs in again.</summary>
    internal void Discard(MiddlewareAccess access) => EvictToken(access.CacheKey, access.Token);

    /// <summary>
    /// Isolation key of a cached token: HMAC-SHA256 over the platform connection id, the login endpoint, the username
    /// and the password, each length-prefixed so no two different tuples encode the same input. A token is therefore
    /// reused only by the connection that obtained it, and only while it presents the same credentials to the same
    /// endpoint.
    /// </summary>
    private string TokenCacheKey(Guid connectionId, string username, string password)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _tokenCacheKeySecret);
        AppendField(hmac, connectionId.ToString("N"));
        AppendField(hmac, _httpClient.BaseAddress?.AbsoluteUri ?? string.Empty);
        AppendField(hmac, _options.TokenPath);
        AppendField(hmac, username);
        AppendField(hmac, password);
        return Convert.ToHexString(hmac.GetHashAndReset());
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private async Task<CachedToken> GetOrRefreshTokenAsync(
        Guid connectionId, string cacheKey, string username, string password, CancellationToken ct)
    {
        var slot = EnterSlot(cacheKey);
        try
        {
            if (TryGetReusable(slot, out var cached))
                return cached;

            // One login per key at a time: concurrent actions of the same connection wait for it instead of each
            // logging in. Different keys never wait for each other. A wait cancelled here never acquired the gate, so
            // it must not release it.
            await slot.Gate.WaitAsync(ct);
            try
            {
                if (TryGetReusable(slot, out cached))
                    return cached;

                var token = await RequestTokenAsync(connectionId, username, password, ct);
                slot.Token = token;
                PruneTokenCache();
                if (_tokenCache.Count > MaxCachedTokens)
                {
                    // Not kept: the slot is retired when its last user leaves, unless a later owner caches a token.
                    slot.Invalidate(token);
                    _logger.LogWarning(
                        "Yemeksepeti token cache is full; the token is used for this request only. ConnectionId={ConnectionId} MaxCachedTokens={MaxCachedTokens}",
                        connectionId,
                        MaxCachedTokens);
                }

                return token;
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            // A failed or cancelled acquisition leaves the slot without a token; the last user to leave removes it.
            ExitSlot(cacheKey, slot);
        }
    }

    // Registers the caller as a user of the key's slot. A retired slot has already been removed from the cache under
    // its lock, so looking again returns the slot that replaced it or creates one.
    private TokenSlot EnterSlot(string cacheKey)
    {
        while (true)
        {
            var slot = _tokenCache.GetOrAdd(cacheKey, static _ => new TokenSlot());
            lock (slot.Sync)
            {
                if (!slot.Retired)
                {
                    slot.Users++;
                    return slot;
                }
            }
        }
    }

    private void ExitSlot(string cacheKey, TokenSlot slot)
    {
        lock (slot.Sync)
        {
            slot.Users--;
            if (slot.Users == 0 && slot.Token is null)
                RetireLocked(cacheKey, slot);
        }
    }

    // Caller holds slot.Sync and has seen that the slot has no users. Only a user writes a token, and no caller can
    // become a user of a retired slot, so a retired slot never holds a token again. The removal compares the slot
    // instance, so a replacement slot registered under the same key is never removed.
    private void RetireLocked(string cacheKey, TokenSlot slot)
    {
        slot.Retired = true;
        _tokenCache.TryRemove(new KeyValuePair<string, TokenSlot>(cacheKey, slot));
    }

    private bool TryGetReusable(TokenSlot slot, [NotNullWhen(true)] out CachedToken? token)
    {
        token = slot.Token;
        return token is not null && token.ExpiresAt > _time.GetUtcNow() + TokenRefreshMargin;
    }

    // Removes entries whose token can no longer be used (expired or never obtained) and that no caller is using.
    private void PruneTokenCache()
    {
        var now = _time.GetUtcNow();
        foreach (var entry in _tokenCache)
        {
            var slot = entry.Value;
            lock (slot.Sync)
            {
                if (slot.Users == 0 && (slot.Token is not { } token || token.ExpiresAt <= now))
                    RetireLocked(entry.Key, slot);
            }
        }
    }

    private void EvictToken(string cacheKey, CachedToken token)
    {
        if (!_tokenCache.TryGetValue(cacheKey, out var slot))
            return;

        lock (slot.Sync)
        {
            slot.Invalidate(token);
            if (slot.Users == 0 && slot.Token is null)
                RetireLocked(cacheKey, slot);
        }
    }

    /// <summary>The middleware login: form fields <c>username</c>, <c>password</c> and <c>grant_type=client_credentials</c>.</summary>
    private async Task<CachedToken> RequestTokenAsync(Guid connectionId, string username, string password, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = password,
            ["grant_type"] = "client_credentials"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, _options.TokenPath)
        {
            Content = new FormUrlEncodedContent(form)
        };

        var sw = Stopwatch.StartNew();
        using var resp = await _httpClient.SendAsync(req, ct);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Provider request failed. Provider={Provider} Operation={Operation} StatusCode={StatusCode} ElapsedMs={ElapsedMs} ConnectionId={ConnectionId}",
                "Yemeksepeti",
                LoginOperation,
                (int)resp.StatusCode,
                sw.ElapsedMilliseconds,
                connectionId);
            throw new ProviderRequestException("Yemeksepeti", LoginOperation, (int)resp.StatusCode);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var tokenResp = await JsonSerializer.DeserializeAsync<LoginResponse>(stream, JsonOptions, ct);

        if (string.IsNullOrWhiteSpace(tokenResp?.AccessToken))
            throw new InvalidOperationException("Yemeksepeti login response did not contain a valid access_token.");

        // The documented example lifetime is 1800 seconds.
        var expirySeconds = tokenResp.ExpiresIn > 0 ? tokenResp.ExpiresIn : 1800;
        var expiresAt = _time.GetUtcNow().AddSeconds(expirySeconds);

        _logger.LogInformation(
            "Yemeksepeti token refreshed. ConnectionId={ConnectionId} ExpiresAt={ExpiresAt}",
            connectionId, expiresAt);

        return new CachedToken(tokenResp.AccessToken!, expiresAt);
    }

    // ── Stored order ──────────────────────────────────────────────────────────

    /// <summary>The parts of a stored middleware order (the dispatch body) that a status update needs.</summary>
    private sealed record StoredOrder(
        string? AcceptedUrl,
        string? RejectedUrl,
        string? PickedUpUrl,
        string? PreparedUrl,
        string? ProductModificationUrl,
        DateTimeOffset? StatedTime,
        ProviderFulfillmentMode? FulfillmentMode,
        IReadOnlyList<StoredProduct> Products)
    {
        public static StoredOrder Parse(ProviderOrderReference order)
        {
            try
            {
                using var document = JsonDocument.Parse(order.StoredPayloadJson);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw Unusable(order);

                if (Text(root, "token") is { } token && !string.Equals(token, order.ExternalOrderId, StringComparison.Ordinal))
                    throw Unusable(order);

                string? accepted = null, rejected = null, pickedUp = null, prepared = null, modification = null;
                if (root.TryGetProperty("callbackUrls", out var callbacks) && callbacks.ValueKind == JsonValueKind.Object)
                {
                    accepted = Text(callbacks, "orderAcceptedUrl");
                    rejected = Text(callbacks, "orderRejectedUrl");
                    pickedUp = Text(callbacks, "orderPickedUpUrl");
                    prepared = Text(callbacks, "orderPreparedUrl");
                    modification = Text(callbacks, "orderProductModificationUrl");
                }

                var pickup = string.Equals(Text(root, "expeditionType"), "pickup", StringComparison.OrdinalIgnoreCase);
                var stated = pickup
                    ? Nested(root, "pickup", "pickupTime")
                    : Nested(root, "delivery", "expectedDeliveryTime");
                return new StoredOrder(
                    accepted, rejected, pickedUp, prepared, modification, ParseTime(stated), YemeksepetiOrderType.FulfillmentMode(root), ProductsOf(root));
            }
            catch (JsonException)
            {
                throw Unusable(order);
            }
        }

        /// <summary>The products in the order's own list order, which is the order of the lines Wasla shows.</summary>
        private static List<StoredProduct> ProductsOf(JsonElement root) =>
            root.TryGetProperty("products", out var products) && products.ValueKind == JsonValueKind.Array
                ? products.EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.Object)
                    .Select(p => new StoredProduct(Text(p, "id"), Text(p, "remoteCode"), Text(p, "name"), YemeksepetiProducts.Quantity(p) ?? 1))
                    .ToList()
                : [];

        private static InvalidOperationException Unusable(ProviderOrderReference order) =>
            new($"The stored payload of Yemeksepeti order {order.ExternalOrderId} is not a middleware order.");

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static string? Nested(JsonElement root, string parent, string name) =>
            root.TryGetProperty(parent, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, name) : null;

        private static DateTimeOffset? ParseTime(string? value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    }

    /// <summary>One product of a stored order, with what the middleware knows it by.</summary>
    private sealed record StoredProduct(string? Id, string? RemoteCode, string? Name, int Quantity);

    // ── Token cache entry ─────────────────────────────────────────────────────

    internal sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);

    /// <summary>A token and the cache entry it came from; it names no credential.</summary>
    internal readonly record struct MiddlewareAccess(string CacheKey, CachedToken Token)
    {
        public override string ToString() => "MiddlewareAccess { [redacted] }";
    }

    private sealed class TokenSlot
    {
        private CachedToken? _token;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Guards <see cref="Users"/> and <see cref="Retired"/> and every removal of this slot.</summary>
        public object Sync { get; } = new();

        /// <summary>Callers between <c>EnterSlot</c> and <c>ExitSlot</c>, waiting or requesting included.</summary>
        public int Users { get; set; }

        /// <summary>Removed from the cache; never used again.</summary>
        public bool Retired { get; set; }

        public CachedToken? Token
        {
            get => Volatile.Read(ref _token);
            set => Volatile.Write(ref _token, value);
        }

        // Clears only the token that was rejected, never one a concurrent refresh has already replaced it with.
        public void Invalidate(CachedToken rejected) => Interlocked.CompareExchange(ref _token, null, rejected);
    }

    // ── Middleware DTOs ───────────────────────────────────────────────────────

    private sealed class LoginResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public double ExpiresIn { get; set; }
    }

    private sealed class StatusUpdate
    {
        [JsonPropertyName("status")]
        public required string Status { get; init; }

        [JsonPropertyName("acceptanceTime")]
        public string? AcceptanceTime { get; init; }

        [JsonPropertyName("reason")]
        public string? Reason { get; init; }
    }

    // "Modify Order Products" (WAS-375): one REMOVAL in this shape was taken over by the middleware on 2026-12-31. A CHANGE
    // follows the contract's example and was never sent.
    private sealed class ProductModificationRequest
    {
        [JsonPropertyName("modifications")]
        public required ProductModifications Modifications { get; init; }
    }

    private sealed class ProductModifications
    {
        [JsonPropertyName("products")]
        public required IReadOnlyList<ProductModification> Products { get; init; }
    }

    private sealed class ProductModification
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("remoteCode")]
        public required string RemoteCode { get; init; }

        [JsonPropertyName("quantity")]
        public string? Quantity { get; init; }

        [JsonPropertyName("modification")]
        public required ModificationKind Modification { get; init; }
    }

    private sealed class ModificationKind
    {
        [JsonPropertyName("type")]
        public required string Type { get; init; }

        [JsonPropertyName("properties")]
        public IReadOnlyList<string>? Properties { get; init; }
    }
}
