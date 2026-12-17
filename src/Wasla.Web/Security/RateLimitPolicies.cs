namespace Wasla.Web.Security;

/// <summary>
/// Named rate-limiting policies registered in <c>Program.cs</c>. The login, forgot-password, signup, contact and pilot
/// limits are <see cref="Wasla.Infrastructure.Security.RateLimiting.AuthenticationRateLimitPolicies"/> instead.
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>Limits one-time setup code exchange attempts (automatic Print Bridge setup).</summary>
    public const string PrintBridgeSetupExchange = "print-bridge-setup-exchange";
}
