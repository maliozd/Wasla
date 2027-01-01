using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IProductPhotoService"/> (WAS-427).</summary>
internal sealed class ProductPhotoService(ITenantDbContextFactory tenants, ILogger<ProductPhotoService> logger) : IProductPhotoService
{
    private const long RestaurantBytes = ProductPhotoRules.RestaurantMegabytes * 1024L * 1024L;

    public async Task<ProductPhotoView?> GetAsync(Guid tenantId, Guid productId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await db.CatalogProductPhotos.AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => new ProductPhotoView(p.Version, new ProductPhotoCrop(p.CenterX, p.CenterY, p.Zoom)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> ListVersionsAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await db.CatalogProductPhotos.AsNoTracking()
            .Select(p => new { p.Id, p.Version })
            .ToDictionaryAsync(p => p.Id, p => p.Version, ct)
            .ConfigureAwait(false);
    }

    public async Task<ProductPhotoContent?> ReadAsync(Guid tenantId, Guid productId, ProductPhotoPicture picture, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await ReadAsync(db.CatalogProductPhotos.Where(p => p.Id == productId), picture, ct).ConfigureAwait(false);
    }

    public async Task<ProductPhotoProblem?> CheckAsync(Guid tenantId, Guid? productId, ProductPhotoInput photo, CancellationToken ct)
    {
        if (ProductPhotoRules.Check(photo, out var pictures) is { } problem)
            return problem;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await HasRoomAsync(db, productId, Bytes(pictures), ct).ConfigureAwait(false) ? null : ProductPhotoProblem.NoRoom;
    }

    public async Task<ProductPhotoProblem?> SaveAsync(Guid tenantId, Guid productId, ProductPhotoInput photo, CancellationToken ct)
    {
        if (ProductPhotoRules.Check(photo, out var pictures) is { } problem)
            return problem;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var bytes = Bytes(pictures);
        if (!await HasRoomAsync(db, productId, bytes, ct).ConfigureAwait(false))
            return ProductPhotoProblem.NoRoom;

        var row = new CatalogProductPhoto
        {
            Id = productId,
            Small = pictures[0].Content,
            Large = pictures[1].Content,
            Source = pictures[2].Content,
            CenterX = photo.Crop.CenterX,
            CenterY = photo.Crop.CenterY,
            Zoom = photo.Crop.Zoom,
            Bytes = bytes,
            Version = VersionOf(pictures[0].Content, pictures[1].Content)
        };
        // In place, so that replacing a photo does not read the old pictures first.
        var replaced = await db.CatalogProductPhotos.Where(p => p.Id == productId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Small, row.Small)
                .SetProperty(p => p.Large, row.Large)
                .SetProperty(p => p.Source, row.Source)
                .SetProperty(p => p.CenterX, row.CenterX)
                .SetProperty(p => p.CenterY, row.CenterY)
                .SetProperty(p => p.Zoom, row.Zoom)
                .SetProperty(p => p.Bytes, row.Bytes)
                .SetProperty(p => p.Version, row.Version)
                .SetProperty(p => p.UpdatedAt, row.UpdatedAt), ct)
            .ConfigureAwait(false);
        if (replaced == 0)
        {
            db.CatalogProductPhotos.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        logger.LogInformation("Product photo stored. TenantId={TenantId}, ProductId={ProductId}, Bytes={Bytes}", tenantId, productId, bytes);
        return null;
    }

    public async Task RemoveAsync(Guid tenantId, Guid productId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await db.CatalogProductPhotos.Where(p => p.Id == productId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One picture of the photo in <paramref name="photo"/>; the others are not read.</summary>
    internal static async Task<ProductPhotoContent?> ReadAsync(IQueryable<CatalogProductPhoto> photo, ProductPhotoPicture picture, CancellationToken ct) =>
        await (picture switch
        {
            ProductPhotoPicture.Small => photo.Select(p => new ProductPhotoContent(p.Small, ProductPhotoImage.ContentType, p.Version)),
            ProductPhotoPicture.Large => photo.Select(p => new ProductPhotoContent(p.Large, ProductPhotoImage.ContentType, p.Version)),
            ProductPhotoPicture.Source => photo.Select(p => new ProductPhotoContent(p.Source, ProductPhotoImage.ContentType, p.Version)),
            _ => throw new ArgumentOutOfRangeException(nameof(picture), picture, "Unknown picture of a product photo.")
        }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private static async Task<bool> HasRoomAsync(TenantDbContext db, Guid? productId, int bytes, CancellationToken ct) =>
        await db.CatalogProductPhotos.Where(p => p.Id != productId).SumAsync(p => (long)p.Bytes, ct).ConfigureAwait(false) + bytes <= RestaurantBytes;

    private static int Bytes(CleanPhoto[] pictures) => pictures.Sum(p => p.Content.Length);

    private static string VersionOf(byte[] small, byte[] large) =>
        Convert.ToHexString(SHA256.HashData([.. small, .. large]), 0, 16).ToLowerInvariant();
}
