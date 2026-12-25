using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>Orders for an unknown Remote ID (WAS-328): one row per Remote ID and middleware order id, identifiers only.</summary>
public sealed class YemeksepetiUnroutedOrderConfiguration : IEntityTypeConfiguration<YemeksepetiUnroutedOrder>
{
    public void Configure(EntityTypeBuilder<YemeksepetiUnroutedOrder> builder)
    {
        builder.ToTable("YemeksepetiUnroutedOrders");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.RemoteId).IsRequired().HasMaxLength(YemeksepetiUnroutedOrder.RemoteIdMaxLength);
        builder.Property(x => x.ExternalOrderId).IsRequired().HasMaxLength(YemeksepetiUnroutedOrder.ExternalOrderIdMaxLength);
        builder.Property(x => x.OrderCode).HasMaxLength(YemeksepetiUnroutedOrder.OrderCodeMaxLength);
        builder.Property(x => x.VendorCode).HasMaxLength(YemeksepetiUnroutedOrder.VendorCodeMaxLength);

        builder.HasIndex(x => new { x.RemoteId, x.ExternalOrderId })
            .IsUnique()
            .HasDatabaseName("IX_YemeksepetiUnroutedOrders_RemoteId_ExternalOrderId");

        builder.HasIndex(x => x.LastReceivedAtUtc)
            .HasDatabaseName("IX_YemeksepetiUnroutedOrders_LastReceivedAtUtc");
    }
}
