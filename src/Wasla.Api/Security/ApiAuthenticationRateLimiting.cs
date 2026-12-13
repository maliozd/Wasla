using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.Api.Security;

/// <summary>
/// Rate limiting for the Api's anonymous credential check, <c>POST /api/auth/validate</c>: the per-network
/// <see cref="CredentialAttemptLimiter"/> in <see cref="ApiCredentialAttemptLimitMiddleware"/>, which runs after tenant
/// resolution and before authentication (<see cref="WaslaApiPipeline"/>), so a rejected request reaches no controller, no
/// credential validation and no tenant database, not even for a session cookie it carries; and the account backoff
/// (<see cref="IAccountAuthenticationBackoff"/>) in the action, which needs the submitted email.
/// </summary>
public static class ApiAuthenticationRateLimiting
{
    /// <summary>The JSON error of a rejected request: <c>{"error":"too_many_requests"}</c>.</summary>
    public const string ErrorCode = "too_many_requests";

    /// <summary>The JSON error of a check refused because the account backoff was unavailable.</summary>
    public const string UnavailableErrorCode = "authentication_unavailable";

    public static IServiceCollection AddWaslaApiAuthenticationRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddWaslaCredentialAttemptProtection(configuration);
        return services;
    }

    /// <summary>
    /// 429 with <c>Retry-After</c>, <c>Cache-Control: no-store</c> and a fixed JSON error, like the Api's other status
    /// answers: no redirect, no HTML, nothing about the tenant, the account, the partition or which limit applied.
    /// </summary>
    public static async Task WriteRejectionAsync(HttpContext context, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        AuthenticationRateLimiting.ApplyRejection(context.Response, retryAfter);
        await context.Response.WriteAsJsonAsync(new { error = ErrorCode }, cancellationToken);
    }

    /// <summary>
    /// The answer to a credential check whose account is cooling down: exactly the per-network limit's answer. The
    /// attempt is reported as not checked, so it uses none of the network's failures.
    /// </summary>
    public static async Task WriteAccountCoolingDownAsync(HttpContext context, string policy, AccountBackoffDecision decision, CancellationToken cancellationToken)
    {
        CredentialAttempts.Complete(context, CredentialAttemptResult.NotChecked);
        AuthenticationRateLimiting.LogAccountCooldown(context, policy, decision);
        await WriteRejectionAsync(context, decision.RetryAfter, cancellationToken);
    }

    /// <summary>
    /// The answer to a check whose account backoff could not be read or written (fail closed): 503 with
    /// <c>Retry-After</c>, <c>Cache-Control: no-store</c> and <c>{"error":"authentication_unavailable"}</c>. The password
    /// was not checked; the attempt uses none of the network's failures.
    /// </summary>
    public static async Task WriteBackoffUnavailableAsync(HttpContext context, CancellationToken cancellationToken)
    {
        CredentialAttempts.Complete(context, CredentialAttemptResult.NotChecked);
        AuthenticationRateLimiting.ApplyUnavailable(context.Response);
        await context.Response.WriteAsJsonAsync(new { error = UnavailableErrorCode }, cancellationToken);
    }
}

/// <summary>Puts an Api action under <see cref="CredentialAttemptLimiter"/> with a password-check policy.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ApiCredentialAttemptLimitAttribute : Attribute
{
    public ApiCredentialAttemptLimitAttribute(string policy)
    {
        if (!AuthenticationRateLimitPolicies.IsCredentialCheck(policy))
            throw new ArgumentOutOfRangeException(nameof(policy), policy, "Not a password-check policy.");
        Policy = policy;
    }

    public string Policy { get; }
}

/// <summary>
/// Applies <see cref="ApiCredentialAttemptLimitAttribute"/>: an attempt over the limit is answered 429 here; one that is
/// let through counts as failed unless the action reports otherwise (<see cref="CredentialAttempts.Complete"/>).
/// </summary>
public sealed class ApiCredentialAttemptLimitMiddleware(RequestDelegate next, CredentialAttemptLimiter limiter)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var policy = context.GetEndpoint()?.Metadata.GetMetadata<ApiCredentialAttemptLimitAttribute>()?.Policy;
        if (policy is null)
        {
            await next(context);
            return;
        }

        using var lease = await limiter.AcquireAsync(policy, context, context.RequestAborted);
        if (lease.IsAcquired)
        {
            await next(context);
            return;
        }

        AuthenticationRateLimiting.LogRejection(context, policy, lease.RetryAfter);
        await ApiAuthenticationRateLimiting.WriteRejectionAsync(context, lease.RetryAfter, context.RequestAborted);
    }
}
