using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using FluentValidation;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Billing;
using Wasla.Application.Abstractions.Branches;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.DevelopmentTools;
using Wasla.Application.Abstractions.Notifications;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Abstractions.Onboarding;
using Wasla.Application.Abstractions.Onboarding.PendingRegistrations;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tours;
using Wasla.Application.Demos;
using Wasla.Application.Abstractions.Signup;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Infrastructure.Couriers;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Plans;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Platform.Yemeksepeti;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Infrastructure.Tenant;
using Wasla.Integrations.DependencyInjection;

namespace Wasla.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWaslaInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatorsFromAssembly(typeof(Wasla.Application.Branches.CreateBranchCommandValidator).Assembly);

        services.AddDbContext<CentralDbContext>(options =>
            options.UseSqlServer(configuration.GetConnectionString("CentralDb")));

        services.AddSingleton<ISecretManager, AesSecretManager>();
        services.AddSingleton<ITenantDbContextFactory, TenantDbContextFactory>();
        services.AddSingleton<IOrderStatusMapper, DefaultOrderStatusMapper>();
        services.AddSingleton(TimeProvider.System);

        // The test shop's one connection goes to the Trendyol GO stage API; every host that calls Trendyol GO binds that rule,
        // and the Trendyol GO client asks it before every request (ITrendyolGoApiRouter, WAS-233).
        services.AddTrendyolGoMealWebhookPilotOptions(configuration);
        services.AddOptions<TenantOnboardingOptions>()
            .Bind(configuration.GetSection(TenantOnboardingOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TenantOnboardingOptions>, TenantOnboardingOptionsValidator>());

        services.AddWaslaEmail(configuration);

        services.AddSingleton<IWaslaPlanCatalog, WaslaPlanCatalog>();
        services.AddSingleton<ISignupCompletionTokenService, SignupCompletionTokenService>();
        services.AddScoped<IPendingRegistrationService, PendingRegistrationService>();
        services.AddScoped<IBillingSubscriptionStore, BillingSubscriptionStore>();
        services.AddScoped<IBillingPlanPriceAdminService, BillingPlanPriceAdminService>();
        services.AddScoped<IBillingPlanPriceReader, BillingPlanPriceReader>();
        services.AddScoped<ISignupReferenceDataService, SignupReferenceDataService>();
        services.AddScoped<ITenantBusinessSubtypeReader, TenantBusinessSubtypeReader>();

        // The food-platform provider clients, Mock or Real by Platforms:ProviderMode, with their options and provider HTTP
        // clients: the provider library's own registration (WAS-233).
        services.AddWaslaIntegrations(configuration);
        // Deletes the provider capture's expired days hourly in every host that writes them (Web, Api, Worker).
        services.AddHostedService<ProviderCaptureCleanupService>();

        services.AddScoped<ITenantResolver, TenantResolver>();
        services.AddScoped<ITenantProductReader, TenantProductReader>();
        // What the business's package includes, asked at every entry that not every package has, and its change.
        services.AddScoped<IPackageGate, PackageGate>();
        services.AddScoped<ITenantPackageService, TenantPackageService>();

        // Platform branch and menu management (WAS-268): open to every active Orders tenant (the gate checks that); its
        // settings section holds only the menu refresh interval, which startup validates.
        services.AddOptions<PlatformManagementOptions>()
            .Bind(configuration.GetSection(PlatformManagementOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PlatformManagementOptions>, PlatformManagementOptionsValidator>());
        services.AddScoped<IPlatformManagementGate, PlatformManagementGate>();

        // Branch and menu commands (WAS-269): Web sends them; the Worker takes over commands of stopped requests. Every
        // command clears the connection's cached menu read (WAS-274).
        services.AddSingleton<PlatformMenuReadCache>();
        services.AddScoped<PlatformCommandService>();
        services.AddScoped<MenuCacheClearingPlatformCommandService>();
        services.AddScoped<IPlatformCommandService>(sp => sp.GetRequiredService<MenuCacheClearingPlatformCommandService>());
        services.AddScoped<IPlatformProductPriceCommandService>(sp => sp.GetRequiredService<MenuCacheClearingPlatformCommandService>());
        services.AddScoped<IPlatformCommandTakeover, PlatformCommandTakeover>();
        // The menu screen's live read (WAS-274).
        services.AddScoped<IPlatformMenuQuery, PlatformMenuQuery>();
        // The branch card's reads (WAS-273): the provider's branch state and the stored request state, never a write.
        services.AddScoped<IPlatformBranchQuery, PlatformBranchQuery>();

        // Observations of a branch or product and drift (WAS-272): the Worker's branch observation records through it,
        // and the branch and menu screens may record their reads through it too.
        services.AddScoped<IPlatformTargetObservationRecorder, PlatformTargetObservationRecorder>();

        services.AddScoped<IAuthValidationService, AuthValidationService>();
        services.AddScoped<ITenantLoginRecorder, TenantLoginRecorder>();
        services.AddScoped<ITenantSessionValidator, TenantSessionValidator>();
        services.AddScoped<ITenantSessionRegistry, TenantSessionRegistry>();
        services.AddScoped<IPasswordPolicy, DefaultPasswordPolicy>();
        services.AddScoped<ITenantPasswordResetService, TenantPasswordResetService>();
        services.AddScoped<ITenantUserRoleService, TenantUserRoleService>();
        services.AddScoped<ITenantOwnAccountService, TenantOwnAccountService>();
        services.AddScoped<ICentralAdminAuthService, CentralAdminAuthService>();
        services.AddScoped<ICentralAdminSessionValidator, CentralAdminSessionValidator>();
        services.AddScoped<ICentralAdminTenantService, CentralAdminTenantService>();
        services.AddScoped<ICentralAdminTenantOperationsService, CentralAdminTenantOperationsService>();
        services.AddScoped<ICentralAdminWaitingWorkService, CentralAdminWaitingWorkService>();
        services.AddOptions<TenantOperationalHealthOptions>();
        // Singleton so concurrent detail requests for the same tenant share one in-flight read.
        services.AddSingleton<ITenantOperationalHealthReader, TenantOperationalHealthReader>();
        services.AddScoped<ICentralAdminPendingRegistrationService, CentralAdminPendingRegistrationService>();
        services.AddScoped<ITenantDatabaseProvisioningOperations, SqlServerTenantDatabaseProvisioningOperations>();
        services.AddScoped<IPendingRegistrationProvisioningService, PendingRegistrationProvisioningService>();
        services.AddScoped<IOrderReportService, OrderReportService>();
        services.AddScoped<IOrderHoursReportService, OrderReportService>();
        services.AddScoped<IProductReportService, ProductReportService>();
        services.AddScoped<IOrderDurationReportService, OrderDurationReportService>();
        services.AddScoped<IOpenTimeReportService, OpenTimeReportService>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IDashboardPanelService, DashboardPanelService>();
        services.AddScoped<ITenantSetupStatusService, TenantSetupStatusService>();
        services.AddScoped<IUserProductTourService, UserProductTourService>();
        services.AddScoped<IGuidedDemoDeliverySimulator, GuidedDemoDeliverySimulator>();
        services.AddScoped<ITenantOperationalModeService, TenantOperationalModeService>();
        services.AddScoped<IOrderReadService, OrderReadService>();
        services.AddScoped<ILiveScreenPrintStatusReader, LiveScreenPrintStatusReader>();
        // Refund requests as Wasla.Worker last read them (AddOrderRefundWorker), and the answers people give (WAS-379).
        services.AddOrderRefunds(configuration);
        // Whether Yemeksepeti's pushed orders reach Wasla (WAS-344). The checks that fill the state run only in Wasla.Web
        // (AddYemeksepetiWebhookCheck); elsewhere it stays empty.
        services.AddSingleton<YemeksepetiWebhookCheckState>();
        services.AddScoped<IYemeksepetiOrderIntakeReader, YemeksepetiOrderIntakeReader>();
        services.AddScoped<OrderActionService>();
        services.AddScoped<IOrderActionService>(sp => sp.GetRequiredService<OrderActionService>());
        // Orders the restaurant's own couriers carry (WAS-373), the couriers and their phones (WAS-381). Closed for every
        // tenant whose courier package is closed, which is the default.
        services.AddScoped<ICourierModuleGate, CourierModuleGate>();
        services.AddScoped<ICourierPackageService, CourierPackageService>();
        services.AddSingleton(_ => CourierCodes.FromMasterKey());
        services.AddScoped<CourierCodeTryLimiter>();
        services.AddScoped<ICourierManagementService, CourierManagementService>();
        services.AddScoped<ICourierPhoneAccess, CourierPhoneAccess>();
        services.AddScoped<IDeliveryOrderSteps>(sp => sp.GetRequiredService<OrderActionService>());
        services.AddScoped<DeliveryService>();
        services.AddScoped<IDeliveryService>(sp => sp.GetRequiredService<DeliveryService>());
        services.AddScoped<IDeliveryReader, DeliveryReader>();
        // What a courier's phone reads and sends (WAS-428): Wasla.Api answers it, and Wasla.Worker finishes its reports
        // (CourierReportWorker).
        services.AddScoped<ICourierPhoneReader, CourierPhoneReader>();
        services.AddSingleton<CourierStepTurns>();
        services.AddScoped<ICourierStepService, CourierStepService>();
        services.AddScoped<CourierReportFinisher>();
        // The restaurant's own order channel (WAS-410): closed until Wasla:OwnChannel is set, the right is given and the
        // restaurant publishes its page.
        services.AddOptions<OwnChannelOptions>().Bind(configuration.GetSection(OwnChannelOptions.SectionName));
        services.AddScoped<IOwnChannelGate, OwnChannelGate>();
        services.AddScoped<IOwnChannelRightService, OwnChannelRightService>();
        services.AddScoped<OwnChannelRequests>();
        services.AddScoped<IOwnChannelPublishingService, OwnChannelPublishingService>();
        services.AddScoped<ICentralAdminOwnChannelRequestService, CentralAdminOwnChannelRequestService>();
        services.AddSingleton<IOwnChannelPaymentStep, NoOwnChannelPaymentYet>();
        services.AddScoped<IOwnChannelPreviewReader, OwnChannelPreviewReader>();
        services.AddScoped<IOwnChannelSettingsService, OwnChannelSettingsService>();
        services.AddScoped<ICatalogService, CatalogService>();
        services.AddOwnChannelMenuImport(configuration);
        services.AddOwnChannelDomains(configuration);
        services.AddScoped<IProductPhotoService, ProductPhotoService>();
        services.AddSingleton(_ => OwnChannelOrderKeys.FromMasterKey());
        services.AddScoped<IOwnChannelStorefront, OwnChannelStorefront>();
        services.AddScoped<IOrderPackageFollowUp>(sp => sp.GetRequiredService<OrderActionService>());
        // Reads the platform's orders again after a request to take products out; it starts no polling (WAS-375).
        services.TryAddScoped<OrderSyncService>();
        services.AddScoped<IOrderItemRemovalService, OrderItemRemovalService>();
        services.AddScoped<ITenantOrderSettingsService, TenantOrderSettingsService>();
        services.AddScoped<IReceiptTemplateSettingsService, ReceiptTemplateSettingsService>();
        services.AddScoped<IRestaurantLogoService, RestaurantLogoService>();
        services.AddScoped<IOrderAutoApproveService, OrderAutoApproveService>();
        services.AddScoped<IOrderReceiptCreationService, OrderReceiptCreationService>();
        services.AddScoped<IReceiptPrintJobService, ReceiptPrintJobService>();
        services.AddScoped<IPlatformConnectionService, PlatformConnectionService>();
        // Yemeksepeti by link or code (WAS-328): the restaurant's setup, the operator's steps, and retiring a setup whose
        // connection is removed. The setups live in CentralDb.
        services.AddScoped<IYemeksepetiConnectionService, YemeksepetiConnectionService>();
        // Wasla's Yemeksepeti plugin credentials, which every Yemeksepeti connection uses (WAS-328).
        services.AddSingleton<YemeksepetiPluginCredentialSource>();
        services.AddScoped<IYemeksepetiSetupRetirement, YemeksepetiSetupRetirement>();
        services.AddScoped<ICentralAdminYemeksepetiService, CentralAdminYemeksepetiService>();
        // Store change requests (WAS-347): the restaurant asks once its connection's store is locked, the Wasla team
        // applies or turns it down in Central Admin. The requests live in CentralDb.
        services.AddScoped<IStoreChangeRequestService, StoreChangeRequestService>();
        services.AddScoped<IStoreChangeRequestClosure, StoreChangeRequestClosure>();
        services.AddScoped<ICentralAdminStoreChangeRequestService, CentralAdminStoreChangeRequestService>();
        services.AddScoped<IBranchService, BranchService>();
        services.AddScoped<IUserNotificationSettingsService, UserNotificationSettingsService>();
        services.AddScoped<IUserOrderActionPreferenceService, UserOrderActionPreferenceService>();
        services.AddScoped<IUserEmailLanguageService, UserEmailLanguageService>();
        services.AddScoped<IPrintBridgeAuthService, PrintBridgeAuthService>();
        services.AddScoped<IPrintBridgeJobService, PrintBridgeJobService>();
        services.AddScoped<IPrintBridgeActivePrintJobChecker, PrintBridgeActivePrintJobChecker>();
        services.AddScoped<IPrintBridgeDeviceManagementService, PrintBridgeDeviceManagementService>();
        services.AddScoped<IPrintBridgeSetupTenantLock, SqlServerPrintBridgeSetupTenantLock>();
        services.AddScoped<IPrintBridgeSetupSessionService, PrintBridgeSetupSessionService>();
        // Temporary Development tool; the Web layer only exposes it in Development with an explicit option.
        services.AddScoped<ITenantDevelopmentResetService, TenantDevelopmentResetService>();
        services.AddScoped<IPrintJobHistoryService, PrintJobHistoryService>();
        services.AddScoped<IPrintBridgeReceiptService, PrintBridgeReceiptService>();
        services.AddScoped<IManualOrderPrintService, ManualOrderPrintService>();
        // Live change notifications: dropped unless the host registers a channel (Wasla.Web's SignalR hub, or the
        // internal channel to Wasla.Web in Wasla.Worker and Wasla.Api).
        services.TryAddSingleton<ITenantChangeNotifier>(NullTenantChangeNotifier.Instance);

        return services;
    }
}

