using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

/// <summary>
/// The platforms a filter of Orders or Reports offers. The restaurant's own channel is one of them only for a business that
/// has the right (WAS-412), or while it is the chosen one; no other panel page names the channel without the right.
/// </summary>
public static class PlatformFilterOptions
{
    public static async Task<IReadOnlyList<FoodPlatform>> ListAsync(HttpContext context, FoodPlatform? chosen) =>
        chosen == FoodPlatform.OwnChannel || await HasOwnChannelAsync(context).ConfigureAwait(false)
            ? Enum.GetValues<FoodPlatform>()
            : FoodPlatforms.WithProvider;

    /// <summary>The right is in CentralDb. When it cannot be read, the filter has one entry less and the page still opens.</summary>
    private static async Task<bool> HasOwnChannelAsync(HttpContext context)
    {
        var services = context.RequestServices;
        if (services.GetService<IOwnChannelGate>() is not { } gate
            || services.GetService<ICurrentTenantService>()?.CurrentTenant is not { } tenant)
        {
            return false;
        }

        try
        {
            return await gate.IsOpenAsync(tenant.Id, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PlatformFilterOptions)).LogWarning(
                "The own channel right could not be read for a platform filter ({ExceptionType}). TenantId={TenantId}", ex.GetType().Name, tenant.Id);
            return false;
        }
    }
}
