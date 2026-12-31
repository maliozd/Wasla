using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Refunds;

/// <summary>Configuration section <c>OrderRefunds</c> of Wasla.Worker and Wasla.Web (WAS-379).</summary>
public sealed class OrderRefundOptions
{
    public const string SectionName = "OrderRefunds";

    /// <summary>
    /// Whether Wasla.Worker reads refund requests from the platforms and Wasla.Web answers them. False unless it is set: no
    /// real account has been called yet, so the first call is made when someone looks at its answer. While it is false nothing
    /// is asked or answered.
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>
/// Reads the refund requests of every active Orders tenant (Wasla.Worker only, WAS-379). A hosted service of its own: it
/// never takes the order synchronization's time, and nothing it meets touches an order, a connection's sync state or
/// another tenant. It only reads from the platform; a person answers in Wasla.Web (<see cref="OrderRefundAnswerService"/>).
/// </summary>
public sealed class OrderRefundWorker(
    IServiceScopeFactory scopes,
    IOptions<OrderRefundOptions> options,
    TimeProvider time,
    ILogger<OrderRefundWorker> logger) : BackgroundService
{
    /// <summary>The platform sends no notice about refund requests, so Wasla asks. The restaurant has four hours.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    internal const int ParallelTenants = 2;

    private readonly OrderRefundSchedule _schedule = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();

        if (!options.Value.Enabled)
        {
            logger.LogInformation(
                "Refund requests are not read ({Setting} is off).",
                $"{OrderRefundOptions.SectionName}:{nameof(OrderRefundOptions.Enabled)}");
            return;
        }

        logger.LogInformation("Refund requests are read. IntervalMinutes={IntervalMinutes}", Interval.TotalMinutes);
        try
        {
            while (true)
            {
                await RunRoundAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown, also when it surfaces as a database or provider error.
        }
    }

    internal async Task RunRoundAsync(CancellationToken ct)
    {
        List<Guid> tenants;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            tenants = await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Tenants.AsNoTracking()
                .ActiveOrdersTenants()
                .OrderBy(tenant => tenant.Id)
                .Select(tenant => tenant.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Refund requests: the tenants could not be read; the next round tries again. ExceptionType={ExceptionType}", ex.GetType().Name);
            return;
        }

        await Parallel.ForEachAsync(
                tenants,
                new ParallelOptions { MaxDegreeOfParallelism = ParallelTenants, CancellationToken = ct },
                async (tenantId, token) => await RunTenantAsync(tenantId, token).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    private async Task RunTenantAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            // Again, right before the tenant's database is opened: a round over many tenants takes a while.
            var isOrders = await services.GetRequiredService<CentralDbContext>().Tenants.AsNoTracking()
                .ActiveOrdersTenants()
                .AnyAsync(tenant => tenant.Id == tenantId, ct)
                .ConfigureAwait(false);
            if (isOrders)
                await services.GetRequiredService<OrderRefundRound>().RunAsync(tenantId, _schedule, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Refund requests of one tenant could not be handled; the others go on and the next round tries again. TenantId={TenantId} ExceptionType={ExceptionType}",
                tenantId,
                ex.GetType().Name);
        }
    }
}
