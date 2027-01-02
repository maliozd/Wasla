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
        url.Action("Index", "OwnChannel", Values(step, more))!;

    /// <summary>The page with the row for the restaurant's own domain open.</summary>
    /// <param name="owns">To write a domain the restaurant has, instead of choosing a name.</param>
    public static string OwnChannelDomain(this IUrlHelper url, bool owns) => url.OwnChannelStep(null, new { domain = owns ? OwnDomain : NewDomain });

    /// <summary>The values of <c>domain</c> in the address.</summary>
    public const string OwnDomain = "own";
    public const string NewDomain = "new";

    public static RouteValueDictionary Values(OwnChannelSetupStep? step, object? more)
    {
        var values = new RouteValueDictionary { ["area"] = AreaNames.Tenant, ["step"] = step?.ToString().ToLowerInvariant() };
        foreach (var (name, value) in new RouteValueDictionary(more))
            values[name] = value;
        return values;
    }
}
