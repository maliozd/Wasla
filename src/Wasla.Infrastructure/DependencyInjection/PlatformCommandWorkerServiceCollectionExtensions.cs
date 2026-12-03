using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.PlatformManagement;

namespace Wasla.Infrastructure.DependencyInjection;

public static class PlatformCommandWorkerServiceCollectionExtensions
{
    /// <summary>
    /// The platform command worker (Wasla.Worker only, WAS-272): a hosted service of its own that resolves Unknown
    /// commands within their window, takes over commands of stopped requests and observes branches. Needs what
    /// <c>AddWaslaInfrastructure</c> registers: the rollout gate, the takeover, the observation recorder, the store and
    /// menu clients, the tenant database factory, the secret manager and a <see cref="TimeProvider"/>.
    /// </summary>
    public static IServiceCollection AddPlatformCommandWorker(this IServiceCollection services)
    {
        services.AddScoped<PlatformTargetReader>();
        services.AddScoped<PlatformCommandVerifier>();
        services.AddScoped<PlatformCommandRound>();
        services.AddHostedService<PlatformCommandWorker>();
        return services;
    }
}
