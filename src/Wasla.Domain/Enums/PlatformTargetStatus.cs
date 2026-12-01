namespace Wasla.Domain.Enums;

/// <summary>
/// The status of a branch or product on a food platform, as Wasla stores it (WAS-261, M1). A store target uses
/// <see cref="Open"/> and <see cref="Closed"/>; a product target uses <see cref="Active"/> and <see cref="Passive"/>.
/// The database refuses any other pairing. Numbers are stored and never reused.
/// </summary>
public enum PlatformTargetStatus
{
    /// <summary>The branch takes orders.</summary>
    Open = 1,

    /// <summary>The branch does not take orders.</summary>
    Closed = 2,

    /// <summary>The product is on sale.</summary>
    Active = 3,

    /// <summary>The product is not on sale.</summary>
    Passive = 4,

    /// <summary>
    /// The provider returned a status Wasla does not recognize. Only ever an observed or read-back value, never a
    /// requested one, and never mapped to one of the other values. Wasla stores no provider text.
    /// </summary>
    Unrecognized = 5
}
