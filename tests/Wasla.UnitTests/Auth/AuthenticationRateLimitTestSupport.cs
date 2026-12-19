using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// Wraps the real <see cref="AuthValidationService"/> and <see cref="CentralAdminAuthService"/> to count how many
/// credential checks actually ran (each one is a database read and a password hash verification) and how many tenant
/// checks ran at the same time. With <see cref="Gate"/> set, every check waits for it, so a test can hold permitted
/// attempts open while others arrive; after <see cref="HoldUntilOverlapping"/>, tenant checks wait until that many run at
/// once, which proves that concurrent requests really overlapped inside the check.
/// </summary>
internal sealed class CredentialCheckProbe
{
    private int _tenantChecks;
    private int _adminChecks;
    private int _runningTenantChecks;
    private int _mostTenantChecksAtOnce;
    private int _overlapCount;
    private TaskCompletionSource? _overlapping;
    private int _failNextTenantCheck;

    public int TenantChecks => Volatile.Read(ref _tenantChecks);

    public int AdminChecks => Volatile.Read(ref _adminChecks);

    /// <summary>The most tenant checks that were running at the same moment.</summary>
    public int MostTenantChecksAtOnce => Volatile.Read(ref _mostTenantChecksAtOnce);

    public TaskCompletionSource? Gate { get; set; }

    /// <summary>The next tenant check throws, as when the tenant database fails.</summary>
    public void FailNextTenantCheck() => Volatile.Write(ref _failNextTenantCheck, 1);

    /// <summary>
    /// From now on a tenant check waits until <paramref name="count"/> run at the same time (at most 30 seconds, then it
    /// throws); once they have, no check waits any more.
    /// </summary>
    public void HoldUntilOverlapping(int count)
    {
        _overlapCount = count;
        _overlapping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Register(IServiceCollection services)
    {
        services.RemoveAll<IAuthValidationService>();
        services.AddScoped<AuthValidationService>();
        services.AddScoped<IAuthValidationService>(provider => new CountingTenantChecks(provider.GetRequiredService<AuthValidationService>(), this));
        services.RemoveAll<ICentralAdminAuthService>();
        services.AddScoped<CentralAdminAuthService>();
        services.AddScoped<ICentralAdminAuthService>(provider => new CountingAdminChecks(provider.GetRequiredService<CentralAdminAuthService>(), this));
    }

    private async Task EnterTenantCheckAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _tenantChecks);
        var running = Interlocked.Increment(ref _runningTenantChecks);
        var most = Volatile.Read(ref _mostTenantChecksAtOnce);
        while (running > most)
        {
            var seen = Interlocked.CompareExchange(ref _mostTenantChecksAtOnce, running, most);
            if (seen == most)
                break;
            most = seen;
        }

        if (Gate is { } gate)
            await gate.Task.WaitAsync(ct);

        if (Interlocked.Exchange(ref _failNextTenantCheck, 0) == 1)
            throw new InvalidOperationException("The tenant database is unavailable (test).");

        if (_overlapping is { } overlapping)
        {
            if (running >= _overlapCount)
                overlapping.TrySetResult();
            await overlapping.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private Task EnterAdminCheckAsync()
    {
        Interlocked.Increment(ref _adminChecks);
        return Gate?.Task ?? Task.CompletedTask;
    }

    private sealed class CountingTenantChecks(IAuthValidationService inner, CredentialCheckProbe probe) : IAuthValidationService
    {
        public async Task<AuthSessionResult?> ValidateAsync(Guid tenantId, string email, string password, CancellationToken ct)
        {
            try
            {
                await probe.EnterTenantCheckAsync(ct);
                return await inner.ValidateAsync(tenantId, email, password, ct);
            }
            finally
            {
                Interlocked.Decrement(ref probe._runningTenantChecks);
            }
        }

        public Task<AuthSessionResult?> GetActiveSessionAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
            inner.GetActiveSessionAsync(tenantId, userId, ct);
    }

    private sealed class CountingAdminChecks(ICentralAdminAuthService inner, CredentialCheckProbe probe) : ICentralAdminAuthService
    {
        public async Task<CentralAdminLoginResult> ValidateAsync(string email, string password, CancellationToken ct)
        {
            await probe.EnterAdminCheckAsync();
            return await inner.ValidateAsync(email, password, ct);
        }
    }
}

internal static class RateLimitTestConfig
{
    /// <summary>The same limit for every credential-entry policy.</summary>
    public static Dictionary<string, string?> Limits(int permitLimit, string window = "00:05:00")
    {
        var configuration = new Dictionary<string, string?>();
        foreach (var policy in new[] { "TenantLogin", "CentralAdminLogin", "ApiCredentialValidation" })
        {
            configuration[$"AuthenticationRateLimiting:{policy}:PermitLimit"] = permitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            configuration[$"AuthenticationRateLimiting:{policy}:Window"] = window;
        }

        return configuration;
    }

    public static Dictionary<string, string?> With(this Dictionary<string, string?> configuration, string key, string? value)
    {
        configuration[key] = value;
        return configuration;
    }

    /// <summary>The test client connects from loopback, so trusting 127.0.0.1 makes it the proxy.</summary>
    public static Dictionary<string, string?> TrustingLoopbackProxy(this Dictionary<string, string?> configuration) =>
        configuration.With("TrustedProxies:KnownProxies:0", "127.0.0.1");

    public static KeyValuePair<string, string> ForwardedFor(string value) => new("X-Forwarded-For", value);

    public static int RetryAfterSeconds(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var value = Assert.Single(response.Headers.GetValues("Retry-After"));
        return int.Parse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// An account backoff that allows every check, for tests that construct a login controller directly and are not about
/// the backoff (<c>AccountAuthenticationBackoffTests</c> covers it).
/// </summary>
internal sealed class PermissiveAccountBackoff : IAccountAuthenticationBackoff
{
    public Task<IAccountAuthenticationCheck> BeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct) =>
        Task.FromResult<IAccountAuthenticationCheck>(new AllowedCheck());

    private sealed class AllowedCheck : IAccountAuthenticationCheck
    {
        public AccountBackoffDecision Decision { get; } = AccountBackoffDecision.Allow("test");

        public Task RecordFailureAsync() => Task.CompletedTask;

        public Task RecordSuccessAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Whole checks of the account backoff, for tests that drive the store directly.</summary>
internal static class AccountBackoffTestChecks
{
    /// <summary>One check that, if allowed, ends with a wrong password. Returns the decision.</summary>
    public static async Task<AccountBackoffDecision> FailAsync(this IAccountAuthenticationBackoff backoff, AuthenticationAccount account, string network, CancellationToken ct)
    {
        await using var check = await backoff.BeginAsync(account, network, ct);
        if (check.Decision.Allowed)
            await check.RecordFailureAsync();
        return check.Decision;
    }

    /// <summary>One check that, if allowed, ends with a verified password. Returns the decision.</summary>
    public static async Task<AccountBackoffDecision> SucceedAsync(this IAccountAuthenticationBackoff backoff, AuthenticationAccount account, string network, CancellationToken ct)
    {
        await using var check = await backoff.BeginAsync(account, network, ct);
        if (check.Decision.Allowed)
            await check.RecordSuccessAsync();
        return check.Decision;
    }

    /// <summary>One check that, if allowed, ends without a verdict, as a cancelled request or a failed tenant database.</summary>
    public static async Task<AccountBackoffDecision> AbandonAsync(this IAccountAuthenticationBackoff backoff, AuthenticationAccount account, string network, CancellationToken ct)
    {
        await using var check = await backoff.BeginAsync(account, network, ct);
        return check.Decision;
    }
}

/// <summary>
/// One fixed account backoff key for every test host, as every Web and Api process derives the same key from the
/// master key in production, so hosts started over one CentralDb count one account under one key.
/// </summary>
internal static class BackoffTestKey
{
    public static readonly Wasla.Infrastructure.Security.RateLimiting.AccountAuthenticationBackoffKey Key =
        new(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    public static void Use(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton(Key));
}
