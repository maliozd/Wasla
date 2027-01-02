using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Infrastructure.Tenant;
using Wasla.UnitTests.Platform;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-268: the tenant check of platform branch and menu management. Every active tenant assigned to Wasla Orders may use
/// it (AGENTS.md 5.5; owner decision 2026-12-23), checked again on every call, and the Worker visits exactly those
/// tenants. No setting narrows it: the section <c>Wasla:PlatformManagement</c> holds only the menu refresh interval.
/// </summary>
public sealed class PlatformManagementGateTests
{
    private static readonly Guid Alpha = Guid.Parse("6f1c2a52-6c3c-4f43-9d55-0d7a7f2d6a11");
    private static readonly Guid Beta = Guid.Parse("0b9e7c6d-2f71-4c8e-8a39-53c1d3f0e722");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Configuration ------------------------------------------------------------------------------------------

    [Fact]
    public void TheSection_HoldsOnlyTheMenuRefreshInterval()
    {
        Assert.Equal(
            [nameof(PlatformManagementOptions.MenuRefreshInterval)],
            typeof(PlatformManagementOptions).GetProperties().Select(p => p.Name));
    }

    /// <summary>WAS-297: the menu refresh interval is the cache's 30 seconds unless set, and only 5 to 30 seconds start.</summary>
    [Theory]
    [InlineData(null, 30)]
    [InlineData("00:00:05", 5)]
    [InlineData("00:00:12", 12)]
    [InlineData("00:00:30", 30)]
    public void TheMenuRefreshInterval_IsTheCacheLifetimeUnlessSet(string? value, int expectedSeconds)
    {
        var options = value is null ? Bind() : Bind(("Wasla:PlatformManagement:MenuRefreshInterval", value));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), options.MenuRefreshInterval);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), new PlatformMenuReadCache(TimeProvider.System, Options.Create(options)).RefreshInterval);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("00:00:04")]
    [InlineData("00:00:31")]
    [InlineData("00:05:00")]
    public void AMenuRefreshIntervalOutsideItsRange_StopsStartup(string value)
    {
        var error = Assert.Throws<OptionsValidationException>(() => Bind(("Wasla:PlatformManagement:MenuRefreshInterval", value)));

        Assert.Contains("Wasla:PlatformManagement:MenuRefreshInterval", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The hosts bind the section through <c>AddWaslaInfrastructure</c> and validate it when they start.</summary>
    [Fact]
    public async Task AHost_DoesNotStart_WithAMenuRefreshIntervalOutsideItsRange()
    {
        using var host = Host(("Wasla:PlatformManagement:MenuRefreshInterval", "00:01:00"));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains("Wasla:PlatformManagement:MenuRefreshInterval", error.Message, StringComparison.Ordinal);
    }

    // ---- The tenant check ---------------------------------------------------------------------------------------

    [Fact]
    public async Task ATenantNotOnOrders_IsRefused_AndAnOrdersTenantIsAllowed()
    {
        var notServed = new CountingProducts(served: false);
        var served = new CountingProducts(served: true);

        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, await new PlatformManagementGate(notServed, new Plans.FixedPackageGate()).CheckTenantAsync(Alpha, Ct));
        Assert.Equal(PlatformManagementTenantAccess.Allowed, await new PlatformManagementGate(served, new Plans.FixedPackageGate()).CheckTenantAsync(Alpha, Ct));
        // Each check reads the assignment again; nothing is cached.
        var gate = new PlatformManagementGate(served, new Plans.FixedPackageGate());
        await gate.CheckTenantAsync(Alpha, Ct);
        await gate.CheckTenantAsync(Alpha, Ct);
        Assert.Equal((1, 3), (notServed.Reads, served.Reads));
        Assert.Equal([Alpha], served.Tenants.Distinct());
    }

    /// <summary>
    /// WAS-430: using it asks the package too, after the assignment. The check without the package stays what the Worker and
    /// the reading of a menu for the own order page ask.
    /// </summary>
    [Theory]
    [InlineData(true, TenantPackage.Starter, PlatformManagementTenantAccess.NotInPackage)]
    [InlineData(true, TenantPackage.Pro, PlatformManagementTenantAccess.Allowed)]
    [InlineData(true, TenantPackage.Enterprise, PlatformManagementTenantAccess.Allowed)]
    [InlineData(false, TenantPackage.Starter, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(false, TenantPackage.Pro, PlatformManagementTenantAccess.NotOrdersTenant)]
    public async Task UsingIt_AsksThePackage_AfterTheAssignment(bool served, TenantPackage package, PlatformManagementTenantAccess expected)
    {
        var gate = new PlatformManagementGate(new CountingProducts(served), new Plans.FixedPackageGate(package));

        Assert.Equal(expected, await gate.CheckUseAsync(Alpha, Ct));
        Assert.Equal(served ? PlatformManagementTenantAccess.Allowed : PlatformManagementTenantAccess.NotOrdersTenant, await gate.CheckTenantAsync(Alpha, Ct));
    }

    [Fact]
    public async Task TheEmptyTenantId_IsRefused_WithoutReadingTheRegistry()
    {
        var products = new CountingProducts(served: true);

        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, await new PlatformManagementGate(products, new Plans.FixedPackageGate()).CheckTenantAsync(Guid.Empty, Ct));
        Assert.Equal(0, products.Reads);
    }

    /// <summary>
    /// The gate over the real reader and a CentralDb: a tenant is allowed only while it is active and on Orders, the rule
    /// of the Worker's tenant list. An inactive tenant is refused even though tenant resolution may still hold it in its
    /// cache (Web) or never resolves it (Worker).
    /// </summary>
    [Theory]
    [InlineData(true, TenantProduct.Orders, PlatformManagementTenantAccess.Allowed)]
    [InlineData(false, TenantProduct.Orders, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(true, TenantProduct.Pos, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(true, TenantProduct.MovingToPos, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(false, TenantProduct.Pos, PlatformManagementTenantAccess.NotOrdersTenant)]
    public async Task OnlyAnActiveOrdersTenant_IsAllowed(bool active, TenantProduct product, PlatformManagementTenantAccess expected)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var central = await CentralAsync(connection, (Alpha, active, product));

        await using var reader = new CentralDbContext(central);
        var gate = new PlatformManagementGate(new TenantProductReader(reader), new Plans.FixedPackageGate());

        Assert.Equal(expected, await gate.CheckTenantAsync(Alpha, Ct));
        // Missing from the registry.
        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, await gate.CheckTenantAsync(Beta, Ct));
    }

    /// <summary>The Worker's tenant list over the real reader: every active Orders tenant, and no other.</summary>
    [Fact]
    public async Task TheTenantList_IsEveryActiveOrdersTenant()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var central = await CentralAsync(
            connection,
            (Alpha, true, TenantProduct.Orders),
            (Beta, true, TenantProduct.Orders),
            (Guid.NewGuid(), false, TenantProduct.Orders),
            (Guid.NewGuid(), true, TenantProduct.Pos),
            (Guid.NewGuid(), true, TenantProduct.MovingToPos));

        await using var reader = new CentralDbContext(central);
        var tenants = await new PlatformManagementGate(new TenantProductReader(reader), new Plans.FixedPackageGate()).ListTenantsAsync(Ct);

        Assert.Equal(new HashSet<Guid> { Alpha, Beta }, tenants.ToHashSet());
        Assert.Equal(2, tenants.Count);
    }

    [Fact]
    public void AnUnsetAnswer_Refuses()
    {
        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, default(PlatformManagementTenantAccess));
    }

    /// <summary>
    /// Every host composes the same gate through <c>AddWaslaInfrastructure</c>, with no setting in front of it: the tenant
    /// registry alone decides. The Web entry points are covered by <c>PlatformManagementWebAccessTests</c>.
    /// </summary>
    [Fact]
    public async Task TheComposedGate_ListsAndChecksThroughTheTenantRegistry_WithoutAnySetting()
    {
        var products = new CountingProducts(served: true, listed: [Alpha, Beta]);
        using var host = Host(products);
        await host.StartAsync(Ct);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var gate = scope.ServiceProvider.GetRequiredService<IPlatformManagementGate>();
            Assert.IsType<PlatformManagementGate>(gate);
            Assert.Equal([Alpha, Beta], await gate.ListTenantsAsync(Ct));
            Assert.Equal(PlatformManagementTenantAccess.Allowed, await gate.CheckTenantAsync(Alpha, Ct));
        }

        await host.StopAsync(Ct);
        Assert.Equal([Alpha], products.Tenants);
    }

    private static PlatformManagementOptions Bind(params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection();
        services.AddOptions<PlatformManagementOptions>()
            .Bind(Configuration(values).GetSection(PlatformManagementOptions.SectionName));
        services.AddSingleton<IValidateOptions<PlatformManagementOptions>, PlatformManagementOptionsValidator>();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<PlatformManagementOptions>>().Value;
    }

    private static IHost Host(params (string Key, string Value)[] values) => Host(new CountingProducts(served: true), values);

    /// <summary>A generic host composed with <c>AddWaslaInfrastructure</c>, as Web, Api and Worker are; it opens no database.</summary>
    private static IHost Host(CountingProducts products, params (string Key, string Value)[] values)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            DisableDefaults = true
        });
        builder.Configuration.AddConfiguration(Configuration(
        [
            ("Platforms:ProviderMode", "Mock"),
            ("ConnectionStrings:CentralDb", "Server=unused;Database=unused"),
            .. values
        ]));
        builder.Services.AddLogging();
        builder.Services.AddWaslaInfrastructure(builder.Configuration);
        // AesSecretManager needs ENCRYPTION_MASTER_KEY, which CI does not have; nothing is decrypted here.
        builder.Services.AddSingleton<ISecretManager, PassthroughSecrets>();
        builder.Services.AddScoped<ITenantProductReader>(_ => products);
        return builder.Build();
    }

    private static async Task<DbContextOptions<CentralDbContext>> CentralAsync(
        SqliteConnection connection,
        params (Guid Id, bool Active, TenantProduct Product)[] tenants)
    {
        var central = new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(connection).Options;
        await using var db = new CentralDbContext(central);
        db.Database.EnsureCreated();
        foreach (var (id, active, product) in tenants)
        {
            var slug = $"t{id:N}"[..12];
            db.Tenants.Add(new CentralTenant
            {
                Id = id,
                Name = $"Restaurant {slug}",
                Slug = slug,
                PrimaryDomain = $"{slug}.app.wasla.local",
                DatabaseName = $"Wasla_test_{slug}",
                EncryptedConnectionString = "unused",
                IsActive = active,
                Product = product
            });
        }

        await db.SaveChangesAsync(Ct);
        return central;
    }

    private static IConfiguration Configuration(IEnumerable<(string Key, string Value)> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    /// <summary>Answers the gate's check; the product-only check fails the test, because it ignores whether the tenant is active.</summary>
    private sealed class CountingProducts(bool served, IReadOnlyList<Guid>? listed = null) : ITenantProductReader
    {
        public int Reads => Tenants.Count;

        public List<Guid> Tenants { get; } = [];

        public Task<bool> IsOrdersTenantAsync(Guid tenantId, CancellationToken ct) =>
            throw new InvalidOperationException("The gate must check that the tenant is active as well as on Orders.");

        public Task<bool> IsActiveOrdersTenantAsync(Guid tenantId, CancellationToken ct)
        {
            Tenants.Add(tenantId);
            return Task.FromResult(served);
        }

        public Task<IReadOnlyList<Guid>> ListActiveOrdersTenantIdsAsync(CancellationToken ct) =>
            Task.FromResult(listed ?? (IReadOnlyList<Guid>)[]);
    }
}
