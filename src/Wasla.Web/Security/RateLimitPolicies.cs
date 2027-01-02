using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Middleware;

namespace Wasla.Web.Security;

/// <summary>
/// Named rate-limiting policies registered in <c>Program.cs</c>. The login, forgot-password, signup, contact and pilot
/// limits are <see cref="Wasla.Infrastructure.Security.RateLimiting.AuthenticationRateLimitPolicies"/> instead.
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>Limits one-time setup code exchange attempts (automatic Print Bridge setup).</summary>
    public const string PrintBridgeSetupExchange = "print-bridge-setup-exchange";

    /// <summary>Reading the restaurant's own order page and an order's status (WAS-421).</summary>
    public const string StorefrontRead = "storefront-read";

    /// <summary>The photos of its products (WAS-427).</summary>
    public const string StorefrontPhoto = "storefront-photo";

    /// <summary>Placing an order there.</summary>
    public const string StorefrontOrder = "storefront-order";

    /// <summary>
    /// The limits of the own order page, per restaurant and client network. Many phones share one address on a
    /// mobile network, and a page that waits for an answer reads every five seconds, so reading only stops a flood.
    /// Orders are limited over the ten minutes one may wait for its answer: phone numbers are not verified, so without it
    /// one network could take every waiting place of a restaurant (<c>OwnChannelLimits.WaitingOrders</c>) with invented ones.
    /// </summary>
    public static void AddStorefrontPolicies(RateLimiterOptions options)
    {
        options.AddPolicy(StorefrontRead, context => RateLimitPartition.GetFixedWindowLimiter(
            RestaurantAndNetwork(context),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        // One customer who reads a long menu asks for a hundred photos, so these must not use up the reads of the others.
        options.AddPolicy(StorefrontPhoto, context => RateLimitPartition.GetFixedWindowLimiter(
            RestaurantAndNetwork(context),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 3000, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        options.AddPolicy(StorefrontOrder, context => RateLimitPartition.GetSlidingWindowLimiter(
            RestaurantAndNetwork(context),
            _ => new SlidingWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(10), SegmentsPerWindow = 10, QueueLimit = 0 }));
    }

    /// <summary>The restaurant's short address and its panel's address count together.</summary>
    private static string RestaurantAndNetwork(HttpContext context) =>
        $"{context.Features.Get<OrderPageHostRequest>()?.TenantHost ?? context.Request.Host.Host.ToLowerInvariant()}|{ClientNetworkPartition.For(context.Connection.RemoteIpAddress)}";
}
