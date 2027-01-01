using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// Acceptances of the terms of use (WAS-314). No foreign key to the registration or the tenant: the record stays when
/// they are deleted. The lengths are those of the registration the values come from.
/// </summary>
public sealed class TermsAcceptanceConfiguration : IEntityTypeConfiguration<TermsAcceptance>
{
    public void Configure(EntityTypeBuilder<TermsAcceptance> builder)
    {
        builder.ToTable("TermsAcceptances");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.BusinessName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.PrimaryDomain).IsRequired().HasMaxLength(255);
        builder.Property(x => x.AcceptedByName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.AcceptedByEmail).IsRequired().HasMaxLength(256);
        builder.Property(x => x.TermsVersion).IsRequired().HasMaxLength(20);
        builder.Property(x => x.PrivacyNoticeVersion).IsRequired().HasMaxLength(20);

        builder.HasIndex(x => x.PendingRegistrationId).HasDatabaseName("IX_TermsAcceptances_PendingRegistrationId");
        builder.HasIndex(x => x.PrimaryDomain).HasDatabaseName("IX_TermsAcceptances_PrimaryDomain");
    }
}
