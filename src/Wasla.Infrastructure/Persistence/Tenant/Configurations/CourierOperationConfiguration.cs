using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>
/// The operations of couriers' phones (WAS-428). The unique number is the last guard of "the same number counts once", and
/// the filtered unique index that of "one report waits per package", in every process.
/// </summary>
public class CourierOperationConfiguration : IEntityTypeConfiguration<CourierOperation>
{
    internal const int HashLength = 32;
    internal const string NumberIndex = "IX_CourierOperations_CourierId_OperationId";
    internal const string WaitingIndex = "IX_CourierOperations_DeliveryId_Waiting";
    internal const string DueCheck = "CK_CourierOperations_Due";

    private static readonly string Waiting = ((int)CourierOperationState.Waiting).ToString(CultureInfo.InvariantCulture);
    private static readonly string Recorded = ((int)CourierOperationState.Recorded).ToString(CultureInfo.InvariantCulture);

    /// <summary>A time to act is there exactly while there is something left to do.</summary>
    internal static readonly string DueSql =
        $"(State IN ({Waiting}, {Recorded}) AND DueAt IS NOT NULL) OR (State NOT IN ({Waiting}, {Recorded}) AND DueAt IS NULL)";

    public void Configure(EntityTypeBuilder<CourierOperation> builder)
    {
        builder.ToTable("CourierOperations", table => table.HasCheckConstraint(DueCheck, DueSql));
        builder.HasKey(operation => operation.Id);
        builder.Property(operation => operation.Id).ValueGeneratedOnAdd();
        builder.Property(operation => operation.ContentHash).HasMaxLength(HashLength).IsFixedLength();

        builder.HasOne<Courier>().WithMany().HasForeignKey(operation => operation.CourierId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Delivery>().WithMany().HasForeignKey(operation => operation.DeliveryId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(operation => new { operation.CourierId, operation.OperationId }).IsUnique().HasDatabaseName(NumberIndex);
        builder.HasIndex(operation => operation.DeliveryId)
            .IsUnique()
            .HasFilter($"[State] = {Waiting}")
            .HasDatabaseName(WaitingIndex);
        // Everything the Worker's search for due reports reads, so that it never looks at a row which another step is changing.
        builder.HasIndex(operation => new { operation.State, operation.DueAt }).HasFilter("[DueAt] IS NOT NULL");
    }
}
