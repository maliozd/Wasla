using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.Refunds;

namespace Wasla.Infrastructure.DependencyInjection;

public static class OrderRefundServiceCollectionExtensions
{
    /// <summary>
    /// Reading the platforms' refund requests (Wasla.Worker only, WAS-379), off unless <c>OrderRefunds:Enabled</c> is true.
    /// Needs what <c>AddWaslaInfrastructure</c> registers: CentralDb, the tenant database factory, the refund clients, the
    /// secret manager and a <see cref="TimeProvider"/>.
    /// </summary>
    public static IServiceCollection AddOrderRefundWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OrderRefundOptions>(configuration.GetSection(OrderRefundOptions.SectionName));
        services.AddScoped<OrderRefundRecorder>();
        services.AddScoped<OrderRefundRound>();
        services.AddHostedService<OrderRefundWorker>();
        return services;
    }
}
