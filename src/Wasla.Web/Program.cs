using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Security;
using Wasla.Web;
using Wasla.Web.DevelopmentTools;
using Wasla.Web.Legal;
using Wasla.Web.Localization;
using Wasla.Web.Middleware;
using Wasla.Web.OwnChannel;
using Wasla.Web.Realtime;
using Wasla.Web.Reports.Export;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.StatusPages;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Web.Tenant;

// Web needs encryption master key to decrypt tenant database connection strings
AesSecretManager.ValidateMasterKeyOrThrow();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

builder.Services.Configure<RequestLocalizationOptions>(WaslaRequestLocalization.Configure);

var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Wasla");

var keyPath = builder.Configuration["DataProtection:KeyPath"];
if (!string.IsNullOrWhiteSpace(keyPath))
{
    try
    {
        var keyDir = new DirectoryInfo(keyPath);
        if (!keyDir.Exists)
            Directory.CreateDirectory(keyDir.FullName);
        dataProtection.PersistKeysToFileSystem(keyDir);
    }
    catch
    {
        // Key persistence unavailable; default DataProtection key storage applies.
    }
}

// Development: allow auth cookies over local HTTP (e.g. *.wasla.local:5200).
// Production: keep HTTPS-only secure cookies.
var authCookieSecurePolicy = builder.Environment.IsDevelopment()
    ? CookieSecurePolicy.SameAsRequest
    : CookieSecurePolicy.Always;

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = authCookieSecurePolicy;
});

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = AuthSchemes.Tenant;
    options.DefaultAuthenticateScheme = AuthSchemes.Tenant;
    options.DefaultChallengeScheme = AuthSchemes.Tenant;
})
// Tenant cookie scheme; every tenant request is revalidated against the user in the tenant database.
.AddWaslaTenantCookie(authCookieSecurePolicy)
// Central Admin cookie scheme; every Central Admin request is revalidated against the admin in CentralDb.
.AddWaslaCentralAdminCookie(authCookieSecurePolicy);

builder.Services.AddScoped<IAuthorizationHandler, TenantRoleAuthorizationHandler>();
builder.Services.AddScoped<ITenantNavigationAuthorizationService, TenantNavigationAuthorizationService>();
builder.Services.AddScoped<Wasla.Web.Ui.NoPlatformReader>();
builder.Services.AddWaslaOwnChannelPages();
builder.Services.AddScoped<Wasla.Web.Plans.PackageOfferReader>();
// Post-login destination: a safe ReturnUrl the user may open, otherwise the role's landing page (WAS-113).
builder.Services.AddWaslaTenantLandingPages();
// Print Bridge updates (WAS-63): the release offered to devices is the downloadable setup and its metadata.
builder.Services.AddSingleton<Wasla.Web.PrintBridge.PrintBridgeReleaseCatalog>();
// Report exports (WAS-184): one export at a time per user, a few at once per process.
builder.Services.AddWaslaReportExports();

// Tenant role policies, shared with Wasla.Api (WaslaTenantPolicies.AllowedRoles).
builder.Services.AddAuthorization(options => options.AddWaslaTenantRolePolicies());

// Rate limit automatic Print Bridge setup code exchange attempts (per client IP).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(RateLimitPolicies.PrintBridgeSetupExchange, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            }));
    RateLimitPolicies.AddStorefrontPolicies(options);
});

// Tenant and Central Admin login attempts and failures, and tenant forgot-password and reset-password requests, per
// tenant and client network (AuthenticationRateLimiting section), and the account cooldown (AuthenticationBackoff section).
builder.Services.AddWaslaWebAuthenticationRateLimiting(builder.Configuration);

// X-Forwarded-For / X-Forwarded-Proto only from the proxies listed under TrustedProxies.
builder.Services.AddWaslaTrustedProxies(builder.Configuration);

// Unknown tenant hosts: one CentralDb lookup per host per short TTL, bounded in size (TenantResolution:MissCache).
builder.Services.AddWaslaTenantHostMissCache(builder.Configuration);

// The marketing host shows only the coming-soon page until Wasla:MarketingSite:FullSiteEnabled publishes the full site.
builder.Services.Configure<MarketingSiteOptions>(builder.Configuration.GetSection(MarketingSiteOptions.SectionName));
// The pilot restaurant application at /pilot (WAS-217): off unless Wasla:PilotApplication:Enabled; outside Development
// it stays closed until every privacy notice fact under Wasla:PilotApplication:PrivacyNotice is configured, and in every
// environment until the CentralDb city catalog holds the 81 provinces. The readiness check logs why it is closed and
// any notification that started but never finished.
builder.Services.Configure<PilotApplicationOptions>(builder.Configuration.GetSection(PilotApplicationOptions.SectionName));
builder.Services.AddSingleton<PilotApplicationGate>();
builder.Services.AddHostedService<PilotApplicationReadinessCheck>();

// The terms of use and the privacy notices (WAS-314): their facts come from configuration only, and a text is published
// once every fact it names is there and everything it promises is confirmed (Wasla:LegalTexts, docs/operations/legal-texts.md).
builder.Services.Configure<LegalTextOptions>(builder.Configuration.GetSection(LegalTextOptions.SectionName));

// Temporary Development tools: off unless Development and explicitly enabled (appsettings.Development.json).
var developmentToolsSection = builder.Configuration.GetSection(DevelopmentToolsOptions.SectionName);
builder.Services.Configure<DevelopmentToolsOptions>(developmentToolsSection);
var tenantResetAvailable = DevelopmentToolsAvailability.IsTenantResetAvailable(
    builder.Environment,
    developmentToolsSection.Get<DevelopmentToolsOptions>());

builder.Services
    .AddControllersWithViews(options => options.Conventions.Add(new DevelopmentToolsConvention(tenantResetAvailable)))
    .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
    .AddDataAnnotationsLocalization(options =>
    {
        options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource));
    });

// The panel's own 404 page, and the page for a form from an outdated page, in place of the browser's (WAS-118).
builder.Services.AddWaslaStatusPages();

builder.Services.AddScoped<ICurrentTenantService, CurrentTenantService>();
builder.Services.AddWaslaInfrastructure(builder.Configuration);
// The Live Screen's Yemeksepeti state (WAS-344): requests Wasla's own public webhook address about once a minute.
builder.Services.AddYemeksepetiWebhookCheck(builder.Configuration);
// The public contact form: messages are stored in CentralDb and emailed to Wasla:Contact:RecipientEmail.
builder.Services.AddWaslaContactMessages(builder.Configuration);
// Registration drafts and mandatory owner phone verification (WAS-192): Wasla:Signup, and the SMS sender of
// Wasla:Sms:Mode (missing or Disabled fails closed; Fake only in Development).
builder.Services.AddWaslaRegistrationDrafts(builder.Configuration, builder.Environment);
// The tenant forgot-password queue and its background sender (WAS-99): in memory, so a restart drops waiting requests.
builder.Services.AddWaslaPasswordResetRequests();
// The order report by email (WAS-215): sent from here, because this host has the report's texts and file writers.
builder.Services.AddWaslaScheduledReportMails();
// Marketing and application host domains: outside Development they must be set to public host names (WAS-66).
builder.Services.AddWaslaHostDomains(builder.Configuration, builder.Environment);
builder.Services.AddWaslaHealthChecks();

// Live tenant notifications: the SignalR hub and, with Realtime:Internal, the loopback listener for Worker and Api.
builder.Services.AddWaslaRealtime(builder.Configuration);

var app = builder.Build();

app.Logger.LogInformation(
    "Environment={Environment}, AuthCookieSecurePolicy={SecurePolicy}",
    app.Environment.EnvironmentName,
    authCookieSecurePolicy);
app.Services.LogInternalListenerState(builder.Configuration);
var pilotGate = app.Services.GetRequiredService<PilotApplicationGate>();
if (pilotGate.ClosedForMissingNotice)
{
    app.Logger.LogWarning(
        "The pilot application form stays closed: Wasla:PilotApplication:Enabled is true, but the privacy notice lacks {MissingNoticeFields} (Environment={Environment}; a draft notice is shown only in Development).",
        string.Join(", ", pilotGate.MissingNoticeFields),
        app.Environment.EnvironmentName);
}
else if (pilotGate.Enabled && pilotGate.NoticeIsDraft)
{
    app.Logger.LogWarning(
        "The pilot application form is open with a draft privacy notice (Environment={Environment}); every other environment keeps it closed until {MissingNoticeFields} are set.",
        app.Environment.EnvironmentName,
        string.Join(", ", pilotGate.MissingNoticeFields));
}

var legalTexts = new LegalTexts(app.Services.GetRequiredService<IOptions<LegalTextOptions>>(), app.Environment);
if (!legalTexts.UserTextsAreOpen)
{
    app.Logger.LogWarning(
        "The terms of use, the users' privacy notice and the cookie policy are not published: {MissingLegalTextSettings} are not set. Their pages answer 404, and signup and the pilot invitation ask for no acceptance.",
        string.Join(", ", legalTexts.MissingForUserTexts));
}
if (!legalTexts.ContactNoticeIsOpen && app.Services.GetRequiredService<IOptions<MarketingSiteOptions>>().Value.FullSiteEnabled)
{
    app.Logger.LogWarning(
        "The contact form and its privacy notice are closed: {MissingLegalTextSettings} are not set.",
        string.Join(", ", legalTexts.MissingForContactNotice));
}
if (app.Services.GetRequiredService<IOptions<MarketingSiteOptions>>().Value.FullSiteEnabled)
{
    foreach (var page in new[] { LegalPage.About, LegalPage.SalesContract }.Where(page => !legalTexts.IsOpen(page)))
    {
        app.Logger.LogWarning(
            "{LegalPages} not published: {MissingLegalTextSettings} are not set.",
            page == LegalPage.About ? "The about page is" : "The delivery and refund terms and the distance sales contract are",
            string.Join(", ", legalTexts.MissingFor(page)));
    }
}

// First, so that everything after it (rate-limit partitions, HTTPS redirection, logs) sees the forwarded client.
app.UseWaslaTrustedProxies();
app.UseMiddleware<RequestDiagnosticsMiddleware>();
app.UseWaslaExceptionHandling(app.Environment);

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Only the marketing site belongs in search results; every other host answers with X-Robots-Tag: noindex.
app.UseMiddleware<SearchIndexingMiddleware>();

app.UseStaticFiles(EmailPictureFiles.StaticFileOptions());

var locOptions = app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>();
app.UseRequestLocalization(locOptions.Value);

// Around everything that may answer an empty 404 or refuse a form, tenant resolution included (WAS-118).
app.UseWaslaStatusPages();

// Before routing: on a restaurant's order page host the page is at the root.
app.UseMiddleware<OrderPageHostMiddleware>();

app.UseRouting();

// Live hub requests from another origin are refused before any tenant or session work.
app.UseWaslaRealtimeOriginCheck();

app.UseRateLimiter();

app.UseMiddleware<TenantResolutionMiddleware>();
app.UseMiddleware<PrintBridgeAuthMiddleware>();

// Before authentication: a tenant logout that fails on the tenant database, in the session check or in the revocation,
// gets the logout failure page instead of the error page.
app.UseMiddleware<TenantLogoutFailureMiddleware>();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapWaslaHealthChecks();
app.MapWaslaRealtime();
app.EnableWaslaTenantLandingPages();

app.Run();
