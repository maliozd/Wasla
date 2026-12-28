using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>The Trendyol GO endpoint families sent through <see cref="TrendyolGoStoreMenuTransport"/>, each with a limiter of its own.</summary>
internal enum TrendyolGoEndpointFamily
{
    /// <summary><c>/integrator/store/meal/</c>: the store list and the store status.</summary>
    Store,

    /// <summary><c>/integrator/product/meal/</c>: the menu and the product status.</summary>
    Product,

    /// <summary><c>/integrator/claim/meal/</c>: the refund requests (WAS-379), read only.</summary>
    Claim
}

/// <summary>
/// Sends Trendyol GO store and menu requests and classifies their answers (WAS-266). The Trendyol GO store and menu
/// clients (WAS-270, WAS-271) and the refund client (WAS-379) build the paths and read the bodies; this class owns what
/// every such request shares:
/// <list type="bullet">
/// <item>The Trendyol GO named client (<see cref="TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName"/>), the API
/// router and the request headers of the order calls (<see cref="TrendyolGoRequests"/>).</item>
/// <item>One <see cref="TrendyolRequestRateLimiter"/> per endpoint family, chosen from the path, at the package limiter's
/// 40 requests per 10 seconds (WAS-239 is open). They are this singleton's own instances, apart from the package
/// limiter, so a 429 defers only its own family and never package polling.</item>
/// <item>One attempt per call: a 429 is <see cref="PlatformCallOutcome.Throttled"/> and is not repeated.</item>
/// <item>Classification (<see cref="Classify"/>). A response body is read only for a successful read; an unsuccessful
/// answer's body is never read as JSON, never logged and never returned.</item>
/// </list>
/// Registered only in Real mode, so Mock mode never creates it.
/// </summary>
internal sealed class TrendyolGoStoreMenuTransport
{
    internal const string StorePathPrefix = "/integrator/store/meal/";
    internal const string ProductPathPrefix = "/integrator/product/meal/";
    internal const string ClaimPathPrefix = "/integrator/claim/meal/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly Func<HttpClient> _createClient;
    private readonly IOptions<TrendyolGoOptions> _options;
    private readonly ITrendyolGoApiRouter _apiRouter;
    private readonly ILogger<TrendyolGoStoreMenuTransport> _logger;
    private readonly TimeProvider _time;

    public TrendyolGoStoreMenuTransport(
        IHttpClientFactory httpClientFactory,
        IOptions<TrendyolGoOptions> options,
        ITrendyolGoApiRouter apiRouter,
        ILogger<TrendyolGoStoreMenuTransport> logger,
        TimeProvider time)
        : this(
            () => httpClientFactory.CreateClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName),
            options,
            apiRouter,
            logger,
            time,
            new TrendyolRequestRateLimiter(time),
            new TrendyolRequestRateLimiter(time))
    {
    }

    /// <param name="createClient">
    /// Gives the client for one request. The factory pools and rotates handlers, so a client is never kept.
    /// </param>
    internal TrendyolGoStoreMenuTransport(
        Func<HttpClient> createClient,
        IOptions<TrendyolGoOptions> options,
        ITrendyolGoApiRouter apiRouter,
        ILogger<TrendyolGoStoreMenuTransport> logger,
        TimeProvider time,
        TrendyolRequestRateLimiter storeLimiter,
        TrendyolRequestRateLimiter productLimiter,
        TrendyolRequestRateLimiter? claimLimiter = null)
    {
        if (ReferenceEquals(storeLimiter, productLimiter))
            throw new ArgumentException("Each endpoint family needs a limiter of its own.", nameof(productLimiter));

        _createClient = createClient;
        _options = options;
        _apiRouter = apiRouter;
        _logger = logger;
        _time = time;
        StoreLimiter = storeLimiter;
        ProductLimiter = productLimiter;
        ClaimLimiter = claimLimiter ?? new TrendyolRequestRateLimiter(time);
    }

    /// <summary>The <c>/store/meal</c> family's limiter.</summary>
    internal TrendyolRequestRateLimiter StoreLimiter { get; }

    /// <summary>The <c>/product/meal</c> family's limiter.</summary>
    internal TrendyolRequestRateLimiter ProductLimiter { get; }

    /// <summary>The <c>/claim/meal</c> family's limiter.</summary>
    internal TrendyolRequestRateLimiter ClaimLimiter { get; }

    /// <summary>
    /// Sends one GET and reads a successful answer's JSON as <typeparamref name="T"/>. A successful answer that cannot
    /// be read is <see cref="PlatformCallOutcome.Unknown"/> (<see cref="PlatformCallFailure.UnreadableResponse"/>), and so
    /// is a timeout, a dropped connection or a 5xx. Cancelling <paramref name="ct"/> throws.
    /// </summary>
    /// <param name="operation">A fixed name for the logs, such as <c>ReadStores</c>.</param>
    /// <param name="path">A path in one of the families, built from <paramref name="connection"/>.</param>
    internal async Task<PlatformCallResult<T>> ReadAsync<T>(
        ProviderConnectionContext connection,
        string operation,
        string path,
        CancellationToken ct)
        where T : class
    {
        using var exchange = await SendAsync(connection, operation, HttpMethod.Get, path, body: null, isWrite: false, ct);
        if (exchange.Response is not { } response || !exchange.Result.IsSuccess)
            return PlatformCallResult<T>.Failed(exchange.Result);

        T? value;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct);
        }
        catch (JsonException)
        {
            value = null;
        }

        if (value is null)
        {
            _logger.LogWarning(
                "Provider response could not be read. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                (int)response.StatusCode);
            return PlatformCallResult<T>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, (int)response.StatusCode);
        }

        return PlatformCallResult<T>.Success(value, (int)response.StatusCode);
    }

    /// <summary>
    /// Sends one write with <paramref name="body"/> as JSON and classifies the answer; the body of the answer is not
    /// read. Never repeated. <paramref name="ct"/> applies only until the request is sent: it is then sent without a
    /// token, so a caller that stops cannot cut it off, and the client's request timeout bounds it. A timeout, a dropped
    /// connection and a 5xx are <see cref="PlatformCallOutcome.Unknown"/>: the provider may have applied the change.
    /// </summary>
    internal async Task<PlatformCallResult> WriteAsync(
        ProviderConnectionContext connection,
        string operation,
        HttpMethod method,
        string path,
        object body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var exchange = await SendAsync(connection, operation, method, path, body, isWrite: true, ct);
        return exchange.Result;
    }

    /// <summary>
    /// <see cref="WriteAsync"/> for a write whose successful answer carries a reference (WAS-295, the price request's
    /// <c>batchRequestId</c>): the same single send and classification, and a successful answer's JSON read as
    /// <typeparamref name="T"/>. A success whose body cannot be read stays a success with a null value: the write was
    /// accepted, only its reference is missing. An unsuccessful answer's body is never read.
    /// </summary>
    internal async Task<(PlatformCallResult Call, T? Value)> WriteAndReadAsync<T>(
        ProviderConnectionContext connection,
        string operation,
        HttpMethod method,
        string path,
        object body,
        CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(body);
        using var exchange = await SendAsync(connection, operation, method, path, body, isWrite: true, ct);
        if (exchange.Response is not { } response || !exchange.Result.IsSuccess)
            return (exchange.Result, null);

        T? value;
        try
        {
            // The write has been answered: reading its body is bounded by the client's timeout, never by the caller.
            await using var stream = await response.Content.ReadAsStreamAsync(CancellationToken.None);
            value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, CancellationToken.None);
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or OperationCanceledException)
        {
            value = null;
        }

        if (value is null)
        {
            _logger.LogWarning(
                "Provider accepted the write but its answer could not be read. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                (int)response.StatusCode);
        }

        return (exchange.Result, value);
    }

    /// <summary>
    /// The outcome of an answered request, from its status alone; a 404 also looks at the declared content type.
    /// <list type="bullet">
    /// <item>2xx: <see cref="PlatformCallOutcome.Succeeded"/>.</item>
    /// <item>401, 403: <see cref="PlatformCallOutcome.AuthFailed"/>.</item>
    /// <item>404 declared as plain text (<c>text/plain</c>, as Trendyol GO answers for stores moved by the Uber Eats
    /// migration): <see cref="PlatformCallOutcome.NotSupported"/>. Every other 404 (JSON, HTML, no content type) is an
    /// ordinary refusal, <see cref="PlatformCallOutcome.Rejected"/>, as the decision record says. The body is not read
    /// either way.</item>
    /// <item>409: <see cref="PlatformCallOutcome.Conflict"/>. 429: <see cref="PlatformCallOutcome.Throttled"/>.</item>
    /// <item>400 and every other 4xx: <see cref="PlatformCallOutcome.Rejected"/>.</item>
    /// <item>5xx and every other status (1xx, 3xx: redirects are never followed): <see cref="PlatformCallOutcome.Unknown"/>.</item>
    /// </list>
    /// </summary>
    internal static PlatformCallResult Classify(HttpStatusCode statusCode, MediaTypeHeaderValue? contentType)
    {
        var status = (int)statusCode;
        if (status is >= 200 and <= 299)
            return PlatformCallResult.Success(status);

        var outcome = status switch
        {
            401 or 403 => PlatformCallOutcome.AuthFailed,
            404 => IsPlainText(contentType) ? PlatformCallOutcome.NotSupported : PlatformCallOutcome.Rejected,
            409 => PlatformCallOutcome.Conflict,
            429 => PlatformCallOutcome.Throttled,
            >= 400 and <= 499 => PlatformCallOutcome.Rejected,
            _ => PlatformCallOutcome.Unknown
        };
        return PlatformCallResult.Failed(outcome, PlatformCallFailure.Status, status);
    }

    /// <summary>
    /// The family of <paramref name="path"/>; throws for a path outside the families. A path whose
    /// segments could move it out of its family once the request URI is resolved is refused as well, so the prefix the
    /// family comes from is the prefix that is sent:
    /// <list type="bullet">
    /// <item>a <c>.</c> or <c>..</c> segment, also percent-encoded (<c>%2e</c>), which URI resolution removes;</item>
    /// <item>a backslash, which URI resolution turns into a slash;</item>
    /// <item>an encoded slash or backslash (<c>%2f</c>, <c>%5c</c>), which a server may decode into a separator.</item>
    /// </list>
    /// Only the part before <c>?</c> or <c>#</c> is checked: a query or a fragment is never resolved as a path.
    /// </summary>
    internal static TrendyolGoEndpointFamily FamilyOf(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        TrendyolGoEndpointFamily family;
        if (path.StartsWith(StorePathPrefix, StringComparison.Ordinal))
            family = TrendyolGoEndpointFamily.Store;
        else if (path.StartsWith(ProductPathPrefix, StringComparison.Ordinal))
            family = TrendyolGoEndpointFamily.Product;
        else if (path.StartsWith(ClaimPathPrefix, StringComparison.Ordinal))
            family = TrendyolGoEndpointFamily.Claim;
        else
            throw new ArgumentException("The path is not a Trendyol GO store, product or claim path.", nameof(path));

        if (!StaysInItsFamily(path))
            throw new ArgumentException("The path has a segment that would leave its Trendyol GO endpoint family.", nameof(path));

        return family;
    }

    private static bool StaysInItsFamily(string path)
    {
        var end = path.IndexOfAny(['?', '#']);
        var pathPart = end < 0 ? path : path[..end];
        if (pathPart.Contains('\\'))
            return false;

        foreach (var segment in pathPart.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\'))
                return false;
        }

        return true;
    }

    private TrendyolRequestRateLimiter LimiterFor(TrendyolGoEndpointFamily family) => family switch
    {
        TrendyolGoEndpointFamily.Store => StoreLimiter,
        TrendyolGoEndpointFamily.Product => ProductLimiter,
        _ => ClaimLimiter
    };

    private async Task<Exchange> SendAsync(
        ProviderConnectionContext connection,
        string operation,
        HttpMethod method,
        string path,
        object? body,
        bool isWrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var family = FamilyOf(path);
        var supplierId = TrendyolGoRequests.EnsureSupplierAndExecutor(connection);
        var limiter = LimiterFor(family);

        // Everything up to here may stop on ct: nothing has been sent.
        await limiter.AcquireAsync(ct);
        using var request = await TrendyolGoRequests.BuildAsync(method, path, connection, supplierId, _apiRouter, _options.Value.AgentName, ct);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);

        var sw = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            // A write leaves without the caller's token: once sent it may be applied, so it is never cut off half-way.
            response = await _createClient().SendAsync(request, isWrite ? CancellationToken.None : ct);
        }
        catch (OperationCanceledException) when (!isWrite && ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return Unanswered(PlatformCallFailure.Timeout, ex, sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return Unanswered(PlatformCallFailure.ConnectionFailed, ex, sw.ElapsedMilliseconds);
        }

        sw.Stop();
        var result = Classify(response.StatusCode, response.Content.Headers.ContentType);
        if (result.IsSuccess)
        {
            _logger.LogDebug(
                "Provider request succeeded. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Family={Family} StatusCode={StatusCode} ElapsedMs={ElapsedMs}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                family,
                result.StatusCode,
                sw.ElapsedMilliseconds);
            return new Exchange(result, response);
        }

        if (result.Outcome == PlatformCallOutcome.Throttled)
        {
            var (delay, source) = TrendyolGoRequests.ThrottleDelay(response.Headers.RetryAfter, _time);
            limiter.Defer(delay);
            _logger.LogWarning(
                "Provider throttled the request; deferring its endpoint family only. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Family={Family} StatusCode={StatusCode} ElapsedMs={ElapsedMs} RetryDelayMs={RetryDelayMs} RetryDelaySource={RetryDelaySource}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                family,
                result.StatusCode,
                sw.ElapsedMilliseconds,
                (long)delay.TotalMilliseconds,
                source);
        }
        else
        {
            _logger.LogWarning(
                "Provider request failed. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Family={Family} StatusCode={StatusCode} Outcome={Outcome} ElapsedMs={ElapsedMs}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                family,
                result.StatusCode,
                result.Outcome,
                sw.ElapsedMilliseconds);
        }

        response.Dispose();
        return new Exchange(result, null);

        Exchange Unanswered(PlatformCallFailure failure, Exception ex, long elapsedMs)
        {
            // The exception type only: a message may name the host, and the outcome is what matters.
            _logger.LogWarning(
                "Provider request got no answer. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Family={Family} Failure={Failure} ExceptionType={ExceptionType} IsWrite={IsWrite} ElapsedMs={ElapsedMs}",
                "TrendyolGo",
                operation,
                connection.ConnectionId,
                family,
                failure,
                ex.GetType().Name,
                isWrite,
                elapsedMs);
            return new Exchange(PlatformCallResult.Failed(PlatformCallOutcome.Unknown, failure), null);
        }
    }

    private static bool IsPlainText(MediaTypeHeaderValue? contentType) =>
        string.Equals(contentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase);

    /// <summary>A classified result and, for a success only, the response whose body a read may still read.</summary>
    private sealed class Exchange(PlatformCallResult result, HttpResponseMessage? response) : IDisposable
    {
        public PlatformCallResult Result { get; } = result;

        public HttpResponseMessage? Response { get; } = response;

        public void Dispose() => Response?.Dispose();
    }
}
