using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// An address under <c>/admin</c> that no other route matches. A signed-in Central Admin gets the Admin 404 page; anyone
/// else keeps the empty 404, so the Admin navigation is never shown without a session.
/// </summary>
[Area(AreaNames.Admin)]
[AllowAnonymous]
public sealed class NotFoundController : Controller
{
    [HttpGet("admin/{**path}")]
    public async Task<IActionResult> Index()
    {
        var session = await HttpContext.AuthenticateAsync(AuthSchemes.CentralAdmin).ConfigureAwait(false);
        return session.Succeeded ? AdminNotFoundPageAttribute.Page(this, message: null) : NotFound();
    }
}
