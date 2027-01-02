using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Options;

namespace Wasla.Api.Couriers;

public static class CourierAppRegistration
{
    /// <summary>Binds <see cref="CourierAppOptions"/> and validates them when the host starts.</summary>
    public static IServiceCollection AddWaslaCourierApp(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CourierAppOptions>().Bind(configuration.GetSection(CourierAppOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<CourierAppOptions>, CourierAppOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
