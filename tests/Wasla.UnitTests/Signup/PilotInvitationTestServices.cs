using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Plans;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Signup;

/// <summary>The pilot invitation services over one CentralDb context, for tests that build the draft service by hand.</summary>
internal static class PilotInvitationTestServices
{
    public static PilotInvitationService Invitations(
        CentralDbContext db,
        TimeProvider? clock = null,
        TenantOnboardingOptions? onboarding = null,
        SignupOptions? signup = null) => new(
        db,
        new PendingRegistrationService(db, new WaslaPlanCatalog(), new SignupReferenceDataService(db),
            Options.Create(onboarding ?? new TenantOnboardingOptions()), NullLogger<PendingRegistrationService>.Instance),
        new SignupReferenceDataService(db),
        new WaslaPlanCatalog(),
        Options.Create(onboarding ?? new TenantOnboardingOptions()),
        Options.Create(signup ?? new SignupOptions()),
        clock ?? TimeProvider.System,
        NullLogger<PilotInvitationService>.Instance);

    /// <param name="tenants">The tenant databases a completion writes the owner account to; none for tests that never complete one.</param>
    /// <param name="emails">Where the panel ready email goes; none for tests that do not look at it.</param>
    public static PilotInvitationCompletion Completion(
        CentralDbContext db,
        TimeProvider? clock = null,
        ITenantDbContextFactory? tenants = null,
        IEmailSender? emails = null)
    {
        var services = new ServiceCollection();
        if (tenants is not null)
            services.AddSingleton(tenants);
        if (emails is not null)
            services.AddSingleton(emails).AddSingleton(new ProvisioningEmailFactory(new EmailTemplateRenderer(), Options.Create(new EmailOptions())));
        return new PilotInvitationCompletion(
            db,
            Invitations(db, clock),
            new WaslaPlanCatalog(),
            new SignupReferenceDataService(db),
            services.BuildServiceProvider(),
            clock ?? TimeProvider.System,
            NullLogger<PilotInvitationCompletion>.Instance);
    }
}
