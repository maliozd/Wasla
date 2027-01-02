using System.Net;

namespace Wasla.Application.Onboarding;

/// <summary>The role a request host plays in Wasla Orders (WAS-66).</summary>
public enum WaslaHostKind
{
    /// <summary>Not a Wasla host: unknown, malformed, reserved, an extra label or a look-alike suffix.</summary>
    Invalid,

    /// <summary>
    /// The public marketing site: the marketing domain or <c>www.</c> in front of it, and, only where local hosts are
    /// allowed (Development), <c>localhost</c> or an IP address.
    /// </summary>
    Public,

    /// <summary>The central application entry: exactly the application domain (<c>app.wasla.tr</c>).</summary>
    Application,

    /// <summary>A tenant address: exactly one valid, unreserved slug label in front of the application domain.</summary>
    Tenant,

    /// <summary>
    /// A restaurant's order page for its customers (WAS-410), and nothing else of the application: exactly one valid slug
    /// label that is no reserved root name, in front of the order page domain (<c>{slug}.wasla.tr</c>). Only where that
    /// domain is configured.
    /// </summary>
    OrderPage
}

/// <param name="Kind">The host's role.</param>
/// <param name="Host">The host lower-cased, without a trailing dot; the form tenant lookups and cache keys use.</param>
/// <param name="Slug">
/// The tenant slug when <paramref name="Kind"/> is <see cref="WaslaHostKind.Tenant"/> or <see cref="WaslaHostKind.OrderPage"/>.
/// </param>
public readonly record struct WaslaHost(WaslaHostKind Kind, string Host, string? Slug = null);

/// <summary>
/// Classifies a request host against the configured marketing and application domains (WAS-66). Only exact host
/// boundaries count: a tenant host is <c>{slug}.{applicationBaseDomain}</c> and nothing else, so extra labels, an empty
/// label, an invalid or reserved slug and names that merely contain or end with a Wasla domain
/// (<c>tenant.app.wasla.tr.evil.example</c>) are <see cref="WaslaHostKind.Invalid"/>. Case and one trailing dot are
/// normalized; the port is never part of the host. <c>localhost</c> and IP addresses are Development-only: they count
/// as the marketing host only when the caller allows local hosts, and are invalid otherwise.
/// </summary>
public static class WaslaHostClassifier
{
    /// <param name="allowLocalHosts">
    /// True only in Development: <c>localhost</c> and IP addresses then serve as the marketing host, so a local run works
    /// without host names. Elsewhere they are <see cref="WaslaHostKind.Invalid"/>.
    /// </param>
    /// <param name="orderPageBaseDomain">
    /// The domain restaurants' order pages are under, for a caller that serves them (Wasla.Web). Without it every such name
    /// is <see cref="WaslaHostKind.Invalid"/>, as it is for Wasla.Api and for Print Bridge.
    /// </param>
    public static WaslaHost Classify(
        string? host,
        string marketingBaseDomain,
        string applicationBaseDomain,
        bool allowLocalHosts,
        string? orderPageBaseDomain = null)
    {
        var normalized = NormalizeHost(host);
        if (normalized is null)
            return new WaslaHost(WaslaHostKind.Invalid, string.Empty);

        if (IsLocalHost(normalized))
            return new WaslaHost(allowLocalHosts ? WaslaHostKind.Public : WaslaHostKind.Invalid, normalized);

        var marketing = NormalizeDomain(marketingBaseDomain);
        if (marketing.Length > 0 && (normalized == marketing || normalized == "www." + marketing))
            return new WaslaHost(WaslaHostKind.Public, normalized);

        var application = NormalizeDomain(applicationBaseDomain);
        if (application.Length > 0 && normalized == application)
            return new WaslaHost(WaslaHostKind.Application, normalized);

        if (TryGetTenantSlug(normalized, application) is { } slug)
            return new WaslaHost(WaslaHostKind.Tenant, normalized, slug);

        return TryGetSlugLabel(normalized, orderPageBaseDomain) is { } label && !RegistrationNameNormalizer.IsReservedRootName(label)
            ? new WaslaHost(WaslaHostKind.OrderPage, normalized, label)
            : new WaslaHost(WaslaHostKind.Invalid, normalized);
    }

    /// <summary>
    /// The slug of <paramref name="host"/> when it is exactly one valid, unreserved label followed by the application
    /// domain; otherwise null.
    /// </summary>
    public static string? TryGetTenantSlug(string host, string applicationBaseDomain) =>
        TryGetSlugLabel(host, applicationBaseDomain) is { } label && !RegistrationNameNormalizer.IsReservedSlug(label) ? label : null;

    /// <summary>The label of <paramref name="host"/> when it is exactly one label of a slug's form followed by the domain.</summary>
    private static string? TryGetSlugLabel(string host, string? baseDomain)
    {
        var normalized = NormalizeHost(host);
        var domain = NormalizeDomain(baseDomain);
        if (normalized is null || domain.Length == 0)
            return null;

        var suffix = "." + domain;
        if (!normalized.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        var label = normalized[..^suffix.Length];
        return !label.Contains('.') && RegistrationNameNormalizer.IsValidSlugFormat(label) ? label : null;
    }

    /// <summary>A configured domain as hosts are compared with it: trimmed, lower-cased, without outer dots.</summary>
    public static string NormalizeDomain(string? domain) =>
        (domain ?? string.Empty).Trim().Trim('.').ToLowerInvariant();

    /// <summary>
    /// The host trimmed and lower-cased with one trailing dot removed, or null when it is empty or still ends with a dot
    /// or contains an empty label.
    /// </summary>
    private static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;

        var normalized = host.Trim().ToLowerInvariant();
        if (normalized.EndsWith('.'))
            normalized = normalized[..^1];

        if (normalized.Length == 0 || normalized.EndsWith('.') || normalized.StartsWith('.') || normalized.Contains(".."))
            return null;

        return normalized;
    }

    /// <summary><c>localhost</c> or an IPv4/IPv6 address (bracketed or not), compared trimmed and case-insensitively.</summary>
    public static bool IsLocalHost(string? host)
    {
        var normalized = NormalizeHost(host);
        if (normalized is null)
            return false;
        if (normalized == "localhost")
            return true;

        var candidate = normalized.StartsWith('[') && normalized.EndsWith(']') ? normalized[1..^1] : normalized;
        return IPAddress.TryParse(candidate, out _);
    }
}
