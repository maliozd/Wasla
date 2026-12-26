using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// The outcome of this process's checks of the public Yemeksepeti webhook address (WAS-344), shared by every tenant. Kept
/// in memory: Wasla.Web both checks and shows it, so it depends on neither the Worker nor a database, and a restarted Web
/// has a fresh result within seconds.
/// </summary>
public sealed class YemeksepetiWebhookCheckState
{
    private volatile YemeksepetiWebhookCheck? _latest;

    /// <summary>Null until the first check has finished, and always when no check runs.</summary>
    public YemeksepetiWebhookCheck? Latest => _latest;

    /// <summary>Records one finished check. Called by one writer at a time.</summary>
    public YemeksepetiWebhookCheck Record(bool answered, DateTime atUtc)
    {
        var previous = _latest;
        var next = answered
            ? new YemeksepetiWebhookCheck(atUtc, 0)
            : new YemeksepetiWebhookCheck(previous?.LastSuccessUtc, (previous?.ConsecutiveFailures ?? 0) + 1);
        _latest = next;
        return next;
    }
}

/// <summary>
/// Knocks on Wasla's own public Yemeksepeti webhook address about once a minute (WAS-344, Wasla.Web only), the way
/// Yemeksepeti reaches it: DNS, TLS, the public proxy, then Wasla.Api. Only 204 from
/// <see cref="YemeksepetiWebhookRoutes.ReadyPath"/> counts; the proxy itself never answers that. The request carries no
/// secret and no tenant, follows no redirect and calls no provider.
/// <para>
/// Nothing is requested in Mock mode or without a configured public address. It cannot see an outage of the whole server,
/// nor one between Yemeksepeti and the server: it runs on the server itself.
/// </para>
/// </summary>
public sealed class YemeksepetiWebhookMonitor(
    IHttpClientFactory clients,
    YemeksepetiWebhookCheckState state,
    IOptions<YemeksepetiWebhookCheckOptions> options,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<YemeksepetiWebhookMonitor> logger) : BackgroundService
{
    internal const string HttpClientName = "yemeksepeti-webhook-check";

    /// <summary>
    /// After a start the next check comes sooner until the first good answer, for the first <see cref="StartupChecks"/>
    /// checks: after a release Wasla.Web may be up a few seconds before Wasla.Api.
    /// </summary>
    internal static readonly TimeSpan StartupInterval = TimeSpan.FromSeconds(10);

    internal const int StartupChecks = 12;

    /// <summary>How long to wait after <paramref name="check"/> before the next one.</summary>
    internal static TimeSpan DelayAfter(YemeksepetiWebhookCheck check) =>
        check.LastSuccessUtc is null && check.ConsecutiveFailures < StartupChecks
            ? StartupInterval
            : YemeksepetiOrderIntakeRules.CheckInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ProviderModeResolver.Resolve(configuration).IsMock)
            return;

        if (!options.Value.TryGetCheckAddress(out var address))
        {
            logger.LogWarning(
                "The public Yemeksepeti webhook address is not checked: {Setting} is not set. The Live Screen shows a connection issue for every Yemeksepeti connection.",
                $"{YemeksepetiDirectOptions.SectionName}:{nameof(YemeksepetiWebhookCheckOptions.PublicBaseUrl)}");
            return;
        }

        try
        {
            while (true)
            {
                var check = await CheckAsync(address, stoppingToken).ConfigureAwait(false);
                await Task.Delay(DelayAfter(check), time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One check. Logs only when the address stops working and when it works again.</summary>
    internal async Task<YemeksepetiWebhookCheck> CheckAsync(Uri address, CancellationToken stoppingToken)
    {
        var failure = await RequestAsync(address, stoppingToken).ConfigureAwait(false);
        var failuresBefore = state.Latest?.ConsecutiveFailures ?? 0;
        var check = state.Record(failure is null, time.GetUtcNow().UtcDateTime);

        if (check.ConsecutiveFailures == YemeksepetiOrderIntakeRules.FailuresBeforeIssue)
        {
            logger.LogError(
                "Wasla's public Yemeksepeti webhook address does not answer as expected, so Yemeksepeti orders may not arrive; the Live Screen shows a connection issue. Address={Address} Failure={Failure}",
                address,
                failure);
        }
        else if (failure is null && failuresBefore >= YemeksepetiOrderIntakeRules.FailuresBeforeIssue)
        {
            logger.LogInformation(
                "Wasla's public Yemeksepeti webhook address answers again. Address={Address} FailedChecks={FailedChecks}",
                address,
                failuresBefore);
        }

        return check;
    }

    /// <summary>Null when the address answered as expected, otherwise a short reason without any response content.</summary>
    private async Task<string?> RequestAsync(Uri address, CancellationToken stoppingToken)
    {
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client
                .GetAsync(address, HttpCompletionOption.ResponseHeadersRead, stoppingToken)
                .ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.NoContent ? null : $"status {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            return "timeout";
        }
        catch (HttpRequestException ex)
        {
            return ex.HttpRequestError.ToString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.GetType().Name;
        }
    }
}
