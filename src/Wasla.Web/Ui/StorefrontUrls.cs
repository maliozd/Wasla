using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Web.Middleware;
using Wasla.Web.Routing;

namespace Wasla.Web.Ui;

/// <summary>The links of the order page (<c>StorefrontController</c>), right for the host the customer is on.</summary>
public static class StorefrontUrls
{
    /// <summary>
    /// The page is at the root of the restaurant's own address and below <see cref="OwnChannelOrderPage.PanelPath"/> on the
    /// panel's, and routing knows only the second one.
    /// </summary>
    public static string Storefront(this IUrlHelper url, string action, object? values = null)
    {
        var path = url.Action(action, "Storefront", new RouteValueDictionary(values) { ["area"] = AreaNames.Tenant })!;
        if (url.ActionContext.HttpContext.Features.Get<OrderPageHostRequest>() is null)
            return path;

        var own = path[OwnChannelOrderPage.PanelPath.Length..];
        return own.StartsWith('/') ? own : "/" + own;
    }

    /// <summary>The versioned address of a product's photo.</summary>
    public static string StorefrontPhoto(this IUrlHelper url, StorefrontPhoto photo, bool large) =>
        url.Storefront("Photo", new { product = photo.ProductId, large = large ? "true" : null, v = photo.Version });
}
