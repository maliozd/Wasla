using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Wasla.Application.Onboarding;
using Wasla.Infrastructure.Options;

namespace Wasla.Web.Security;

/// <summary>
/// Serves an action only on the marketing host (<see cref="WaslaHostKind.Public"/>): every other host answers 404 as if
/// the page did not exist. The host is classified as <c>TenantResolutionMiddleware</c> classifies it, so
/// <c>localhost</c> and IP addresses count as the marketing host only in Development.
/// </summary>
/// <remarks>
/// The host and path policy (<c>docs/architecture/tenancy.md</c>) passes every other page of a tenant host on after
/// tenant resolution, so a public page that must not appear under a tenant's address (the homepage, search
/// engine files, the integration and feature pages) carries this filter. A resource filter: it runs before model binding and the action.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class MarketingHostRequiredAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var services = context.HttpContext.RequestServices;
        var onboarding = services.GetRequiredService<IOptions<TenantOnboardingOptions>>().Value;
        var environment = services.GetRequiredService<IWebHostEnvironment>();

        var host = WaslaHostClassifier.Classify(
            context.HttpContext.Request.Host.Host,
            onboarding.MarketingBaseDomain,
            onboarding.ApplicationBaseDomain,
            allowLocalHosts: environment.IsDevelopment());

        if (host.Kind != WaslaHostKind.Public)
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
