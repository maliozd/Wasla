using System.Net.Http.Headers;
using System.Text;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// How every Trendyol GO request is addressed and identified, shared by the order calls
/// (<see cref="TrendyolGoFoodPlatformClient"/>) and the store and menu calls (<see cref="TrendyolGoStoreMenuTransport"/>),
/// so both follow one routing, credential and header rule.
/// </summary>
internal static class TrendyolGoRequests
{
    /// <summary>The connection's supplier id, or its store id when it has none; null when both are blank.</summary>
    internal static string? ResolveSupplierId(ProviderConnectionContext connection)
    {
        if (!string.IsNullOrWhiteSpace(connection.SupplierId)) return connection.SupplierId.Trim();
        if (!string.IsNullOrWhiteSpace(connection.StoreId)) return connection.StoreId.Trim();
        return null;
    }

    /// <summary>The supplier id; throws when it or the executor e-mail is missing, before any request.</summary>
    internal static string EnsureSupplierAndExecutor(ProviderConnectionContext connection)
    {
        var supplierId = ResolveSupplierId(connection);
        if (string.IsNullOrWhiteSpace(supplierId))
            throw new InvalidOperationException("SupplierId could not be resolved (SupplierId and StoreId are empty)");
        if (string.IsNullOrWhiteSpace(connection.ExecutorEmail))
            throw new InvalidOperationException("ExecutorEmail not set on PlatformConnection");
        return supplierId;
    }

    /// <summary>
    /// Builds one request. The API comes from <paramref name="apiRouter"/> before the credentials are read, so a
    /// connection the router refuses (it throws) has no credential read and sends nothing; the credentials are resolved
    /// for this request only and set on it, never on the client.
    /// </summary>
    internal static async Task<HttpRequestMessage> BuildAsync(
        HttpMethod method,
        string path,
        ProviderConnectionContext connection,
        string supplierId,
        ITrendyolGoApiRouter apiRouter,
        string agentName,
        CancellationToken ct)
    {
        // Every request is built here, so a connection the host routes elsewhere never reaches the deployment's API and
        // no other connection reaches its API. Routing is decided before the credentials are read.
        var requestUri = apiRouter.ApiFor(connection) is { } api
            ? new Uri(api, path.TrimStart('/'))
            : new Uri(path, UriKind.Relative);

        // Resolved for this request only, like every request of a fetch or an action.
        var credentials = await connection.Credentials.GetCredentialsAsync(ct);
        var basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.ApiKey}:{credentials.ApiSecret}"));

        var req = new HttpRequestMessage(method, requestUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCredentials);
        req.Headers.Add("x-agentname", agentName);

        req.Headers.Add("x-executor-user", connection.ExecutorEmail
            ?? throw new InvalidOperationException("ExecutorEmail not set on PlatformConnection"));

        req.Headers.UserAgent.Clear();
        req.Headers.TryAddWithoutValidation("User-Agent", $"{supplierId} - {agentName}");

        return req;
    }

    /// <summary>
    /// <c>Retry-After</c> as seconds or as an HTTP date, kept between zero and
    /// <see cref="TrendyolGoFoodPlatformClient.MaxThrottleDelay"/>; <see cref="TrendyolGoFoodPlatformClient.DefaultThrottleDelay"/>
    /// when the header is missing or cannot be parsed.
    /// </summary>
    internal static (TimeSpan Delay, string Source) ThrottleDelay(RetryConditionHeaderValue? retryAfter, TimeProvider time)
    {
        TimeSpan? requested = retryAfter?.Delta;
        if (requested is null && retryAfter?.Date is { } date)
            requested = date - time.GetUtcNow();

        if (requested is not { } value)
            return (TrendyolGoFoodPlatformClient.DefaultThrottleDelay, "fallback");

        if (value < TimeSpan.Zero)
            value = TimeSpan.Zero;
        return (value > TrendyolGoFoodPlatformClient.MaxThrottleDelay ? TrendyolGoFoodPlatformClient.MaxThrottleDelay : value, "retry-after");
    }
}
