using Microsoft.AspNetCore.Mvc.Filters;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Models.Plans;
using Wasla.Web.Plans;

namespace Wasla.Web.Security;

/// <summary>
/// The server-side package check of the report pages, their files and the report emails' settings: the business's package must
/// include reports (<see cref="IPackageGate"/>), read again on every request. Otherwise <see cref="PackageAnswer"/>.
/// </summary>
/// <remarks>
/// A resource filter: it runs after authorization and the antiforgery check, and before model binding and the action. A
/// request without a tenant goes on to the action, which answers it as not found.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class ReportsPackageRequiredAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        if (services.GetRequiredService<ICurrentTenantService>().CurrentTenant is { } tenant
            && !await services.GetRequiredService<IPackageGate>()
                .IncludesAsync(tenant.Id, PackageFeature.Reports, context.HttpContext.RequestAborted))
        {
            context.Result = await PackageAnswer.NotIncludedAsync(context, PackagePage.Reports);
            return;
        }

        await next();
    }
}
