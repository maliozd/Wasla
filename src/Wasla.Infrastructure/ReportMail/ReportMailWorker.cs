using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.ReportMail;

/// <summary>
/// Sends the report emails (WAS-215). Hosted by Wasla.Web, which writes their files; every minute it runs
/// <see cref="ReportMailRun"/> for each active Orders tenant, one after the other. One tenant's failure never stops the
/// next. Does nothing while <c>Email:Provider</c> is not <c>Smtp</c>, so no email is taken for sent that only a log saw.
/// </summary>
public sealed class ReportMailWorker(
    IServiceScopeFactory scopes,
    IOptions<EmailOptions> email,
    TimeProvider time,
    ILogger<ReportMailWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ReportMailSettingsService.CanSend(email.Value))
        {
            logger.LogInformation("Report emails are not sent: Email:Provider is not Smtp.");
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        List<ReportMailTenant> tenants;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            tenants = await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Tenants.AsNoTracking()
                .ActiveOrdersTenants()
                .OrderBy(t => t.Id)
                .Select(t => new ReportMailTenant(t.Id, t.Name, t.PrimaryDomain))
                .ToListAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Report emails: the tenants could not be read; the next pass tries again. ExceptionType={ExceptionType}", ex.GetType().Name);
            return;
        }

        foreach (var tenant in tenants)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ReportMailRun>().RunAsync(tenant, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Report emails of one tenant could not be handled; the next pass tries again. TenantId={TenantId} ExceptionType={ExceptionType}", tenant.Id, ex.GetType().Name);
            }
        }
    }
}
