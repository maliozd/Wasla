using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// The restaurant of a Trendyol GO seller and store (WAS-175). The index is not unique on purpose: two tenants may hold the
/// same store, and the receiver must see both to refuse to choose. <c>TenantId</c> is not a foreign key; every read joins
/// the active Orders tenants.
/// </summary>
public sealed class TrendyolGoWebhookRouteConfiguration : IEntityTypeConfiguration<TrendyolGoWebhookRoute>
{
    public void Configure(EntityTypeBuilder<TrendyolGoWebhookRoute> builder)
    {
        builder.ToTable("TrendyolGoWebhookRoutes");

        builder.HasKey(x => x.TenantId);
        builder.Property(x => x.TenantId).ValueGeneratedNever();
        builder.Property(x => x.SellerId).IsRequired().HasMaxLength(TrendyolGoWebhookRoute.IdentifierMaxLength);
        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(TrendyolGoWebhookRoute.IdentifierMaxLength);

        builder.HasIndex(x => new { x.SellerId, x.StoreId })
            .HasDatabaseName("IX_TrendyolGoWebhookRoutes_SellerId_StoreId");
    }
}

/// <summary>The Trendyol GO Meal webhook events of restaurants on Wasla (WAS-175): identifiers and processing state only.</summary>
public sealed class TrendyolGoWebhookEventConfiguration : IEntityTypeConfiguration<TrendyolGoWebhookEvent>
{
    /// <summary>One row per event, whatever the number of deliveries.</summary>
    internal const string DedupIndex = "IX_TrendyolGoWebhookEvents_DedupKey";

    public void Configure(EntityTypeBuilder<TrendyolGoWebhookEvent> builder)
    {
        builder.ToTable("TrendyolGoWebhookEvents");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.EventType).IsRequired().HasMaxLength(TrendyolGoWebhookEvent.EventTypeMaxLength);
        builder.Property(x => x.ExternalOrderId).IsRequired().HasMaxLength(TrendyolGoWebhookEvent.ExternalOrderIdMaxLength);
        builder.Property(x => x.DedupKey).IsRequired().HasMaxLength(TrendyolGoWebhookEvent.DedupKeyMaxLength);
        builder.Property(x => x.PackageStatus).HasMaxLength(TrendyolGoWebhookEvent.PackageStatusMaxLength);
        builder.Property(x => x.Status).HasConversion<int>();
        builder.Property(x => x.Outcome).HasMaxLength(TrendyolGoWebhookEvent.OutcomeMaxLength);
        builder.Property(x => x.LastError).HasMaxLength(TrendyolGoWebhookEvent.LastErrorMaxLength);

        builder.HasIndex(x => x.DedupKey).IsUnique().HasDatabaseName(DedupIndex);
        // Which restaurant a package belongs to, for the events that do not name the seller.
        builder.HasIndex(x => x.ExternalOrderId).HasDatabaseName("IX_TrendyolGoWebhookEvents_ExternalOrderId");
        // The processor's queue: due events by status and time.
        builder.HasIndex(x => new { x.Status, x.NextAttemptAtUtc }).HasDatabaseName("IX_TrendyolGoWebhookEvents_Status_NextAttemptAtUtc");
        // Old rows are deleted by this time.
        builder.HasIndex(x => x.ReceivedAtUtc).HasDatabaseName("IX_TrendyolGoWebhookEvents_ReceivedAtUtc");
    }
}
