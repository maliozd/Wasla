using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Security;
using Wasla.Web.Areas.Admin.Models;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// The businesses that asked for the own order channel and wait for the team (WAS-410). The answer is given on the business's
/// page, where the right is (<see cref="OwnChannelRightsController"/>).
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/own-channel-requests")]
public sealed class OwnChannelRequestsController(IOwnChannelRequestService requests, TimeProvider time) : Controller
{
    /// <summary>How many requests the list shows, the oldest first.</summary>
    public const int Shown = 200;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(new AdminOwnChannelRequestsViewModel(await requests.ListWaitingAsync(Shown, ct), time.GetUtcNow().UtcDateTime));
}
