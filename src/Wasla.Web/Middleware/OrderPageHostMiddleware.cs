using Microsoft.Extensions.Options;
using Wasla.Application.Onboarding;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;

namespace Wasla.Web.Middleware;

/// <summary>A request on the host of a restaurant's order page, as <see cref="OrderPageHostMiddleware"/> read it.</summary>
/// <param name="TenantHost">The restaurant's panel address, under which the restaurant is looked up.</param>
/// <param name="Path">The path the browser asked for.</param>
public sealed record OrderPageHostRequest(string TenantHost, PathString Path);

/// <summary>
/// Serves a restaurant's order page at the root of its own host (WAS-410). Every path there is put below
/// <see cref="OwnChannelOrderPage.PanelPath"/>, where the application has the page, its status pages and its photos. So no
/// panel page, sign-in, API or public page can be reached on such a host: whatever is asked for, only something below that path
/// can answer, and the rest is 404. <see cref="TenantResolutionMiddleware"/> then finds the restaurant.
/// </summary>
/// <remarks>It runs before routing, which has to see the path it chose.</remarks>
public sealed class OrderPageHostMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, IOptions<TenantOnboardingOptions> onboardingOptions, IWebHostEnvironment environment)
    {
        var options = onboardingOptions.Value;
        var host = options.ClassifyHost(context.Request.Host.Host, allowLocalHosts: environment.IsDevelopment());
        var path = context.Request.Path;
        if (host.Kind != WaslaHostKind.OrderPage || TenantResolutionMiddleware.IsServedOnEveryHost(path))
            return next(context);

        var tenantHost = $"{host.Slug}.{WaslaHostClassifier.NormalizeDomain(options.ApplicationBaseDomain)}";
        context.Features.Set(new OrderPageHostRequest(tenantHost, path));
        context.Request.Path = path.HasValue && path != "/"
            ? new PathString(OwnChannelOrderPage.PanelPath).Add(path)
            : OwnChannelOrderPage.PanelPath;
        return next(context);
    }
}
