using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Demos;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Integrations.Platform;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Worker.Console;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Worker.Jobs;

public sealed class OrderSyncWorker : BackgroundService
{
    private const int CycleIntervalSeconds = OrderSyncSchedule.WorkerCycleSeconds;
    private const int CatastrophicFailureBackoffSeconds = 30;
    private const int MaxParallelTenants = 5;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OrderSyncWorker> _logger;
    private readonly IConfiguration _config;
    private readonly IHostEnvironment _env;
    private readonly GuidedDemoSchedule _demoSchedule;
    private readonly OrderSyncCycleRunner _cycleRunner;

    public OrderSyncWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<OrderSyncWorker> logger,
        IConfiguration config,
        IHostEnvironment env,
        GuidedDemoSchedule demoSchedule,
        TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _config = config;
        _env = env;
        _demoSchedule = demoSchedule;
        _cycleRunner = new OrderSyncCycleRunner(time, MaxParallelTenants);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var providerMode = ProviderModeResolver.Resolve(_config);

        _logger.LogInformation(
            "Platform provider mode: {ProviderMode}. ConfigKey=Platforms:ProviderMode. Environment={EnvironmentName}",
            providerMode.ModeLabel,
            _env.EnvironmentName);

        if (providerMode.IsMock)
        {
            _logger.LogInformation(
                "Mock provider clients active for Yemeksepeti and TrendyolYemek. Real platform APIs will not be called.");
        }
        else
        {
            _logger.LogWarning(
                "Real provider mode active. TrendyolYemek uses Trendyol GO HTTP client; Yemeksepeti uses the Delivery Hero POS middleware client, and its orders arrive at the plugin endpoints, not through this sync.");
        }

        if (_env.IsDevelopment())
        {
            WorkerConsole.WriteStartupBanner(providerMode.ModeLabel, _env.EnvironmentName, CycleIntervalSeconds);
        }
        else
        {
            _logger.LogInformation("OrderSyncWorker started");
        }

        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("OrderSyncWorker stopped");
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("Worker stopping");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync cycle failed catastrophically, will retry in {BackoffSeconds}s", CatastrophicFailureBackoffSeconds);
                if (_env.IsDevelopment())
                    WorkerConsole.WriteError($"Cycle failed — retrying in {CatastrophicFailureBackoffSeconds}s");

                if (!await SafeDelayAsync(TimeSpan.FromSeconds(CatastrophicFailureBackoffSeconds), stoppingToken))
                    break;
            }
        }
    }

    private async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        var swCycle = Stopwatch.StartNew();
        var cycleStartUtc = DateTime.UtcNow;

        var tenants = await LoadActiveTenantsAsync(stoppingToken);

        if (_env.IsDevelopment())
        {
            WorkerConsole.WriteCycleStarted(cycleStartUtc, tenants.Count, CycleIntervalSeconds);
        }
        else
        {
            _logger.LogDebug(
                "Order sync cycle started. StartedAtUtc={StartedAtUtc}, IntervalSeconds={IntervalSeconds}, ActiveTenants={TenantCount}",
                cycleStartUtc,
                CycleIntervalSeconds,
                tenants.Count);
        }

        // Phase 1: every tenant's current window. Phase 2: bounded, round-robin history recovery.
        var byId = tenants.ToDictionary(c => c.Id);
        var cycle = await _cycleRunner.RunAsync(
            tenants.Select(c => c.Id).ToList(),
            (tenantId, ct) => SyncSingleTenantAsync(byId[tenantId], ct),
            (tenantId, ct) => BackfillSingleTenantAsync(byId[tenantId], ct),
            stoppingToken);

        swCycle.Stop();

        LogCycleTotals(swCycle.ElapsedMilliseconds, tenants.Count, cycle.Current.Concat(cycle.Backfill).ToList());

        var remaining = TimeSpan.FromSeconds(CycleIntervalSeconds) - swCycle.Elapsed;
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, stoppingToken);
    }

    private async Task<List<ActiveTenant>> LoadActiveTenantsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();

        // WAS-235: only tenants assigned to Wasla Orders. The sync checks the assignment again before each tenant and
        // connection pass, so a change during the cycle takes effect at the next boundary.
        return await central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .Select(c => new ActiveTenant(c.Id, c.Slug, c.Name))
            .ToListAsync(ct);
    }

    private async Task<OrderSyncTenantResult?> SyncSingleTenantAsync(ActiveTenant tenant, CancellationToken ct)
    {
        OrderSyncTenantResult? result = null;
        using var activity = new Activity("Wasla.OrderSync");
        activity.SetTag("tenant.id", tenant.Id.ToString("D"));
        activity.Start();
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["TraceId"] = activity.TraceId.ToString(),
            ["TenantId"] = tenant.Id.ToString("D")
        });

        using var scope = _scopeFactory.CreateScope();
        var syncer = scope.ServiceProvider.GetRequiredService<IOrderSyncService>();

        try
        {
            _logger.LogDebug(
                "Starting sync for tenant {TenantId} ({TenantSlug}). TenantName={TenantName}",
                tenant.Id,
                tenant.Slug,
                tenant.Name);

            var r = await syncer.SyncTenantWithResultAsync(tenant.Id, ct);
            result = r;

            if (_env.IsDevelopment())
                WorkerConsole.WriteTenantResult(tenant.Name, r.WasSyncDisabled, r.Connections);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One tenant's failure must not stop the others in the same cycle.
            _logger.LogError(
                ex,
                "Sync failed for tenant {TenantId} ({TenantSlug}). TenantName={TenantName}",
                tenant.Id,
                tenant.Slug,
                tenant.Name);

            if (_env.IsDevelopment())
                WorkerConsole.WriteError($"Sync failed for {tenant.Name} ({tenant.Slug})");
        }

        await DeliverGuidedDemosAsync(scope, tenant, ct);
        return result;
    }

    /// <summary>One history-recovery turn for a tenant whose current pass reported a backlog.</summary>
    private async Task<OrderSyncTenantResult?> BackfillSingleTenantAsync(ActiveTenant tenant, CancellationToken ct)
    {
        using var activity = new Activity("Wasla.OrderSync.Backfill");
        activity.SetTag("tenant.id", tenant.Id.ToString("D"));
        activity.Start();
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["TraceId"] = activity.TraceId.ToString(),
            ["TenantId"] = tenant.Id.ToString("D")
        });

        using var scope = _scopeFactory.CreateScope();
        var syncer = scope.ServiceProvider.GetRequiredService<IOrderSyncService>();

        try
        {
            return await syncer.BackfillTenantAsync(tenant.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One tenant's failure must not stop the others in the same cycle.
            _logger.LogError(
                ex,
                "Order history recovery failed for tenant {TenantId} ({TenantSlug}). TenantName={TenantName}",
                tenant.Id,
                tenant.Slug,
                tenant.Name);
            return null;
        }
    }

    /// <summary>
    /// Plays the platform courier for guided demos in this cycle. Runs even when the tenant's
    /// sync is disabled or has no connection yet (onboarding tenants), and only touches demo sessions.
    /// It also hands the tenant's next demo deadline to <see cref="GuidedDemoScheduler"/>, which moves the practice
    /// order on time between cycles (and this first cycle catches up overdue stages after a restart). The cycle's own
    /// timing does not change.
    /// </summary>
    private async Task DeliverGuidedDemosAsync(IServiceScope scope, ActiveTenant tenant, CancellationToken ct)
    {
        try
        {
            var simulator = scope.ServiceProvider.GetRequiredService<IGuidedDemoDeliverySimulator>();
            var result = await simulator.AdvanceDueAndPlanAsync(tenant.Id, ct);
            _demoSchedule.Plan(tenant.Id, result.NextCheckAtUtc);
            if (result.Advanced > 0)
                _logger.LogDebug("Guided demo courier simulated for {TenantSlug}. Advanced={Advanced}", tenant.Slug, result.Advanced);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A training convenience must never disturb order synchronization.
            _logger.LogWarning(
                "Guided demo delivery simulation failed for {TenantSlug}: {ExceptionType}",
                tenant.Slug,
                ex.GetType().Name);
        }
    }

    private void LogCycleTotals(
        long elapsedMs,
        int tenantCount,
        IEnumerable<OrderSyncTenantResult> results)
    {
        var totals = new OrderSyncCycleTotals(
            TenantCount: tenantCount,
            ConnectionCount: results.Sum(r => r.ConnectionCount),
            FetchedCount: results.Sum(r => r.FetchedCount),
            InsertedCount: results.Sum(r => r.InsertedCount),
            UpdatedCount: results.Sum(r => r.UpdatedCount),
            SkippedCount: results.Sum(r => r.SkippedCount),
            UnchangedCount: results.Sum(r => r.UnchangedCount),
            FailedConnections: results.Sum(r => r.FailedConnections));

        if (_env.IsDevelopment())
        {
            WorkerConsole.WriteCycleCompleted(
                totals.TenantCount,
                totals.ConnectionCount,
                totals.FetchedCount,
                totals.InsertedCount,
                totals.UpdatedCount,
                totals.UnchangedCount,
                totals.FailedConnections,
                elapsedMs);
        }
        else
        {
            var level = totals.FailedConnections > 0 ? LogLevel.Warning : LogLevel.Debug;
            _logger.Log(
                level,
                "Order sync cycle completed in {ElapsedMs} ms. Tenants={TenantCount}, Connections={ConnectionCount}, Fetched={FetchedCount}, Inserted={InsertedCount}, Updated={UpdatedCount}, Skipped={SkippedCount}, Unchanged={UnchangedCount}, FailedConnections={FailedConnectionCount}",
                elapsedMs,
                totals.TenantCount,
                totals.ConnectionCount,
                totals.FetchedCount,
                totals.InsertedCount,
                totals.UpdatedCount,
                totals.SkippedCount,
                totals.UnchangedCount,
                totals.FailedConnections);
        }
    }

    private static async Task<bool> SafeDelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record ActiveTenant(Guid Id, string Slug, string Name);
}
