using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

public static class TrendyolGoMealWebhookRegistration
{
    /// <summary>
    /// The Trendyol GO Meal webhook receiver for Wasla.Api (WAS-175), with its options validated at startup. Off unless
    /// <c>TrendyolGoMealWebhook:Enabled</c> is true. Needs <c>AddWaslaInfrastructure</c>.
    /// </summary>
    public static IServiceCollection AddTrendyolGoMealWebhook(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddTrendyolGoMealWebhookOptions(configuration);
        services.TryAddSingleton<TrendyolGoMealWebhookTally>();
        services.TryAddScoped<TrendyolGoMealWebhookReceiver>();
        return services;
    }

    /// <summary>Wasla.Worker's part: keeping the routes the receiver reads. Off with the same setting.</summary>
    public static IServiceCollection AddTrendyolGoMealWebhookWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddTrendyolGoMealWebhookOptions(configuration);
        services.TryAddScoped<TrendyolGoWebhookRoutePublisher>();
        services.AddHostedService<TrendyolGoWebhookRouteWorker>();
        return services;
    }

    private static void AddTrendyolGoMealWebhookOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TrendyolGoMealWebhookOptions>()
            .Bind(configuration.GetSection(TrendyolGoMealWebhookOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TrendyolGoMealWebhookOptions>, TrendyolGoMealWebhookOptionsValidator>());
    }
}
