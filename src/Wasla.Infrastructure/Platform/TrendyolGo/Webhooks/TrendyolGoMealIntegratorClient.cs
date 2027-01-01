using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// What Get Integrator reports. Of its <c>secrets</c> it tells only whether the header secret is still the public placeholder
/// (<see cref="TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret"/>).
/// </summary>
public sealed record TrendyolGoMealIntegratorView(
    string? BaseUrl,
    int? TimeoutMs,
    IReadOnlyList<long> SellerIds,
    IReadOnlyDictionary<string, string?> EventDestinations,
    bool Enabled,
    long? LastModifiedDate,
    bool HasPlaceholderSecret = false);

/// <summary>A seller's own API credentials, for the calls that need them. Its text form shows none of them.</summary>
public sealed class TrendyolGoSellerCredentials(long sellerId, string apiKey, string apiSecret)
{
    public long SellerId { get; } = sellerId;

    internal string Basic { get; } = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}"));

    internal string[] Secrets => [apiKey, apiSecret, Basic];

    public override string ToString() => $"TrendyolGoSellerCredentials {{ SellerId = {SellerId}, [redacted] }}";
}

/// <summary>
/// A Trendyol GO integrator call that did not succeed: refused (the status code and the provider's error text, with
/// secrets removed), not answered, or answered with something unreadable.
/// </summary>
public sealed class TrendyolGoMealIntegratorException(string message, int? statusCode = null) : Exception(message)
{
    /// <summary>The refusal's status code, or null when there was no usable answer.</summary>
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// The endpoints of one registered Trendyol GO Meal webhook integrator ("Webhook Meal Integration", checked 2027-01-01):
/// get, update, token refresh, enable, disable, add and remove a seller, and a webhook test order. Create Integrator is
/// not here: Trendyol GO makes the live registration itself, from <see cref="TrendyolGoMealIntegratorExpectation.CreateRequest"/>.
/// Every call carries <c>Authorization-int: Bearer</c> with the integrator's token; only Add Seller and the test order also
/// need the seller's Basic credentials. Runs against exactly one of the two Trendyol GO APIs. The token, credentials and
/// header secret are set per request and removed from any error text.
/// </summary>
public sealed class TrendyolGoMealIntegratorClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string _agentName;
    private readonly string _executorEmail;
    private readonly long? _userAgentSeller;
    private readonly string _integratorPath;
    private readonly string _token;

    /// <param name="userAgentSeller">The seller named in the <c>User-Agent</c> of calls that are not about one seller.</param>
    public TrendyolGoMealIntegratorClient(
        HttpClient http,
        string agentName,
        string executorEmail,
        long? userAgentSeller,
        string integratorName,
        string token)
    {
        if (http.BaseAddress is not { IsAbsoluteUri: true } api
            || !(TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(api.OriginalString) || TrendyolGoMealIntegratorExpectation.IsLiveApiBaseUrl(api.OriginalString)))
        {
            throw new InvalidOperationException(
                $"The integrator client runs only against exactly {TrendyolGoMealIntegratorExpectation.LiveApiBaseUrl} or {TrendyolGoMealIntegratorExpectation.StageApiBaseUrl}.");
        }

        _http = http;
        _agentName = agentName;
        _executorEmail = executorEmail;
        _userAgentSeller = userAgentSeller;
        _integratorPath = "/integrator/order/meal/webhook/" + Uri.EscapeDataString(integratorName);
        _token = token;
    }

    public async Task<TrendyolGoMealIntegratorView> GetAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, string.Empty);
        var view = await SendAsync<GetResponse>(request, [], ct).ConfigureAwait(false);
        return new TrendyolGoMealIntegratorView(
            view.HttpConfigs?.BaseUrl,
            view.HttpConfigs?.Timeout,
            (view.SellerIds ?? throw Unreadable()).Distinct().ToList(),
            (view.EventTypes ?? []).ToDictionary(e => e.Key, e => e.Value?.DestinationUrl),
            view.Enabled ?? throw Unreadable(),
            view.LastModifiedDate,
            HoldsPlaceholder(view.Secrets));
    }

    /// <summary>Whether a registered header still has the placeholder. Any other value, or form, says nothing and is not kept.</summary>
    private static bool HoldsPlaceholder(JsonElement? secrets) =>
        secrets is { ValueKind: JsonValueKind.Object } registered
        && registered.TryGetProperty("httpHeaders", out var headers)
        && headers.ValueKind == JsonValueKind.Object
        && headers.EnumerateObject().Any(header =>
            header.Value.ValueKind == JsonValueKind.String && header.Value.ValueEquals(TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret));

    /// <summary>
    /// Replaces the integrator's receiver configuration with Update Integrator: base URL, timeout, event destinations and
    /// header secret. Every field is sent, because the documentation does not say what an omitted one becomes. The sellers
    /// and the enabled state are not part of the call.
    /// </summary>
    public async Task UpdateAsync(string receiverBaseUrl, string headerSecret, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Put, "/update");
        request.Content = JsonContent.Create(TrendyolGoMealIntegratorExpectation.ReceiverConfiguration(receiverBaseUrl, headerSecret), options: Json);
        using var response = await SendAsync(request, [headerSecret], ct).ConfigureAwait(false);
    }

    /// <summary>Asks for a new integrator token and returns it. Whether the old one ends at once is not documented.</summary>
    public async Task<string> RefreshTokenAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "/token/refresh");
        var refreshed = await SendAsync<TokenResponse>(request, [], ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(refreshed.Token) ? throw Unreadable() : refreshed.Token.Trim();
    }

    public Task EnableAsync(CancellationToken ct) => PatchAsync("/enable", ct);

    public Task DisableAsync(CancellationToken ct) => PatchAsync("/disable", ct);

    /// <summary>Adds a seller, proven by its own credentials.</summary>
    public async Task AddSellerAsync(TrendyolGoSellerCredentials seller, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Patch, "/seller/add", seller.SellerId, seller);
        request.Content = JsonContent.Create(new { sellerId = seller.SellerId }, options: Json);
        using var response = await SendAsync(request, seller.Secrets, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a seller. Needs no credentials of the seller. Removing the last one disables the integrator.</summary>
    public async Task RemoveSellerAsync(long sellerId, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Patch, "/seller/remove", sellerId);
        request.Content = JsonContent.Create(new { sellerId }, options: Json);
        using var response = await SendAsync(request, [], ct).ConfigureAwait(false);
    }

    /// <summary>Asks Trendyol GO to create a webhook test order for the seller's store; returns its order number.</summary>
    public async Task<string?> CreateTestOrderAsync(TrendyolGoSellerCredentials seller, long storeId, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "/order/test", seller.SellerId, seller);
        request.Content = JsonContent.Create(new { storeId, sellerId = seller.SellerId }, options: Json);
        return (await SendAsync<TestOrderResponse>(request, seller.Secrets, ct).ConfigureAwait(false)).OrderNumber;
    }

    private async Task PatchAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Patch, path);
        using var response = await SendAsync(request, [], ct).ConfigureAwait(false);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, long? sellerId = null, TrendyolGoSellerCredentials? credentials = null)
    {
        var request = new HttpRequestMessage(method, _integratorPath + path);
        request.Headers.Add("x-agentname", _agentName);
        request.Headers.Add("x-executor-user", _executorEmail);
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            (sellerId ?? _userAgentSeller) is { } seller ? FormattableString.Invariant($"{seller} - {_agentName}") : _agentName);
        request.Headers.TryAddWithoutValidation("Authorization-int", "Bearer " + _token);
        if (credentials is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials.Basic);
        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, string[] redact, CancellationToken ct)
        where T : class
    {
        using var response = await SendAsync(request, redact, ct).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false) ?? throw Unreadable();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // The parser's message may quote the body, which can hold the integrator's secrets.
            throw Unreadable();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string[] redact, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new TrendyolGoMealIntegratorException(
                ex is HttpRequestException ? "Trendyol GO could not be reached." : "Trendyol GO did not answer in time.");
        }

        if (response.IsSuccessStatusCode)
            return response;

        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        response.Dispose();
        foreach (var secret in redact.Append(_token).Where(s => !string.IsNullOrEmpty(s)))
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        throw new TrendyolGoMealIntegratorException($"Trendyol GO answered {status}: {(text.Length <= 300 ? text : text[..300])}", status);
    }

    private static TrendyolGoMealIntegratorException Unreadable() => new("Trendyol GO's answer could not be read.");

    private sealed record TokenResponse(string? Token);

    private sealed record TestOrderResponse(string? OrderNumber);

    private sealed class GetResponse
    {
        public HttpConfigsResponse? HttpConfigs { get; set; }
        public List<long>? SellerIds { get; set; }
        public Dictionary<string, EventTypeResponse?>? EventTypes { get; set; }
        public bool? Enabled { get; set; }
        public long? LastModifiedDate { get; set; }

        /// <summary>Compared with the placeholder while reading (<see cref="HoldsPlaceholder"/>), never kept or printed.</summary>
        public JsonElement? Secrets { get; set; }
    }

    private sealed record HttpConfigsResponse(string? BaseUrl, int? Timeout);

    private sealed record EventTypeResponse(string? DestinationUrl);
}
