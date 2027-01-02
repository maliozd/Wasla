using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SetCookieHeaderValue = Microsoft.Net.Http.Headers.SetCookieHeaderValue;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.Web;
using Wasla.Web.Middleware;
using Wasla.Web.OwnChannel;
using Wasla.Web.Realtime;
using Wasla.Web.Reports.Export;
using Wasla.Web.Routing;
using Wasla.Infrastructure.Security;
using Wasla.UnitTests.Web;
using Wasla.Web.Security;
using Wasla.Web.StatusPages;
using CurrentTenantService = Wasla.Web.Tenant.CurrentTenantService;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// Serves the tenant application in-process for tenant session tests: the real <see cref="TenantResolutionMiddleware"/>
/// resolving two tenant hosts (<c>alpha.app.wasla.local</c>, <c>beta.app.wasla.local</c>) from a SQLite CentralDb, the real tenant
/// cookie scheme, the tenant role policies Web Program.cs registers, the real tenant AuthController and
/// TenantUsersController with their compiled views, and the real Infrastructure services over one SQLite database per
/// tenant. Requests carry a tenant host in the Host header. Users, passwords and data are fake.
/// </summary>
internal sealed class TenantSessionWebHost : IAsyncDisposable
{
    public const string Password = "Correct-Horse-9";
    public const string AlphaHost = "alpha.app.wasla.local";
    public const string BetaHost = "beta.app.wasla.local";

    private readonly WebApplication _app;
    private readonly string _contentRoot;
    private readonly TenantSessionStorage _storage;
    private readonly bool _ownsStorage;

    private TenantSessionWebHost(
        WebApplication app,
        string contentRoot,
        TenantSessionStorage storage,
        bool ownsStorage,
        RecordingTenantDbFactory tenants,
        CapturingLoggerProvider logs)
    {
        _app = app;
        _contentRoot = contentRoot;
        _storage = storage;
        _ownsStorage = ownsStorage;
        Tenants = tenants;
        AlphaId = storage.AlphaId;
        BetaId = storage.BetaId;
        Logs = logs;
        BaseAddress = new Uri(app.Urls.First());
    }

    public Uri BaseAddress { get; }

    public Guid AlphaId { get; }

    public Guid BetaId { get; }

    public RecordingTenantDbFactory Tenants { get; }

    public CapturingLoggerProvider Logs { get; }

    public IServiceProvider Services => _app.Services;

    public CentralTestDatabase Central => _storage.Central;

    /// <summary>
    /// Starts the host. With <paramref name="sharedDataProtectionKeys"/>, Data Protection uses application name
    /// <c>Wasla</c> and that key folder, as Web and Api do when an operator points both at one key ring; otherwise the
    /// keys are ephemeral and private to this host.
    /// </summary>
    /// <param name="storage">
    /// The databases to run on, owned by the caller and kept when this host stops, so another host (a second instance,
    /// or this one started again) can use them. Without it the host creates its own and deletes them when disposed.
    /// </param>
    /// <param name="configuration">Extra configuration, for example rate limits or trusted proxies.</param>
    /// <param name="configureServices">Runs after the application's registrations, to wrap or replace a service.</param>
    /// <param name="withoutWebRoot">
    /// Starts without a web root, as Web started from a folder that has no <c>wwwroot</c>: ASP.NET Core then leaves
    /// <c>WebRootPath</c> null (the temporary content root has none).
    /// </param>
    public static async Task<TenantSessionWebHost> StartAsync(
        DirectoryInfo? sharedDataProtectionKeys = null,
        IReadOnlyDictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? configureServices = null,
        bool withoutWebRoot = false,
        TenantSessionStorage? storage = null)
    {
        var ownsStorage = storage is null;
        storage ??= new TenantSessionStorage();
        var central = storage.Central;
        var tenants = storage.OpenTenants();

        var contentRoot = Directory.CreateTempSubdirectory("wasla-session-host-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(SharedResource).Assembly.GetName().Name,
            ContentRootPath = contentRoot,
            WebRootPath = withoutWebRoot ? null : TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot")
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var logs = new CapturingLoggerProvider();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Platforms:ProviderMode"] = "Mock",
            // Never opened: CentralDbContext is replaced by SQLite below.
            ["ConnectionStrings:CentralDb"] = "Server=(none);Database=WaslaSessionTests",
            // The contact and pilot forms Program.cs registers; Email:Provider defaults to Log, so nothing is sent.
            ["Wasla:Contact:RecipientEmail"] = "contact-inbox@wasla.test"
        });
        if (configuration is not null)
            builder.Configuration.AddInMemoryCollection(configuration);

        var services = builder.Services;
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.Configure<RequestLocalizationOptions>(options =>
        {
            var supported = new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" }.Select(PageCulture.Of).ToList();
            options.DefaultRequestCulture = new RequestCulture("en-US");
            options.SupportedCultures = supported;
            options.SupportedUICultures = supported;
            options.RequestCultureProviders = new List<IRequestCultureProvider> { new CookieRequestCultureProvider() };
        });
        if (sharedDataProtectionKeys is null)
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
        else
            services.AddDataProtection().SetApplicationName("Wasla").PersistKeysToFileSystem(sharedDataProtectionKeys);
        services.AddAntiforgery();

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = AuthSchemes.Tenant;
                options.DefaultAuthenticateScheme = AuthSchemes.Tenant;
                options.DefaultChallengeScheme = AuthSchemes.Tenant;
            })
            // The tenant cookie registration Web Program.cs uses, including its session revalidation.
            .AddWaslaTenantCookie(CookieSecurePolicy.SameAsRequest)
            .AddCookie(AuthSchemes.CentralAdmin, options => options.Cookie.Name = CentralAdminAuthCookieNames.Active);

        services.AddScoped<ICurrentTenantService, CurrentTenantService>();
        services.AddScoped<IAuthorizationHandler, TenantRoleAuthorizationHandler>();
        services.AddScoped<ITenantNavigationAuthorizationService, TenantNavigationAuthorizationService>();
        services.AddScoped<Wasla.Web.Ui.NoPlatformReader>();
        services.AddWaslaOwnChannelPages();
        services.AddScoped<Wasla.Web.Plans.PackageOfferReader>();
        services.AddWaslaTenantLandingPages();
        // The tenant role policies Web Program.cs registers (the shared table, also used by Wasla.Api).
        services.AddAuthorization(options => options.AddWaslaTenantRolePolicies());
        services.AddControllersWithViews()
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization(options =>
                options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

        // The real application services, with both databases replaced by SQLite.
        services.AddWaslaInfrastructure(builder.Configuration);
        services.RemoveAll<DbContextOptions<CentralDbContext>>();
        services.RemoveAll<CentralDbContext>();
        services.AddDbContext<CentralDbContext>(options => options.UseSqlite(central.ConnectionString));
        services.RemoveAll<ITenantDbContextFactory>();
        services.AddSingleton<ITenantDbContextFactory>(tenants);
        // AesSecretManager needs the machine's ENCRYPTION_MASTER_KEY, which a developer machine may have and CI does not
        // (pages such as Orders resolve services that take it); nothing here decrypts a real secret.
        services.RemoveAll<Wasla.Application.Abstractions.Security.ISecretManager>();
        services.AddSingleton<Wasla.Application.Abstractions.Security.ISecretManager, Wasla.UnitTests.Platform.PassthroughSecrets>();

        // The login rate limits, trusted proxies and unknown-host cache Web Program.cs registers.
        services.AddWaslaWebAuthenticationRateLimiting(builder.Configuration);
        // The account backoff key Web and Api derive from ENCRYPTION_MASTER_KEY, which CI does not have.
        Wasla.UnitTests.Auth.BackoffTestKey.Use(services);
        Wasla.UnitTests.Couriers.CourierTestKit.UseTestKey(services);
        Wasla.UnitTests.OwnChannel.OwnChannelTestKit.UseTestKey(services);
        services.AddWaslaTrustedProxies(builder.Configuration);
        services.AddWaslaTenantHostMissCache(builder.Configuration);
        // Wasla:MarketingSite as Program.cs binds it: without the test's configuration only the coming-soon page is published.
        services.Configure<MarketingSiteOptions>(builder.Configuration.GetSection(MarketingSiteOptions.SectionName));
        // The pilot application (WAS-217) and the contact messages it is stored with, as Program.cs registers them.
        services.Configure<PilotApplicationOptions>(builder.Configuration.GetSection(PilotApplicationOptions.SectionName));
        services.Configure<Wasla.Web.Legal.LegalTextOptions>(builder.Configuration.GetSection(Wasla.Web.Legal.LegalTextOptions.SectionName));
        services.AddSingleton<PilotApplicationGate>();
        services.AddWaslaContactMessages(builder.Configuration);
        // The device API answers with it (PrintBridgeApiController), as in Program.cs.
        services.AddSingleton<Wasla.Web.PrintBridge.PrintBridgeReleaseCatalog>();
        // The live tenant hub, its notifier and (with Realtime:Internal) the loopback listener, as in Web Program.cs.
        services.AddWaslaRealtime(builder.Configuration);
        // Registration drafts with the fake SMS sender (WAS-192), as the signup page on this host needs them.
        services.AddWaslaRegistrationDrafts(builder.Configuration, builder.Environment);
        Wasla.UnitTests.Signup.SignupWebHost.UseFakeSms(services);
        // The forgot-password queue and its background sender (WAS-99), as in Web Program.cs.
        services.AddWaslaPasswordResetRequests();
        // The report emails (WAS-215), as in Web Program.cs; Email:Provider is Log here, so the sender does nothing.
        services.AddWaslaScheduledReportMails();
        // The panel's 404 and outdated-form pages (WAS-118), as in Web Program.cs.
        services.AddWaslaStatusPages();
        // The own order page's limits (WAS-421), as in Web Program.cs. Setup code exchanges are not limited here.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicies.PrintBridgeSetupExchange, _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test"));
            RateLimitPolicies.AddStorefrontPolicies(options);
        });
        configureServices?.Invoke(services);

        var app = builder.Build();

        // Same middleware order as Web Program.cs.
        app.UseWaslaTrustedProxies();
        app.UseWaslaExceptionHandling(app.Environment);
        app.UseMiddleware<SearchIndexingMiddleware>();
        app.UseStaticFiles();
        app.UseRequestLocalization();
        app.UseWaslaStatusPages();
        app.UseMiddleware<OrderPageHostMiddleware>();
        app.UseRouting();
        app.UseWaslaRealtimeOriginCheck();
        app.UseRateLimiter();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseMiddleware<PrintBridgeAuthMiddleware>();
        app.UseMiddleware<TenantLogoutFailureMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapControllerRoute(name: "areas", pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");
        app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
        app.MapWaslaRealtime();
        app.EnableWaslaTenantLandingPages();

        await app.StartAsync();
        return new TenantSessionWebHost(app, contentRoot, storage, ownsStorage, tenants, logs);
    }

    public TenantSessionClient Client(string host) => new(BaseAddress, host);

    public AppUser SeedUser(Guid tenantId, string email, UserRole role, bool isActive = true, Guid? id = null)
    {
        var user = new AppUser
        {
            Id = id ?? Guid.NewGuid(),
            Email = email,
            // Low work factor: fake test credentials only.
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, workFactor: 4),
            FullName = email.Split('@')[0],
            Role = role,
            IsActive = isActive
        };
        Tenants.Seed(tenantId, db => db.AppUsers.Add(user));
        return user;
    }

    public AppUser? ReadUser(Guid tenantId, Guid userId)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(Tenants.ConnectionStringFor(tenantId)).Options);
        return db.AppUsers.AsNoTracking().SingleOrDefault(u => u.Id == userId);
    }

    public void UpdateUser(Guid tenantId, Guid userId, Action<AppUser> change)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(Tenants.ConnectionStringFor(tenantId)).Options);
        var user = db.AppUsers.Single(u => u.Id == userId);
        change(user);
        db.SaveChanges();
    }

    public void DeleteUser(Guid tenantId, Guid userId) =>
        Tenants.Execute(tenantId, $"DELETE FROM \"AppUsers\" WHERE \"Id\" = '{userId.ToString().ToUpperInvariant()}'");

    /// <summary>
    /// Builds a tenant auth cookie value the way the cookie handler does (the scheme's own ticket format and
    /// Data Protection keys), for principals the login flow does not produce: missing or malformed claims, an old
    /// issue time, optionally as a remember-me (persistent) ticket. The real handler reads it back on the next request.
    /// It protects exactly the given claims and writes nothing: a cookie that should be valid needs a stored session
    /// (<see cref="SeedSession"/>) named by its claims.
    /// </summary>
    public string ProtectTenantCookie(IEnumerable<Claim> claims, DateTimeOffset issuedUtc, DateTimeOffset expiresUtc, bool isPersistent = false)
    {
        var ticket = new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, AuthSchemes.Tenant)),
            new AuthenticationProperties { IssuedUtc = issuedUtc, ExpiresUtc = expiresUtc, IsPersistent = isPersistent },
            AuthSchemes.Tenant);
        return TenantCookieOptions().TicketDataFormat.Protect(ticket);
    }

    /// <summary>
    /// Reads a tenant auth cookie value back with this host's ticket format and keys, as the cookie handler does before
    /// validation (expiry is not checked here). Null when the value is not a ticket this host can read.
    /// </summary>
    public AuthenticationTicket? UnprotectTenantCookie(string cookieValue) =>
        TenantCookieOptions().TicketDataFormat.Unprotect(cookieValue);

    /// <summary>
    /// Deliberately stores a login session for the user, as a sign-in does, so that a cookie built with
    /// <see cref="ProtectTenantCookie"/> naming it can be valid. With <paramref name="revokedAtUtc"/> it is stored as
    /// already logged out. Returns the session id.
    /// </summary>
    public Guid SeedSession(Guid tenantId, Guid userId, Guid? id = null, DateTime? revokedAtUtc = null)
    {
        var session = new TenantSession
        {
            Id = id ?? Guid.NewGuid(),
            UserId = userId,
            CreatedAtUtc = DateTime.UtcNow,
            RevokedAtUtc = revokedAtUtc
        };
        Tenants.Seed(tenantId, db => db.TenantSessions.Add(session));
        return session.Id;
    }

    /// <summary>Every stored login session of the tenant, oldest first.</summary>
    public IReadOnlyList<TenantSession> ReadSessions(Guid tenantId)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(Tenants.ConnectionStringFor(tenantId)).Options);
        return db.TenantSessions.AsNoTracking().AsEnumerable().OrderBy(s => s.CreatedAtUtc).ToList();
    }

    private CookieAuthenticationOptions TenantCookieOptions() =>
        _app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthSchemes.Tenant);

    /// <summary>
    /// Stops the host and disposes its service provider. Databases it created itself are deleted; a caller's
    /// <see cref="TenantSessionStorage"/> is left as it is.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Tenants.Dispose();
        if (_ownsStorage)
            _storage.Dispose();
        try { Directory.Delete(_contentRoot, recursive: true); } catch (IOException) { }
    }
}

/// <summary>
/// A browser-like client for one Host header: it keeps its own cookies (including deletions), never follows
/// redirects, and reads antiforgery tokens from rendered forms.
/// </summary>
internal sealed class TenantSessionClient : IDisposable
{
    private static readonly Regex AntiforgeryInput = new(
        "<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"",
        RegexOptions.Compiled);

    private readonly HttpClient _http;

    public TenantSessionClient(Uri baseAddress, string host)
    {
        Host = host;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = baseAddress
        };
    }

    public string Host { get; }

    public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);

    public string? AuthCookie => Cookies.GetValueOrDefault(TenantAuthCookieNames.Active);

    /// <summary>Every Set-Cookie header of the last response, as sent.</summary>
    public IReadOnlyList<string> LastSetCookies { get; private set; } = [];

    public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);

    public Task<HttpResponseMessage> PostFormAsync(string path, IEnumerable<KeyValuePair<string, string>> form) =>
        SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form));

    public Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        IEnumerable<KeyValuePair<string, string>>? headers = null) =>
        SendCoreAsync(method, path, content, headers, TestContext.Current.CancellationToken);

    /// <summary>A request the test abandons by cancelling <paramref name="leave"/>, as a browser that goes away.</summary>
    public Task<HttpResponseMessage> SendUntilLeftAsync(HttpMethod method, string path, HttpContent? content, CancellationToken leave) =>
        SendCoreAsync(method, path, content, null, leave);

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        IEnumerable<KeyValuePair<string, string>>? headers,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Host = Host;
        foreach (var header in headers ?? [])
            request.Headers.Add(header.Key, header.Value);
        if (Cookies.Count > 0)
            request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));

        var response = await _http.SendAsync(request, cancellationToken);
        LastSetCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        foreach (var header in LastSetCookies)
        {
            var cookie = SetCookieHeaderValue.Parse(header);
            var name = cookie.Name.ToString();
            if (cookie.Expires is { } expires && expires <= DateTimeOffset.UtcNow || cookie.Value.Length == 0)
                Cookies.Remove(name);
            else
                Cookies[name] = cookie.Value.ToString();
        }

        return response;
    }

    /// <summary>
    /// Signs in through the real login form; the response must be the post-login redirect to a landing page (which
    /// one depends on the role, see <c>TenantPostLoginRedirectTests</c>), or to the login page for a session that may
    /// open none (obsolete Staff).
    /// </summary>
    public async Task LoginAsync(string email, string password = TenantSessionWebHost.Password, bool rememberMe = false)
    {
        var token = await AntiforgeryTokenAsync("/auth/login");
        var response = await PostFormAsync("/auth/login",
        [
            new("Email", email),
            new("Password", password),
            new("RememberMe", rememberMe ? "true" : "false"),
            new("__RequestVerificationToken", token)
        ]);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(response.Headers.Location?.OriginalString, TenantLandingPageResolver.LandingPages.Append("/auth/login"));
        Assert.NotNull(AuthCookie);
    }

    public async Task<string> AntiforgeryTokenAsync(string path)
    {
        var response = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var match = AntiforgeryInput.Match(html);
        Assert.True(match.Success, $"No antiforgery token on {path}.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    /// <summary>The edit page of a tenant user: its antiforgery token and the version of the user it was made from.</summary>
    public async Task<(string Token, string? Version)> OpenUserEditAsync(Guid userId)
    {
        var response = await GetAsync($"/settings/users/{userId}/edit");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var token = AntiforgeryInput.Match(html);
        Assert.True(token.Success, "No antiforgery token on the user's edit page.");
        return (WebUtility.HtmlDecode(token.Groups[1].Value), UserVersion(html));
    }

    /// <summary>The user version a rendered edit form carries; null when it has none.</summary>
    public static string? UserVersion(string html)
    {
        var match = Regex.Match(html, "name=\"Version\" value=\"(\\d+)\"");
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>The same cookies, sent to another host: a manual replay, which a browser would not do.</summary>
    public TenantSessionClient ReplayTo(Uri baseAddress, string host)
    {
        var replay = new TenantSessionClient(baseAddress, host);
        foreach (var cookie in Cookies)
            replay.Cookies[cookie.Key] = cookie.Value;
        return replay;
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}
