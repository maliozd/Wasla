using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Infrastructure.Refunds;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.DependencyInjection;

public static class OrderRefundServiceCollectionExtensions
{
    /// <summary>
    /// What the screens get about refund requests and the answers people give there (WAS-379). Answers are off, like the
    /// reading, unless <c>OrderRefunds:Enabled</c> is true for Wasla.Web.
    /// </summary>
    internal static IServiceCollection AddOrderRefunds(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OrderRefundOptions>(configuration.GetSection(OrderRefundOptions.SectionName));
        services.AddScoped<OrderRefundRecorder>();
        services.AddScoped<IOrderRefundReader, OrderRefundReader>();
        services.AddScoped<IOrderRefundAnswerService, OrderRefundAnswerService>();
        return services;
    }

    /// <summary>
    /// Reading the platforms' refund requests (Wasla.Worker only, WAS-379), off unless <c>OrderRefunds:Enabled</c> is true.
    /// Needs what <c>AddWaslaInfrastructure</c> registers: CentralDb, the tenant database factory, the refund clients, the
    /// secret manager and a <see cref="TimeProvider"/>.
    /// </summary>
    public static IServiceCollection AddOrderRefundWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<OrderRefundRound>();
        services.AddHostedService<OrderRefundWorker>();
        return services;
    }
}
