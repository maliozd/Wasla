using Microsoft.AspNetCore.Mvc;
using Wasla.Web.Localization;

namespace Wasla.Web.Controllers;

[Route("culture")]
public sealed class CultureController : Controller
{
    private readonly IWebHostEnvironment _environment;

    public CultureController(IWebHostEnvironment environment)
    {
        _environment = environment;
    }

    [HttpGet("set")]
    public IActionResult Set([FromQuery] string? culture, [FromQuery] string? returnUrl)
    {
        var chosen = SupportedCultures.NormalizeOrDefault(culture);

        CultureCookie.Append(HttpContext, _environment, chosen);

        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
            return LocalRedirect(returnUrl);

        return Redirect("/");
    }
}

