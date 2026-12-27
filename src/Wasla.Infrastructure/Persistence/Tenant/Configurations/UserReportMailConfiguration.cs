using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>One row of report email settings per user (WAS-215).</summary>
public class UserReportMailSettingsConfiguration : IEntityTypeConfiguration<UserReportMailSettings>
{
    internal const string UserIndex = "IX_UserReportMailSettings_UserId";

    public void Configure(EntityTypeBuilder<UserReportMailSettings> builder)
    {
        builder.ToTable("UserReportMailSettings");
        builder.HasKey(s => s.Id);
        builder.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade).IsRequired();
        builder.HasIndex(s => s.UserId).IsUnique().HasDatabaseName(UserIndex);
    }
}

/// <summary>The report emails that were due (WAS-215); the unique index keeps a period from being sent to a user twice.</summary>
public class UserReportMailConfiguration : IEntityTypeConfiguration<UserReportMail>
{
    internal const string PeriodIndex = "IX_UserReportMails_UserId_PeriodStart_PeriodEnd";
    internal const string OpenIndex = "IX_UserReportMails_Status_NextAttemptAtUtc";
    internal const int LastFailureLength = 40;

    public void Configure(EntityTypeBuilder<UserReportMail> builder)
    {
        builder.ToTable("UserReportMails");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.LastFailure).HasMaxLength(LastFailureLength);
        builder.HasOne(m => m.User).WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade).IsRequired();
        builder.HasIndex(m => new { m.UserId, m.PeriodStart, m.PeriodEnd }).IsUnique().HasDatabaseName(PeriodIndex);
        builder.HasIndex(m => new { m.Status, m.NextAttemptAtUtc }).HasDatabaseName(OpenIndex);
    }
}
