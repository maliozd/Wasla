namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Where Wasla checks its own public Yemeksepeti webhook address (WAS-344). Section <c>YemeksepetiDirect</c>, read by
/// Wasla.Web.
/// </summary>
public sealed class YemeksepetiWebhookCheckOptions
{
    /// <summary>
    /// The receiver's public base address, as Yemeksepeti calls it: <c>https://api.wasla.tr/webhooks/yemeksepeti</c>.
    /// Empty: no check runs, and a Yemeksepeti connection is never shown as live in Real mode.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>The problems that stop Wasla.Web from starting; empty when the setting is absent or can be used.</summary>
    public IReadOnlyList<string> Validate() =>
        string.IsNullOrWhiteSpace(PublicBaseUrl) || TryGetCheckAddress(out _)
            ? []
            : [$"{YemeksepetiDirectOptions.SectionName}:PublicBaseUrl must be an https address without user info, query or fragment (http only on loopback)."];

    /// <summary>The address one check requests; false when no usable address is configured.</summary>
    public bool TryGetCheckAddress(out Uri address)
    {
        address = null!;
        if (!Uri.TryCreate(PublicBaseUrl?.Trim().TrimEnd('/'), UriKind.Absolute, out var root)
            || !(root.Scheme == Uri.UriSchemeHttps || (root.Scheme == Uri.UriSchemeHttp && root.IsLoopback))
            || root.UserInfo.Length > 0
            || root.Query.Length > 0
            || root.Fragment.Length > 0)
            return false;

        address = new Uri(root.AbsoluteUri.TrimEnd('/') + "/" + YemeksepetiWebhookRoutes.Ready);
        return true;
    }
}
