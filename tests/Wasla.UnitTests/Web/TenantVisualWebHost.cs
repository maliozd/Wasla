using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Platform;
using Wasla.Web;
using Wasla.Web.Localization;
using Wasla.Web.OwnChannel;
using Wasla.Web.Reports.Export;
using Wasla.Web.Realtime;
using Wasla.Infrastructure.Security;
using Wasla.Web.Security;
using Wasla.Web.StatusPages;
using CurrentTenantService = Wasla.Web.Tenant.CurrentTenantService;

namespace Wasla.UnitTests.Web;

/// <summary>
/// Serves the populated tenant application for visual checks: Dashboard, Orders and an order's details, the Live Screen
/// with its snapshot, Platform Connections, Users and the tenant settings pages, all through the real controllers, compiled
/// Razor views, wwwroot and Infrastructure services. CentralDb and the tenant database are file-backed SQLite databases
/// seeded with fake orders, connections, users and devices; nothing reaches a shared database, a provider or a printer.
/// Tenant resolution is replaced by one fixed tenant, and a test-only endpoint signs in its Owner with no password.
/// </summary>
internal sealed class TenantVisualWebHost : IAsyncDisposable
{
    public const string SignInPath = "/__test/tenant-sign-in";

    public static readonly Guid TenantId = Guid.Parse("81d0a2b4-3c55-4f0e-9a81-0d8a2c6e7b81");
    public static readonly Guid OwnerId = Guid.Parse("81000000-0000-4000-8000-000000000001");
    public static readonly Guid NewOwnerId = Guid.Parse("81000000-0000-4000-8000-000000000002");
    public static readonly Guid ResumingOwnerId = Guid.Parse("81000000-0000-4000-8000-000000000003");
    public static readonly Guid DetailOrderId = Guid.Parse("81000000-0000-4000-8000-0000000000a1");
    public static readonly Guid KitchenUserId = Guid.Parse("81000000-0000-4000-8000-000000000004");
    public static readonly Guid ManagerId = Guid.Parse("81000000-0000-4000-8000-000000000005");
    /// <summary>A Cashier session (<c>?as=cashier</c>); no Cashier is seeded.</summary>
    public static readonly Guid CashierSessionUserId = Guid.Parse("81000000-0000-4000-8000-0000000000f5");
    /// <summary>A Viewer session (<c>?as=viewer</c>); the seeded Viewer of the users list is another user.</summary>
    public static readonly Guid ViewerSessionUserId = Guid.Parse("81000000-0000-4000-8000-0000000000f6");

    private readonly WebApplication _app;
    private readonly string _contentRoot;
    private readonly CentralTestDatabase _central;
    private readonly RecordingTenantDbFactory _tenants;
    private readonly ServerErrorLog _serverErrors;
    private readonly RequestHolds _holds;

    private TenantVisualWebHost(
        WebApplication app, string contentRoot, CentralTestDatabase central, RecordingTenantDbFactory tenants, ServerErrorLog serverErrors, RequestHolds holds)
    {
        _app = app;
        _contentRoot = contentRoot;
        _central = central;
        _tenants = tenants;
        _serverErrors = serverErrors;
        _holds = holds;
        BaseAddress = new Uri(app.Urls.First());
    }

    public Uri BaseAddress { get; }

    /// <summary>The host's services, for driving server-side work (for example a print job) during a browser test.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// Every tenant database context opened from now on, the host's and the test's own, gets <paramref name="interceptor"/>,
    /// for a test that puts a write between two statements of one request.
    /// </summary>
    public void InterceptTenantDatabase(IInterceptor interceptor) =>
        _tenants.Override(TenantId, _ => Task.FromResult<TenantDbContext>(new SqliteAggregateTenantDbContext(_tenants.ConnectionStringFor(TenantId), interceptor)));

    /// <summary>
    /// <paramref name="tenantInSetup"/> seeds a tenant still in Setup with its setup checklist open, and three Owners at
    /// different points of guided setup: <see cref="OwnerId"/> in order training, <see cref="NewOwnerId"/> before the
    /// first-use decision and <see cref="ResumingOwnerId"/> in the platform connections section.
    /// <paramref name="configuration"/> adds or overrides settings, for example <c>Realtime:Internal</c>.
    /// <paramref name="seed"/> adds fake rows to the tenant database after the standard seed (it receives the seed time),
    /// for example a large set of active orders.
    /// <paramref name="configureServices"/> runs after the application's registrations, to replace a service such as a
    /// provider client with a scripted fake.
    /// </summary>
    public static Task<TenantVisualWebHost> StartAsync(
        bool tenantInSetup = false, IReadOnlyDictionary<string, string?>? configuration = null, Action<TenantDbContext, DateTime>? seed = null,
        Action<IServiceCollection>? configureServices = null) =>
        StartAsync(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot"), "http://127.0.0.1:0", tenantInSetup, configuration, seed, configureServices);

    public static Task<TenantVisualWebHost> StartAsync(string webRootPath, string url) => StartAsync(webRootPath, url, tenantInSetup: false);

    public static async Task<TenantVisualWebHost> StartAsync(
        string webRootPath, string url, bool tenantInSetup, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<TenantDbContext, DateTime>? seed = null, Action<IServiceCollection>? configureServices = null)
    {
        var central = new CentralTestDatabase();
        var tenants = new RecordingTenantDbFactory();
        SeedCentral(central);
        tenants.CreateTenantDatabase(TenantId);
        tenants.Override(TenantId, _ => Task.FromResult<TenantDbContext>(new SqliteAggregateTenantDbContext(tenants.ConnectionStringFor(TenantId))));
        using (var db = new SqliteAggregateTenantDbContext(tenants.ConnectionStringFor(TenantId)))
        {
            var now = DateTime.UtcNow;
            SeedTenant(db, now, tenantInSetup);
            db.SaveChanges();
            if (seed is not null)
            {
                seed(db, now);
                db.SaveChanges();
            }
        }

        var contentRoot = Directory.CreateTempSubdirectory("wasla-visual-host-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(SharedResource).Assembly.GetName().Name,
            ContentRootPath = contentRoot,
            // The real stylesheets and scripts, so a real browser renders the pages as deployed.
            WebRootPath = webRootPath
        });
        builder.WebHost.UseUrls(url);
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Platforms:ProviderMode"] = "Mock",
            // Never opened: CentralDbContext is replaced by SQLite below.
            ["ConnectionStrings:CentralDb"] = "Server=(none);Database=WaslaVisualTests",
            // The test sign-in stores no login session, so a periodic session check would close the live connection;
            // keep it beyond any test's length. Session checks are covered by the TenantSessionWebHost tests.
            ["Realtime:SessionRevalidationSeconds"] = "600"
        });
        if (configuration is not null)
            builder.Configuration.AddInMemoryCollection(configuration);

        var services = builder.Services;
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.Configure<RequestLocalizationOptions>(options =>
        {
            // The Web application's cultures (Gregorian in every language), chosen by the culture cookie only.
            WaslaRequestLocalization.Configure(options);
            options.RequestCultureProviders = new List<IRequestCultureProvider> { new CookieRequestCultureProvider() };
        });
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery();

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = AuthSchemes.Tenant;
                options.DefaultAuthenticateScheme = AuthSchemes.Tenant;
                options.DefaultChallengeScheme = AuthSchemes.Tenant;
            })
            .AddCookie(AuthSchemes.Tenant, options =>
            {
                options.Cookie.Name = TenantAuthCookieNames.Active;
                options.LoginPath = "/auth/login";
                options.AccessDeniedPath = "/auth/access-denied";
            })
            .AddCookie(AuthSchemes.CentralAdmin, options => options.Cookie.Name = CentralAdminAuthCookieNames.Active);

        // Same tenant role policies as Program.cs.
        services.AddScoped<ICurrentTenantService, CurrentTenantService>();
        services.AddScoped<IAuthorizationHandler, TenantRoleAuthorizationHandler>();
        services.AddScoped<ITenantNavigationAuthorizationService, TenantNavigationAuthorizationService>();
        services.AddScoped<Wasla.Web.Ui.NoPlatformReader>();
        services.AddWaslaOwnChannelPages();
        services.AddScoped<Wasla.Web.Plans.PackageOfferReader>();
        services.Configure<Wasla.Web.Legal.LegalTextOptions>(builder.Configuration.GetSection(Wasla.Web.Legal.LegalTextOptions.SectionName));
        services.AddWaslaTenantLandingPages();
        // The report export endpoint's gate, as in Web Program.cs (WAS-184).
        services.AddWaslaReportExports();
        services.AddWaslaScheduledReportMails();
        services.AddAuthorization(options =>
        {
            AddTenantRolePolicy(options, TenantPolicies.TenantOwner, UserRole.Owner);
            AddTenantRolePolicy(options, TenantPolicies.TenantManagerOrOwner, UserRole.Owner, UserRole.Manager);
            AddTenantRolePolicy(options, TenantPolicies.CanManageTenantUsers, UserRole.Owner);
            AddTenantRolePolicy(options, TenantPolicies.CanManageTenantSettings, UserRole.Owner);
            AddTenantRolePolicy(options, TenantPolicies.CanManagePrintBridgeDevices, UserRole.Owner);
            AddTenantRolePolicy(options, TenantPolicies.CanManageDeviceSecurity, UserRole.Owner);
            AddTenantRolePolicy(options, TenantPolicies.CanViewOrders, UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer);
            AddTenantRolePolicy(options, TenantPolicies.CanManageOrders, UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier);
            AddTenantRolePolicy(options, TenantPolicies.CanManualPrint, UserRole.Owner, UserRole.Manager, UserRole.Cashier);
            AddTenantRolePolicy(options, TenantPolicies.CanViewLiveScreen, UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer);
            AddTenantRolePolicy(options, TenantPolicies.CanViewReports, UserRole.Owner, UserRole.Manager, UserRole.Viewer);
            AddTenantRolePolicy(options, TenantPolicies.CanManagePlatformStoreAndMenu, UserRole.Owner, UserRole.Manager);
            AddTenantRolePolicy(options, TenantPolicies.CanAnswerRefundRequests, UserRole.Owner, UserRole.Manager, UserRole.Cashier);
            AddTenantRolePolicy(options, TenantPolicies.AuthenticatedTenantUser, UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer);
        });
        services.AddControllersWithViews()
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization(options =>
                options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

        // The real application services, with both databases replaced by the seeded SQLite ones.
        services.AddWaslaInfrastructure(builder.Configuration);
        services.RemoveAll<DbContextOptions<CentralDbContext>>();
        services.RemoveAll<CentralDbContext>();
        services.AddDbContext<CentralDbContext>(options => options.UseSqlite(central.ConnectionString));
        services.RemoveAll<ITenantDbContextFactory>();
        services.AddSingleton<ITenantDbContextFactory>(tenants);
        // AesSecretManager needs the machine's ENCRYPTION_MASTER_KEY, which a developer machine may have and CI does not;
        // the seeded credentials are fake markers that no page decrypts.
        services.RemoveAll<ISecretManager>();
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        // The live tenant hub and its notifier, as in Web Program.cs.
        services.AddWaslaRealtime(builder.Configuration);
        // The login limits and the account backoff the tenant AuthController takes, as Web Program.cs registers them.
        services.AddWaslaWebAuthenticationRateLimiting(builder.Configuration);
        // The account backoff key Web and Api derive from ENCRYPTION_MASTER_KEY, which CI does not have.
        Wasla.UnitTests.Auth.BackoffTestKey.Use(services);
        Wasla.UnitTests.Couriers.CourierTestKit.UseTestKey(services);
        Wasla.UnitTests.OwnChannel.OwnChannelTestKit.UseTestKey(services);
        // The forgot-password queue the tenant AuthController takes (WAS-99), as Web Program.cs registers it.
        services.AddWaslaPasswordResetRequests();
        // The panel's 404 and outdated-form pages (WAS-118), as in Web Program.cs.
        services.AddWaslaStatusPages();
        // SQLite has no DATEDIFF, which the report's stage times need (WAS-202).
        services.AddSingleton<Wasla.Application.Abstractions.Reports.IOrderDurationReportService>(new Wasla.UnitTests.Reports.FixedDurations());
        configureServices?.Invoke(services);

        var app = builder.Build();
        var serverErrors = new ServerErrorLog();
        app.Use(async (http, next) =>
        {
            // Logging is off and the browser shows its own error page for an empty 500, so an exception in a page is
            // recorded here for the test's failure message (a CI run is diagnosed from that message alone).
            try
            {
                await next(http);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                // The browser abandoned the request (a page or frame closed while its poll was running). That is not a
                // server error, and ASP.NET Core treats it as a client disconnect too.
                throw;
            }
            catch (Exception ex)
            {
                serverErrors.Add(http.Request.Path, ex);
                throw;
            }
        });
        var holds = new RequestHolds();
        app.Use(async (http, next) =>
        {
            var hold = holds.Take(http.Request);
            if (hold is not null)
                await hold.WaitAsync(http);
            await next(http);
        });
        app.UseStaticFiles();
        app.UseRequestLocalization();
        app.UseWaslaStatusPages();
        app.UseRouting();
        app.UseWaslaRealtimeOriginCheck();

        // Stands in for TenantResolutionMiddleware: every request is this tenant.
        var tenant = new ResolvedTenantDto(TenantId, "Visual Test Restaurant", "visual-test", "127.0.0.1");
        app.Use((http, next) =>
        {
            http.Items["CurrentTenant"] = tenant;
            return next(http);
        });

        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet(SignInPath, async (HttpContext http) =>
        {
            // ?as=new or ?as=resume signs in one of the Owners seeded for a tenant in setup; ?as=kitchen a Kitchen user,
            // ?as=manager the Manager, ?as=viewer a Viewer, ?as=cashier a Cashier.
            var userId = http.Request.Query["as"].ToString() switch
            {
                "new" => NewOwnerId,
                "resume" => ResumingOwnerId,
                "kitchen" => KitchenUserId,
                "manager" => ManagerId,
                "viewer" => ViewerSessionUserId,
                "cashier" => CashierSessionUserId,
                _ => OwnerId
            };
            var role = userId == KitchenUserId ? UserRole.Kitchen
                : userId == ManagerId ? UserRole.Manager
                : userId == ViewerSessionUserId ? UserRole.Viewer
                : userId == CashierSessionUserId ? UserRole.Cashier
                : UserRole.Owner;
            // The session claims the real sign-in issues, with the user's stored security stamp (a new one for a user that is
            // not seeded) and a login session id, so that actions for the session's own user, such as the name and password
            // changes of Account settings (WAS-301), find it. This host does not revalidate sessions, so no session is stored.
            Guid stamp;
            await using (var db = await http.RequestServices.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantId, http.RequestAborted))
                stamp = await db.AppUsers.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleOrDefaultAsync(http.RequestAborted);
            var identity = new ClaimsIdentity(
                Wasla.Application.Security.TenantSessionClaims
                    .Create(TenantId, userId, role, stamp == Guid.Empty ? Guid.NewGuid() : stamp, Guid.NewGuid())
                    .Append(new Claim(ClaimTypes.Name, "Visual Owner"))
                    .Append(new Claim(ClaimTypes.Email, "owner@visual.test")),
                AuthSchemes.Tenant);
            await http.SignInAsync(AuthSchemes.Tenant, new ClaimsPrincipal(identity));
            return Results.Ok();
        });

        app.MapControllers();
        app.MapControllerRoute(name: "areas", pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");
        app.MapWaslaRealtime();
        app.EnableWaslaTenantLandingPages();

        await app.StartAsync();
        return new TenantVisualWebHost(app, contentRoot, central, tenants, serverErrors, holds);
    }

    /// <summary>
    /// The unhandled exceptions of this host's requests so far, newest first, one line each ("path: type: message @
    /// first Wasla frame"), or null when there were none.
    /// </summary>
    public string? ServerErrors => _serverErrors.Describe();

    /// <summary>
    /// The same as <see cref="ServerErrors"/>, limited to the requests for one of <paramref name="paths"/> (a page and
    /// the files it loads), or null when there were none.
    /// </summary>
    public string? ServerErrorsFor(params PathString[] paths) => _serverErrors.Describe(paths);

    private sealed class ServerErrorLog
    {
        private readonly System.Collections.Concurrent.ConcurrentStack<(PathString Path, string Line)> _errors = new();

        public void Add(PathString path, Exception exception)
        {
            var root = exception.GetBaseException();
            var frame = new System.Diagnostics.StackTrace(root).GetFrames()
                .Select(f => f.GetMethod())
                .FirstOrDefault(m => m?.DeclaringType?.FullName?.StartsWith("Wasla.", StringComparison.Ordinal) == true);
            var where = frame is null ? "" : $" @ {frame.DeclaringType!.FullName}.{frame.Name}";
            _errors.Push((path, $"{path}: {root.GetType().Name}: {root.Message}{where}"));
        }

        public string? Describe() => Describe(_errors.ToArray());

        public string? Describe(PathString[] paths) =>
            Describe(_errors.Where(e => paths.Any(p => p.Equals(e.Path, StringComparison.OrdinalIgnoreCase))).ToArray());

        private static string? Describe((PathString Path, string Line)[] newestFirst) => newestFirst.Length == 0
            ? null
            : $"{newestFirst.Length} server error(s), newest: {string.Join(" | ", newestFirst.Take(3).Select(e => e.Line))}";
    }

    /// <summary>
    /// Holds the next <paramref name="method"/> request for <paramref name="path"/> before it is handled, until the hold is
    /// released: the page waits for that answer as for a slow server, and the answer is made at the release.
    /// </summary>
    public RequestHold HoldNextRequest(string method, PathString path) => _holds.Add(method, path);

    internal sealed class RequestHold(string method, PathString path)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Method { get; } = method;
        public PathString Path { get; } = path;

        /// <summary>Completes once the request has arrived and is held.</summary>
        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        internal Task WaitAsync(HttpContext http)
        {
            _reached.TrySetResult();
            return _released.Task.WaitAsync(http.RequestAborted);
        }
    }

    private sealed class RequestHolds
    {
        private readonly object _gate = new();
        private readonly List<RequestHold> _waiting = [];
        private readonly List<RequestHold> _all = [];

        public RequestHold Add(string method, PathString path)
        {
            var hold = new RequestHold(method, path);
            lock (_gate)
            {
                _waiting.Add(hold);
                _all.Add(hold);
            }
            return hold;
        }

        public RequestHold? Take(HttpRequest request)
        {
            lock (_gate)
            {
                var hold = _waiting.FirstOrDefault(h =>
                    string.Equals(h.Method, request.Method, StringComparison.OrdinalIgnoreCase) && h.Path.Equals(request.Path, StringComparison.OrdinalIgnoreCase));
                if (hold is not null)
                    _waiting.Remove(hold);
                return hold;
            }
        }

        /// <summary>A test that failed while holding a request must not keep the host from stopping.</summary>
        public void ReleaseAll()
        {
            lock (_gate)
            {
                foreach (var hold in _all)
                    hold.Release();
            }
        }
    }

    /// <summary>
    /// A real browser with the culture cookie for this origin and a signed-in Owner session, at the given viewport. Null
    /// when no Chromium browser is installed.
    /// </summary>
    public async Task<HeadlessChromium?> BrowserAsync(string culture, int width, int height, bool mobile, CancellationToken ct, string? signInAs = null)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            return null;

        var cookies = new System.Net.CookieContainer();
        using (var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true }) { BaseAddress = BaseAddress })
            (await client.GetAsync(signInAs is null ? SignInPath : $"{SignInPath}?as={signInAs}", ct)).EnsureSuccessStatusCode();

        var browser = await HeadlessChromium.StartAsync(executable, ct);
        return await browser.SetUpAsync(async started =>
        {
            foreach (System.Net.Cookie cookie in cookies.GetCookies(BaseAddress))
                await started.SetCookieAsync(BaseAddress, cookie.Name, cookie.Value, ct);
            await started.SetCookieAsync(BaseAddress, CookieRequestCultureProvider.DefaultCookieName,
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))), ct);
            await started.SetViewportAsync(width, height, mobile, ct);
        });
    }

    public async ValueTask DisposeAsync()
    {
        _holds.ReleaseAll();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
        try { Directory.Delete(_contentRoot, recursive: true); } catch (IOException) { }
    }

    private static void AddTenantRolePolicy(AuthorizationOptions options, string name, params UserRole[] roles) =>
        options.AddPolicy(name, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.Requirements.Add(new TenantRoleRequirement(roles));
        });

    private static void SeedCentral(CentralTestDatabase central)
    {
        using var db = central.CreateContext();
        var now = DateTime.UtcNow;
        db.Tenants.Add(new Tenant
        {
            Id = TenantId,
            Name = "Visual Test Restaurant",
            Slug = "visual-test",
            PrimaryDomain = "visual-test.app.wasla.local",
            DatabaseName = "Wasla_Tenant_visual_test",
            EncryptedConnectionString = SecretMarkers.EncryptedConnectionString,
            IsActive = true,
            CreatedAt = now.AddDays(-30),
            UpdatedAt = now.AddDays(-30)
        });
        db.PrintBridgeDevices.Add(new PrintBridgeDevice
        {
            TenantId = TenantId,
            Name = "Kitchen printer",
            TokenHash = SecretMarkers.TokenHash + "kitchen",
            IsActive = true,
            LastSeenAt = now.AddSeconds(-20),
            AppVersion = "1.4.2",
            MachineName = "KITCHEN-PC",
            InstallationId = Guid.NewGuid()
        });
        db.PrintBridgeDevices.Add(new PrintBridgeDevice
        {
            TenantId = TenantId,
            Name = "Front desk",
            TokenHash = SecretMarkers.TokenHash + "desk",
            IsActive = true,
            LastSeenAt = now.AddDays(-2),
            AppVersion = "1.4.0",
            MachineName = "DESK-PC",
            InstallationId = Guid.NewGuid()
        });
        db.SaveChanges();
    }

    private static void SeedTenant(TenantDbContext db, DateTime now, bool tenantInSetup)
    {
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = TenantOperationalModes.SettingsId,
            OperationalMode = tenantInSetup ? TenantOperationalMode.Setup : TenantOperationalMode.Live,
            AutoApproveNewOrders = false,
            AutoPrintReceiptOnAutoApprove = true,
            SetupGuidanceCompletedAtUtc = tenantInSetup ? null : now.AddDays(-20)
        });

        var branch = new Branch { Name = "Kadıköy", Address = "Moda Cd. 12, İstanbul", IsActive = true };
        db.Branches.Add(branch);

        db.AppUsers.Add(new AppUser { Id = OwnerId, Email = "owner@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "Ayşe Owner", Role = UserRole.Owner, IsActive = true, LastLoginAt = now.AddMinutes(-5), CreatedAt = now.AddDays(-30) });
        db.AppUsers.Add(new AppUser { Id = ManagerId, Email = "manager@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "Selim Manager", Role = UserRole.Manager, IsActive = true, LastLoginAt = now.AddDays(-1), CreatedAt = now.AddDays(-25) });
        db.AppUsers.Add(new AppUser { Email = "kitchen@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "Kitchen Screen", Role = UserRole.Kitchen, IsActive = false, CreatedAt = now.AddDays(-20) });
        db.AppUsers.Add(new AppUser { Email = "viewer@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "", Role = UserRole.Viewer, IsActive = true, CreatedAt = now.AddDays(-2) });
        if (tenantInSetup)
        {
            db.AppUsers.Add(new AppUser { Id = NewOwnerId, Email = "new-owner@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "New Owner", Role = UserRole.Owner, IsActive = true, CreatedAt = now.AddDays(-1) });
            db.AppUsers.Add(new AppUser { Id = ResumingOwnerId, Email = "resuming-owner@visual.test", PasswordHash = SecretMarkers.TenantUserPasswordHash, FullName = "Resuming Owner", Role = UserRole.Owner, IsActive = true, CreatedAt = now.AddDays(-1) });
            db.UserGuidedSetupStates.Add(new UserGuidedSetupState { UserId = OwnerId, Status = GuidedSetupStatus.InProgress, CurrentSectionKey = "live-screen-demo", StartedAtUtc = now.AddHours(-1) });
            db.UserGuidedSetupStates.Add(new UserGuidedSetupState { UserId = NewOwnerId, Status = GuidedSetupStatus.NotStarted });
            db.UserGuidedSetupStates.Add(new UserGuidedSetupState { UserId = ResumingOwnerId, Status = GuidedSetupStatus.InProgress, CurrentSectionKey = "platform-connections", StartedAtUtc = now.AddHours(-1) });
        }
        else
        {
            db.UserGuidedSetupStates.Add(new UserGuidedSetupState { UserId = OwnerId, Status = GuidedSetupStatus.Completed, StartedAtUtc = now.AddDays(-20), CompletedAtUtc = now.AddDays(-19) });
        }

        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.Yemeksepeti, StoreId = YemeksepetiStoreId, EncryptedApiKey = SecretMarkers.ApiKey,
            EncryptedApiSecret = SecretMarkers.ApiSecret, IsActive = true, LastSyncAttempt = now.AddSeconds(-30), LastSuccessfulSync = now.AddSeconds(-30)
        });
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek, StoreId = TrendyolStoreId, SupplierId = TrendyolSupplierId, EncryptedApiKey = SecretMarkers.ApiKey,
            EncryptedApiSecret = SecretMarkers.ApiSecret, IsActive = true, LastSyncAttempt = now.AddMinutes(-1), LastSuccessfulSync = now.AddHours(-3),
            ConsecutiveFailures = 4, CircuitOpenUntil = now.AddMinutes(10)
        });

        var orders = new[]
        {
            Order(DetailOrderId, FoodPlatform.Yemeksepeti, "YS-48211", OrderStatus.New, "Zeynep Kaya", 412.50m, now.AddMinutes(-2), "Please ring the bell twice."),
            Order(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "TY-77310", OrderStatus.Preparing, "Can Demir", 238.00m, now.AddMinutes(-6), null),
            Order(Guid.NewGuid(), FoodPlatform.Yemeksepeti, "YS-10944", OrderStatus.Preparing, "Elif Şahin", 189.90m, now.AddMinutes(-11), null),
            Order(Guid.NewGuid(), FoodPlatform.Yemeksepeti, "YS-48190", OrderStatus.ReadyForPickup, "Burak Yılmaz", 655.00m, now.AddMinutes(-18), "No cutlery."),
            Order(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "TY-77288", OrderStatus.OnTheWay, "Selin Arslan", 302.40m, now.AddMinutes(-31), null),
            Order(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "TY-10901", OrderStatus.Delivered, "Deniz Aydın", 147.00m, now.AddMinutes(-45), null, deliveredAt: now.AddMinutes(-1)),
            Order(Guid.NewGuid(), FoodPlatform.Yemeksepeti, "YS-48102", OrderStatus.Cancelled, "Okan Çelik", 96.50m, now.AddMinutes(-70), null),
            Order(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "TY-76002", OrderStatus.Delivered, "Ece Koç", 274.00m, now.AddDays(-1), null, deliveredAt: now.AddDays(-1).AddMinutes(30))
        };
        db.Orders.AddRange(orders);

        // The report's open time (WAS-282): Trendyol GO read as open, then closed, with an unread stretch before now.
        var readConnection = Guid.Parse("81000000-0000-4000-8000-0000000000b1");
        db.PlatformBranchStatusPeriods.AddRange(
            new PlatformBranchStatusPeriod { ConnectionId = readConnection, Platform = FoodPlatform.TrendyolYemek, StoreId = "visual", Status = PlatformTargetStatus.Open, StartedAt = now.AddDays(-3), Until = now.AddDays(-1) },
            new PlatformBranchStatusPeriod { ConnectionId = readConnection, Platform = FoodPlatform.TrendyolYemek, StoreId = "visual", Status = PlatformTargetStatus.Closed, StartedAt = now.AddDays(-1), Until = now.AddHours(-20), IsCurrent = true });

        db.PrintJobs.Add(new PrintJob { OrderId = orders[1].Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}", AttemptCount = 1, PrintedAt = now.AddMinutes(-5) });
        db.PrintJobs.Add(new PrintJob { OrderId = orders[2].Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Failed, PayloadJson = "{}", AttemptCount = 3, ErrorMessage = "Printer offline", LastAttemptAt = now.AddMinutes(-9) });
        // The Live Screen calls a receipt still Pending one minute after it was created a waiting receipt (WAS-340). Created
        // with the host, this one would turn into a waiting receipt part-way through a class that shares the host, and an
        // unchanged snapshot would suddenly add its marker (LiveScreenLargeSnapshotBrowserTests). It has waited five
        // minutes already, so every snapshot in the host's life shows the same marker (TenantVisualWebHostReceiptTests).
        db.PrintJobs.Add(new PrintJob { OrderId = orders[3].Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}", CreatedAt = now.AddMinutes(-5), UpdatedAt = now.AddMinutes(-5) });
    }

    internal const string YemeksepetiStoreId = "YS-1001";
    internal const string TrendyolStoreId = "TY-2002";
    private const string TrendyolSupplierId = "5501";

    /// <summary>
    /// The Orders list of yesterday and today in Türkiye. The list opens on today only, and a seeded order some minutes
    /// old is yesterday's for as many minutes after midnight there.
    /// </summary>
    public static string RecentOrdersPath
    {
        get
        {
            var today = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
            return $"/orders?startDate={OrdersReceivedAtQueryRange.FormatWebDate(today.AddDays(-1))}&endDate={OrdersReceivedAtQueryRange.FormatWebDate(today)}";
        }
    }

    /// <summary>
    /// The store of the connection this host seeds for <paramref name="platform"/>. An order seeded
    /// for the platform records it, as an order imported under that connection would (WAS-241).
    /// </summary>
    public static string? StoreIdOf(FoodPlatform platform) => platform switch
    {
        FoodPlatform.Yemeksepeti => YemeksepetiStoreId,
        FoodPlatform.TrendyolYemek => TrendyolStoreId,
        _ => null
    };

    /// <summary>The supplier of the connection this host seeds for <paramref name="platform"/>, recorded with <see cref="StoreIdOf"/>.</summary>
    public static string? SupplierIdOf(FoodPlatform platform) => platform == FoodPlatform.TrendyolYemek ? TrendyolSupplierId : null;

    private static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, string customer, decimal total,
        DateTime receivedAt, string? note, DateTime? deliveredAt = null) => new()
    {
        Id = id,
        Platform = platform,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{platform}:{code}",
        StoreId = StoreIdOf(platform),
        SupplierId = SupplierIdOf(platform),
        InternalStatus = status,
        PlatformStatus = status.ToString(),
        CustomerName = customer,
        CustomerPhone = "5551112233",
        CustomerAddress = "Caferağa Mh. Moda Cd. No: 12, Kadıköy",
        CustomerNote = note,
        TotalAmount = total,
        DeliveryFee = 19.90m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = receivedAt,
        ReceivedAt = receivedAt,
        AcceptedAt = status is OrderStatus.New or OrderStatus.Cancelled ? null : receivedAt.AddMinutes(1),
        DeliveredAt = deliveredAt,
        CancelledAt = status == OrderStatus.Cancelled ? receivedAt.AddMinutes(4) : null,
        RawPayloadJson = "{}",
        Items =
        [
            new OrderItem { ProductName = "Adana Kebap", Quantity = 2, UnitPrice = 140m, TotalPrice = 280m, Notes = "Extra spicy" },
            new OrderItem { ProductName = "Ayran", Quantity = 2, UnitPrice = 25m, TotalPrice = 50m },
            new OrderItem { ProductName = "Künefe", Quantity = 1, UnitPrice = 82.5m, TotalPrice = 82.5m }
        ]
    };

    /// <summary>
    /// SQLite cannot sum decimals, which the Dashboard does on SQL Server, so amounts are read as doubles here. Test data
    /// only: the product keeps its decimal columns.
    /// </summary>
    private sealed class SqliteAggregateTenantDbContext(string connectionString, IInterceptor? interceptor = null)
        : TenantDbContext(interceptor is null
            ? new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connectionString).Options
            : new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            configurationBuilder.Properties<decimal>().HaveConversion<double>();
        }
    }
}
