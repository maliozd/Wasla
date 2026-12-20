using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// The two bearer tokens of a pilot invitation never reach a log line Web writes: the invitation token
/// (<c>/signup/invite?token=</c>) and the one-time sign-in token of the completed form (<c>/auth/welcome?token=</c>).
/// Each log entry is captured with its message, its structured values and every scope it was written in, including the
/// per-request scope ASP.NET Core opens (<c>RequestPath</c>, <c>RequestId</c>), which a console logger with
/// <c>IncludeScopes</c> (Web's production setting) writes on every line. Valid, malformed, unknown, expired, used and
/// unprepared invitations are all checked. Served by the real Web controllers and services over SQLite
/// (<see cref="TenantSessionWebHost"/>); every value is fake. Nginx's access log is configured separately
/// (<c>deploy/linux/nginx/wasla-https.conf</c>).
/// </summary>
public sealed class PilotInvitationLogTests : IAsyncLifetime
{
    private const string MarketingHost = "wasla.local";
    private const string PilotHost = "hardal-burger.app.wasla.local";

    private readonly TenantSessionStorage _storage = new();
    private readonly ScopeCapturingLoggerProvider _logs = new();
    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        using (var db = _storage.Central.CreateContext())
        {
            db.Cities.Add(new City { Id = 54, CountryCode = "TR", Name = "Sakarya", IsActive = true });
            db.Districts.Add(new District { Id = 5401, CityId = 54, Name = "Akyazı", IsActive = true });
            db.SaveChanges();
        }

        var configuration = new Dictionary<string, string?>
        {
            ["Wasla:TenantOnboarding:PublicSignupEnabled"] = "false",
            ["AuthenticationRateLimiting:SignupDraftCreation:PermitLimit"] = "1000"
        };
        // Web's own log levels (src/Wasla.Web/appsettings.json): what production writes, not the test host's default.
        // Lowering Microsoft.AspNetCore below Warning there would log each request's full URL, query included.
        foreach (var (category, level) in WebLogLevels())
            configuration[$"Logging:LogLevel:{category}"] = level;

        _host = await TenantSessionWebHost.StartAsync(
            configuration: configuration,
            configureServices: services => services.AddSingleton<ILoggerProvider>(_logs),
            storage: _storage);
    }

    private static IEnumerable<(string Category, string Level)> WebLogLevels()
    {
        using var settings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Wasla.UnitTests.Admin.TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "appsettings.json")));
        var levels = settings.RootElement.GetProperty("Logging").GetProperty("LogLevel");
        Assert.Equal("Warning", levels.GetProperty("Microsoft.AspNetCore").GetString());
        foreach (var level in levels.EnumerateObject())
            yield return (level.Name, level.Value.GetString()!);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _storage.Dispose();
    }

    public static TheoryData<string> Links => new() { "valid", "unknown", "malformed", "expired", "used", "not-ready" };

    [Theory]
    [MemberData(nameof(Links))]
    public async Task OpeningAnInvitationLink_WritesNoLogLineThatHoldsItsToken(string link)
    {
        var token = link switch
        {
            "unknown" => "Zz9yXw7vUt5sRq3pOn1mLk9jIh7gFe5dCb3aZz1yXw7",
            "malformed" => "not-a-token-but-still-SECRET-text",
            _ => await CreateInvitationAsync(prepared: link != "not-ready")
        };
        if (link is "expired" or "used")
        {
            await using var db = _storage.Central.CreateContext();
            var invitation = await db.PilotInvitations.SingleAsync(TestContext.Current.CancellationToken);
            if (link == "expired")
                invitation.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            else
                invitation.CompletedAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var browser = new TestBrowser(_host.BaseAddress);
        var opened = await browser.GetAsync($"/signup/invite?token={Uri.EscapeDataString(token)}", MarketingHost);

        if (link == "valid")
        {
            Assert.Equal(HttpStatusCode.Redirect, opened.Status);
            Assert.Equal("/signup/welcome", opened.Location);
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/signup/welcome", MarketingHost)).Status);
            // The opening is logged inside the request's scope, so the capture reads a line written while the link was
            // handled, with the scope that carries the request path.
            Assert.Contains(_logs.Lines, line => line.Contains("Pilot invitation opened", StringComparison.Ordinal)
                                                 && line.Contains("RequestPath=/signup/invite", StringComparison.Ordinal));
        }
        else
        {
            Assert.NotEqual(HttpStatusCode.Redirect, opened.Status);
        }

        Assert.NotEmpty(_logs.Lines);
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(Uri.EscapeDataString(token), StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSignInLink_WritesNoLogLineThatHoldsItsToken()
    {
        var tenant = _storage.Central.AddTenant("hardal-burger", name: "Hardal Burger", planCode: "Pro");
        using (var tenants = _storage.OpenTenants())
            tenants.CreateTenantDatabase(tenant.Id);
        var owner = _host.SeedUser(tenant.Id, "owner@hardal-burger.test", UserRole.Owner);
        string signIn;
        using (var scope = _host.Services.CreateScope())
        {
            signIn = scope.ServiceProvider.GetRequiredService<ISignupCompletionTokenService>().CreateToken(
                new SignupCompletionPayload(tenant.Id, owner.Id, owner.Email, owner.FullName, UserRole.Owner));
        }

        using var browser = new TestBrowser(_host.BaseAddress);
        var welcomed = await browser.GetAsync($"/auth/welcome?token={Uri.EscapeDataString(signIn)}", PilotHost);

        Assert.Equal(HttpStatusCode.Redirect, welcomed.Status);
        Assert.False(welcomed.Location?.StartsWith("/auth/login", StringComparison.Ordinal), welcomed.Location);
        Assert.NotEmpty(_logs.Lines);
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(signIn, StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(Uri.EscapeDataString(signIn), StringComparison.Ordinal));
    }

    private async Task<string> CreateInvitationAsync(bool prepared)
    {
        string token;
        await using (var db = _storage.Central.CreateContext())
        {
            var created = await PilotInvitationTestServices.Invitations(db).CreateAsync(new PilotInvitationRequest(
                "hardal-burger", "Hardal Burger", "Sedat Can ÖZSOY", "Sakarya", "Akyazı", null, "Ada Caddesi", "54400",
                null, "Pro", TimeSpan.FromDays(7)), TestContext.Current.CancellationToken);
            Assert.True(created.Succeeded, created.Message);
            token = created.Token!;
        }

        if (!prepared)
            return token;

        var tenant = _storage.Central.AddTenant("hardal-burger", name: "Hardal Burger", planCode: "Pro");
        using (var tenants = _storage.OpenTenants())
            tenants.CreateTenantDatabase(tenant.Id);
        await using (var db = _storage.Central.CreateContext())
        {
            var registration = await db.PendingRegistrations.SingleAsync(TestContext.Current.CancellationToken);
            registration.Status = PendingRegistrationStatus.Provisioned;
            registration.TenantId = tenant.Id;
            registration.ProvisionedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return token;
    }

    /// <summary>Every entry with its message, its structured values and the scopes it was written in.</summary>
    private sealed class ScopeCapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => _lines.ToArray();

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(ScopeCapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{logLevel} {category}: {formatter(state, exception)} {exception}");
                Append(line, state);
                owner._scopes.ForEachScope((scope, text) =>
                {
                    text.Append(" | ").Append(scope);
                    Append(text, scope);
                }, line);
                owner._lines.Enqueue(line.ToString());
            }

            private static void Append(StringBuilder text, object? values)
            {
                if (values is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                        text.Append(' ').Append(pair.Key).Append('=').Append(pair.Value);
                }
                else if (values is IEnumerable<KeyValuePair<string, object>> objects)
                {
                    foreach (var pair in objects)
                        text.Append(' ').Append(pair.Key).Append('=').Append(pair.Value);
                }
            }
        }
    }
}
