using Microsoft.Extensions.Options;
using Wasla.Application.Onboarding;
using Wasla.Infrastructure.Options;

namespace Wasla.Web.Middleware;

/// <summary>
/// Keeps everything but the public marketing site out of search results: responses of the application host, tenant hosts
/// and invalid hosts carry <c>X-Robots-Tag: noindex</c>, and so does the tenant address page on the marketing host, which
/// sign-in redirects there with a different <c>returnUrl</c> each time. The host is classified as
/// <see cref="TenantResolutionMiddleware"/> classifies it.
/// </summary>
/// <remarks>
/// A crawler must be able to fetch a page to see the header, so no <c>robots.txt</c> rule blocks these pages. The
/// middleware runs before static files and tenant resolution, so redirects and early answers carry the header too.
/// </remarks>
public sealed class SearchIndexingMiddleware
{
    public const string HeaderName = "X-Robots-Tag";
    public const string NoIndex = "noindex";

    private readonly RequestDelegate _next;

    public SearchIndexingMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public Task InvokeAsync(HttpContext context, IOptions<TenantOnboardingOptions> onboardingOptions, IWebHostEnvironment environment)
    {
        var options = onboardingOptions.Value;
        var host = WaslaHostClassifier.Classify(
            context.Request.Host.Host, options.MarketingBaseDomain, options.ApplicationBaseDomain, allowLocalHosts: environment.IsDevelopment());

        if (host.Kind != WaslaHostKind.Public || context.Request.Path.StartsWithSegments("/tenant-address-required"))
            context.Response.Headers[HeaderName] = NoIndex;

        return _next(context);
    }
}
