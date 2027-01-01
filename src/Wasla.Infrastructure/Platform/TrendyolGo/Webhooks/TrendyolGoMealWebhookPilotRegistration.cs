using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

public static class TrendyolGoMealWebhookPilotRegistration
{
    /// <summary>
    /// Binds and validates the test shop's stage API routing once, at startup: a provider API override that is not exactly
    /// the stage API for one identified connection stops the host. Every host that calls Trendyol GO registers it (through
    /// <c>AddWaslaInfrastructure</c>), so the connection is routed the same way in Web, Api and Worker. The Trendyol GO client
    /// gets that routing as its <see cref="ITrendyolGoApiRouter"/> (<see cref="TrendyolGoMealWebhookPilotApiRouter"/>), in
    /// place of the provider library's default, whether this runs before or after <c>AddWaslaIntegrations</c>.
    /// </summary>
    internal static IServiceCollection AddTrendyolGoMealWebhookPilotOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TrendyolGoMealWebhookPilotOptions>()
            .Bind(configuration.GetSection(TrendyolGoMealWebhookPilotOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<TrendyolGoMealWebhookPilotOptions>, TrendyolGoMealWebhookPilotOptionsValidator>();
        services.Replace(ServiceDescriptor.Singleton<ITrendyolGoApiRouter, TrendyolGoMealWebhookPilotApiRouter>());
        return services;
    }
}
