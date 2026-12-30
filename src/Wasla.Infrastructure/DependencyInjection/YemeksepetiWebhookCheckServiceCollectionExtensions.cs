using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

namespace Wasla.Infrastructure.DependencyInjection;

public static class YemeksepetiWebhookCheckServiceCollectionExtensions
{
    /// <summary>
    /// Checks Wasla's own public Yemeksepeti webhook address about once a minute (WAS-344, Wasla.Web only), at
    /// <c>YemeksepetiDirect:PublicBaseUrl</c>. Does nothing in Mock mode or without that setting. Needs
    /// <c>AddWaslaInfrastructure</c>, which registers the shared result the Live Screen reads.
    /// </summary>
    public static IServiceCollection AddYemeksepetiWebhookCheck(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<YemeksepetiWebhookCheckOptions>()
            .Bind(configuration.GetSection(YemeksepetiDirectOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<YemeksepetiWebhookCheckOptions>, OptionsValidator>());

        services.AddHttpClient(
                YemeksepetiWebhookMonitor.HttpClientName,
                client =>
                {
                    client.Timeout = YemeksepetiOrderIntakeRules.CheckTimeout;
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Wasla-Webhook-Check");
                })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                // Every check opens its own connection, so DNS and the certificate are checked too.
                PooledConnectionLifetime = TimeSpan.Zero
            })
            // One line per request would fill the log; the monitor logs when the address stops working and works again.
            .RemoveAllLoggers();
        services.AddHostedService<YemeksepetiWebhookMonitor>();
        return services;
    }

    private sealed class OptionsValidator : IValidateOptions<YemeksepetiWebhookCheckOptions>
    {
        public ValidateOptionsResult Validate(string? name, YemeksepetiWebhookCheckOptions options)
        {
            var failures = options.Validate();
            return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
        }
    }
}
