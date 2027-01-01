using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Web.Routing;

namespace Wasla.Web.Ui;

public static class StorefrontPhotoUrls
{
    /// <summary>The versioned address of a product's photo on the order page (served by <c>StorefrontController</c>).</summary>
    public static string StorefrontPhoto(this IUrlHelper url, StorefrontPhoto photo, bool large) =>
        url.Action("Photo", "Storefront", new { area = AreaNames.Tenant, product = photo.ProductId, large = large ? "true" : null, v = photo.Version })!;
}
