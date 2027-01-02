using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

public sealed class OwnChannelSettingsConfiguration : IEntityTypeConfiguration<OwnChannelSettings>
{
    public void Configure(EntityTypeBuilder<OwnChannelSettings> builder)
    {
        builder.ToTable("OwnChannelSettings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.MealCards).IsRequired().HasMaxLength(50);
        builder.Property(s => s.ContactPhone).IsRequired().HasMaxLength(OwnChannelLimits.ContactPhone);
        builder.Property(s => s.PickupAddress).IsRequired().HasMaxLength(OwnChannelLimits.PickupAddress);
        builder.Property(s => s.DeliveryFee).HasPrecision(18, 2);
        builder.Property(s => s.MinimumDeliveryAmount).HasPrecision(18, 2);
        builder.Property(s => s.DeliveryAreas).IsRequired();
        builder.Property(s => s.OpeningHours).IsRequired().HasMaxLength(200);
    }
}

public sealed class CatalogCategoryConfiguration : IEntityTypeConfiguration<CatalogCategory>
{
    public void Configure(EntityTypeBuilder<CatalogCategory> builder)
    {
        builder.ToTable("CatalogCategories");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Name).IsRequired().HasMaxLength(OwnChannelLimits.CategoryName);
    }
}

public sealed class CatalogProductConfiguration : IEntityTypeConfiguration<CatalogProduct>
{
    public void Configure(EntityTypeBuilder<CatalogProduct> builder)
    {
        builder.ToTable("CatalogProducts");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Name).IsRequired().HasMaxLength(OwnChannelLimits.ProductName);
        builder.Property(p => p.Description).HasMaxLength(OwnChannelLimits.ProductDescription);
        builder.Property(p => p.Price).HasPrecision(18, 2);
        builder.Property(p => p.Version).IsConcurrencyToken();
        // A category is removed only when it is empty.
        builder.HasOne(p => p.Category).WithMany(c => c.Products).HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class CatalogOptionGroupConfiguration : IEntityTypeConfiguration<CatalogOptionGroup>
{
    public void Configure(EntityTypeBuilder<CatalogOptionGroup> builder)
    {
        builder.ToTable("CatalogOptionGroups");
        builder.HasKey(g => g.Id);
        builder.Property(g => g.Id).ValueGeneratedNever();
        builder.Property(g => g.Name).IsRequired().HasMaxLength(OwnChannelLimits.OptionName);
        builder.HasOne(g => g.Product).WithMany(p => p.OptionGroups).HasForeignKey(g => g.ProductId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class CatalogOptionConfiguration : IEntityTypeConfiguration<CatalogOption>
{
    public void Configure(EntityTypeBuilder<CatalogOption> builder)
    {
        builder.ToTable("CatalogOptions");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Id).ValueGeneratedNever();
        builder.Property(o => o.Name).IsRequired().HasMaxLength(OwnChannelLimits.OptionName);
        builder.Property(o => o.ExtraPrice).HasPrecision(18, 2);
        builder.HasOne(o => o.Group).WithMany(g => g.Options).HasForeignKey(o => o.GroupId).OnDelete(DeleteBehavior.Cascade);
    }
}
