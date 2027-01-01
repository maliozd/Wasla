using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Wasla.Infrastructure.Security.RateLimiting;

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

    /// <summary>Placing an order there.</summary>
    public const string StorefrontOrder = "storefront-order";

    /// <summary>
    /// The limits of the own order page, per restaurant address and client network. Many phones share one address on a
    /// mobile network, and a page that waits for an answer reads every five seconds, so these only stop a flood; how many
    /// orders may wait at a restaurant is limited with the order itself (<c>OwnChannelLimits</c>).
    /// </summary>
    public static void AddStorefrontPolicies(RateLimiterOptions options)
    {
        options.AddPolicy(StorefrontRead, context => PerMinute(context, 600));
        options.AddPolicy(StorefrontOrder, context => PerMinute(context, 30));
    }

    private static RateLimitPartition<string> PerMinute(HttpContext context, int permits) =>
        RateLimitPartition.GetFixedWindowLimiter(
            $"{context.Request.Host.Host.ToLowerInvariant()}|{ClientNetworkPartition.For(context.Connection.RemoteIpAddress)}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
}
