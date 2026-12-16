using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>The login cooldown's records (WAS-99): keyed by a 32-byte hash, with an index for cleanup.</summary>
public sealed class AuthenticationFailureCounterConfiguration : IEntityTypeConfiguration<AuthenticationFailureCounter>
{
    public const int KeyHashLength = 32;

    /// <summary>At most 32 running checks of 16 bytes each (their end and a token) per record.</summary>
    public const int RunningChecksMaxLength = 512;

    public void Configure(EntityTypeBuilder<AuthenticationFailureCounter> builder)
    {
        builder.ToTable("AuthenticationFailureCounters");

        builder.HasKey(x => x.KeyHash);
        builder.Property(x => x.KeyHash).HasMaxLength(KeyHashLength).IsFixedLength().ValueGeneratedNever();
        builder.Property(x => x.RunningChecks).HasMaxLength(RunningChecksMaxLength);

        builder.HasIndex(x => x.ExpiresAtUtc).HasDatabaseName("IX_AuthenticationFailureCounters_ExpiresAtUtc");
    }
}

public sealed class AuthenticationKnownNetworkConfiguration : IEntityTypeConfiguration<AuthenticationKnownNetwork>
{
    public void Configure(EntityTypeBuilder<AuthenticationKnownNetwork> builder)
    {
        builder.ToTable("AuthenticationKnownNetworks");

        builder.HasKey(x => x.KeyHash);
        builder.Property(x => x.KeyHash)
            .HasMaxLength(AuthenticationFailureCounterConfiguration.KeyHashLength)
            .IsFixedLength()
            .ValueGeneratedNever();

        builder.HasIndex(x => x.ExpiresAtUtc).HasDatabaseName("IX_AuthenticationKnownNetworks_ExpiresAtUtc");
    }
}
