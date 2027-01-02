using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Models.Plans;
using Wasla.Web.Plans;

namespace Wasla.Web.Security;

/// <summary>
/// The server-side tenant check of every platform branch and menu management entry point (WAS-268): the request's
/// tenant must be active and assigned to Wasla Orders, and its package must include it
/// (<see cref="IPlatformManagementGate.CheckUseAsync"/>), read again even while tenant resolution still has the tenant in its
/// cache. Without the assignment it answers 404 without a body, as for a page that does not exist, so a missing tenant, an
/// inactive one and one that is not on Orders get the same answer. A business whose package does not include it gets
/// <see cref="PackageAnswer"/>. Either way nothing runs.
/// </summary>
/// <remarks>
/// <para>
/// An entry point carries this attribute and <c>[Authorize(Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]</c>,
/// and a write also <c>[ValidateAntiForgeryToken]</c>. <c>PlatformManagementEndpointContractTests</c> enforce that on
/// every Wasla.Web controller. Hiding a button or a menu entry is not this check.
/// </para>
/// <para>
/// A resource filter: it runs after authorization (a role outside the policy is sent to the access-denied page first)
/// and after the antiforgery check (an authorization filter), and before model binding and the action. A refused request
/// therefore binds nothing and reaches no Application service and no provider.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class PlatformManagementRequiredAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var tenant = services.GetRequiredService<ICurrentTenantService>().CurrentTenant;
        var access = tenant is null
            ? PlatformManagementTenantAccess.NotOrdersTenant
            : await services.GetRequiredService<IPlatformManagementGate>()
                .CheckUseAsync(tenant.Id, context.HttpContext.RequestAborted);

        if (access == PlatformManagementTenantAccess.NotInPackage)
        {
            var isMenu = PlatformMenuController.IsMenuPage(context.HttpContext.Request.Path.Value ?? "");
            context.Result = await PackageAnswer.NotIncludedAsync(context, isMenu ? PackagePage.Menu : PackagePage.StoreStatus);
            return;
        }

        if (access != PlatformManagementTenantAccess.Allowed)
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next();
    }
}
