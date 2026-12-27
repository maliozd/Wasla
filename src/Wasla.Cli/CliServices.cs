using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Signup;
using Wasla.Application.Abstractions.Security;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Plans;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Services;

namespace Wasla.Cli;

/// <summary>
/// The services the CLI commands use once CentralDb is known to be configured, and the configuration sections they
/// bind. The tenant SQL Server is not bound here: provisioning reads <c>TenantDb:ServerInstance</c> when it runs.
/// </summary>
internal static class CliServices
{
    public static IServiceCollection AddWaslaCliServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<CentralDbContext>(options =>
            options.UseSqlServer(configuration.GetConnectionString("CentralDb")));

        services.AddSingleton<ISecretManager, AesSecretManager>();
        services.Configure<TenantOnboardingOptions>(configuration.GetSection(TenantOnboardingOptions.SectionName));
        services.AddScoped<ITenantDatabaseProvisioningOperations, SqlServerTenantDatabaseProvisioningOperations>();
        services.AddScoped<IPendingRegistrationProvisioningService, PendingRegistrationProvisioningService>();
        services.AddWaslaEmail(configuration);
        services.AddWaslaPilotApplicationRetention();
        // Free pilot invitations (create-pilot-invitation, renew-pilot-invitation): the plan catalog and the address
        // reference data they validate against.
        services.TryAddSingleton<IWaslaPlanCatalog, WaslaPlanCatalog>();
        services.TryAddScoped<ISignupReferenceDataService, SignupReferenceDataService>();
        services.AddWaslaPilotInvitations();
        // adopt-yemeksepeti-connection (WAS-328): a tenant's database through CentralDb, and the move itself.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITenantDbContextFactory, TenantDbContextFactory>();
        services.TryAddScoped<YemeksepetiConnectionAdoption>();
        // count-order-customer-data (WAS-369): only counts; the removal itself runs in Wasla.Worker alone.
        services.AddOrderCustomerDataRun();
        return services;
    }
}
