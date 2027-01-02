using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// Central registry record for a restaurant business using Wasla (the SaaS tenant).
/// Each record has its own dedicated tenant database (<see cref="DatabaseName"/>).
/// This entity lives ONLY in CentralDb.
/// </summary>
/// <remarks>
/// Terminology note: this entity represents the tenant (restaurant/business), not an
/// end customer who places a food order. Order-level fields such as <c>CustomerName</c>
/// on <see cref="Wasla.Domain.Entities.TenantDb.Order"/> refer to the food orderer
/// and must keep Customer terminology.
/// </remarks>
public class Tenant : BaseEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// URL-friendly unique slug, e.g. "restaurant-a".
    /// </summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>
    /// Primary domain used to resolve requests to this tenant, e.g. "restaurant-a.myWasla.com".
    /// </summary>
    public string PrimaryDomain { get; set; } = string.Empty;

    /// <summary>
    /// Physical database name. Used in ops/admin tooling only; the connection
    /// string below already encodes how to reach it.
    /// </summary>
    public string DatabaseName { get; set; } = string.Empty;

    /// <summary>
    /// AES-256-GCM encrypted connection string (Base64).
    /// NEVER log this value, encrypted or not.
    /// </summary>
    public string EncryptedConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Which master key version was used to encrypt the connection string.
    /// Enables key rotation without re-encrypting everything at once.
    /// </summary>
    public int EncryptionKeyVersion { get; set; } = 1;

    /// <summary>
    /// Schema version this tenant's database is currently on, e.g. "1.0.0".
    /// The app can check this at startup to decide if the tenant is compatible.
    /// </summary>
    public string SchemaVersion { get; set; } = "1.0.0";

    public DateTime? LastMigrationAt { get; set; }

    /// <summary>
    /// Free-text result of the last migration attempt, e.g. "Success" or "Failed: timeout".
    /// </summary>
    public string? LastMigrationResult { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>
    /// The product the tenant is assigned to (WAS-235), the one record of it. Wasla Orders serves the tenant only while
    /// this is <see cref="TenantProduct.Orders"/>, the database default. Changing it is the cutover (WAS-240).
    /// </summary>
    public TenantProduct Product { get; set; } = TenantProduct.Orders;

    /// <summary>
    /// The Wasla Orders package, the one record of it: what the business may use. Changed through
    /// <c>ITenantPackageService</c>, which also records every change, and read again at every entry it closes
    /// (<c>IPackageGate</c>). <see cref="TenantMembership.PlanCode"/> only remembers what the signup named.
    /// </summary>
    public TenantPackage Package { get; set; } = TenantPackage.Pro;

    /// <summary>
    /// The Wasla Kurye package (WAS-381), the one record of it. Closed unless somebody opened one (<c>ICourierPackageService</c>, which also records every change); every courier
    /// operation reads it again (<c>ICourierModuleGate</c>).
    /// </summary>
    public CourierPackage CourierPackage { get; set; } = CourierPackage.Closed;

    /// <summary>
    /// The right to the own order channel (WAS-412), an add-on to Wasla Orders and the one record of it. Changed through
    /// <c>IOwnChannelRightService</c>, which also records every change, and read again for every new order (<c>IOwnChannelGate</c>).
    /// </summary>
    public bool HasOwnChannel { get; set; }

    /// <summary>Future billing payment state for tenant subscription (not order payment).</summary>
    public TenantBillingPaymentStatus BillingPaymentStatus { get; set; } = TenantBillingPaymentStatus.Pending;

    public ProvisioningStatus ProvisioningStatus { get; set; } = ProvisioningStatus.NotStarted;

    public SubscriptionStatus SubscriptionStatus { get; set; } = SubscriptionStatus.None;
}
