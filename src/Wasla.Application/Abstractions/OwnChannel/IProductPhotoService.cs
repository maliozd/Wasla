namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The photos of the own channel's products in the panel (WAS-427). The caller checks the right and the role. Customers read
/// them through <see cref="IOwnChannelStorefront.ReadPhotoAsync"/>.
/// </summary>
public interface IProductPhotoService
{
    /// <summary>The product's photo without its pictures, or null when it has none.</summary>
    Task<ProductPhotoView?> GetAsync(Guid tenantId, Guid productId, CancellationToken ct);

    /// <summary>The version of every product's photo by product id. Products without a photo are not in it.</summary>
    Task<IReadOnlyDictionary<Guid, string>> ListVersionsAsync(Guid tenantId, CancellationToken ct);

    Task<ProductPhotoContent?> ReadAsync(Guid tenantId, Guid productId, ProductPhotoPicture picture, CancellationToken ct);

    /// <summary>
    /// Why <see cref="SaveAsync"/> would refuse the photo; null when it would not. So a product is not saved without the photo
    /// that came with it.
    /// </summary>
    /// <param name="productId">Null for a product that is not stored yet.</param>
    Task<ProductPhotoProblem?> CheckAsync(Guid tenantId, Guid? productId, ProductPhotoInput photo, CancellationToken ct);

    /// <summary>
    /// Stores the photo in place of any earlier one, without its metadata. The browser draws the pictures; this checks what
    /// arrived and does not trust it. A photo that is not stored changes nothing. The product is stored before its photo, so a
    /// database failure the caller can explain comes back as a problem; any other one is thrown.
    /// </summary>
    Task<ProductPhotoProblem?> SaveAsync(Guid tenantId, Guid productId, ProductPhotoInput photo, CancellationToken ct);

    /// <summary>Fails like <see cref="SaveAsync"/>.</summary>
    Task<ProductPhotoProblem?> RemoveAsync(Guid tenantId, Guid productId, CancellationToken ct);
}

/// <summary>Where the square is in the whole photo; see <c>CatalogProductPhoto</c> for the units.</summary>
public sealed record ProductPhotoCrop(int CenterX, int CenterY, int Zoom);

public sealed record ProductPhotoView(string Version, ProductPhotoCrop Crop);

public sealed record ProductPhotoContent(byte[] Content, string ContentType, string Version);

/// <param name="Source">The whole photo, scaled down to <c>ProductPhotoRules.SourceSide</c>.</param>
public sealed record ProductPhotoInput(byte[] Small, byte[] Large, byte[] Source, ProductPhotoCrop Crop);

public enum ProductPhotoPicture
{
    Small = 1,
    Large = 2,
    Source = 3
}

/// <summary>Why a photo was refused. Each has a text of its own, <c>OwnChannel.Photo.Problem.{name}</c>.</summary>
public enum ProductPhotoProblem
{
    /// <summary>It is no JPEG photo, or not a whole one.</summary>
    NotAPhoto = 1,

    /// <summary>A picture has another size than the browser gives it, or more bytes than one may have.</summary>
    WrongSize = 2,

    /// <summary>The restaurant's photos together may not take more room.</summary>
    NoRoom = 3,

    /// <summary>The database did not take the change, for example because it did not answer in time.</summary>
    NotStored = 4,

    /// <summary>The product was removed in the meantime. Said with the text of <see cref="CatalogProblem.NotFound"/>.</summary>
    ProductGone = 5
}
