namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>
/// Configuration for the Delivery Hero POS Integration Middleware, which Yemeksepeti restaurants use (WAS-306, Direct
/// flow). Bind from appsettings: Platform:Yemeksepeti. The plugin username and password are each connection's two
/// credentials, not configuration.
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
