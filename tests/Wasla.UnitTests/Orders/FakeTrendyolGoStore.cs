using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>What the fake answers to a request to cancel items.</summary>
internal enum CancelAnswer
{
    Accept,
    Refuse,

    /// <summary>The items are cancelled, but the answer never arrives.</summary>
    AcceptButLoseTheAnswer
}

/// <summary>
/// A Trendyol GO store behind the real provider client (WAS-375): packages in the documented shape, whose units the cancel
/// call marks <c>isCancelled</c>. That a real package looks like this after a partial cancellation, with the same id and a
/// lower total, is an assumption no test here can prove. Every value is synthetic.
/// </summary>
internal sealed class FakeTrendyolGoStore : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _packages = [];
    private readonly List<(string Path, string Body)> _writes = [];
    private long _clock = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds();

    public CancelAnswer Answer { get; set; } = CancelAnswer.Accept;

    /// <summary>Runs while a cancel request is on its way, before it changes anything.</summary>
    public Func<Task>? DuringCancel { get; set; }

    public IReadOnlyList<(string Path, string Body)> Writes
    {
        get { lock (_gate) return [.. _writes]; }
    }

    public IReadOnlyList<string> CancelRequests => Writes.Where(w => w.Path.EndsWith("/unsupplied", StringComparison.Ordinal)).Select(w => w.Body).ToList();

    /// <summary>Adds a package; every line is a name, a number of units and the price of one.</summary>
    public void Add(string id, string status, params (string Name, int Units, decimal Price)[] lines)
    {
        lock (_gate)
        {
            var unit = 0;
            _packages.Add(new JsonObject
            {
                ["id"] = id,
                ["orderCode"] = "7XK",
                ["orderNumber"] = $"1190000048{_packages.Count}",
                ["deliveryType"] = "GO",
                ["storePickupSelected"] = false,
                ["packageCreationDate"] = _clock,
                ["packageModificationDate"] = _clock,
                ["packageStatus"] = status,
                ["totalPrice"] = lines.Sum(l => l.Units * l.Price),
                ["customer"] = new JsonObject { ["firstName"] = "Örnek", ["lastName"] = "Müşteri" },
                ["address"] = new JsonObject { ["phone"] = "0850 000 00 00", ["pinCode"] = "900000482" },
                ["payment"] = new JsonObject { ["paymentType"] = "PAY_WITH_CARD" },
                ["lines"] = new JsonArray(lines.Select(l => (JsonNode)new JsonObject
                {
                    ["name"] = l.Name,
                    ["price"] = l.Price,
                    ["unitSellingPrice"] = l.Price,
                    ["items"] = new JsonArray(Enumerable.Range(0, l.Units)
                        .Select(_ => (JsonNode)new JsonObject { ["packageItemId"] = $"{id}-u{++unit}", ["lineItemId"] = unit, ["isCancelled"] = false })
                        .ToArray())
                }).ToArray())
            });
        }
    }

    /// <summary>The units of a package that are not cancelled, by id.</summary>
    public IReadOnlyList<string> UnitsLeft(string id)
    {
        lock (_gate)
            return Units(id).Where(u => !u["isCancelled"]!.GetValue<bool>()).Select(u => u["packageItemId"]!.GetValue<string>()).ToList();
    }

    /// <summary>Someone cancels units on the platform's own panel.</summary>
    public void CancelOnThePanel(string id, params string[] units)
    {
        lock (_gate)
            Cancel(id, units);
    }

    public TrendyolGoFoodPlatformClient Client()
    {
        var options = new TrendyolGoOptions { AgentName = "WaslaTest", BaseUrl = "https://stageapi.tgoapis.com" };
        return new TrendyolGoFoodPlatformClient(
            new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri(options.BaseUrl) },
            Options.Create(options),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoFoodPlatformClient>.Instance,
            new LimiterClock().Limiter(),
            TimeProvider.System);
    }

    /// <summary>The web host's only provider is this store's client.</summary>
    public void Register(IServiceCollection services)
    {
        services.RemoveAll<IFoodPlatformClient>();
        services.AddSingleton<IFoodPlatformClient>(Client());
        services.RemoveAll<ISecretManager>();
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
    }

    public Task PollAsync(TenantSessionWebHost host, Guid tenantId, CancellationToken ct) => PollAsync(host.Services, tenantId, ct);

    /// <summary>One pass of the Worker over the tenant: the real synchronization with the host's own receipts and notifications.</summary>
    public async Task PollAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenants = services.GetRequiredService<ITenantDbContextFactory>();
        // Every pass is due and asks for the last hour again: the checkpoint would hide a package this test has just added.
        await using (var db = await tenants.CreateAsync(tenantId, ct))
        {
            await db.PlatformConnections.Where(c => c.Platform == FoodPlatform.TrendyolYemek).ExecuteUpdateAsync(
                s => s.SetProperty(c => c.LastSuccessfulSync, (DateTime?)null).SetProperty(c => c.LastSyncAttempt, (DateTime?)null)
                    .SetProperty(c => c.ConsecutiveFailures, 0).SetProperty(c => c.CircuitOpenUntil, (DateTime?)null)
                    .SetProperty(c => c.ExecutorEmail, "executor@example.invalid"),
                ct);
        }

        using var scope = services.CreateScope();
        var sync = new OrderSyncService(
            tenants,
            [Client()],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            scope.ServiceProvider.GetRequiredService<IOrderAutoApproveService>(),
            scope.ServiceProvider.GetRequiredService<IOrderReceiptCreationService>(),
            scope.ServiceProvider.GetRequiredService<ITenantChangeNotifier>(),
            NullLogger<OrderSyncService>.Instance);
        await sync.SyncTenantWithResultAsync(tenantId, ct);
        await using var after = await tenants.CreateAsync(tenantId, ct);
        Assert.True(await after.PlatformConnections.AnyAsync(c => c.Platform == FoodPlatform.TrendyolYemek && c.LastSuccessfulSync != null, ct), "The poll failed.");
    }

    public static async Task SetAutomaticReceiptsAsync(TenantSessionWebHost host, Guid tenantId, bool on, CancellationToken ct)
    {
        await using var db = await host.Tenants.CreateAsync(tenantId, ct);
        await db.TenantOperationalSettings.ExecuteUpdateAsync(
            s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, on).SetProperty(x => x.OperationalMode, TenantOperationalMode.Live), ct);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get)
        {
            lock (_gate)
            {
                var page = new JsonObject
                {
                    ["page"] = 0,
                    ["size"] = 50,
                    ["totalPages"] = 1,
                    ["totalCount"] = _packages.Count,
                    ["content"] = new JsonArray(_packages.Select(p => p.DeepClone()).ToArray())
                };
                return Json(HttpStatusCode.OK, page.ToJsonString());
            }
        }

        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
            _writes.Add((path, body));
        if (!path.EndsWith("/unsupplied", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, "");

        if (DuringCancel is not null)
            await DuringCancel();
        if (Answer == CancelAnswer.Refuse)
            return Json(HttpStatusCode.BadRequest, "");

        using var sent = JsonDocument.Parse(body);
        lock (_gate)
            Cancel(sent.RootElement.GetProperty("packageId").GetString()!, sent.RootElement.GetProperty("itemIdList").EnumerateArray().Select(i => i.GetString()!).ToArray());
        return Answer == CancelAnswer.AcceptButLoseTheAnswer
            ? throw new HttpRequestException("The connection was lost.")
            : Json(HttpStatusCode.OK, "");
    }

    private void Cancel(string id, string[] units)
    {
        foreach (var unit in Units(id).Where(u => units.Contains(u["packageItemId"]!.GetValue<string>())))
            unit["isCancelled"] = true;

        var package = _packages.Single(p => p["id"]!.GetValue<string>() == id);
        package["totalPrice"] = package["lines"]!.AsArray().Sum(l =>
            l!["unitSellingPrice"]!.GetValue<decimal>() * l["items"]!.AsArray().Count(u => !u!["isCancelled"]!.GetValue<bool>()));
        package["packageModificationDate"] = _clock += 1000;
    }

    private IEnumerable<JsonObject> Units(string id) =>
        _packages.Single(p => p["id"]!.GetValue<string>() == id)["lines"]!.AsArray().SelectMany(l => l!["items"]!.AsArray()).Select(u => u!.AsObject());

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
