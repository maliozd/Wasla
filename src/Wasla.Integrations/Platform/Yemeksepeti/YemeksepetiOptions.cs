namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>
/// Configuration for the Delivery Hero POS Integration Middleware, which Yemeksepeti restaurants use (WAS-306, Direct
/// flow). Bind from appsettings: Platform:Yemeksepeti. The plugin username and password Yemeksepeti issued to Wasla as
/// the integrator are server secrets here (WAS-328), never a restaurant's connection credentials.
/// </summary>
public sealed class YemeksepetiOptions
{
    public const string SectionName = "Platform:Yemeksepeti";

    /// <summary>
    /// Base URL of the middleware for the environment the credentials belong to: the login goes there. Order status
    /// updates go to the callback address that came with each order; see <see cref="CallbackBaseUrl"/>.
    /// </summary>
    public string BaseUrl { get; set; } = "https://integration-middleware.stg.restaurant-partners.com";

    /// <summary>
    /// The only origin (https, host and port) an order's callback address may be on, when the environment's orders name
    /// another host than <see cref="BaseUrl"/> (WAS-329). Empty means the host of <see cref="BaseUrl"/>. The bearer token
    /// is never sent to an origin that is not configured, whatever an order names.
    /// </summary>
    public string CallbackBaseUrl { get; set; } = string.Empty;

    /// <summary>Path of the middleware login, which issues the bearer token for status updates.</summary>
    public string TokenPath { get; set; } = "/v2/login";

    /// <summary>
    /// The plugin username Yemeksepeti issued to Wasla, for the middleware login. A server secret
    /// (<c>Platform__Yemeksepeti__PluginUsername</c> in the secrets file), one for every restaurant: it is never stored
    /// with a restaurant's connection, shown on a screen or logged. Assumes, until WAS-70 confirms it, that one set of
    /// plugin credentials serves all restaurants.
    /// </summary>
    public string PluginUsername { get; set; } = string.Empty;

    /// <summary>The plugin password that goes with <see cref="PluginUsername"/>. A server secret; never logged.</summary>
    public string PluginPassword { get; set; } = string.Empty;

    /// <summary>
    /// Lets the restaurant take some units of a product out of an order when the platform reports <c>REDUCE_QUANTITY</c> for it
    /// (WAS-375). Off: the request follows the contract's example and was never sent to the real middleware.
    /// </summary>
    public bool ReduceQuantityEnabled { get; set; }

    /// <summary>
    /// Lets the restaurant take out a product for which the platform reports anything else than <c>REMOVE</c>, once somebody
    /// has said that they spoke to the customer (WAS-375). Off until the owner decides it: the middleware took one such
    /// removal (<c>CALL_CUSTOMER_AND_REPLACE</c>, 2026-12-31).
    /// </summary>
    public bool RemoveAfterCallEnabled { get; set; }

    /// <summary>HTTP request timeout for API calls.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Empty, or an https origin without a path, query, fragment or user info.</summary>
    internal static bool IsValidCallbackBaseUrl(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || (Uri.TryCreate(value, UriKind.Absolute, out var url)
            && url.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(url.UserInfo)
            && url.PathAndQuery == "/"
            && string.IsNullOrEmpty(url.Fragment));
}
