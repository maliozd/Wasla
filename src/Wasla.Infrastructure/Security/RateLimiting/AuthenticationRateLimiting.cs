using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// The parts of credential-entry rate limiting that Wasla.Web and Wasla.Api share: configuration, partitions, the
/// <c>Retry-After</c> value and the rejection log. Wasla.Api applies the policy with the ASP.NET Core rate-limiting
/// middleware; Wasla.Web applies it in an MVC filter so that the login page can be shown again.
/// </summary>
/// <remarks>
/// A partition is the policy, the tenant resolved from the host (tenant-scoped policies only) and the client network
/// (<see cref="ClientNetworkPartition"/>). Nothing from the request body, a query string or a forwarded header that did
/// not come through a trusted proxy is part of it. Counters are in process memory: they are not shared between
/// processes and start empty after a restart.
/// </remarks>
public static class AuthenticationRateLimiting
{
    public const string LoggerCategory = "Wasla.Security.AuthenticationRateLimiting";

    /// <summary>The JSON error of a rejected Api or device request: <c>{"error":"too_many_requests"}</c>.</summary>
    public const string JsonErrorCode = "too_many_requests";

    private const string NoTenant = "no-tenant";
    private const string RejectionLogCachePrefix = "wasla:auth-rate-limit-rejected:";
    private const string CooldownLogCachePrefix = "wasla:auth-account-cooldown:";

    // Per-process key: log lines from one process can be correlated by client, but the tag cannot be reversed into an
    // address, and tags differ between processes and restarts.
    private static readonly byte[] ClientTagKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>Binds <see cref="AuthenticationRateLimitOptions"/> and validates them when the host starts.</summary>
    public static IServiceCollection AddWaslaAuthenticationRateLimitOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<AuthenticationRateLimitOptions>()
            .Bind(configuration.GetSection(AuthenticationRateLimitOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AuthenticationRateLimitOptions>, AuthenticationRateLimitOptionsValidator>());
        return services;
    }

    /// <summary>
    /// What the password-check endpoints of Web and Api share (WAS-99): the options above, the per-network
    /// <see cref="CredentialAttemptLimiter"/> (process memory) and the account backoff
    /// (<see cref="IAccountAuthenticationBackoff"/>, records in CentralDb, options bound from <c>AuthenticationBackoff</c>
    /// and validated when the host starts). The records' key is derived from <c>ENCRYPTION_MASTER_KEY</c>
    /// (<see cref="AccountAuthenticationBackoffKey"/>), which Web and Api require at startup. Needs CentralDb registered.
    /// </summary>
    public static IServiceCollection AddWaslaCredentialAttemptProtection(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddWaslaAuthenticationRateLimitOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CredentialAttemptLimiter>();
        services.TryAddSingleton<PrintBridgeDeviceAttempts>();
        services.TryAddSingleton<CourierPhoneAttempts>();

        services.AddOptions<AccountAuthenticationBackoffOptions>()
            .Bind(configuration.GetSection(AccountAuthenticationBackoffOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AccountAuthenticationBackoffOptions>, AccountAuthenticationBackoffOptionsValidator>());
        services.TryAddSingleton(_ => AccountAuthenticationBackoffKey.FromMasterKey());
        services.TryAddScoped<IAccountAuthenticationBackoff, CentralDbAccountAuthenticationBackoff>();
        services.TryAddScoped<AuthenticationBackoffCleanup>();
        return services;
    }

    /// <summary>The client network partition of the request (<see cref="ClientNetworkPartition"/>), for the account backoff.</summary>
    public static string ClientNetwork(HttpContext context) => ClientNetworkPartition.For(context.Connection.RemoteIpAddress);

    /// <summary>The partition a request counts against for <paramref name="policy"/>. Never sent to the client.</summary>
    public static string PartitionKey(string policy, HttpContext context)
    {
        var client = ClientNetworkPartition.For(context.Connection.RemoteIpAddress);
        if (!AuthenticationRateLimitPolicies.IsTenantScoped(policy))
            return client;

        var tenant = context.RequestServices.GetRequiredService<ICurrentTenantService>().CurrentTenant;
        return (tenant is null ? NoTenant : tenant.Id.ToString("N")) + "|" + client;
    }

    /// <summary>A fixed window per partition, without a queue: an attempt over the limit is rejected at once.</summary>
    public static RateLimitPartition<string> Partition(string policy, AuthenticationRateLimitRule rule, HttpContext context) =>
        RateLimitPartition.GetFixedWindowLimiter(
            PartitionKey(policy, context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rule.PermitLimit,
                Window = rule.Window,
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            });

    /// <summary>
    /// The time until the partition's window resets, as the limiter reports it; at most the window length. Falls back
    /// to the window length when the limiter gives no value.
    /// </summary>
    public static TimeSpan RetryAfter(RateLimitLease lease, AuthenticationRateLimitRule rule) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) && retryAfter > TimeSpan.Zero
            ? retryAfter
            : rule.Window;

    /// <summary>Whole seconds, rounded up, never below 1.</summary>
    public static string RetryAfterHeaderValue(TimeSpan retryAfter) =>
        Math.Max(1L, (long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Status 429, <c>Retry-After</c> and <c>Cache-Control: no-store</c>. The body is left to the caller.</summary>
    public static void ApplyRejection(HttpResponse response, TimeSpan retryAfter)
    {
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers.RetryAfter = RetryAfterHeaderValue(retryAfter);
        response.Headers.CacheControl = "no-store";
    }

    /// <summary>
    /// <see cref="ApplyRejection"/> with a fixed JSON error: no redirect, no HTML, nothing about the tenant, the account,
    /// the device, the partition or which limit applied.
    /// </summary>
    public static async Task WriteJsonRejectionAsync(HttpContext context, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        ApplyRejection(context.Response, retryAfter);
        await context.Response.WriteAsJsonAsync(new { error = JsonErrorCode }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Logs a rejection: a warning for the first rejection of a partition in its window, Debug for the rest, so that an
    /// attack does not flood the log. Logs the policy, the resolved tenant id, an opaque client tag and the retry delay;
    /// never the address, the partition key, the submitted email or password, cookies or headers.
    /// </summary>
    public static void LogRejection(HttpContext context, string policy, TimeSpan retryAfter)
    {
        var services = context.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        var cache = services.GetRequiredService<IMemoryCache>();
        var partitionKey = PartitionKey(policy, context);
        var tenantId = AuthenticationRateLimitPolicies.IsTenantScoped(policy)
            ? services.GetRequiredService<ICurrentTenantService>().CurrentTenant?.Id
            : null;
        var clientTag = ClientTag(ClientNetworkPartition.For(context.Connection.RemoteIpAddress));
        var retryAfterSeconds = RetryAfterHeaderValue(retryAfter);

        var cacheKey = RejectionLogCachePrefix + policy + "|" + partitionKey;
        if (cache.TryGetValue(cacheKey, out RejectionCount? count) && count is not null)
        {
            var total = count.Increment();
            logger.LogDebug(
                "Authentication rate limit rejected another request. Policy={Policy} TenantId={TenantId} ClientTag={ClientTag} RetryAfterSeconds={RetryAfterSeconds} RejectedInWindow={RejectedInWindow}",
                policy, tenantId, clientTag, retryAfterSeconds, total);
            return;
        }

        cache.Set(cacheKey, new RejectionCount(), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = retryAfter,
            Size = 1
        });
        logger.LogWarning(
            "Authentication rate limit reached; rejecting requests until the window resets. Policy={Policy} TenantId={TenantId} ClientTag={ClientTag} RetryAfterSeconds={RetryAfterSeconds}",
            policy, tenantId, clientTag, retryAfterSeconds);
    }

    /// <summary>
    /// Logs a password check refused because its account is cooling down: a warning for the first refusal of the account
    /// in that cooldown, Debug for the rest. Logs the policy, the resolved tenant id, the opaque client and account tags
    /// and the retry delay; never the email, the address, the record key, the password, cookies or headers.
    /// </summary>
    public static void LogAccountCooldown(HttpContext context, string policy, AccountBackoffDecision decision)
    {
        var services = context.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        var cache = services.GetRequiredService<IMemoryCache>();
        var tenantId = AuthenticationRateLimitPolicies.IsTenantScoped(policy)
            ? services.GetRequiredService<ICurrentTenantService>().CurrentTenant?.Id
            : null;
        var clientTag = ClientTag(ClientNetwork(context));
        var retryAfterSeconds = RetryAfterHeaderValue(decision.RetryAfter);

        var cacheKey = CooldownLogCachePrefix + policy + "|" + decision.AccountTag;
        if (cache.TryGetValue(cacheKey, out RejectionCount? count) && count is not null)
        {
            var total = count.Increment();
            logger.LogDebug(
                "Authentication account cooldown rejected another attempt. Policy={Policy} TenantId={TenantId} ClientTag={ClientTag} AccountTag={AccountTag} RetryAfterSeconds={RetryAfterSeconds} RejectedInCooldown={RejectedInCooldown}",
                policy, tenantId, clientTag, decision.AccountTag, retryAfterSeconds, total);
            return;
        }

        cache.Set(cacheKey, new RejectionCount(), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = decision.RetryAfter > TimeSpan.Zero ? decision.RetryAfter : TimeSpan.FromSeconds(1),
            Size = 1
        });
        logger.LogWarning(
            "Authentication account cooldown reached; rejecting password checks for the account until it ends. Policy={Policy} TenantId={TenantId} ClientTag={ClientTag} AccountTag={AccountTag} RetryAfterSeconds={RetryAfterSeconds}",
            policy, tenantId, clientTag, decision.AccountTag, retryAfterSeconds);
    }

    internal static string ClientTag(string clientPartition)
    {
        var hash = HMACSHA256.HashData(ClientTagKey, Encoding.UTF8.GetBytes(clientPartition));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private sealed class RejectionCount
    {
        private int _count = 1;

        public int Increment() => Interlocked.Increment(ref _count);
    }
}
