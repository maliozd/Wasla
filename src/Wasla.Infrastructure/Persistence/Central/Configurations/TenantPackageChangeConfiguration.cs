using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>The history of the packages, read per tenant in the order it happened.</summary>
public sealed class TenantPackageChangeConfiguration : IEntityTypeConfiguration<TenantPackageChange>
{
    public void Configure(EntityTypeBuilder<TenantPackageChange> builder)
    {
        builder.ToTable("TenantPackageChanges");
        builder.HasKey(change => change.Id);
        builder.Property(change => change.Id).ValueGeneratedOnAdd();
        builder.Property(change => change.Before).HasConversion<int>();
        builder.Property(change => change.After).HasConversion<int>();
        builder.Property(change => change.ActorKind).HasConversion<int>();
        builder.HasIndex(change => new { change.TenantId, change.Id });
    }
}
