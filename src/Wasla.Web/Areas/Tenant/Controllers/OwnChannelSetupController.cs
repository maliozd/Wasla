using Microsoft.AspNetCore.Mvc;
using Wasla.Application.OwnChannel;
using Wasla.Web.Controllers;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The controllers that answer with the setup page (WAS-410). Every state of the page has an address, so it works without its
/// script; the script (setup.js) asks for the same addresses and gets the left part alone, and the preview stays where it is.
/// </summary>
public abstract class OwnChannelSetupController(OwnChannelSetupPage page) : BaseController
{
    private const string Folder = "~/Areas/Tenant/Views/OwnChannel/";

    protected async Task<IActionResult> SetupAsync(OwnChannelSetupRequest asked, CancellationToken ct)
    {
        var model = await page.BuildAsync(Request, User, Url, asked, ct);
        return Request.Headers.XRequestedWith == "XMLHttpRequest"
            ? PartialView($"{Folder}_Setup.cshtml", model)
            : View($"{Folder}Index.cshtml", model);
    }

    /// <summary>The page with a step open, or without one.</summary>
    protected RedirectToActionResult ToStep(OwnChannelSetupStep? step, object? more = null)
    {
        var values = new RouteValueDictionary(more) { ["step"] = step?.ToString().ToLowerInvariant() };
        return RedirectToAction(nameof(OwnChannelController.Index), "OwnChannel", values);
    }
}
