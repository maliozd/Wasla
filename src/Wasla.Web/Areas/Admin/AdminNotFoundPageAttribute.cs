using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Wasla.Web.Areas.Admin;

/// <summary>
/// Shows a Central Admin 404 inside the Admin layout, with the way back, instead of a bare text or the browser's own
/// error page. The status code stays 404. An action's <c>NotFound("...")</c> text becomes the page's message.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AdminNotFoundPageAttribute : ResultFilterAttribute
{
    public const string ViewName = "AdminNotFound";

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Controller is not Controller controller)
            return;

        switch (context.Result)
        {
            case NotFoundResult:
                context.Result = Page(controller, message: null);
                break;
            case NotFoundObjectResult { Value: string message }:
                context.Result = Page(controller, message);
                break;
        }
    }

    public static ViewResult Page(Controller controller, string? message) => new()
    {
        ViewName = ViewName,
        StatusCode = StatusCodes.Status404NotFound,
        TempData = controller.TempData,
        ViewData = new ViewDataDictionary<string?>(controller.ViewData, message)
    };
}
