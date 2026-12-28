using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>
/// Names, lengths, filters and check constraints of the courier delivery tables (WAS-373). The two filtered unique indexes
/// are the last guard of "one order is with one courier at a time" and "a courier has one open trip", in every process.
/// </summary>
internal static class DeliverySchema
{
    internal const string OpenDeliveryIndex = "IX_Deliveries_OrderId_Open";
    internal const string AttemptIndex = "IX_Deliveries_OrderId_Attempt";
    internal const string OpenTripIndex = "IX_DeliveryTrips_CourierId_Open";

    internal const string StatusCheck = "CK_Deliveries_Status";
    internal const string TripCheck = "CK_Deliveries_Trip";
    internal const string ReasonCheck = "CK_Deliveries_Reasons";

    private static readonly string OnTheWay = Number(DeliveryStatus.OnTheWay);
    private static readonly string Undelivered = Number(DeliveryStatus.Undelivered);
    private static readonly string Refused = Number(DeliveryStatus.Refused);

    internal static readonly string OpenDeliveryFilter = $"[Status] IN ({Number(DeliveryStatus.Assigned)}, {OnTheWay})";
    internal const string OpenTripFilter = "[EndedAt] IS NULL";

    internal static readonly string StatusSql =
        $"Status IN ({string.Join(", ", Enum.GetValues<DeliveryStatus>().Select(Number))})";

    /// <summary>A package on the way belongs to a trip.</summary>
    internal static readonly string TripSql = $"Status <> {OnTheWay} OR TripId IS NOT NULL";

    /// <summary>A reason is there exactly for the status it explains.</summary>
    internal static readonly string ReasonSql =
        $"((Status = {Undelivered} AND UndeliveredReason IS NOT NULL) OR (Status <> {Undelivered} AND UndeliveredReason IS NULL)) AND " +
        $"((Status = {Refused} AND RefusalReason IS NOT NULL) OR (Status <> {Refused} AND RefusalReason IS NULL))";

    private static string Number(DeliveryStatus status) => ((int)status).ToString(CultureInfo.InvariantCulture);
}

public class CourierConfiguration : IEntityTypeConfiguration<Courier>
{
    public void Configure(EntityTypeBuilder<Courier> builder)
    {
        builder.ToTable("Couriers");
        builder.HasKey(courier => courier.Id);
        builder.Property(courier => courier.Name).IsRequired().HasMaxLength(CourierLimits.NameLength);
        builder.Property(courier => courier.PhoneNumber).HasMaxLength(CourierLimits.PhoneDigits);
    }
}

public class DeliveryTripConfiguration : IEntityTypeConfiguration<DeliveryTrip>
{
    public void Configure(EntityTypeBuilder<DeliveryTrip> builder)
    {
        builder.ToTable("DeliveryTrips");
        builder.HasKey(trip => trip.Id);
        builder.HasOne<Courier>().WithMany().HasForeignKey(trip => trip.CourierId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(trip => new { trip.CourierId, trip.StartedAt });
        builder.HasIndex(trip => trip.CourierId)
            .IsUnique()
            .HasFilter(DeliverySchema.OpenTripFilter)
            .HasDatabaseName(DeliverySchema.OpenTripIndex);
    }
}

public class DeliveryConfiguration : IEntityTypeConfiguration<Delivery>
{
    public void Configure(EntityTypeBuilder<Delivery> builder)
    {
        builder.ToTable("Deliveries", table =>
        {
            table.HasCheckConstraint(DeliverySchema.StatusCheck, DeliverySchema.StatusSql);
            table.HasCheckConstraint(DeliverySchema.TripCheck, DeliverySchema.TripSql);
            table.HasCheckConstraint(DeliverySchema.ReasonCheck, DeliverySchema.ReasonSql);
        });
        builder.HasKey(delivery => delivery.Id);

        builder.HasOne<Order>().WithMany().HasForeignKey(delivery => delivery.OrderId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Courier>().WithMany().HasForeignKey(delivery => delivery.CourierId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DeliveryTrip>().WithMany().HasForeignKey(delivery => delivery.TripId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(delivery => delivery.OrderId)
            .IsUnique()
            .HasFilter(DeliverySchema.OpenDeliveryFilter)
            .HasDatabaseName(DeliverySchema.OpenDeliveryIndex);
        builder.HasIndex(delivery => new { delivery.OrderId, delivery.Attempt })
            .IsUnique()
            .HasDatabaseName(DeliverySchema.AttemptIndex);
        builder.HasIndex(delivery => new { delivery.CourierId, delivery.Status });
        builder.HasIndex(delivery => delivery.TripId);
    }
}

public class DeliveryEventConfiguration : IEntityTypeConfiguration<DeliveryEvent>
{
    public void Configure(EntityTypeBuilder<DeliveryEvent> builder)
    {
        builder.ToTable("DeliveryEvents");
        builder.HasKey(change => change.Id);
        builder.Property(change => change.Id).ValueGeneratedOnAdd();
        builder.HasOne<Delivery>().WithMany().HasForeignKey(change => change.DeliveryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(change => new { change.DeliveryId, change.Id });
    }
}
