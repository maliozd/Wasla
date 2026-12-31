using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Sync;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

public static class YemeksepetiDirectRegistration
{
    /// <summary>
    /// The Yemeksepeti Direct-flow receiver for Wasla.Api (WAS-306): its options, validated at startup (an enabled
    /// receiver with an incomplete configuration stops the host), and the receiver, which routes each order by the
    /// restaurant setups in CentralDb (WAS-328) and stores it through <see cref="OrderSyncService"/>. Needs
    /// <c>AddWaslaInfrastructure</c>.
    /// </summary>
    public static IServiceCollection AddYemeksepetiDirect(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<YemeksepetiDirectOptions>()
            .Bind(configuration.GetSection(YemeksepetiDirectOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<YemeksepetiDirectOptions>, YemeksepetiDirectOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<OrderSyncService>();
        services.TryAddScoped<YemeksepetiRestaurantLinkStore>();
        services.TryAddScoped<YemeksepetiDirectReceiver>();
        services.TryAddSingleton<YemeksepetiDispatchAutomation>();
        services.TryAddSingleton<YemeksepetiOrderFailureRecorder>();
        return services;
    }

    private sealed class YemeksepetiDirectOptionsValidator : IValidateOptions<YemeksepetiDirectOptions>
    {
        public ValidateOptionsResult Validate(string? name, YemeksepetiDirectOptions options)
        {
            var failures = options.Validate();
            return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
        }
    }
}
