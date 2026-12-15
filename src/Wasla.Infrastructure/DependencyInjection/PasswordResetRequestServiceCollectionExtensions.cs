using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.DependencyInjection;

public static class PasswordResetRequestServiceCollectionExtensions
{
    /// <summary>
    /// The tenant forgot-password queue and its background sender (WAS-99, Wasla.Web only): the page queues a request
    /// and answers; <see cref="TenantPasswordResetEmailService"/> looks the account up, writes the token and sends the
    /// email. Needs <see cref="ITenantPasswordResetService"/> (<c>AddWaslaInfrastructure</c>).
    /// </summary>
    public static IServiceCollection AddWaslaPasswordResetRequests(this IServiceCollection services)
    {
        services.TryAddSingleton<TenantPasswordResetRequestQueue>();
        services.TryAddSingleton<ITenantPasswordResetRequestQueue>(sp => sp.GetRequiredService<TenantPasswordResetRequestQueue>());
        services.AddHostedService<TenantPasswordResetEmailService>();
        return services;
    }
}
