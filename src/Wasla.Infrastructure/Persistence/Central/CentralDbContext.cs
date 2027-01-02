using Microsoft.EntityFrameworkCore;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;
using CentralAdminUser = Wasla.Domain.Entities.Central.CentralAdminUser;
using TenantMembership = Wasla.Domain.Entities.Central.TenantMembership;
using PendingRegistration = Wasla.Domain.Entities.Central.PendingRegistration;
using PrintBridgeDevice = Wasla.Domain.Entities.Central.PrintBridgeDevice;
using PrintBridgeSetupSession = Wasla.Domain.Entities.Central.PrintBridgeSetupSession;
using BusinessType = Wasla.Domain.Entities.Central.BusinessType;
using Country = Wasla.Domain.Entities.Central.Country;
using City = Wasla.Domain.Entities.Central.City;
using District = Wasla.Domain.Entities.Central.District;
using Neighborhood = Wasla.Domain.Entities.Central.Neighborhood;
using Street = Wasla.Domain.Entities.Central.Street;
using PendingRegistrationBusinessType = Wasla.Domain.Entities.Central.PendingRegistrationBusinessType;
using BillingSubscription = Wasla.Domain.Entities.Central.BillingSubscription;
using BillingPayment = Wasla.Domain.Entities.Central.BillingPayment;
using BillingPlanPrice = Wasla.Domain.Entities.Central.BillingPlanPrice;
using BillingPlanPriceCorrection = Wasla.Domain.Entities.Central.BillingPlanPriceCorrection;
using ContactMessage = Wasla.Domain.Entities.Central.ContactMessage;
using DataDestructionRecord = Wasla.Domain.Entities.Central.DataDestructionRecord;
using RegistrationDraft = Wasla.Domain.Entities.Central.RegistrationDraft;
using PilotInvitation = Wasla.Domain.Entities.Central.PilotInvitation;
using RegistrationPhoneVerification = Wasla.Domain.Entities.Central.RegistrationPhoneVerification;
using RegistrationPhoneVerificationSend = Wasla.Domain.Entities.Central.RegistrationPhoneVerificationSend;
using AuthenticationFailureCounter = Wasla.Domain.Entities.Central.AuthenticationFailureCounter;
using AuthenticationKnownNetwork = Wasla.Domain.Entities.Central.AuthenticationKnownNetwork;
using YemeksepetiRestaurantLink = Wasla.Domain.Entities.Central.YemeksepetiRestaurantLink;
using YemeksepetiUnroutedOrder = Wasla.Domain.Entities.Central.YemeksepetiUnroutedOrder;
using StoreChangeRequest = Wasla.Domain.Entities.Central.StoreChangeRequest;
using CourierPackageChange = Wasla.Domain.Entities.Central.CourierPackageChange;
using TenantPackageChange = Wasla.Domain.Entities.Central.TenantPackageChange;
using CourierPhone = Wasla.Domain.Entities.Central.CourierPhone;
using OwnChannelRequest = Wasla.Domain.Entities.Central.OwnChannelRequest;
using OwnChannelRightChange = Wasla.Domain.Entities.Central.OwnChannelRightChange;
using CourierCodeTries = Wasla.Domain.Entities.Central.CourierCodeTries;
using TrendyolGoWebhookRoute = Wasla.Domain.Entities.Central.TrendyolGoWebhookRoute;
using TrendyolGoWebhookEvent = Wasla.Domain.Entities.Central.TrendyolGoWebhookEvent;
using TermsAcceptance = Wasla.Domain.Entities.Central.TermsAcceptance;
using Wasla.Infrastructure.Persistence.Central.Configurations;

namespace Wasla.Infrastructure.Persistence.Central;

/// <summary>
/// Central database context. Holds the tenant registry and nothing else.
/// This DB is reached through a static, well-known connection string from config.
/// </summary>
public class CentralDbContext : DbContext
{
    public CentralDbContext(DbContextOptions<CentralDbContext> options) : base(options) { }
    public DbSet<CentralTenant> Tenants => Set<CentralTenant>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();
    public DbSet<CentralAdminUser> CentralAdminUsers => Set<CentralAdminUser>();
    public DbSet<PrintBridgeDevice> PrintBridgeDevices => Set<PrintBridgeDevice>();
    public DbSet<PrintBridgeSetupSession> PrintBridgeSetupSessions => Set<PrintBridgeSetupSession>();
    public DbSet<PendingRegistration> PendingRegistrations => Set<PendingRegistration>();
    public DbSet<BusinessType> BusinessTypes => Set<BusinessType>();
    public DbSet<Country> Countries => Set<Country>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<District> Districts => Set<District>();
    public DbSet<Neighborhood> Neighborhoods => Set<Neighborhood>();
    public DbSet<Street> Streets => Set<Street>();
    public DbSet<PendingRegistrationBusinessType> PendingRegistrationBusinessTypes => Set<PendingRegistrationBusinessType>();
    public DbSet<BillingSubscription> BillingSubscriptions => Set<BillingSubscription>();
    public DbSet<BillingPayment> BillingPayments => Set<BillingPayment>();
    public DbSet<BillingPlanPrice> BillingPlanPrices => Set<BillingPlanPrice>();
    public DbSet<BillingPlanPriceCorrection> BillingPlanPriceCorrections => Set<BillingPlanPriceCorrection>();
    public DbSet<ContactMessage> ContactMessages => Set<ContactMessage>();
    public DbSet<DataDestructionRecord> DataDestructionRecords => Set<DataDestructionRecord>();
    public DbSet<RegistrationDraft> RegistrationDrafts => Set<RegistrationDraft>();
    public DbSet<PilotInvitation> PilotInvitations => Set<PilotInvitation>();
    public DbSet<RegistrationPhoneVerification> RegistrationPhoneVerifications => Set<RegistrationPhoneVerification>();
    public DbSet<RegistrationPhoneVerificationSend> RegistrationPhoneVerificationSends => Set<RegistrationPhoneVerificationSend>();
    public DbSet<AuthenticationFailureCounter> AuthenticationFailureCounters => Set<AuthenticationFailureCounter>();
    public DbSet<AuthenticationKnownNetwork> AuthenticationKnownNetworks => Set<AuthenticationKnownNetwork>();
    public DbSet<YemeksepetiRestaurantLink> YemeksepetiRestaurantLinks => Set<YemeksepetiRestaurantLink>();
    public DbSet<YemeksepetiUnroutedOrder> YemeksepetiUnroutedOrders => Set<YemeksepetiUnroutedOrder>();
    public DbSet<StoreChangeRequest> StoreChangeRequests => Set<StoreChangeRequest>();
    public DbSet<TenantPackageChange> TenantPackageChanges => Set<TenantPackageChange>();
    public DbSet<CourierPackageChange> CourierPackageChanges => Set<CourierPackageChange>();
    public DbSet<OwnChannelRightChange> OwnChannelRightChanges => Set<OwnChannelRightChange>();
    public DbSet<OwnChannelRequest> OwnChannelRequests => Set<OwnChannelRequest>();
    public DbSet<CourierPhone> CourierPhones => Set<CourierPhone>();
    public DbSet<CourierCodeTries> CourierCodeTries => Set<CourierCodeTries>();
    public DbSet<TrendyolGoWebhookRoute> TrendyolGoWebhookRoutes => Set<TrendyolGoWebhookRoute>();
    public DbSet<TrendyolGoWebhookEvent> TrendyolGoWebhookEvents => Set<TrendyolGoWebhookEvent>();
    public DbSet<TermsAcceptance> TermsAcceptances => Set<TermsAcceptance>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new TenantConfiguration());
        modelBuilder.ApplyConfiguration(new TenantMembershipConfiguration());
        modelBuilder.ApplyConfiguration(new CentralAdminUserConfiguration());
        modelBuilder.ApplyConfiguration(new PrintBridgeDeviceConfiguration());
        modelBuilder.ApplyConfiguration(new PrintBridgeSetupSessionConfiguration());
        modelBuilder.ApplyConfiguration(new PendingRegistrationConfiguration());
        modelBuilder.ApplyConfiguration(new BusinessTypeConfiguration());
        modelBuilder.ApplyConfiguration(new CountryConfiguration());
        modelBuilder.ApplyConfiguration(new CityConfiguration());
        modelBuilder.ApplyConfiguration(new DistrictConfiguration());
        modelBuilder.ApplyConfiguration(new NeighborhoodConfiguration());
        modelBuilder.ApplyConfiguration(new StreetConfiguration());
        modelBuilder.ApplyConfiguration(new PendingRegistrationBusinessTypeConfiguration());
        modelBuilder.ApplyConfiguration(new BillingSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new BillingPaymentConfiguration());
        modelBuilder.ApplyConfiguration(new BillingPlanPriceConfiguration());
        modelBuilder.ApplyConfiguration(new BillingPlanPriceCorrectionConfiguration());
        modelBuilder.ApplyConfiguration(new ContactMessageConfiguration());
        modelBuilder.ApplyConfiguration(new DataDestructionRecordConfiguration());
        modelBuilder.ApplyConfiguration(new RegistrationDraftConfiguration());
        modelBuilder.ApplyConfiguration(new PilotInvitationConfiguration());
        modelBuilder.ApplyConfiguration(new RegistrationPhoneVerificationConfiguration());
        modelBuilder.ApplyConfiguration(new RegistrationPhoneVerificationSendConfiguration());
        modelBuilder.ApplyConfiguration(new AuthenticationFailureCounterConfiguration());
        modelBuilder.ApplyConfiguration(new AuthenticationKnownNetworkConfiguration());
        modelBuilder.ApplyConfiguration(new YemeksepetiRestaurantLinkConfiguration());
        modelBuilder.ApplyConfiguration(new YemeksepetiUnroutedOrderConfiguration());
        modelBuilder.ApplyConfiguration(new StoreChangeRequestConfiguration());
        modelBuilder.ApplyConfiguration(new TenantPackageChangeConfiguration());
        modelBuilder.ApplyConfiguration(new CourierPackageChangeConfiguration());
        modelBuilder.ApplyConfiguration(new OwnChannelRightChangeConfiguration());
        modelBuilder.ApplyConfiguration(new OwnChannelRequestConfiguration());
        modelBuilder.ApplyConfiguration(new CourierPhoneConfiguration());
        modelBuilder.ApplyConfiguration(new CourierCodeTriesConfiguration());
        modelBuilder.ApplyConfiguration(new TrendyolGoWebhookRouteConfiguration());
        modelBuilder.ApplyConfiguration(new TrendyolGoWebhookEventConfiguration());
        modelBuilder.ApplyConfiguration(new TermsAcceptanceConfiguration());
    }
}
