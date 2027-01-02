using Microsoft.AspNetCore.Mvc;
using Wasla.Application.OwnChannel;
using Wasla.Web.Routing;

namespace Wasla.Web.OwnChannel;

/// <summary>The addresses of the setup page's states (<c>OwnChannelController.Index</c>).</summary>
public static class OwnChannelSetupUrls
{
    /// <param name="step">Null for the page without an open step.</param>
    /// <param name="more">What is open inside the menu step: product, add, category or typing.</param>
    public static string OwnChannelStep(this IUrlHelper url, OwnChannelSetupStep? step, object? more = null) =>
        url.Action("Index", "OwnChannel", new RouteValueDictionary(more) { ["area"] = AreaNames.Tenant, ["step"] = step?.ToString().ToLowerInvariant() })!;
}
