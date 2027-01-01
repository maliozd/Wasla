using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

public sealed class CatalogProductPhotoConfiguration : IEntityTypeConfiguration<CatalogProductPhoto>
{
    public void Configure(EntityTypeBuilder<CatalogProductPhoto> builder)
    {
        builder.ToTable("CatalogProductPhotos");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Small).IsRequired();
        builder.Property(p => p.Large).IsRequired();
        builder.Property(p => p.Source).IsRequired();
        builder.Property(p => p.Version).IsRequired().HasMaxLength(64);
        // One photo for a product, and it goes with the product.
        builder.HasOne<CatalogProduct>().WithOne().HasForeignKey<CatalogProductPhoto>(p => p.Id).OnDelete(DeleteBehavior.Cascade);
    }
}
