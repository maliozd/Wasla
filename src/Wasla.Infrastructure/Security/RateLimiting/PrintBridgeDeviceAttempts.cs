using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// Authenticates the device token of a Print Bridge request under a per-network limit of failed attempts (WAS-299),
/// the same for the device middleware of Wasla.Web and Wasla.Api. Only a missing token and a token that belongs to no
/// device count as failures (<see cref="AuthenticationRateLimitPolicies.PrintBridgeDevice"/>,
/// <see cref="CredentialAttemptLimiter"/>). Over the limit the request is answered 429 before any CentralDb read.
/// </summary>
/// <remarks>
/// <para>
/// The devices of a restaurant share one address, so a working device must not stop because another machine there sends
/// a wrong token. The process therefore knows the token hashes of the registered devices, and a request with one of them
/// never goes through the limiter. Knowing a token accepts nothing: every such request is authenticated in CentralDb as
/// before, so a removed or disabled device, or a replaced token, is refused at its next request.
/// </para>
/// <para>
/// A token becomes known when CentralDb finds its device, and, so that a device keeps working when a restart meets a
/// flood of wrong tokens, by reading the registered devices' hashes when a wrong token arrives, at most twice per window
/// for the whole process. A token that CentralDb no longer finds is forgotten. Hashes are kept in memory only and
/// never logged.
/// </para>
/// </remarks>
public sealed class PrintBridgeDeviceAttempts(
    CredentialAttemptLimiter limiter,
    IMemoryCache cache,
    TimeProvider time,
    ILogger<PrintBridgeDeviceAttempts> logger)
{
    private const string Policy = AuthenticationRateLimitPolicies.PrintBridgeDevice;
    private const string RefusalLogCachePrefix = "wasla:print-bridge-device-refused:";

    private readonly ConcurrentDictionary<string, byte> _knownTokenHashes = new(StringComparer.Ordinal);
    private long _nextLoadUtcTicks;

    /// <summary>The result of the device check, or null when the request was over the limit and has been answered 429.</summary>
    public async Task<PrintBridgeAuthResult?> AuthenticateAsync(
        HttpContext context,
        string? token,
        PrintBridgeClientInfo clientInfo,
        IPrintBridgeAuthService authService)
    {
        var ct = context.RequestAborted;
        var tokenHash = string.IsNullOrWhiteSpace(token) ? null : PrintBridgeTokenHasher.HashToken(token);

        PrintBridgeAuthResult result;
        if (IsKnown(tokenHash))
        {
            result = await CheckAsync(tokenHash!, token!, clientInfo, authService, ct).ConfigureAwait(false);
        }
        else
        {
            using var lease = await limiter.AcquireAsync(Policy, context, ct).ConfigureAwait(false);
            if (lease.IsAcquired)
            {
                // An error or a cancelled request says nothing about the token: a CentralDb outage uses no failures.
                lease.Complete(CredentialAttemptResult.NotChecked);
                result = tokenHash is null
                    ? PrintBridgeAuthResult.Failure(PrintBridgeAuthFailureCode.MissingToken)
                    : await CheckAsync(tokenHash, token!, clientInfo, authService, ct).ConfigureAwait(false);

                if (result.FailureCode == PrintBridgeAuthFailureCode.InvalidToken)
                    await LoadKnownTokensIfDueAsync(context).ConfigureAwait(false);
                if (result.FailureCode is PrintBridgeAuthFailureCode.InvalidToken or PrintBridgeAuthFailureCode.MissingToken)
                    lease.Complete(CredentialAttemptResult.Failed);
            }
            else if (IsKnown(tokenHash))
            {
                // Became known while the attempt waited for the checks running before it.
                result = await CheckAsync(tokenHash!, token!, clientInfo, authService, ct).ConfigureAwait(false);
            }
            else
            {
                AuthenticationRateLimiting.LogRejection(context, Policy, lease.RetryAfter);
                await AuthenticationRateLimiting.WriteJsonRejectionAsync(context, lease.RetryAfter, ct).ConfigureAwait(false);
                return null;
            }
        }

        if (!result.Succeeded)
            LogRefusal(context, result);
        return result;
    }

    private bool IsKnown(string? tokenHash) => tokenHash is not null && _knownTokenHashes.ContainsKey(tokenHash);

    private async Task<PrintBridgeAuthResult> CheckAsync(
        string tokenHash,
        string token,
        PrintBridgeClientInfo clientInfo,
        IPrintBridgeAuthService authService,
        CancellationToken ct)
    {
        var result = await authService.AuthenticateDetailedAsync(token, clientInfo, ct).ConfigureAwait(false);

        // A device that is disabled, of an inactive tenant or answering another installation stays known: its token is
        // genuine, and it has to work again as soon as it is allowed to.
        if (result.FailureCode is PrintBridgeAuthFailureCode.InvalidToken or PrintBridgeAuthFailureCode.DeviceRemoved)
            _knownTokenHashes.TryRemove(tokenHash, out _);
        else
            _knownTokenHashes.TryAdd(tokenHash, 0);
        return result;
    }

    private async Task LoadKnownTokensIfDueAsync(HttpContext context)
    {
        var now = time.GetUtcNow().UtcTicks;
        var due = Interlocked.Read(ref _nextLoadUtcTicks);
        if (now < due || Interlocked.CompareExchange(ref _nextLoadUtcTicks, now + limiter.Rule(Policy).Window.Ticks / 2, due) != due)
            return;

        try
        {
            // Not the request's cancellation: a client that hangs up must not keep the other devices unknown.
            var centralDb = context.RequestServices.GetRequiredService<CentralDbContext>();
            foreach (var hash in await PrintBridgeDeviceRowReads.TokenHashesAsync(centralDb, CancellationToken.None).ConfigureAwait(false))
                _knownTokenHashes.TryAdd(hash, 0);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "The registered Print Bridge devices could not be read; until the next try only devices seen since the start are exempt from the limit. Reason={Reason}",
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// A warning for the first refusal of a network, reason and device in a window, Debug for the rest. A request without
    /// a token is only Debug. Never the token, its hash or the address.
    /// </summary>
    private void LogRefusal(HttpContext context, PrintBridgeAuthResult result)
    {
        var network = AuthenticationRateLimiting.ClientNetwork(context);
        var cacheKey = $"{RefusalLogCachePrefix}{network}|{result.FailureCode}|{result.RefusedDeviceId}";
        var level = LogLevel.Debug;
        if (result.FailureCode != PrintBridgeAuthFailureCode.MissingToken && !cache.TryGetValue(cacheKey, out _))
        {
            cache.Set(cacheKey, true, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = limiter.Rule(Policy).Window,
                Size = 1
            });
            level = LogLevel.Warning;
        }

        logger.Log(
            level,
            "Print Bridge request rejected. FailureCode={FailureCode} DeviceId={DeviceId} TenantId={TenantId} ClientTag={ClientTag}",
            result.FailureCode,
            result.RefusedDeviceId,
            result.RefusedTenantId,
            AuthenticationRateLimiting.ClientTag(network));
    }
}
