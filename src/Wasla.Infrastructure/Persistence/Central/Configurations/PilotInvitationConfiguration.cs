using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>Free pilot invitations: one per registration, found only by the hash of their token.</summary>
public sealed class PilotInvitationConfiguration : IEntityTypeConfiguration<PilotInvitation>
{
    public void Configure(EntityTypeBuilder<PilotInvitation> builder)
    {
        builder.ToTable("PilotInvitations");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(PilotInvitation.TokenHashLength).IsFixedLength();

        // Billing and history keep registrations; an invitation never outlives its registration either.
        builder.HasOne<PendingRegistration>()
            .WithMany()
            .HasForeignKey(x => x.PendingRegistrationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => x.PendingRegistrationId)
            .IsUnique()
            .HasDatabaseName("IX_PilotInvitations_PendingRegistrationId");
        builder.HasIndex(x => x.TokenHash)
            .IsUnique()
            .HasDatabaseName("IX_PilotInvitations_TokenHash");
    }
}
