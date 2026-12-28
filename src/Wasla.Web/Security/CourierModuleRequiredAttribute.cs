using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Web.Security;

/// <summary>
/// The server-side module check of every courier entry point (WAS-381): the request's tenant must have an open courier
/// package and be served by Wasla Orders (<see cref="ICourierModuleGate"/>), read again on every request. Otherwise the
/// answer is 404, as for a page that does not exist.
/// </summary>
/// <remarks>
/// A resource filter: it runs after authorization and the antiforgery check, and before model binding and the action. An
/// entry point also carries its policy, and a write <c>[ValidateAntiForgeryToken]</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class CourierModuleRequiredAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var tenant = services.GetRequiredService<ICurrentTenantService>().CurrentTenant;
        if (tenant is null
            || !await services.GetRequiredService<ICourierModuleGate>().IsOpenAsync(tenant.Id, context.HttpContext.RequestAborted))
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next();
    }
}
