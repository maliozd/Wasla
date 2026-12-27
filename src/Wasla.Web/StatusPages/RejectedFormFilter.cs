using Microsoft.AspNetCore.Mvc.Core.Infrastructure;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Wasla.Web.StatusPages;

/// <summary>
/// Marks a request whose antiforgery token was refused, so <see cref="StatusPageMiddleware"/> can tell it from every
/// other empty 400. The refusal happens before the action, so for a marked request nothing was saved.
/// </summary>
public sealed class RejectedFormFilter : IAlwaysRunResultFilter
{
    private static readonly object ItemKey = new();

    public static bool WasRejected(HttpContext context) => context.Items.ContainsKey(ItemKey);

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is IAntiforgeryValidationFailedResult)
            context.HttpContext.Items[ItemKey] = true;
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
