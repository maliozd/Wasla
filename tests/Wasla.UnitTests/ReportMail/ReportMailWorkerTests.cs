using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.ReportMail;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Setup;
using static Wasla.UnitTests.ReportMail.ReportMailTestKit;

namespace Wasla.UnitTests.ReportMail;

/// <summary>WAS-215: which tenants the background sender works for, and that one tenant's failure does not stop the next.</summary>
public sealed class ReportMailWorkerTests : IDisposable
{
    private static readonly DateTime Due = new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);

    private readonly SqliteCentralDatabase _central = new();
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new() { Now = Due };
    private readonly Sender _sender = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _databases.Dispose();
        _central.Dispose();
    }

    [Fact]
    public async Task EveryActiveOrdersTenant_GetsItsOwn_AlsoAfterOneThatFails()
    {
        var broken = await TenantAsync("broken", Guid.Parse("00000000-0000-4000-8000-000000000001"));
        await TenantAsync("first", Guid.Parse("10000000-0000-4000-8000-000000000002"));
        await TenantAsync("second", Guid.Parse("20000000-0000-4000-8000-000000000003"));
        await TenantAsync("inactive", Guid.Parse("30000000-0000-4000-8000-000000000004"), active: false);
        await TenantAsync("pos", Guid.Parse("40000000-0000-4000-8000-000000000005"), product: TenantProduct.Pos);

        await Worker(new BrokenFor(_databases, broken)).RunOnceAsync(Ct);

        Assert.Equal(["first@example.test", "second@example.test"], _sender.Sent.Select(m => m.ToEmail));
        Assert.All(_sender.Sent, m => Assert.Contains($"Restaurant {m.ToEmail.Split('@')[0]}", m.TextBody, StringComparison.Ordinal));
    }

    /// <summary>A host that only logs emails must not note one as sent.</summary>
    [Fact]
    public async Task WithoutAMailServer_NothingIsNotedOrSent()
    {
        var tenant = await TenantAsync("first", Guid.NewGuid());
        IHostedService worker = Worker(_databases, provider: "Log");

        await worker.StartAsync(Ct);
        await ((BackgroundService)worker).ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(0, _sender.Attempts);
        await using var db = await _databases.CreateAsync(tenant, Ct);
        Assert.Empty(db.UserReportMails);
    }

    private async Task<Guid> TenantAsync(string name, Guid id, bool active = true, TenantProduct product = TenantProduct.Orders)
    {
        var tenant = BillingTestData.Tenant(id);
        tenant.Name = $"Restaurant {name}";
        tenant.IsActive = active;
        tenant.Product = product;
        var central = _central.Open();
        central.Tenants.Add(tenant);
        await central.SaveChangesAsync(Ct);

        await using var db = await _databases.CreateAsync(id, Ct);
        var user = User(name);
        db.AppUsers.Add(user);
        db.UserReportMailSettings.Add(Settings(user, Due.AddDays(-3)));
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private ReportMailWorker Worker(ITenantDbContextFactory databases, string provider = "Smtp")
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _central.Open());
        services.AddSingleton(databases);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IOrderReportService>(new FixedReport());
        services.AddSingleton<IReportMailComposer>(Composer());
        services.AddSingleton(Emails());
        services.AddSingleton<IEmailSender>(_sender);
        services.AddSingleton<Wasla.Application.Abstractions.Plans.IPackageGate>(new Plans.FixedPackageGate());
        services.AddScoped<ReportMailRun>();
        return new ReportMailWorker(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new EmailOptions { Provider = provider }), _clock, NullLogger<ReportMailWorker>.Instance);
    }

    private sealed class BrokenFor(ITenantDbContextFactory inner, Guid tenantId) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid id, CancellationToken ct) =>
            id == tenantId ? throw new InvalidOperationException("synthetic") : inner.CreateAsync(id, ct);
    }
}
