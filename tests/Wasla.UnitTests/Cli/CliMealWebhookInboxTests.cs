using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Cli;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Cli;

/// <summary>The operator's look at the stored Trendyol GO webhook events (WAS-175). Synthetic values over SQLite.</summary>
[Collection(nameof(CliConsoleCollection))]
public sealed class CliMealWebhookInboxTests : IDisposable
{
    private readonly CentralTestDatabase _central = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _central.Dispose();

    [Fact]
    public async Task ItListsEveryRestaurantsEvents_OrOnes_AndQueuesAFailedOneAgain()
    {
        var failed = AddEvent(_central.AddTenant("alpha").Id, "pkg-alpha", ProviderWebhookEventStatus.Failed);
        var waiting = AddEvent(_central.AddTenant("beta").Id, "pkg-beta", ProviderWebhookEventStatus.Pending);
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_central.ConnectionString)))
            .Build();

        var all = await CaptureAsync(() => CliMealWebhookCommands.InboxAsync(host, 20, slug: null, replay: null, Ct));
        var one = await CaptureAsync(() => CliMealWebhookCommands.InboxAsync(host, 20, "beta", replay: null, Ct));
        var unknown = await CaptureAsync(() => CliMealWebhookCommands.InboxAsync(host, 20, "nobody", replay: null, Ct));
        var replayed = await CaptureAsync(() => CliMealWebhookCommands.InboxAsync(host, 20, slug: null, failed.ToString(), Ct));
        var refused = await CaptureAsync(() => CliMealWebhookCommands.InboxAsync(host, 20, slug: null, waiting.ToString(), Ct));

        Assert.Equal(0, all.Code);
        Assert.Contains("Tenant=alpha", all.Text, StringComparison.Ordinal);
        Assert.Contains("Package=pkg-beta", all.Text, StringComparison.Ordinal);
        Assert.Equal(0, one.Code);
        Assert.DoesNotContain("pkg-alpha", one.Text, StringComparison.Ordinal);
        Assert.Equal(2, unknown.Code);
        Assert.Equal((0, 2), (replayed.Code, refused.Code));
        await using var central = _central.CreateContext();
        var again = await central.TrendyolGoWebhookEvents.AsNoTracking().SingleAsync(e => e.Id == failed, Ct);
        Assert.Equal((ProviderWebhookEventStatus.Pending, 0), (again.Status, again.Attempts));
    }

    private Guid AddEvent(Guid tenantId, string package, ProviderWebhookEventStatus status)
    {
        var stored = new TrendyolGoWebhookEvent
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ConnectionId = Guid.NewGuid(), EventType = "created", ExternalOrderId = package, DedupKey = package,
            ReceivedAtUtc = DateTime.UtcNow, LastDeliveredAtUtc = DateTime.UtcNow, NextAttemptAtUtc = DateTime.UtcNow, Status = status, Attempts = 8
        };
        using var central = _central.CreateContext();
        central.TrendyolGoWebhookEvents.Add(stored);
        central.SaveChanges();
        return stored.Id;
    }

    private static async Task<(int Code, string Text)> CaptureAsync(Func<Task<int>> action)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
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
