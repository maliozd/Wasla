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
    /// Base URL of the middleware for the environment the credentials belong to. Order status updates go to the callback
    /// address that came with each order, and only when that address is on this host.
    /// </summary>
    public string BaseUrl { get; set; } = "https://integration-middleware.stg.restaurant-partners.com";

    /// <summary>Path of the middleware login, which issues the bearer token for status updates.</summary>
    public string TokenPath { get; set; } = "/v2/login";

    /// <summary>HTTP request timeout for API calls.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
