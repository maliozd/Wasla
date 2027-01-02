using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    /// <summary>
    /// SQL of the stored <see cref="Order.OrderedAt"/> column (WAS-125): the provider's creation time when it sent one,
    /// otherwise Wasla's first-import time. Unquoted names keep it valid on SQL Server and SQLite.
    /// </summary>
    internal const string OrderedAtSql = "COALESCE(CreatedAtPlatform, ReceivedAt)";

    internal const string CancellationMetadataCheckName = "CK_Orders_CancellationMetadata";

    /// <summary>
    /// WAS-200: an origin exists only on a Cancelled order, and a reason code always has an origin and its own order's
    /// platform. The explicit IS NOT NULL matters: a CHECK passes on UNKNOWN. Unquoted names keep it valid on SQL Server
    /// and SQLite.
    /// </summary>
    internal static readonly string CancellationMetadataCheckSql =
        $"(CancellationOrigin IS NULL OR InternalStatus = {(int)OrderStatus.Cancelled}) AND (" +
        "(CancellationReasonCode IS NULL AND CancellationReasonPlatform IS NULL) OR " +
        "(CancellationOrigin IS NOT NULL AND CancellationReasonCode IS NOT NULL " +
        "AND CancellationReasonPlatform IS NOT NULL AND CancellationReasonPlatform = Platform))";

    internal const string WaslaOrderNumberCheckName = "CK_Orders_WaslaOrderNumber";

    /// <summary>WAS-358: the number and its sequence are set together, and numbers start at 1.</summary>
    internal const string WaslaOrderNumberCheckSql =
        "(WaslaOrderNumber IS NULL AND WaslaOrderNumberSequence IS NULL) OR " +
        "(WaslaOrderNumber IS NOT NULL AND WaslaOrderNumberSequence IS NOT NULL AND WaslaOrderNumber >= 1)";

    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("Orders", t =>
        {
            t.HasCheckConstraint(CancellationMetadataCheckName, CancellationMetadataCheckSql);
            t.HasCheckConstraint(WaslaOrderNumberCheckName, WaslaOrderNumberCheckSql);
        });
        builder.HasKey(o => o.Id);

        builder.Property(o => o.ExternalOrderId).IsRequired().HasMaxLength(128);
        builder.Property(o => o.ExternalOrderCode).HasMaxLength(128);
        // WAS-353: no index and no uniqueness. Codes repeat over time, and the only search by it is the Orders list's.
        builder.Property(o => o.ShortOrderCode).HasMaxLength(OrderFieldLimits.ShortOrderCode);
        builder.Property(o => o.IdempotencyKey).IsRequired().HasMaxLength(88); // base64 of sha256
        builder.Property(o => o.PlatformStatus).HasMaxLength(64);

        // WAS-241: the store identity of the connection the order was imported under. The same lengths as
        // PlatformConnections.StoreId and SupplierId, so every stored connection value fits.
        builder.Property(o => o.StoreId).HasMaxLength(128);
        builder.Property(o => o.SupplierId).HasMaxLength(64);

        builder.Property(o => o.CustomerName).HasMaxLength(200);
        builder.Property(o => o.CustomerPhone).HasMaxLength(50);
        builder.Property(o => o.CustomerAddress).HasMaxLength(1000);
        builder.Property(o => o.CustomerNote).HasMaxLength(2000);
        // WAS-330: optional; ingestion trims, drops blanks and cuts longer values to these lengths.
        builder.Property(o => o.CustomerAddressDirections).HasMaxLength(OrderFieldLimits.AddressDirections);
        builder.Property(o => o.CustomerCallCode).HasMaxLength(OrderFieldLimits.CallCode);
        builder.Property(o => o.CustomerDoorCode).HasMaxLength(OrderFieldLimits.DoorCode);
        // WAS-365: optional; the provider client passes only values that fit.
        builder.Property(o => o.CustomerAddressStreet).HasMaxLength(ExternalAddressParts.StreetMaxLength);
        builder.Property(o => o.CustomerAddressHouseNumber).HasMaxLength(ExternalAddressParts.ShortPartMaxLength);
        builder.Property(o => o.CustomerAddressBuilding).HasMaxLength(ExternalAddressParts.BuildingMaxLength);
        builder.Property(o => o.CustomerAddressEntrance).HasMaxLength(ExternalAddressParts.ShortPartMaxLength);
        builder.Property(o => o.CustomerAddressFloor).HasMaxLength(ExternalAddressParts.ShortPartMaxLength);
        builder.Property(o => o.CustomerAddressFlat).HasMaxLength(ExternalAddressParts.ShortPartMaxLength);
        builder.Property(o => o.CustomerAddressArea).HasMaxLength(ExternalAddressParts.AreaMaxLength);
        builder.Property(o => o.CustomerAddressMainArea).HasMaxLength(ExternalAddressParts.AreaMaxLength);
        builder.Property(o => o.CustomerAddressCity).HasMaxLength(ExternalAddressParts.AreaMaxLength);
        builder.Property(o => o.CustomerAddressPostcode).HasMaxLength(ExternalAddressParts.ShortPartMaxLength);
        builder.Property(o => o.CustomerAddressMapUrl).HasMaxLength(ExternalAddressParts.MapUrlMaxLength);
        builder.Property(o => o.CustomerAddressLatitude).HasPrecision(9, ExternalAddressParts.LocationScale);
        builder.Property(o => o.CustomerAddressLongitude).HasPrecision(9, ExternalAddressParts.LocationScale);
        builder.Property(o => o.PickupCode).HasMaxLength(64);
        builder.Property(o => o.ChangeVersion).IsRequired();

        // Stored so the Orders list, Dashboard and Live Screen can sort, filter and count by it through an index.
        builder.Property(o => o.OrderedAt)
            .HasComputedColumnSql(OrderedAtSql, stored: true);

        builder.Property(o => o.TotalAmount).HasPrecision(18, 2);
        builder.Property(o => o.DeliveryFee).HasPrecision(18, 2);
        builder.Property(o => o.ServiceFee).HasPrecision(18, 2);
        builder.Property(o => o.VatAmount).HasPrecision(18, 2);
        builder.Property(o => o.DiscountAmount).HasPrecision(18, 2);
        builder.Property(o => o.CashGiven).HasPrecision(18, 2);

        builder.Property(o => o.TotalBeforeItemsChanged).HasPrecision(18, 2);

        // RawPayloadJson can be large - no max length constraint, let it be nvarchar(max).
        builder.Property(o => o.RawPayloadJson).HasColumnType("nvarchar(max)");

        builder.HasMany(o => o.Items)
            .WithOne(i => i.Order!)
            .HasForeignKey(i => i.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        // --- Indexes ---

        // Idempotency: unique. This is THE index that makes upsert safe.
        builder.HasIndex(o => o.IdempotencyKey)
            .IsUnique()
            .HasDatabaseName("IX_Orders_IdempotencyKey");

        // Also useful for admin lookup by (platform, external id).
        builder.HasIndex(o => new { o.Platform, o.ExternalOrderId })
            .IsUnique()
            .HasDatabaseName("IX_Orders_Platform_ExternalOrderId");

        // WAS-358: a number belongs to one order within its sequence. Not an order identity: a clash here is a failure,
        // never "this order already exists" (OrderIngestion.IsOrderIdentityConflict). Number first, for the search by it.
        builder.HasIndex(o => new { o.WaslaOrderNumber, o.WaslaOrderNumberSequence })
            .IsUnique()
            .HasFilter("[WaslaOrderNumber] IS NOT NULL")
            .HasDatabaseName("IX_Orders_WaslaOrderNumber");

        // Dashboard / list view: "recent orders"
        builder.HasIndex(o => o.ReceivedAt)
            .IsDescending()
            .HasDatabaseName("IX_Orders_ReceivedAt");

        // Filter by status + recency
        builder.HasIndex(o => new { o.InternalStatus, o.ReceivedAt })
            .HasDatabaseName("IX_Orders_InternalStatus_ReceivedAt");

        // Orders list default sort and date filter, Dashboard and Live Screen "today" (WAS-125).
        builder.HasIndex(o => o.OrderedAt)
            .IsDescending()
            .HasDatabaseName("IX_Orders_OrderedAt");

        // WAS-369: the nightly removal of customer data reads only orders that still have it, oldest first. Once the backlog
        // is done the index holds the last weeks and the orders that never ended, however long the history is.
        builder.HasIndex(o => o.OrderedAt, "IX_Orders_OrderedAt_CustomerDataKept")
            .HasFilter("[CustomerDataRemovedAt] IS NULL");

        // WAS-178: the Worker's recovery reads only the few orders with pending automation, never the whole table.
        builder.HasIndex(o => o.AutoApproveState)
            .HasFilter("[AutoApproveState] IS NOT NULL")
            .HasDatabaseName("IX_Orders_AutoApproveState");

        builder.HasIndex(o => o.FirstReceiptDue)
            .HasFilter("[FirstReceiptDue] = 1")
            .HasDatabaseName("IX_Orders_FirstReceiptDue");
        builder.HasIndex(o => o.ChangedReceiptDue)
            .HasFilter("[ChangedReceiptDue] = 1")
            .HasDatabaseName("IX_Orders_ChangedReceiptDue");
        // WAS-375: what the Worker follows up in every pass, for the few orders that have it.
        builder.HasIndex(o => o.PackageStepDue)
            .HasFilter("[PackageStepDue] IS NOT NULL")
            .HasDatabaseName("IX_Orders_PackageStepDue");
        builder.HasIndex(o => o.ItemRemovalState)
            .HasFilter("[ItemRemovalState] IS NOT NULL")
            .HasDatabaseName("IX_Orders_ItemRemovalState");
    }
}
