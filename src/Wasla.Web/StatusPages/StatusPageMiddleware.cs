using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Onboarding;
using Wasla.Infrastructure.Options;
using Wasla.Web.Middleware;
using Wasla.Web.Security;

namespace Wasla.Web.StatusPages;

/// <summary>
/// Gives an empty 404, and an empty 400 for a form from an outdated page, a Wasla page under a restaurant's address
/// (WAS-118), and an empty 404 on the public site the same page in the site's own frame. Without it the browser shows its
/// own error page: no logo, no way back, and no word on whether the change was saved. The status code stays as it was.
/// </summary>
/// <remarks>
/// <para>
/// Only for a page a person opens: a request from a script (JSON, fragments), a sub-resource and the Print Bridge API
/// keep their answers, and so does a response that already has a body. The application host and Central Admin are left alone.
/// </para>
/// <para>
/// On the public site an unknown address and a page that is still closed get the same page: it does not say which one it
/// was. It sets no cookie there, so a drawing may come twice in a row.
/// </para>
/// <para>
/// It wraps tenant resolution, so it also covers the 404 answered there. The page is rendered here, without running the
/// pipeline again, so the signed-in user and the resolved tenant are the request's own. An unknown, a foreign and a
/// malformed order get the same page: nothing on it comes from the address or from a lookup.
/// </para>
/// </remarks>
public sealed class StatusPageMiddleware
{
    public const string ViewPath = "~/Views/Error/StatusPage.cshtml";
    public const string PublicViewPath = "~/Views/Error/PublicStatusPage.cshtml";

    /// <summary>
    /// The drawing this browser saw last in the panel, so the next one differs. A session cookie; it says nothing else.
    /// </summary>
    public const string LastSceneCookie = ".Wasla.StatusPage";

    private const string OrderDetailsPath = "/orders/details";
    private const string SignInPath = "/auth/login";

    private readonly RequestDelegate _next;

    public StatusPageMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        StatusPageScenePicker scenes,
        IOptions<TenantOnboardingOptions> onboardingOptions,
        IWebHostEnvironment environment)
    {
        await _next(context);

        if (KindOf(context) is not { } kind
            || !IsPageRequest(context.Request)
            || SiteOf(context, onboardingOptions.Value, environment) is not { } site)
        {
            return;
        }

        if (site == StatusPageSite.Marketing)
        {
            // The public site has no orders and no panel forms: only its 404 gets a page, and always the same kind.
            if (context.Response.StatusCode == StatusCodes.Status404NotFound)
                await RenderAsync(context, site, StatusPageKind.PageNotFound, scenes);
            return;
        }

        // The sign-in form of a tab that was open while another tab signed in: there is nothing to explain. The sign-in
        // page leads a signed-in user on to the panel and gives anyone else a fresh form.
        if (kind == StatusPageKind.NotSaved && context.Request.Path.Equals(SignInPath, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Redirect(SignInPath + await SignInReturnUrlAsync(context.Request));
            return;
        }

        await RenderAsync(context, site, kind, scenes);
    }

    private static StatusPageKind? KindOf(HttpContext context)
    {
        var response = context.Response;
        if (response.HasStarted || response.ContentType is not null || response.ContentLength > 0)
            return null;

        return response.StatusCode switch
        {
            StatusCodes.Status404NotFound => context.Request.Path.StartsWithSegments(OrderDetailsPath, StringComparison.OrdinalIgnoreCase)
                ? StatusPageKind.OrderNotFound
                : StatusPageKind.PageNotFound,
            StatusCodes.Status400BadRequest when RejectedFormFilter.WasRejected(context) => StatusPageKind.NotSaved,
            _ => null
        };
    }

    /// <summary>
    /// The browser itself says whether it opens a page (<c>Sec-Fetch-*</c>). A browser that does not send these headers,
    /// such as one on a plain HTTP address, is judged by what it accepts; the panel's own scripts name themselves.
    /// </summary>
    private static bool IsPageRequest(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsPost(request.Method))
            return false;

        var mode = request.Headers["Sec-Fetch-Mode"].ToString();
        if (mode.Length > 0)
            return mode == "navigate" && request.Headers["Sec-Fetch-Dest"].ToString() is "" or "document";

        return !request.Headers.ContainsKey("X-Requested-With")
            && request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The site whose page the answer gets, or null where the empty answer stays.</summary>
    private static StatusPageSite? SiteOf(HttpContext context, TenantOnboardingOptions options, IWebHostEnvironment environment)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (context.RequestServices.GetRequiredService<ICurrentTenantService>().CurrentTenant is not null)
            return StatusPageSite.Panel;

        // A 404 answered before the tenant was looked up, such as a page that exists on the marketing site only.
        return WaslaHostClassifier.Classify(
            context.Request.Host.Host,
            options.MarketingBaseDomain,
            options.ApplicationBaseDomain,
            allowLocalHosts: environment.IsDevelopment()).Kind switch
        {
            WaslaHostKind.Tenant => StatusPageSite.Panel,
            WaslaHostKind.Public => StatusPageSite.Marketing,
            _ => null
        };
    }

    /// <summary>The page the refused sign-in form would have led to. The sign-in page checks it, as it does for a link.</summary>
    private static async Task<QueryString> SignInReturnUrlAsync(HttpRequest request)
    {
        if (!request.HasFormContentType)
            return QueryString.Empty;

        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        var returnUrl = form["ReturnUrl"].ToString();
        return returnUrl.Length > 0 ? QueryString.Create("returnUrl", returnUrl) : QueryString.Empty;
    }

    private static async Task RenderAsync(HttpContext context, StatusPageSite site, StatusPageKind kind, StatusPageScenePicker scenes)
    {
        var last = site == StatusPageSite.Panel
            && Enum.TryParse<StatusPageScene>(context.Request.Cookies[LastSceneCookie], ignoreCase: false, out var seen)
            ? seen
            : (StatusPageScene?)null;
        var scene = scenes.Pick(kind, last);

        var showLiveScreen = false;
        if (kind == StatusPageKind.OrderNotFound)
        {
            var navigation = context.RequestServices.GetRequiredService<ITenantNavigationAuthorizationService>();
            showLiveScreen = (await navigation.GetPermissionsAsync(context.User)).CanViewLiveScreen;
        }

        context.Response.ContentLength = null;
        context.Response.Headers.CacheControl = "no-store";
        if (site == StatusPageSite.Panel)
        {
            context.Response.Cookies.Append(LastSceneCookie, scene.ToString(), new CookieOptions
            {
                HttpOnly = true,
                IsEssential = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps
            });
        }
        else
        {
            // The public site is the only one in search results; its not-found page never is (SearchIndexingMiddleware).
            context.Response.Headers[SearchIndexingMiddleware.HeaderName] = SearchIndexingMiddleware.NoIndex;
            // The site's header and footer link to actions, and MVC builds such links only for a request with an
            // endpoint. An unknown address matched none.
            if (context.GetEndpoint() is null)
                context.SetEndpoint(new Endpoint(requestDelegate: null, EndpointMetadataCollection.Empty, "Public site not found"));
        }

        var page = new ViewResult
        {
            ViewName = site == StatusPageSite.Marketing ? PublicViewPath : ViewPath,
            StatusCode = context.Response.StatusCode,
            ViewData = new ViewDataDictionary<StatusPageViewModel>(
                context.RequestServices.GetRequiredService<IModelMetadataProvider>(),
                new ModelStateDictionary())
            {
                Model = new StatusPageViewModel(site, kind, scene, showLiveScreen)
            }
        };
        await page.ExecuteResultAsync(new ActionContext(context, context.GetRouteData(), new ActionDescriptor()));
    }
}
