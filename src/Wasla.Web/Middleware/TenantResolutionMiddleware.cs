using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PendingRegistrations;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Onboarding;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Tenant;
using Wasla.Web.Realtime;
using Wasla.Web.Routing;

namespace Wasla.Web.Middleware;

public sealed class TenantResolutionMiddleware
{
    private const string ItemKey = "CurrentTenant";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    // Paths every host may serve, an empty host included (WAS-66): static assets the static-file middleware did not
    // answer, the error page, health probes and culture switching, so failure pages render on any host.
    private static readonly string[] AnyHostPrefixes =
    {
        "/css",
        "/js",
        "/lib",
        "/images",
        "/img",
        "/error",
        "/health",
        "/swagger",
        "/culture",
        "/setlanguage",
    };

    private const string SignInPath = "/auth/login";

    private readonly RequestDelegate _next;

    public TenantResolutionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IMemoryCache cache,
        ITenantResolver resolver,
        IPendingRegistrationService pendingRegistrations,
        TenantHostMissCache misses,
        IOptions<TenantOnboardingOptions> onboardingOptions,
        IWebHostEnvironment environment,
        ILogger<TenantResolutionMiddleware> logger)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var route = ClassifyPath(path);
        var host = context.Request.Host.Host?.Trim();
        var options = onboardingOptions.Value;
        // localhost and IP addresses are the marketing host only in Development; elsewhere they are invalid hosts.
        var classified = options.ClassifyHost(host, allowLocalHosts: environment.IsDevelopment());
        var isOrderPage = classified.Kind == WaslaHostKind.OrderPage;
        // The unknown-tenant page answers on every host, an empty one included; a tenant host and an order page host are
        // looked up first (below).
        if (route == RouteGroup.AnyHost
            || (route == RouteGroup.TenantNotFound && classified.Kind != WaslaHostKind.Tenant && !isOrderPage))
        {
            await _next(context);
            return;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid host");
            return;
        }

        // Only the Host header decides (WAS-66); X-Forwarded-Host is never applied (TrustedProxies). The host is
        // classified first and then the path, so no path makes a host serve what its role does not
        // (docs/architecture/tenancy.md, host and path policy).
        switch (classified.Kind)
        {
            // Unknown, malformed, reserved and look-alike hosts serve only the any-host paths. They get the
            // unknown-tenant page without any lookup, so they cannot be told apart from an unregistered tenant address;
            // Print Bridge clients get a plain 404.
            case WaslaHostKind.Invalid:
                if (route == RouteGroup.PrintBridgeApi)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                RedirectToTenantNotFound(context, host);
                return;

            // The marketing host serves the public site, signup, checkout, the pilot application, Central Admin and
            // Print Bridge; sign-in asks for the tenant address.
            case WaslaHostKind.Public:
                if (route == RouteGroup.Application && IsUnder(path, "/auth"))
                {
                    RedirectToTenantAddressRequired(context);
                    return;
                }

                await _next(context);
                return;

            // The application entry is neither a tenant nor the marketing site: signup and checkout move to the
            // marketing host; Central Admin, Print Bridge and the tenant address page stay; the pilot application does
            // not exist there; everything else asks for the tenant address.
            case WaslaHostKind.Application:
                switch (route)
                {
                    case RouteGroup.MarketingOnly:
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    case RouteGroup.PublicFlow:
                    case RouteGroup.SignupStatus:
                        RedirectToMarketingHost(context, environment, options.MarketingBaseDomain);
                        return;
                    case RouteGroup.TenantAddressRequired:
                    case RouteGroup.CentralAdmin:
                    case RouteGroup.PrintBridgeApi:
                        await _next(context);
                        return;
                    default:
                        RedirectToTenantAddressRequired(context);
                        return;
                }

            // A restaurant's order page host serves that page only. OrderPageHostMiddleware put every path below the page's
            // own; a path that is not there did not come through it and is not served.
            case WaslaHostKind.OrderPage when route != RouteGroup.TenantNotFound && !IsUnder(path, OwnChannelOrderPage.PanelPath):
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
        }

        // A tenant host. Central Admin and Print Bridge (authenticated by its device token) are served without tenant
        // resolution. The public site is neither shown nor led to under a tenant's address: signup, checkout and the
        // pilot application do not exist there and are answered without a lookup, the same for every address.
        switch (route)
        {
            case RouteGroup.MarketingOnly:
            case RouteGroup.PublicFlow:
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            case RouteGroup.CentralAdmin:
            case RouteGroup.PrintBridgeApi:
                await _next(context);
                return;
        }

        // Lookups and cache keys use the normalized host, so case and a trailing dot resolve the same tenant. An order page's
        // restaurant is the one of the panel address with the same name, so both hosts share one lookup and one rule.
        var tenantHost = isOrderPage
            ? $"{classified.Slug}.{WaslaHostClassifier.NormalizeDomain(options.ApplicationBaseDomain)}"
            : classified.Host;
        var cacheKey = $"tenant:{tenantHost}";
        if (cache.TryGetValue(cacheKey, out ResolvedTenantDto? cachedTenant) && cachedTenant is not null)
        {
            await ContinueWithTenantAsync(context, route, isOrderPage, logger, cachedTenant);
            return;
        }

        // A host without a tenant is remembered for a short time, and concurrent requests for it share one lookup, so
        // requests for unknown hosts cannot turn into one CentralDb query each (TenantHostMissCache).
        var lookup = await misses.GetOrLookupAsync(
            TenantHostMissCache.Key(tenantHost)!,
            () => LookupAsync(tenantHost, resolver, pendingRegistrations, logger),
            context.RequestAborted);
        if (lookup.Tenant is null)
        {
            // The pages for an address without a tenant: the registration's status and the unknown-tenant page.
            if (route is RouteGroup.SignupStatus or RouteGroup.TenantNotFound)
            {
                await _next(context);
                return;
            }

            // The customers of an order page have nothing to do with a registration: to them the address is unknown.
            if (lookup.PendingRegistrationId is Guid pendingId && !isOrderPage)
            {
                context.Response.Redirect($"/signup/pending/{pendingId}");
                return;
            }

            // Subdomain request but no matching tenant: block access with a friendly page.
            RedirectToTenantNotFound(context, host);
            return;
        }

        cache.Set(cacheKey, lookup.Tenant, CacheTtl);
        await ContinueWithTenantAsync(context, route, isOrderPage, logger, lookup.Tenant);
    }

    // Runs once per host at a time, for whichever request arrived first; it is not cancelled when that request ends,
    // because other requests may be waiting for it.
    private static async Task<TenantHostLookup> LookupAsync(
        string host,
        ITenantResolver resolver,
        IPendingRegistrationService pendingRegistrations,
        ILogger logger)
    {
        var tenant = await resolver.ResolveByHostAsync(host, CancellationToken.None);
        if (tenant is not null)
            return new TenantHostLookup(tenant);

        logger.LogInformation("No tenant for host {Host}", host);

        var pending = await pendingRegistrations.GetActiveByPrimaryDomainAsync(host, CancellationToken.None);
        if (pending is null)
            return TenantHostLookup.NotFound;

        logger.LogInformation(
            "Pending registration found for host {Host}. RegistrationId={RegistrationId}, Status={Status}",
            host,
            pending.Id,
            pending.Status);
        return new TenantHostLookup(null, pending.Id, pending.Status);
    }

    private async Task ContinueWithTenantAsync(
        HttpContext context, RouteGroup route, bool isOrderPage, ILogger logger, ResolvedTenantDto tenant)
    {
        if (isOrderPage && route == RouteGroup.TenantNotFound)
        {
            context.Response.Redirect("/");
            return;
        }

        // The address alone, and the pages that guide a visitor to an address (they offer signup and the public
        // homepage), are the tenant's own sign-in, which sends a signed-in user on to the panel's home page.
        if (context.Request.Path == "/"
            || route is RouteGroup.TenantAddressRequired or RouteGroup.SignupStatus or RouteGroup.TenantNotFound)
        {
            context.Response.Redirect(SignInPath);
            return;
        }

        context.Items[ItemKey] = tenant;
        TenantDiagnosticContext.Apply(context, tenant.Id);
        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = tenant.Id.ToString("D")
        }))
        {
            await _next(context);
        }
    }

    /// <summary>A path whose answer does not depend on the host: the any-host paths and the unknown-tenant page.</summary>
    internal static bool IsServedOnEveryHost(PathString path) =>
        ClassifyPath(path.Value ?? string.Empty) is RouteGroup.AnyHost or RouteGroup.TenantNotFound;

    /// <summary>What a path is, for the host and path policy. Prefixes match whole path segments only.</summary>
    private static RouteGroup ClassifyPath(string path)
    {
        if (path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase)
            || AnyHostPrefixes.Any(prefix => IsUnder(path, prefix)))
        {
            return RouteGroup.AnyHost;
        }

        if (IsUnder(path, "/tenant-not-found"))
            return RouteGroup.TenantNotFound;
        if (IsUnder(path, "/tenant-address-required"))
            return RouteGroup.TenantAddressRequired;
        if (IsSignupStatusPath(path))
            return RouteGroup.SignupStatus;
        if (IsUnder(path, "/signup") || IsUnder(path, "/checkout"))
            return RouteGroup.PublicFlow;
        if (IsUnder(path, PublicSiteUrls.PilotPath))
            return RouteGroup.MarketingOnly;
        if (IsUnder(path, "/admin"))
            return RouteGroup.CentralAdmin;
        if (IsUnder(path, "/api/print-bridge") || IsUnder(path, PrintBridgeHub.Path))
            return RouteGroup.PrintBridgeApi;

        return RouteGroup.Application;
    }

    private static bool IsUnder(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (path.Length == prefix.Length || path[prefix.Length] == '/');

    /// <summary><c>/signup/pending/{id}</c>: the registration status page a pending tenant host redirects to.</summary>
    private static bool IsSignupStatusPath(string path)
    {
        const string prefix = "/signup/pending/";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(path[prefix.Length..].TrimEnd('/'), "D", out _);
    }

    /// <summary>The same path and query on the configured marketing host; the host never comes from the request.</summary>
    private static void RedirectToMarketingHost(HttpContext context, IWebHostEnvironment environment, string marketingBaseDomain)
    {
        var origin = TenantWelcomeUrlBuilder.BuildCentralHomepageUrl(context.Request, environment, marketingBaseDomain).TrimEnd('/');
        context.Response.Redirect(origin + context.Request.Path.ToUriComponent() + context.Request.QueryString.ToUriComponent());
    }

    private static void RedirectToTenantAddressRequired(HttpContext context)
    {
        var attemptedUrl = $"{context.Request.Path}{context.Request.QueryString}";
        if (string.IsNullOrWhiteSpace(attemptedUrl) || attemptedUrl == "/")
        {
            context.Response.Redirect("/tenant-address-required");
            return;
        }

        context.Response.Redirect($"/tenant-address-required?returnUrl={Uri.EscapeDataString(attemptedUrl)}");
    }

    private static void RedirectToTenantNotFound(HttpContext context, string host) =>
        context.Response.Redirect($"/tenant-not-found?host={Uri.EscapeDataString(host)}");

    private enum RouteGroup
    {
        /// <summary>Tenant application pages, sign-in and everything not listed below.</summary>
        Application,

        /// <summary>Served on every host: <see cref="AnyHostPrefixes"/>.</summary>
        AnyHost,

        /// <summary>The unknown-tenant page: every host, except that a tenant's own address answers with its sign-in.</summary>
        TenantNotFound,

        TenantAddressRequired,

        /// <summary>
        /// Signup and checkout: the marketing host; the application entry redirects there and tenant hosts answer 404.
        /// </summary>
        PublicFlow,

        /// <summary>
        /// The pilot application and its notice (<c>/pilot</c>, WAS-217): the marketing host only, 404 on the application
        /// entry and tenant hosts.
        /// </summary>
        MarketingOnly,

        /// <summary><c>/signup/pending/{id}</c>.</summary>
        SignupStatus,

        CentralAdmin,

        /// <summary>The Print Bridge device API and device hub (WAS-364), authenticated by <c>X-PrintBridge-Token</c>.</summary>
        PrintBridgeApi
    }
}
