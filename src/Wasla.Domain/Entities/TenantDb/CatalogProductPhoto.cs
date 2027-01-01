using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// The photo of a <see cref="CatalogProduct"/> on the restaurant's own order page (WAS-427); its id is the product's. It has a
/// table of its own and the product has no reference to it, so reading the menu never loads a picture. All three pictures are
/// JPEG without metadata.
/// </summary>
public sealed class CatalogProductPhoto : BaseEntity
{
    /// <summary>The chosen square in the size of a menu row.</summary>
    public byte[] Small { get; set; } = [];

    /// <summary>The chosen square in the size of the product window.</summary>
    public byte[] Large { get; set; } = [];

    /// <summary>The whole photo, scaled down. Only the panel reads it, to choose another square later.</summary>
    public byte[] Source { get; set; } = [];

    /// <summary>The middle of the square in the whole photo, in ten-thousandths of its width and height.</summary>
    public int CenterX { get; set; }
    public int CenterY { get; set; }

    /// <summary>In percent: at 100 the square is as large as the photo allows, at 200 half of that.</summary>
    public int Zoom { get; set; }

    /// <summary>The bytes of the three pictures together, for the restaurant's limit.</summary>
    public int Bytes { get; set; }

    /// <summary>A hash of the two squares; it is part of the photo's address, so that a browser may keep it for good.</summary>
    public string Version { get; set; } = string.Empty;
}
