using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>The history of the courier packages (WAS-381), read per tenant in the order it happened.</summary>
public sealed class CourierPackageChangeConfiguration : IEntityTypeConfiguration<CourierPackageChange>
{
    public void Configure(EntityTypeBuilder<CourierPackageChange> builder)
    {
        builder.ToTable("CourierPackageChanges");
        builder.HasKey(change => change.Id);
        builder.Property(change => change.Id).ValueGeneratedOnAdd();
        builder.Property(change => change.Before).HasConversion<int>();
        builder.Property(change => change.After).HasConversion<int>();
        builder.Property(change => change.ActorKind).HasConversion<int>();
        builder.HasIndex(change => new { change.TenantId, change.Id });
    }
}

/// <summary>
/// The phone access of couriers (WAS-381). The unique indexes make a code or a token find one courier across all tenants,
/// and keep one row per courier. Deleted with the tenant.
/// </summary>
public sealed class CourierPhoneConfiguration : IEntityTypeConfiguration<CourierPhone>
{
    internal const int SecretHashLength = 88;
    internal const int DigitsHashLength = 32;

    public void Configure(EntityTypeBuilder<CourierPhone> builder)
    {
        builder.ToTable("CourierPhones");
        builder.HasKey(phone => phone.Id);
        builder.Property(phone => phone.QrSecretHash).HasMaxLength(SecretHashLength);
        builder.Property(phone => phone.DigitsHash).HasMaxLength(DigitsHashLength).IsFixedLength();
        builder.Property(phone => phone.TokenHash).HasMaxLength(SecretHashLength);

        builder.HasOne(phone => phone.Tenant)
            .WithMany()
            .HasForeignKey(phone => phone.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(phone => new { phone.TenantId, phone.CourierId }).IsUnique();
        builder.HasIndex(phone => phone.QrSecretHash).IsUnique().HasFilter("[QrSecretHash] IS NOT NULL");
        builder.HasIndex(phone => phone.DigitsHash).IsUnique().HasFilter("[DigitsHash] IS NOT NULL");
        builder.HasIndex(phone => phone.TokenHash).IsUnique().HasFilter("[TokenHash] IS NOT NULL");
    }
}

/// <summary>The counters of wrong typed courier codes (WAS-381): keyed by a 32-byte hash, with an index for their cleanup.</summary>
public sealed class CourierCodeTriesConfiguration : IEntityTypeConfiguration<CourierCodeTries>
{
    public void Configure(EntityTypeBuilder<CourierCodeTries> builder)
    {
        builder.ToTable("CourierCodeTries");
        builder.HasKey(tries => tries.KeyHash);
        builder.Property(tries => tries.KeyHash)
            .HasMaxLength(CourierPhoneConfiguration.DigitsHashLength)
            .IsFixedLength()
            .ValueGeneratedNever();
        builder.HasIndex(tries => tries.EndsAtUtc);
    }
}
