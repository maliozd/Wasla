namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// The Yemeksepeti Direct-flow receiver (WAS-306): the plugin endpoints the Delivery Hero POS middleware calls. Section
/// <c>YemeksepetiDirect</c>, read by Wasla.Api. While <see cref="Enabled"/> is false the endpoints answer 404.
/// </summary>
public sealed class YemeksepetiDirectOptions
{
    public const string SectionName = "YemeksepetiDirect";

    /// <summary>The largest body the middleware may send, and the default: 1 MiB, the public proxy's limit.</summary>
    public const int MaxBodyBytesLimit = 1024 * 1024;

    public bool Enabled { get; set; }

    /// <summary>
    /// The secret Delivery Hero issued with the plugin credentials. Every middleware request carries a JWT signed with it
    /// (HS512, claim <c>service: middleware</c>). It differs between staging and production. A secret, never logged.
    /// </summary>
    public string? PluginSecret { get; set; }

    public int MaxBodyBytes { get; set; } = MaxBodyBytesLimit;

    /// <summary>
    /// Which tenant serves each Remote ID: the vendor id Wasla gave Delivery Hero for a restaurant. The tenant's active
    /// Yemeksepeti connection must have the same Remote ID as its store id, or the request is refused.
    /// </summary>
    public List<YemeksepetiDirectVendor> Vendors { get; set; } = [];

    /// <summary>The problems that stop the processes from starting; empty when the settings can be used.</summary>
    public IReadOnlyList<string> Validate()
    {
        var failures = new List<string>();
        if (!Enabled)
            return failures;

        const string section = SectionName;
        if (string.IsNullOrWhiteSpace(PluginSecret) || PluginSecret.Trim().Length < 16)
            failures.Add($"{section}:PluginSecret must be set (at least 16 characters) when the receiver is enabled.");
        if (MaxBodyBytes is < 1024 or > MaxBodyBytesLimit)
            failures.Add($"{section}:MaxBodyBytes must be between 1024 and {MaxBodyBytesLimit}.");
        if (Vendors.Count == 0)
            failures.Add($"{section}:Vendors must name at least one Remote ID when the receiver is enabled.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Vendors.Count; i++)
        {
            var vendor = Vendors[i];
            if (string.IsNullOrWhiteSpace(vendor.RemoteId) || vendor.RemoteId.Length > 128 || vendor.RemoteId != vendor.RemoteId.Trim())
                failures.Add($"{section}:Vendors:{i}:RemoteId must be set, at most 128 characters, without surrounding spaces.");
            else if (!seen.Add(vendor.RemoteId))
                failures.Add($"{section}:Vendors:{i}:RemoteId is listed twice.");
            if (vendor.TenantId == Guid.Empty)
                failures.Add($"{section}:Vendors:{i}:TenantId must be set.");
        }

        return failures;
    }
}

/// <summary>One restaurant of the Direct flow: its Remote ID and the tenant that serves it.</summary>
public sealed class YemeksepetiDirectVendor
{
    public string RemoteId { get; set; } = string.Empty;

    public Guid TenantId { get; set; }
}
