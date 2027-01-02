using System.Text;
using System.Text.RegularExpressions;

namespace Wasla.Application.Onboarding;

public static class RegistrationNameNormalizer
{
    private static readonly Regex SlugPattern = new(@"^[a-z0-9][a-z0-9_-]*$", RegexOptions.Compiled);

    /// <summary>A slug is one DNS label of the tenant host, so it is never longer than a label may be.</summary>
    public const int MaxSlugLength = 63;

    /// <summary>
    /// Names that are never a tenant address (WAS-66): they belong to Wasla's own hosts and products, as
    /// <c>{name}.app.wasla.tr</c> or as root-level names such as <c>admin.wasla.tr</c>. Signup refuses them and host
    /// resolution never looks them up. <see cref="IsReservedRootName"/> adds the names only signup refuses.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedSlugs = new HashSet<string>(StringComparer.Ordinal)
    {
        "admin", "api", "app", "docs", "help", "partners", "pos", "status", "www"
    };

    public static bool IsValidSlugFormat(string slug) =>
        !string.IsNullOrWhiteSpace(slug) && slug.Length <= MaxSlugLength && SlugPattern.IsMatch(slug);

    public static bool IsReservedSlug(string slug) => ReservedSlugs.Contains(slug);

    /// <summary>
    /// Further names no new restaurant gets (WAS-410), because <c>{slug}.wasla.tr</c> is a restaurant's order page: names of
    /// mail, DNS and server hosts, and names a customer would take for a page of Wasla itself, such as a sign-in or a payment
    /// page. Unlike <see cref="ReservedSlugs"/> they are not refused by host resolution: a restaurant that already has one
    /// keeps its panel, and its order page stays on the panel's address.
    /// </summary>
    private static readonly HashSet<string> ReservedRootNames = new(StringComparer.Ordinal)
    {
        // Mail, DNS and servers.
        "autoconfig", "autodiscover", "dns", "email", "ftp", "imap", "mail", "mx", "ns", "ns1", "ns2", "ns3", "ns4",
        "pop", "pop3", "sftp", "smtp", "ssh", "vpn", "webmail",
        // Parts of the application and its environments.
        "assets", "cdn", "dev", "download", "downloads", "files", "hooks", "images", "img", "internal", "localhost",
        "media", "monitor", "panel", "preview", "sandbox", "stage", "staging", "static", "test", "webhook", "webhooks",
        // What would be read as Wasla speaking.
        "abuse", "account", "accounts", "auth", "billing", "blog", "contact", "destek", "fatura", "giris", "guvenlik", "hesap",
        "hostmaster", "iletisim", "info", "kvkk", "legal", "login", "noreply", "odeme", "pay", "payment", "payments",
        "postmaster", "privacy", "security", "signin", "signup", "support", "wasla", "webmaster", "yardim"
    };

    /// <summary>A name that is never <c>{slug}.wasla.tr</c> and that no new restaurant gets.</summary>
    public static bool IsReservedRootName(string slug) => IsReservedSlug(slug) || ReservedRootNames.Contains(slug);

    public static string NormalizeSlug(string slug) =>
        slug.Trim().ToLowerInvariant();

    public static string GenerateSlugFromBusinessName(string businessName)
    {
        if (string.IsNullOrWhiteSpace(businessName))
            return string.Empty;

        var ascii = ToAsciiTurkish(businessName.Trim()).ToLowerInvariant();
        var builder = new StringBuilder(ascii.Length);
        var lastWasHyphen = false;

        foreach (var ch in ascii)
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(ch);
                lastWasHyphen = false;
                continue;
            }

            if (char.IsWhiteSpace(ch) || ch is '-' or '_')
            {
                if (builder.Length > 0 && !lastWasHyphen)
                {
                    builder.Append('-');
                    lastWasHyphen = true;
                }
            }
        }

        return builder.ToString().Trim('-');
    }

    /// <summary>The tenant host <c>{slug}.{applicationBaseDomain}</c>, stored as the tenant's primary domain.</summary>
    public static string BuildPrimaryDomain(string slug, string applicationBaseDomain)
    {
        var domain = applicationBaseDomain.Trim().TrimStart('.');
        return $"{slug}.{domain}";
    }

    /// <summary>
    /// Normalizes host input for tenant/pending-registration lookup.
    /// Accepts bare hostnames, host:port, or absolute URLs and returns lowercase host only.
    /// </summary>
    public static string? NormalizeHostForComparison(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim().TrimEnd('.');

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri)
            && !string.IsNullOrWhiteSpace(absoluteUri.Host))
        {
            return absoluteUri.Host.ToLowerInvariant();
        }

        if (Uri.TryCreate($"http://{trimmed}", UriKind.Absolute, out var implicitUri)
            && !string.IsNullOrWhiteSpace(implicitUri.Host))
        {
            return implicitUri.Host.ToLowerInvariant();
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary>
    /// The tenant slug of a host, URL or <c>host:port</c> value when it is exactly <c>{slug}.{applicationBaseDomain}</c>
    /// with a valid, unreserved slug (<see cref="WaslaHostClassifier"/>); otherwise null.
    /// </summary>
    public static string? ExtractSlugFromHost(string? host, string applicationBaseDomain)
    {
        var normalizedHost = NormalizeHostForComparison(host);
        if (string.IsNullOrWhiteSpace(normalizedHost))
            return null;

        return WaslaHostClassifier.TryGetTenantSlug(normalizedHost, applicationBaseDomain);
    }

    private static string ToAsciiTurkish(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(ch switch
            {
                'ç' or 'Ç' => 'c',
                'ğ' or 'Ğ' => 'g',
                'ı' => 'i',
                'İ' => 'i',
                'ö' or 'Ö' => 'o',
                'ş' or 'Ş' => 's',
                'ü' or 'Ü' => 'u',
                _ => ch
            });
        }

        return builder.ToString();
    }
}
