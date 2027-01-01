using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>The record of given and ended own-channel rights (WAS-412).</summary>
public sealed class OwnChannelRightChangeConfiguration : IEntityTypeConfiguration<OwnChannelRightChange>
{
    public void Configure(EntityTypeBuilder<OwnChannelRightChange> builder)
    {
        builder.ToTable("OwnChannelRightChanges");
        builder.HasKey(change => change.Id);
        builder.Property(change => change.Id).ValueGeneratedOnAdd();
        builder.HasIndex(change => new { change.TenantId, change.Id });
    }
}
