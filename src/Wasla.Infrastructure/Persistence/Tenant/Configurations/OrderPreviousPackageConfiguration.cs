using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

public class OrderPreviousPackageConfiguration : IEntityTypeConfiguration<OrderPreviousPackage>
{
    public void Configure(EntityTypeBuilder<OrderPreviousPackage> builder)
    {
        builder.ToTable("OrderPreviousPackages");
        builder.HasKey(p => new { p.Platform, p.ExternalOrderId });
        builder.Property(p => p.ExternalOrderId).HasMaxLength(128);
        builder.HasOne(p => p.Order).WithMany().HasForeignKey(p => p.OrderId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(p => p.OrderId).HasDatabaseName("IX_OrderPreviousPackages_OrderId");
    }
}
