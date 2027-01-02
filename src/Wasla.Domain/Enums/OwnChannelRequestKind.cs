namespace Wasla.Domain.Enums;

/// <summary>What a business asks the Wasla team for in its own order channel (WAS-410).</summary>
public enum OwnChannelRequestKind
{
    /// <summary>To publish its order page for the first time.</summary>
    Publish = 1,

    /// <summary>To use a domain of its own for that page (WAS-424).</summary>
    Domain = 2
}
