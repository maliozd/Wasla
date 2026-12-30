using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Application.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>The branch status history (WAS-282). Unquoted column names keep the check valid on SQL Server and SQLite.</summary>
public class PlatformBranchStatusPeriodConfiguration : IEntityTypeConfiguration<PlatformBranchStatusPeriod>
{
    internal const string CurrentIndex = "IX_PlatformBranchStatusPeriods_Current";
    internal const string PlatformUntilIndex = "IX_PlatformBranchStatusPeriods_Platform_Until";
    internal const string CheckName = "CK_PlatformBranchStatusPeriods_Period";

    internal static readonly string CheckSql =
        $"Status IN ({(int)PlatformTargetStatus.Open}, {(int)PlatformTargetStatus.Closed}, {(int)PlatformTargetStatus.Unrecognized}) AND Until >= StartedAt";

    public void Configure(EntityTypeBuilder<PlatformBranchStatusPeriod> builder)
    {
        builder.ToTable("PlatformBranchStatusPeriods", table => table.HasCheckConstraint(CheckName, CheckSql));
        builder.HasKey(p => p.Id);
        builder.Property(p => p.StoreId).IsRequired().HasMaxLength(PlatformCommandSchema.StoreIdLength);
        builder.Property(p => p.WorkingHours).HasMaxLength(BranchWorkingHours.MaxLength);

        // Two Workers, or a Worker and a screen, that see a change at once: only one of them starts the next stretch.
        builder.HasIndex(p => p.ConnectionId)
            .IsUnique()
            .HasFilter("[IsCurrent] = 1")
            .HasDatabaseName(CurrentIndex);
        builder.HasIndex(p => new { p.Platform, p.Until }).HasDatabaseName(PlatformUntilIndex);
    }
}
