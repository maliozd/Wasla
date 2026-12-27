using System.CommandLine;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Security;
using Wasla.Cli;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Setup;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.UnitTests.Cli;

/// <summary>
/// WAS-369 in the CLI, through the registered command tree on SQLite: <c>count-order-customer-data</c> prints counts per
/// restaurant and changes nothing, and <c>migrate-tenant</c> opens an inactive restaurant's database only when asked to.
/// </summary>
[Collection(nameof(CliConsoleCollection))]
public sealed class CliOrderCustomerDataTests : IDisposable
{
    private readonly SqliteConnection _central = new("Data Source=:memory:");
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public CliOrderCustomerDataTests()
    {
        _central.Open();
        using var db = Central();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _central.Dispose();
        _databases.Dispose();
    }

    [Fact]
    public async Task TheCount_PrintsNumbersPerRestaurant_AndChangesNothing()
    {
        var open = await AddTenantAsync("moda", isActive: true);
        var closed = await AddTenantAsync("eski", isActive: false);
        await AddOrderAsync(open, OrderStatus.Delivered, 31);
        await AddOrderAsync(open, OrderStatus.Cancelled, 45);
        await AddOrderAsync(open, OrderStatus.Delivered, 29);
        await AddOrderAsync(open, OrderStatus.New, 60);
        await AddOrderAsync(closed, OrderStatus.Delivered, 400);
        using var host = Host(_databases);

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(["count-order-customer-data"]));

        Assert.Equal(0, code);
        Assert.Contains("30 days after the order ended. Counted only, nothing was changed.", output, StringComparison.Ordinal);
        Assert.Contains("eski (inactive): orders=1 receipts=1 notices=0 never-ended-orders=0", output, StringComparison.Ordinal);
        Assert.Contains("moda: orders=2 receipts=2 notices=0 never-ended-orders=1", output, StringComparison.Ordinal);
        Assert.Contains("Total of 2 tenant(s): orders=3 receipts=3 notices=0 never-ended-orders=1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Örnek Kişi", output, StringComparison.Ordinal);
        await using var db = await _databases.CreateAsync(open, Ct);
        Assert.False(await db.Orders.AnyAsync(o => o.CustomerDataRemovedAt != null || o.CustomerName == "", Ct));
    }

    [Fact]
    public async Task ARestaurantThatCannotBeCounted_IsNamed_AndTheCommandExitsWithOne()
    {
        var good = await AddTenantAsync("moda", isActive: true);
        await AddTenantAsync("bozuk", isActive: true);
        await AddOrderAsync(good, OrderStatus.Delivered, 31);
        using var host = Host(new OnlyFor(_databases, good));

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(["count-order-customer-data"]));

        Assert.Equal(1, code);
        Assert.Contains("bozuk: NOT COUNTED: InvalidOperationException", output, StringComparison.Ordinal);
        Assert.Contains("Total of 1 tenant(s): orders=1", output, StringComparison.Ordinal);
    }

    /// <summary>The refusal is as before; with the option the command goes on to the database (here to its connection string).</summary>
    [Theory]
    [InlineData(false, "Tenant is inactive.", 2)]
    [InlineData(true, "the connection string was asked for", 1)]
    public async Task MigrateTenant_OpensAnInactiveRestaurant_OnlyWhenAskedTo(bool includeInactive, string expected, int expectedCode)
    {
        await AddTenantAsync("eski", isActive: false);
        using var host = Host(_databases);
        string[] args = ["migrate-tenant", "--slug", "eski", .. includeInactive ? new[] { "--include-inactive" } : []];

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(args));

        Assert.Equal(expectedCode, code);
        Assert.Contains(expected, output, StringComparison.Ordinal);
    }

    private CentralDbContext Central() => new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_central).Options);

    private IHost Host(ITenantDbContextFactory databases) => new HostBuilder()
        .ConfigureServices(services =>
        {
            services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_central));
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(databases);
            services.AddSingleton<ISecretManager, NoSecrets>();
            services.AddOrderCustomerDataRun();
        })
        .Build();

    private async Task<Guid> AddTenantAsync(string slug, bool isActive)
    {
        await using var db = Central();
        var tenant = new CentralTenant
        {
            Id = Guid.NewGuid(),
            Name = "Örnek " + slug,
            Slug = slug,
            PrimaryDomain = slug + ".app.wasla.local",
            DatabaseName = "Wasla_test_" + slug,
            EncryptedConnectionString = "unused",
            IsActive = isActive,
            Product = TenantProduct.Orders
        };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(Ct);
        return tenant.Id;
    }

    private async Task AddOrderAsync(Guid tenantId, OrderStatus status, int daysAgo)
    {
        await using var db = await _databases.CreateAsync(tenantId, Ct);
        var id = Guid.NewGuid();
        var at = _clock.UtcNow.AddDays(-daysAgo);
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = id.ToString("N"),
            IdempotencyKey = id.ToString("N"),
            InternalStatus = status,
            CustomerName = "Örnek Kişi",
            ReceivedAt = at,
            RawPayloadJson = "{}",
            CreatedAt = at,
            UpdatedAt = at
        });
        db.PrintJobs.Add(new PrintJob { OrderId = id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = """{"customerName":"Örnek Kişi"}""" });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<(int Code, string Output)> CaptureAsync(Func<Task<int>> action)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        await using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Console.SetError(writer);
            return (await action(), writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed class OnlyFor(ITenantDbContextFactory databases, Guid tenant) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            tenantId == tenant ? databases.CreateAsync(tenantId, ct) : throw new InvalidOperationException("Örnek Kişi");
    }

    private sealed class NoSecrets : ISecretManager
    {
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) =>
            throw new InvalidOperationException("the connection string was asked for");
    }
}
