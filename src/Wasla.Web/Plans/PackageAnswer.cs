using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Wasla.Web.Models.Plans;

namespace Wasla.Web.Plans;

/// <summary>
/// The answer of an entry that the business's package does not include: 403, before model binding and the action. A page
/// address shows the one page about the package; a write or any other method gets no body.
/// </summary>
internal static class PackageAnswer
{
    internal const string PageView = "~/Areas/Tenant/Views/Plans/NotIncluded.cshtml";

    public static async Task<IActionResult> NotIncludedAsync(ResourceExecutingContext context, PackagePage page)
    {
        var request = context.HttpContext.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        // A change of the package shows with the next request, so the page is never kept.
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        var services = context.HttpContext.RequestServices;
        var offer = await services.GetRequiredService<PackageOfferReader>().ReadAsync(context.HttpContext.User, context.HttpContext.RequestAborted);
        return new ViewResult
        {
            ViewName = PageView,
            StatusCode = StatusCodes.Status403Forbidden,
            ViewData = new ViewDataDictionary<PackagePageModel>(
                services.GetRequiredService<IModelMetadataProvider>(), context.ModelState)
            {
                Model = new PackagePageModel(page, offer)
            }
        };
    }
}
