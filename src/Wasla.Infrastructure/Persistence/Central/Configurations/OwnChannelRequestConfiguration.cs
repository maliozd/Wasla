using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// Own channel requests (WAS-410). The filtered unique index refuses a business's second open request of a kind, also when two
/// are sent at the same moment.
/// </summary>
public sealed class OwnChannelRequestConfiguration : IEntityTypeConfiguration<OwnChannelRequest>
{
    public void Configure(EntityTypeBuilder<OwnChannelRequest> builder)
    {
        builder.ToTable("OwnChannelRequests");
        builder.HasKey(request => request.Id);
        builder.Property(request => request.Id).ValueGeneratedNever();
        builder.Property(request => request.DomainName).HasMaxLength(OwnChannelRequest.DomainNameMaxLength);
        builder.Property(request => request.DecisionNote).HasMaxLength(OwnChannelRequest.DecisionNoteMaxLength);
        builder.HasIndex(request => new { request.TenantId, request.Kind })
            .IsUnique()
            .HasFilter("[Status] = 0")
            .HasDatabaseName("IX_OwnChannelRequests_TenantId_Kind_Open");
        builder.HasIndex(request => new { request.TenantId, request.RequestedAtUtc });
    }
}
