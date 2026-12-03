using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// Wasla.Worker's platform command worker (WAS-272; decision record <c>docs/integrations/platform-store-management.md</c>,
/// "Unknown resolution window" and "Branch observation"). A hosted service of its own: <c>OrderSyncWorker</c>, its cycle
/// runner and its constants are not involved, and it never takes their time or tenant slots. It only reads from the
/// provider; no path sends a write.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="PlatformCommandWorkerSchedule.RoundInterval"/> it visits the tenants inside the rollout gate
/// (<see cref="IPlatformManagementGate.OpenTenantIds"/>, configuration read once at startup; none means the worker
/// exits at once). Each round checks every one of them again with <see cref="IPlatformManagementGate.CheckTenantAsync"/>
/// (the gate, then active and assigned to Orders) and skips the ones it refuses. The tenant's Order Sync setting does not
/// apply: branch status is a separate concept. An admitted tenant gets one <see cref="PlatformCommandRound"/>, with a
/// branch observation every <see cref="PlatformCommandWorkerSchedule.BranchObservationInterval"/>.
/// </para>
/// <para>
/// One tenant's failure is logged and does not stop the others. Host shutdown ends the loop without an error: a read cut
/// short records nothing, and its claim is taken up again once it expired.
/// </para>
/// </remarks>
public sealed class PlatformCommandWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformCommandWorker> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _nextObservationAt = new();

    public PlatformCommandWorker(IServiceScopeFactory scopes, TimeProvider time, ILogger<PlatformCommandWorker> logger)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting before the first round.
        await Task.Yield();

        var gated = OpenTenantIds();
        if (gated.Count == 0)
        {
            _logger.LogInformation("Platform command worker idle: no tenant is inside the platform management gate (Wasla:PlatformManagement).");
            return;
        }

        _logger.LogInformation(
            "Platform command worker started. GatedTenants={TenantCount} RoundIntervalSeconds={RoundIntervalSeconds} BranchObservationMinutes={BranchObservationMinutes}",
            gated.Count,
            PlatformCommandWorkerSchedule.RoundInterval.TotalSeconds,
            PlatformCommandWorkerSchedule.BranchObservationInterval.TotalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunRoundAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutdown, also when it surfaces as a database or provider error: not a failure.
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Platform command round failed; the next round runs as scheduled.");
            }

            try
            {
                await Task.Delay(PlatformCommandWorkerSchedule.RoundInterval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("Platform command worker stopped.");
    }

    /// <summary>One round over every tenant inside the gate, up to <see cref="PlatformCommandWorkerSchedule.ParallelTenants"/> at a time.</summary>
    public async Task RunRoundAsync(CancellationToken ct)
    {
        var tenants = OpenTenantIds();
        foreach (var gone in _nextObservationAt.Keys.Where(id => !tenants.Contains(id)))
            _nextObservationAt.TryRemove(gone, out _);

        await Parallel.ForEachAsync(
                tenants,
                new ParallelOptions { MaxDegreeOfParallelism = PlatformCommandWorkerSchedule.ParallelTenants, CancellationToken = ct },
                async (tenantId, token) => await RunTenantAsync(tenantId, token).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    private async Task RunTenantAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;

            // Every round, before the tenant database is opened: the gate, then active and assigned to Orders.
            var access = await services.GetRequiredService<IPlatformManagementGate>().CheckTenantAsync(tenantId, ct).ConfigureAwait(false);
            if (access != PlatformManagementTenantAccess.Allowed)
            {
                _logger.LogDebug("Platform command round skipped the tenant: {Access}. TenantId={TenantId}", access, tenantId);
                return;
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var observe = !_nextObservationAt.TryGetValue(tenantId, out var nextObservation) || nextObservation <= now;
            if (observe)
                _nextObservationAt[tenantId] = now + PlatformCommandWorkerSchedule.BranchObservationInterval;

            await services.GetRequiredService<PlatformCommandRound>().RunAsync(tenantId, observe, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One tenant's failure must not stop the others.
            _logger.LogError(ex, "Platform command round failed for a tenant; the other tenants continue. TenantId={TenantId}", tenantId);
        }
    }

    private IReadOnlySet<Guid> OpenTenantIds()
    {
        using var scope = _scopes.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IPlatformManagementGate>().OpenTenantIds;
    }
}
