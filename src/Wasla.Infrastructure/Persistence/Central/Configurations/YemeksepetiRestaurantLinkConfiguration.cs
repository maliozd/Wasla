using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.Central;

namespace Wasla.Infrastructure.Persistence.Central.Configurations;

/// <summary>
/// Yemeksepeti setups (WAS-328). The Remote ID is unique across every row, retired ones included, so it is never given to
/// a second restaurant; a tenant has at most one setup that is not retired. <c>TenantId</c> is deliberately not a foreign
/// key: a setup outlives a deleted tenant (<c>delete-tenant</c>), so its Remote ID stays taken and a later tenant with
/// the same slug never receives orders Yemeksepeti still routes to it. Such a setup routes nothing: the receiver serves
/// only an active Wasla Orders tenant.
/// </summary>
public sealed class YemeksepetiRestaurantLinkConfiguration : IEntityTypeConfiguration<YemeksepetiRestaurantLink>
{
    public void Configure(EntityTypeBuilder<YemeksepetiRestaurantLink> builder)
    {
        builder.ToTable("YemeksepetiRestaurantLinks");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.RemoteId).IsRequired().HasMaxLength(YemeksepetiRestaurantLink.RemoteIdMaxLength).IsUnicode(false);
        builder.Property(x => x.RestaurantReference).IsRequired().HasMaxLength(YemeksepetiRestaurantLink.RestaurantReferenceMaxLength);
        builder.Property(x => x.VendorCode).IsRequired().HasMaxLength(YemeksepetiRestaurantLink.VendorCodeMaxLength).IsUnicode(false);
        builder.Property(x => x.CountryCode)
            .IsRequired()
            .HasMaxLength(YemeksepetiRestaurantLink.CountryCodeLength)
            .IsFixedLength()
            .IsUnicode(false);

        builder.HasIndex(x => x.RemoteId)
            .IsUnique()
            .HasDatabaseName(RemoteIdIndex);

        builder.HasIndex(x => x.TenantId)
            .IsUnique()
            .HasFilter("[RetiredAtUtc] IS NULL")
            .HasDatabaseName(ActiveTenantIndex);

        builder.HasIndex(x => x.VendorCode)
            .HasDatabaseName("IX_YemeksepetiRestaurantLinks_VendorCode");
    }

    internal const string RemoteIdIndex = "IX_YemeksepetiRestaurantLinks_RemoteId";
    internal const string ActiveTenantIndex = "IX_YemeksepetiRestaurantLinks_TenantId_Active";
}
