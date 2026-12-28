using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Orders;
using Wasla.Application.Time;

namespace Wasla.Infrastructure.CustomerData;

/// <summary>Configuration section <c>OrderCustomerDataRemoval</c> of Wasla.Worker (WAS-369).</summary>
public sealed class OrderCustomerDataOptions
{
    public const string SectionName = "OrderCustomerDataRemoval";

    /// <summary>
    /// Whether the nightly removal runs. False unless it is set: the removal is final, so it starts only after a backup, a
    /// count and the owner's yes (docs/operations/linux-vds-runbook.md).
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>
/// Removes due customer data every night (Wasla.Worker only, WAS-369): a hosted service of its own, so it never takes the
/// order synchronization's time. While <see cref="OrderCustomerDataOptions.Enabled"/> is false it reads and changes
/// nothing. A start of the Worker removes nothing either; it waits for the next <see cref="RunHour"/>.
/// </summary>
public sealed class OrderCustomerDataWorker(
    IServiceScopeFactory scopes,
    IOptions<OrderCustomerDataOptions> options,
    TimeProvider time,
    ILogger<OrderCustomerDataWorker> logger) : BackgroundService
{
    /// <summary>Turkey time: after the nightly backup, and the quietest hour of a restaurant's day.</summary>
    internal const int RunHour = 5;

    /// <summary>A long backlog is worked off over several nights rather than into the restaurants' day.</summary>
    internal static readonly TimeSpan RunBudget = TimeSpan.FromHours(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();

        if (!options.Value.Enabled)
        {
            logger.LogInformation(
                "Order customer data removal is off ({Setting}); nothing is removed.",
                $"{OrderCustomerDataOptions.SectionName}:{nameof(OrderCustomerDataOptions.Enabled)}");
            return;
        }

        try
        {
            while (true)
            {
                var nowUtc = time.GetUtcNow().UtcDateTime;
                var nextRunUtc = NextRunUtc(nowUtc);
                logger.LogInformation(
                    "Order customer data removal is on. PeriodDays={PeriodDays} NextRunUtc={NextRunUtc}",
                    OrderCustomerDataRetention.PeriodDays,
                    nextRunUtc);
                await Task.Delay(nextRunUtc - nowUtc, time, stoppingToken).ConfigureAwait(false);
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown, also when it surfaces as a database error: whole orders are done, the rest stay due.
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var results = await scope.ServiceProvider.GetRequiredService<OrderCustomerDataRun>()
                .RemoveAsync(RunBudget, ct)
                .ConfigureAwait(false);
            var problems = results.Count(r => r.Problem is not null);
            logger.Log(
                problems == 0 ? LogLevel.Information : LogLevel.Warning,
                "Order customer data removal finished. Tenants={Tenants} Orders={Orders} Receipts={Receipts} Notices={Notices} TenantsWithProblems={TenantsWithProblems}",
                results.Count,
                results.Sum(r => r.Result?.Orders ?? 0),
                results.Sum(r => r.Result?.Receipts ?? 0),
                results.Sum(r => r.Result?.Notices ?? 0),
                problems);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(
                "Order customer data removal failed; the next night tries again. ExceptionType={ExceptionType} SqlErrorNumber={SqlErrorNumber}",
                ex.GetType().Name,
                OrderCustomerDataRemover.SqlErrorNumber(ex));
        }
    }

    /// <summary>The first <see cref="RunHour"/> in Turkey after <paramref name="nowUtc"/>.</summary>
    internal static DateTime NextRunUtc(DateTime nowUtc)
    {
        var zone = TimeZoneHelper.ResolveTurkeyTimeZone();
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
        var runLocal = local.Date.AddHours(RunHour);
        if (runLocal <= local)
            runLocal = runLocal.AddDays(1);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(runLocal, DateTimeKind.Unspecified), zone);
    }
}
