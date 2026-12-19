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
/// WAS-268: the rollout gate of platform branch and menu management, configuration section
/// <c>Wasla:PlatformManagement</c>. A tenant is inside it only when <c>Enabled</c> is true and its id is on
/// <c>TenantIds</c>; a missing section means off; an entry that is not a tenant id stops startup. Inside the gate, the
/// tenant must still be active and assigned to Wasla Orders (AGENTS.md 5.5), and a tenant outside it is refused before
/// anything is read.
/// </summary>
public sealed class PlatformManagementGateTests
{
    private static readonly Guid Alpha = Guid.Parse("6f1c2a52-6c3c-4f43-9d55-0d7a7f2d6a11");
    private static readonly Guid Beta = Guid.Parse("0b9e7c6d-2f71-4c8e-8a39-53c1d3f0e722");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Configuration ------------------------------------------------------------------------------------------

    [Fact]
    public void AMissingSection_IsOff()
    {
        var options = Bind();

        Assert.False(options.Enabled);
        Assert.Empty(options.TenantIds);
        Assert.Empty(options.OpenTenantIds());
    }

    [Fact]
    public void AListedTenant_IsOutsideTheGate_WhileItIsDisabled()
    {
        var options = Bind(("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString()));

        Assert.False(options.Enabled);
        Assert.Empty(options.OpenTenantIds());
    }

    [Fact]
    public void AnEnabledGate_OpensExactlyTheListedTenants()
    {
        var options = Bind(
            ("Wasla:PlatformManagement:Enabled", "true"),
            ("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString().ToUpperInvariant()),
            ("Wasla:PlatformManagement:TenantIds:1", $" {Alpha:B} "));

        Assert.Equal([Alpha], options.OpenTenantIds());
        Assert.DoesNotContain(Beta, options.OpenTenantIds());
    }

    [Fact]
    public void AnEnabledGate_WithoutTenants_OpensNone()
    {
        Assert.Empty(Bind(("Wasla:PlatformManagement:Enabled", "true")).OpenTenantIds());
    }

    /// <summary>
    /// Each entry needs an index (<c>Wasla__PlatformManagement__TenantIds__0</c>). A value set on the list key itself is
    /// not an entry: it opens no tenant and does not stop startup, so the gate stays closed without an error. Gaps in the
    /// numbering, left when an entry is removed, are fine. <c>docs/operations/deployment.md</c> says both.
    /// </summary>
    [Fact]
    public void AValueWithoutAnIndex_OpensNoTenant_AndGapsInTheNumberingAreFine()
    {
        Assert.Empty(Bind(
            ("Wasla:PlatformManagement:Enabled", "true"),
            ("Wasla:PlatformManagement:TenantIds", Alpha.ToString())).OpenTenantIds());

        Assert.Equal(
            new HashSet<Guid> { Alpha, Beta },
            Bind(
                ("Wasla:PlatformManagement:Enabled", "true"),
                ("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString()),
                ("Wasla:PlatformManagement:TenantIds:2", Beta.ToString())).OpenTenantIds());
    }

    [Theory]
    [InlineData("true", "not-a-tenant")]
    [InlineData("false", "not-a-tenant")]
    [InlineData("false", "")]
    [InlineData("true", "00000000-0000-0000-0000-000000000000")]
    [InlineData("true", "6f1c2a52-6c3c-4f43-9d55")]
    public void AnEntryThatIsNotATenantId_StopsStartup_EnabledOrNot(string enabled, string entry)
    {
        var error = Assert.Throws<OptionsValidationException>(() => Bind(
            ("Wasla:PlatformManagement:Enabled", enabled),
            ("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString()),
            ("Wasla:PlatformManagement:TenantIds:1", entry)));

        Assert.Contains("Wasla:PlatformManagement:TenantIds:1", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TenantIds:0", error.Message, StringComparison.Ordinal);
        // The position is named, not the value.
        if (entry.Length > 0)
            Assert.DoesNotContain(entry, error.Message, StringComparison.Ordinal);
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
    public async Task AHost_DoesNotStart_WithAnEntryThatIsNotATenantId()
    {
        using var host = Host(("Wasla:PlatformManagement:TenantIds:0", "pilot-restaurant"));

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains("Wasla:PlatformManagement:TenantIds:0", error.Message, StringComparison.Ordinal);
    }

    // ---- The tenant check ---------------------------------------------------------------------------------------

    [Fact]
    public async Task OutsideTheGate_IsRefused_WithoutReadingTheAssignment()
    {
        var products = new CountingProducts(served: true);

        var disabled = new PlatformManagementGate(Options.Create(new PlatformManagementOptions { TenantIds = [Alpha.ToString()] }), products);
        var unlisted = new PlatformManagementGate(Options.Create(new PlatformManagementOptions { Enabled = true, TenantIds = [Beta.ToString()] }), products);

        Assert.Equal(PlatformManagementTenantAccess.OutsideGate, await disabled.CheckTenantAsync(Alpha, Ct));
        Assert.Equal(PlatformManagementTenantAccess.OutsideGate, await unlisted.CheckTenantAsync(Alpha, Ct));
        Assert.Equal(PlatformManagementTenantAccess.OutsideGate, await unlisted.CheckTenantAsync(Guid.Empty, Ct));
        Assert.Empty(disabled.OpenTenantIds);
        Assert.Equal(0, products.Reads);
    }

    [Fact]
    public async Task InsideTheGate_ATenantNotOnOrders_IsRefused_AndAnOrdersTenantIsAllowed()
    {
        var options = Options.Create(new PlatformManagementOptions { Enabled = true, TenantIds = [Alpha.ToString()] });
        var notServed = new CountingProducts(served: false);
        var served = new CountingProducts(served: true);

        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, await new PlatformManagementGate(options, notServed).CheckTenantAsync(Alpha, Ct));
        Assert.Equal(PlatformManagementTenantAccess.Allowed, await new PlatformManagementGate(options, served).CheckTenantAsync(Alpha, Ct));
        // Each check reads the assignment again; nothing is cached.
        var gate = new PlatformManagementGate(options, served);
        await gate.CheckTenantAsync(Alpha, Ct);
        await gate.CheckTenantAsync(Alpha, Ct);
        Assert.Equal((1, 3), (notServed.Reads, served.Reads));
        Assert.Equal([Alpha], served.Tenants.Distinct());
    }

    /// <summary>
    /// The gate over the real reader and a CentralDb: a listed tenant is allowed only while it is active and on Orders, the
    /// rule of the Worker's tenant list. An inactive tenant is refused even though tenant resolution may still hold it in
    /// its cache (Web) or never resolves it (Worker).
    /// </summary>
    [Theory]
    [InlineData(true, TenantProduct.Orders, PlatformManagementTenantAccess.Allowed)]
    [InlineData(false, TenantProduct.Orders, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(true, TenantProduct.Pos, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(true, TenantProduct.MovingToPos, PlatformManagementTenantAccess.NotOrdersTenant)]
    [InlineData(false, TenantProduct.Pos, PlatformManagementTenantAccess.NotOrdersTenant)]
    public async Task InsideTheGate_OnlyAnActiveOrdersTenant_IsAllowed(bool active, TenantProduct product, PlatformManagementTenantAccess expected)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var central = new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(connection).Options;
        await using (var db = new CentralDbContext(central))
        {
            db.Database.EnsureCreated();
            db.Tenants.Add(new CentralTenant
            {
                Id = Alpha,
                Name = "Restaurant alpha",
                Slug = "alpha",
                PrimaryDomain = "alpha.app.wasla.local",
                DatabaseName = "Wasla_test_alpha",
                EncryptedConnectionString = "unused",
                IsActive = active,
                Product = product
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var reader = new CentralDbContext(central);
        var gate = new PlatformManagementGate(
            Options.Create(new PlatformManagementOptions { Enabled = true, TenantIds = [Alpha.ToString(), Beta.ToString()] }),
            new TenantProductReader(reader));

        Assert.Equal(expected, await gate.CheckTenantAsync(Alpha, Ct));
        // Listed but missing from the registry.
        Assert.Equal(PlatformManagementTenantAccess.NotOrdersTenant, await gate.CheckTenantAsync(Beta, Ct));
    }

    [Fact]
    public void AnUnsetAnswer_Refuses()
    {
        Assert.Equal(PlatformManagementTenantAccess.OutsideGate, default(PlatformManagementTenantAccess));
    }

    /// <summary>
    /// The Worker round (C5, WAS-272) visits <see cref="IPlatformManagementGate.OpenTenantIds"/>: with the gate off there is
    /// no tenant to visit, so no round reaches a provider. The Web entry points are covered by
    /// <c>PlatformManagementWebAccessTests</c>.
    /// </summary>
    [Fact]
    public async Task TheComposedGate_IsTheSameForEveryHost_AndOpensNoTenantWhileOff()
    {
        using (var off = Host(("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString())))
        {
            await off.StartAsync(Ct);
            await using var scope = off.Services.CreateAsyncScope();
            var gate = scope.ServiceProvider.GetRequiredService<IPlatformManagementGate>();
            Assert.IsType<PlatformManagementGate>(gate);
            Assert.Empty(gate.OpenTenantIds);
            Assert.Equal(PlatformManagementTenantAccess.OutsideGate, await gate.CheckTenantAsync(Alpha, Ct));
            await off.StopAsync(Ct);
        }

        using var on = Host(
            ("Wasla:PlatformManagement:Enabled", "true"),
            ("Wasla:PlatformManagement:TenantIds:0", Alpha.ToString()));
        await on.StartAsync(Ct);
        await using (var scope = on.Services.CreateAsyncScope())
            Assert.Equal([Alpha], scope.ServiceProvider.GetRequiredService<IPlatformManagementGate>().OpenTenantIds);
        await on.StopAsync(Ct);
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

    /// <summary>A generic host composed with <c>AddWaslaInfrastructure</c>, as Web, Api and Worker are; it opens no database.</summary>
    private static IHost Host(params (string Key, string Value)[] values)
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
        builder.Services.AddScoped<ITenantProductReader>(_ => new CountingProducts(served: true));
        return builder.Build();
    }

    private static IConfiguration Configuration(IEnumerable<(string Key, string Value)> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    /// <summary>Answers the gate's check; the product-only check fails the test, because it ignores whether the tenant is active.</summary>
    private sealed class CountingProducts(bool served) : ITenantProductReader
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
    }
}
