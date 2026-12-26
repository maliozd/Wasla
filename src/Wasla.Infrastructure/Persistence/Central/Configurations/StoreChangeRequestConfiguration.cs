using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// Store change requests (WAS-347). A tenant has at most one open request per platform: the filtered unique index refuses
/// a second one, also when two requests are sent at the same moment. <c>TenantId</c> is not a foreign key, as for the
/// Yemeksepeti setups.
/// </summary>
public sealed class StoreChangeRequestConfiguration : IEntityTypeConfiguration<StoreChangeRequest>
{
    public void Configure(EntityTypeBuilder<StoreChangeRequest> builder)
    {
        builder.ToTable("StoreChangeRequests");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.CurrentStoreId).IsRequired().HasMaxLength(StoreChangeRequest.StoreIdMaxLength);
        builder.Property(x => x.CurrentSupplierId).HasMaxLength(StoreChangeRequest.SupplierIdMaxLength);
        builder.Property(x => x.CurrentReference).HasMaxLength(StoreChangeRequest.ReferenceMaxLength);
        builder.Property(x => x.RequestedStoreId).IsRequired().HasMaxLength(StoreChangeRequest.StoreIdMaxLength);
        builder.Property(x => x.RequestedSupplierId).HasMaxLength(StoreChangeRequest.SupplierIdMaxLength);
        builder.Property(x => x.RequestedReference).HasMaxLength(StoreChangeRequest.ReferenceMaxLength);
        builder.Property(x => x.Reason).IsRequired().HasMaxLength(StoreChangeRequest.ReasonMaxLength);
        builder.Property(x => x.DecisionNote).HasMaxLength(StoreChangeRequest.DecisionNoteMaxLength);

        builder.HasIndex(x => new { x.TenantId, x.Platform })
            .IsUnique()
            .HasFilter("[Status] = 0")
            .HasDatabaseName(OpenRequestIndex);

        builder.HasIndex(x => new { x.TenantId, x.ConnectionId, x.RequestedAtUtc })
            .HasDatabaseName("IX_StoreChangeRequests_TenantId_ConnectionId_RequestedAtUtc");

        builder.HasIndex(x => new { x.Status, x.RequestedAtUtc })
            .HasDatabaseName("IX_StoreChangeRequests_Status_RequestedAtUtc");
    }

    /// <summary>One open request per tenant and platform.</summary>
    internal const string OpenRequestIndex = "IX_StoreChangeRequests_TenantId_Platform_Open";
}
