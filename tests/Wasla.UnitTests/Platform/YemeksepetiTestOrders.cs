using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// Stored Yemeksepeti orders and Delivery Hero POS Integration Middleware answers for tests that drive the client's
/// status updates (WAS-306). A stored order carries the callback addresses the middleware put into it; the client sends
/// its bearer token only to an https address on the configured middleware host and port.
/// </summary>
internal static class YemeksepetiTestOrders
{
    /// <summary>The middleware login, the default <see cref="YemeksepetiOptions.TokenPath"/>.</summary>
    public const string LoginPath = "/v2/login";

    public const string DefaultOrderToken = "ys-1";

    /// <summary>The middleware's answer to a successful status update.</summary>
    public const string StatusChangedBody = """{"message":"Order status successfully changed."}""";

    public static string StatusPath(string orderToken = DefaultOrderToken) => $"/v2/order/status/{orderToken}";

    /// <summary>The order's status callback: https, on the host and port of <paramref name="baseAddress"/>.</summary>
    public static Uri CallbackUrl(Uri baseAddress, string orderToken = DefaultOrderToken) =>
        new UriBuilder(baseAddress)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = baseAddress.Port,
            Path = StatusPath(orderToken),
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;

    /// <summary>A stored pickup order whose accepted and rejected callbacks point at <paramref name="baseAddress"/>.</summary>
    public static ProviderOrderReference Order(Uri baseAddress, string orderToken = DefaultOrderToken)
    {
        var callback = CallbackUrl(baseAddress, orderToken).AbsoluteUri;
        var payload = JsonSerializer.Serialize(new
        {
            token = orderToken,
            expeditionType = "pickup",
            callbackUrls = new { orderAcceptedUrl = callback, orderRejectedUrl = callback }
        });
        return new ProviderOrderReference(orderToken, payload);
    }

    public static string LoginBody(string accessToken, int expiresIn = 1800) =>
        $$"""{"access_token":"{{accessToken}}","expires_in":{{expiresIn}},"token_type":"bearer"}""";

    /// <summary>
    /// Makes <paramref name="origin"/> answer the middleware login with its <see cref="LoopbackProviderOrigin.AccessToken"/>
    /// and every status update with success. <paramref name="otherwise"/> is asked first, so a test's own failures win.
    /// </summary>
    public static void AnswerAsMiddleware(
        this LoopbackProviderOrigin origin,
        Func<LoopbackRequest, (int Status, string Body)?>? otherwise = null)
    {
        origin.Fail = request => otherwise?.Invoke(request) ?? request.Path switch
        {
            LoginPath => (200, LoginBody(origin.AccessToken)),
            var path when path.StartsWith("/v2/order/status/", StringComparison.Ordinal) => (200, StatusChangedBody),
            _ => null
        };
    }

    /// <summary>
    /// The local fake providers listen on plain http, while the client sends status updates only to an https callback.
    /// This adds <see cref="LoopbackCallbackSchemeHandler"/> to the Yemeksepeti client's handler chain, outside the
    /// production primary handler, so the request still goes through that handler's cookie and redirect rules.
    /// </summary>
    public static IServiceCollection AddYemeksepetiLoopbackCallbacks(this IServiceCollection services)
    {
        services.AddHttpClient(YemeksepetiFoodPlatformClient.YemeksepetiHttpClientName)
            .AddHttpMessageHandler(static () => new LoopbackCallbackSchemeHandler());
        return services;
    }

    /// <summary>Sends an https request for a loopback address over plain http to the same port; changes nothing else.</summary>
    private sealed class LoopbackCallbackSchemeHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { Scheme: "https" } uri && IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address))
                request.RequestUri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp, Port = uri.Port }.Uri;

            return base.SendAsync(request, cancellationToken);
        }
    }
}
