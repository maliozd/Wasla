using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>Column lengths of the refund tables (WAS-379). A longer text is cut; a longer id is never stored, because a cut one names something else.</summary>
internal static class OrderRefundSchema
{
    internal const int IdLength = 128;
    internal const int OrderNumberLength = 128;
    internal const int ProductNameLength = 300;
    internal const int ReasonTextLength = 200;
    internal const int NoteLength = 2000;

    internal const string RequestIndex = "IX_OrderRefundRequests_Platform_ExternalRequestId";
    internal const string ItemIndex = "IX_OrderRefundItems_RequestId_ExternalItemId";
}

public class OrderRefundRequestConfiguration : IEntityTypeConfiguration<OrderRefundRequest>
{
    public void Configure(EntityTypeBuilder<OrderRefundRequest> builder)
    {
        builder.ToTable("OrderRefundRequests");
        builder.HasKey(request => request.Id);
        builder.Property(request => request.ExternalRequestId).IsRequired().HasMaxLength(OrderRefundSchema.IdLength);
        builder.Property(request => request.OrderNumber).HasMaxLength(OrderRefundSchema.OrderNumberLength);
        builder.Property(request => request.TotalAmount).HasPrecision(18, 2);

        builder.HasOne<Order>().WithMany().HasForeignKey(request => request.OrderId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(request => request.Items).WithOne().HasForeignKey(item => item.RequestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(request => new { request.Platform, request.ExternalRequestId })
            .IsUnique()
            .HasDatabaseName(OrderRefundSchema.RequestIndex);
        builder.HasIndex(request => request.OrderId);
        // The Live Screen, Orders and the Panel ask for the requests of the last hours.
        builder.HasIndex(request => request.OpenedAt);
    }
}

public class OrderRefundItemConfiguration : IEntityTypeConfiguration<OrderRefundItem>
{
    public void Configure(EntityTypeBuilder<OrderRefundItem> builder)
    {
        builder.ToTable("OrderRefundItems");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.ExternalItemId).IsRequired().HasMaxLength(OrderRefundSchema.IdLength);
        builder.Property(item => item.ProductName).HasMaxLength(OrderRefundSchema.ProductNameLength);
        builder.Property(item => item.Amount).HasPrecision(18, 2);
        builder.Property(item => item.ReasonText).HasMaxLength(OrderRefundSchema.ReasonTextLength);
        builder.Property(item => item.CustomerNote).HasMaxLength(OrderRefundSchema.NoteLength);
        builder.Property(item => item.AnswerSentAt).IsConcurrencyToken();

        builder.HasIndex(item => new { item.RequestId, item.ExternalItemId })
            .IsUnique()
            .HasDatabaseName(OrderRefundSchema.ItemIndex);
    }
}
