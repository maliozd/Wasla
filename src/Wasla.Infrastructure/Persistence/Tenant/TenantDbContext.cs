using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant.Configurations;

namespace Wasla.Infrastructure.Persistence.Tenant;

/// <summary>
/// Per-tenant database context. One physical database per restaurant.
/// The connection string is resolved per-request/per-sync from CentralDb
/// and passed in via ITenantDbContextFactory.
/// </summary>
public class TenantDbContext : DbContext
{
    public TenantDbContext(DbContextOptions<TenantDbContext> options) : base(options) { }

    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<TenantSession> TenantSessions => Set<TenantSession>();
    public DbSet<UserNotificationSettings> UserNotificationSettings => Set<UserNotificationSettings>();
    public DbSet<UserProductTourCompletion> UserProductTourCompletions => Set<UserProductTourCompletion>();
    public DbSet<UserOrderActionPreference> UserOrderActionPreferences => Set<UserOrderActionPreference>();
    public DbSet<GuidedDemoSession> GuidedDemoSessions => Set<GuidedDemoSession>();
    public DbSet<UserGuidedSetupState> UserGuidedSetupStates => Set<UserGuidedSetupState>();
    public DbSet<TenantOperationalSettings> TenantOperationalSettings => Set<TenantOperationalSettings>();
    public DbSet<RestaurantLogo> RestaurantLogos => Set<RestaurantLogo>();
    public DbSet<PlatformConnection> PlatformConnections => Set<PlatformConnection>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<OrderItemOption> OrderItemOptions => Set<OrderItemOption>();
    public DbSet<OrderPreviousPackage> OrderPreviousPackages => Set<OrderPreviousPackage>();
    public DbSet<OrderRefundRequest> OrderRefundRequests => Set<OrderRefundRequest>();
    public DbSet<OrderRefundItem> OrderRefundItems => Set<OrderRefundItem>();
    public DbSet<OrderNumberCounter> OrderNumberCounters => Set<OrderNumberCounter>();
    public DbSet<SyncLog> SyncLogs => Set<SyncLog>();
    public DbSet<IntegrationError> IntegrationErrors => Set<IntegrationError>();
    public DbSet<PrintJob> PrintJobs => Set<PrintJob>();
    public DbSet<ProviderWebhookEvent> ProviderWebhookEvents => Set<ProviderWebhookEvent>();
    public DbSet<PlatformTargetState> PlatformTargetStates => Set<PlatformTargetState>();
    public DbSet<UserReportMailSettings> UserReportMailSettings => Set<UserReportMailSettings>();
    public DbSet<UserReportMail> UserReportMails => Set<UserReportMail>();
    public DbSet<PlatformBranchStatusPeriod> PlatformBranchStatusPeriods => Set<PlatformBranchStatusPeriod>();
    public DbSet<PlatformCommand> PlatformCommands => Set<PlatformCommand>();
    public DbSet<Courier> Couriers => Set<Courier>();
    public DbSet<DeliveryTrip> DeliveryTrips => Set<DeliveryTrip>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<DeliveryEvent> DeliveryEvents => Set<DeliveryEvent>();
    public DbSet<CourierOperation> CourierOperations => Set<CourierOperation>();
    public DbSet<OwnChannelSettings> OwnChannelSettings => Set<OwnChannelSettings>();
    public DbSet<CatalogCategory> CatalogCategories => Set<CatalogCategory>();
    public DbSet<CatalogProduct> CatalogProducts => Set<CatalogProduct>();
    public DbSet<CatalogOptionGroup> CatalogOptionGroups => Set<CatalogOptionGroup>();
    public DbSet<CatalogOption> CatalogOptions => Set<CatalogOption>();
    public DbSet<CatalogProductPhoto> CatalogProductPhotos => Set<CatalogProductPhoto>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new BranchConfiguration());
        modelBuilder.ApplyConfiguration(new AppUserConfiguration());
        modelBuilder.ApplyConfiguration(new PasswordResetTokenConfiguration());
        modelBuilder.ApplyConfiguration(new TenantSessionConfiguration());
        modelBuilder.ApplyConfiguration(new UserNotificationSettingsConfiguration());
        modelBuilder.ApplyConfiguration(new UserProductTourCompletionConfiguration());
        modelBuilder.ApplyConfiguration(new UserOrderActionPreferenceConfiguration());
        modelBuilder.ApplyConfiguration(new GuidedDemoSessionConfiguration());
        modelBuilder.ApplyConfiguration(new UserGuidedSetupStateConfiguration());
        modelBuilder.ApplyConfiguration(new TenantOperationalSettingsConfiguration());
        modelBuilder.ApplyConfiguration(new RestaurantLogoConfiguration());
        modelBuilder.ApplyConfiguration(new PlatformConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new OrderConfiguration());
        modelBuilder.ApplyConfiguration(new OrderItemConfiguration());
        modelBuilder.ApplyConfiguration(new OrderItemOptionConfiguration());
        modelBuilder.ApplyConfiguration(new OrderPreviousPackageConfiguration());
        modelBuilder.ApplyConfiguration(new OrderRefundRequestConfiguration());
        modelBuilder.ApplyConfiguration(new OrderRefundItemConfiguration());
        modelBuilder.ApplyConfiguration(new OrderNumberCounterConfiguration());
        modelBuilder.ApplyConfiguration(new SyncLogConfiguration());
        modelBuilder.ApplyConfiguration(new IntegrationErrorConfiguration());
        modelBuilder.ApplyConfiguration(new PrintJobConfiguration());
        modelBuilder.ApplyConfiguration(new ProviderWebhookEventConfiguration());
        modelBuilder.ApplyConfiguration(new UserReportMailSettingsConfiguration());
        modelBuilder.ApplyConfiguration(new UserReportMailConfiguration());
        modelBuilder.ApplyConfiguration(new PlatformTargetStateConfiguration());
        modelBuilder.ApplyConfiguration(new PlatformBranchStatusPeriodConfiguration());
        modelBuilder.ApplyConfiguration(new PlatformCommandConfiguration());
        modelBuilder.ApplyConfiguration(new CourierConfiguration());
        modelBuilder.ApplyConfiguration(new DeliveryTripConfiguration());
        modelBuilder.ApplyConfiguration(new DeliveryConfiguration());
        modelBuilder.ApplyConfiguration(new DeliveryEventConfiguration());
        modelBuilder.ApplyConfiguration(new CourierOperationConfiguration());
        modelBuilder.ApplyConfiguration(new OwnChannelSettingsConfiguration());
        modelBuilder.ApplyConfiguration(new CatalogCategoryConfiguration());
        modelBuilder.ApplyConfiguration(new CatalogProductConfiguration());
        modelBuilder.ApplyConfiguration(new CatalogOptionGroupConfiguration());
        modelBuilder.ApplyConfiguration(new CatalogOptionConfiguration());
        modelBuilder.ApplyConfiguration(new CatalogProductPhotoConfiguration());
    }

    /// <summary>
    /// Override SaveChanges to auto-update UpdatedAt on modified BaseEntity rows.
    /// </summary>
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<Domain.Common.BaseEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = DateTime.UtcNow;
            }
        }
        return base.SaveChangesAsync(cancellationToken);
    }
}
