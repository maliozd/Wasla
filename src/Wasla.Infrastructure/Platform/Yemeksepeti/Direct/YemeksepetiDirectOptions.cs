namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// The Yemeksepeti Direct-flow receiver (WAS-306): the plugin endpoints the Delivery Hero POS middleware calls. Section
/// <c>YemeksepetiDirect</c>, read by Wasla.Api. While <see cref="Enabled"/> is false the endpoints answer 404. Which
/// tenant serves a Remote ID is not configuration: it is each restaurant's Yemeksepeti setup in CentralDb (WAS-328).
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

        return failures;
    }
}
