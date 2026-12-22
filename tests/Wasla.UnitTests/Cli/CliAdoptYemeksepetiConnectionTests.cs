using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Cli;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Cli;

/// <summary>
/// <c>adopt-yemeksepeti-connection</c> (WAS-328) as the operator runs it: the plan without <c>--apply</c>, the move with
/// it, exit code 2 for a refusal, and never a credential in the output. The CLI's own composition registers the move.
/// Synthetic values over SQLite.
/// </summary>
[Collection(nameof(CliConsoleCollection))]
public sealed class CliAdoptYemeksepetiConnectionTests : IDisposable
{
    private readonly TenantSessionStorage _storage = new();
    private readonly RecordingTenantDbFactory _tenants;

    public CliAdoptYemeksepetiConnectionTests() => _tenants = _storage.OpenTenants();

    public void Dispose()
    {
        _tenants.Dispose();
        _storage.Dispose();
    }

    [Fact]
    public void TheCliComposition_RegistersTheMoveAndWhatItNeeds()
    {
        var services = new ServiceCollection().AddWaslaCliServices(new ConfigurationBuilder().Build());

        Assert.Contains(services, d => d.ServiceType == typeof(YemeksepetiConnectionAdoption));
        Assert.Contains(services, d => d.ServiceType == typeof(ITenantDbContextFactory));
        Assert.Contains(services, d => d.ServiceType == typeof(TimeProvider));
    }

    [Fact]
    public async Task ThePlan_ThenTheMove_PrintNoCredential_AndARefusalExitsWithTwo()
    {
        _tenants.Seed(_storage.AlphaId, db => db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.Yemeksepeti,
            StoreId = "wasla-test-hb-54",
            EncryptedApiKey = "fake-encrypted:plugin-user-sentinel",
            EncryptedApiSecret = "fake-encrypted:plugin-password-sentinel",
            IsActive = true
        }));
        using var host = Host();

        var plan = await CaptureAsync(() => CliYemeksepetiCommands.AdoptAsync(host, "alpha", "x7kq", apply: false, CancellationToken.None));
        var move = await CaptureAsync(() => CliYemeksepetiCommands.AdoptAsync(host, "alpha", "x7kq", apply: true, CancellationToken.None));
        var refused = await CaptureAsync(() => CliYemeksepetiCommands.AdoptAsync(host, "beta", "x7kq", apply: true, CancellationToken.None));

        Assert.Equal(0, plan.Code);
        Assert.Contains("nothing written", plan.Output, StringComparison.Ordinal);
        Assert.Contains("wasla-test-hb-54", plan.Output, StringComparison.Ordinal);
        Assert.Equal(0, move.Code);
        Assert.Contains("moved to the setup model", move.Output, StringComparison.Ordinal);
        Assert.Contains("cleared", move.Output, StringComparison.Ordinal);
        Assert.Equal(2, refused.Code);
        Assert.Contains("no Yemeksepeti connection", refused.Output, StringComparison.Ordinal);
        foreach (var output in new[] { plan.Output, move.Output, refused.Output })
            Assert.DoesNotContain("sentinel", output, StringComparison.Ordinal);

        await using var central = _storage.Central.CreateContext();
        Assert.Equal("wasla-test-hb-54", (await central.YemeksepetiRestaurantLinks.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).RemoteId);
    }

    private IHost Host() =>
        new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_storage.Central.ConnectionString));
                services.AddSingleton<ITenantDbContextFactory>(_tenants);
                services.AddSingleton(TimeProvider.System);
                services.AddScoped<YemeksepetiConnectionAdoption>();
            })
            .Build();

    private static async Task<(int Code, string Output)> CaptureAsync(Func<Task<int>> action)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        await using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Console.SetError(writer);
            var code = await action();
            return (code, writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
