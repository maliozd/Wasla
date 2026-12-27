using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.CustomerData;

namespace Wasla.Infrastructure.DependencyInjection;

public static class OrderCustomerDataServiceCollectionExtensions
{
    /// <summary>
    /// Counting and removing due order customer data (WAS-369). Needs CentralDb, the tenant database factory and a
    /// <see cref="TimeProvider"/>. Nothing runs by itself: the CLI counts, and only
    /// <see cref="AddOrderCustomerDataWorker"/> removes.
    /// </summary>
    public static IServiceCollection AddOrderCustomerDataRun(this IServiceCollection services) =>
        services.AddScoped<OrderCustomerDataRun>();

    /// <summary>The nightly removal (Wasla.Worker only), off unless <c>OrderCustomerDataRemoval:Enabled</c> is true.</summary>
    public static IServiceCollection AddOrderCustomerDataWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OrderCustomerDataOptions>(configuration.GetSection(OrderCustomerDataOptions.SectionName));
        return services.AddOrderCustomerDataRun().AddHostedService<OrderCustomerDataWorker>();
    }
}
