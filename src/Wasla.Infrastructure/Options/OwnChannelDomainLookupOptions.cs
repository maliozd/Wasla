namespace Wasla.Infrastructure.Options;

/// <summary>Asking the registries whether a domain name is taken (WAS-424), apart from the channel's release switch.</summary>
public sealed class OwnChannelDomainLookupOptions
{
    public const string SectionName = "Wasla:OwnChannel:DomainLookup";

    /// <summary>
    /// Whether the .tr registry is asked. Off by default: its published rules neither allow nor forbid questions sent by a
    /// program, and only the product owner turns it on. Without it a .tr name can still be requested, unchecked.
    /// </summary>
    public bool TrEnabled { get; set; }
}
