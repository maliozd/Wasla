using Wasla.Application.Onboarding;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// Where a restaurant's order page is for its customers. Everything that shows or encodes the address takes it from here:
/// the panel, the QR code, the emails and the way over from the panel's address.
/// </summary>
/// <param name="Host">The host that serves the page.</param>
/// <param name="Path">Its path there: empty at the root of the restaurant's own short address, otherwise <see cref="PanelPath"/>.</param>
public sealed record OwnChannelOrderPage(string Host, string Path)
{
    /// <summary>The page on the panel's host, and where the application itself has it (<c>StorefrontController</c>).</summary>
    public const string PanelPath = "/order";

    /// <summary>The address as people read and type it.</summary>
    public string Text => Host + Path;

    /// <summary>Whether customers open the page on an address of its own.</summary>
    public bool HasOwnHost => Path.Length == 0;

    /// <summary>
    /// The page is at <c>{slug}.{orderPageBaseDomain}</c> when that domain is configured and the restaurant's name may stand
    /// there. Otherwise, also for a restaurant whose name became a reserved one, it stays on the panel's address.
    /// </summary>
    public static OwnChannelOrderPage Of(
        string primaryDomain, string marketingBaseDomain, string applicationBaseDomain, string? orderPageBaseDomain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryDomain);

        if (WaslaHostClassifier.TryGetTenantSlug(primaryDomain, applicationBaseDomain) is { } slug)
        {
            var host = WaslaHostClassifier.Classify(
                $"{slug}.{WaslaHostClassifier.NormalizeDomain(orderPageBaseDomain)}",
                marketingBaseDomain, applicationBaseDomain, allowLocalHosts: false, orderPageBaseDomain);
            if (host.Kind == WaslaHostKind.OrderPage)
                return new OwnChannelOrderPage(host.Host, string.Empty);
        }

        return new OwnChannelOrderPage(primaryDomain.Trim(), PanelPath);
    }
}
