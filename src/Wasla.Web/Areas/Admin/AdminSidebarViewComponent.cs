using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.Admin;

namespace Wasla.Web.Areas.Admin;

/// <summary>
/// The Central Admin menu, with the number of things that wait beside each list. A count that cannot be read is left
/// out: the menu never fails a page.
/// </summary>
public sealed class AdminSidebarViewComponent(
    ICentralAdminWaitingWorkService waiting,
    ILogger<AdminSidebarViewComponent> logger) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        CentralAdminWaitingWork? work = null;
        try
        {
            work = await waiting.GetAsync(HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The Admin menu's waiting counts could not be read ({ExceptionType}).", ex.GetType().Name);
        }

        return View(new AdminSidebarViewModel(work, UserClaimsPrincipal.FindFirstValue(ClaimTypes.Name)));
    }
}

/// <param name="Waiting">Null when the counts could not be read.</param>
public sealed record AdminSidebarViewModel(CentralAdminWaitingWork? Waiting, string? AdminName);
