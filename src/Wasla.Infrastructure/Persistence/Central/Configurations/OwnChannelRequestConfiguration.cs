using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// Requests for the own order channel (WAS-410). The filtered unique index refuses a business's second open request, also
/// when two are sent at the same moment.
/// </summary>
public sealed class OwnChannelRequestConfiguration : IEntityTypeConfiguration<OwnChannelRequest>
{
    public void Configure(EntityTypeBuilder<OwnChannelRequest> builder)
    {
        builder.ToTable("OwnChannelRequests");
        builder.HasKey(request => request.Id);
        builder.Property(request => request.Id).ValueGeneratedNever();
        builder.HasIndex(request => request.TenantId)
            .IsUnique()
            .HasFilter("[ClosedAtUtc] IS NULL")
            .HasDatabaseName("IX_OwnChannelRequests_TenantId_Open");
    }
}
