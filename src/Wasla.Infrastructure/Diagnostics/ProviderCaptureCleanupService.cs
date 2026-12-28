using Microsoft.Extensions.Hosting;
using Wasla.Integrations.Diagnostics;

namespace Wasla.Infrastructure.Diagnostics;

/// <summary>
/// Deletes the provider capture's expired days at start and then every hour, so a host that writes nothing for a while
/// still keeps no file past the retention (<see cref="ProviderExchangeCaptureOptions.RetentionDays"/>). Writing also
/// deletes them at most hourly. Does nothing while the capture is off.
/// </summary>
public sealed class ProviderCaptureCleanupService(ProviderCaptureFileWriter writer, TimeProvider time) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!writer.IsActive)
            return;

        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            writer.DeleteExpired();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
