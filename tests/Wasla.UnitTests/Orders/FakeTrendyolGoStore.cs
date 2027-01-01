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
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>What the fake does with a request.</summary>
internal enum CancelAnswer
{
    Accept,
    Refuse,

    /// <summary>It is carried out, but the answer never arrives.</summary>
    AcceptButLoseTheAnswer,

    /// <summary>It never arrives: nothing changes and nothing is answered.</summary>
    LoseTheRequest
}

/// <summary>The waits of a removal, which a test does not sit through.</summary>
internal sealed class NoPauses : OrderItemRemovalPauses
{
    public List<TimeSpan> Asked { get; } = [];

    /// <summary>Runs instead of the wait.</summary>
    public Func<Task>? Meanwhile { get; set; }

    public override async Task WaitAsync(TimeSpan pause)
    {
        lock (Asked)
            Asked.Add(pause);
        if (Meanwhile is { } meanwhile)
            await meanwhile();
    }
}

/// <summary>
/// A Trendyol GO store behind the real provider client (WAS-375). A partial cancellation does what the stage API did on
/// 2026-12-27: the package is closed as <c>UnSupplied</c> with its total unchanged, and a new package goes on with the rest,
/// with another id and other item ids, the same order number and <c>lineItemId</c>s, as <c>Created</c>. Production was not
/// seen. Every value is synthetic.
/// </summary>
internal sealed class FakeTrendyolGoStore : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _packages = [];
    private readonly List<(string Path, string Body)> _writes = [];
    private readonly List<JsonObject> _held = [];
    private int _orders;
    private int _units;
    private long _clock = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds();

    public CancelAnswer Answer { get; set; } = CancelAnswer.Accept;

    /// <summary>What it does with "accepted" and "ready".</summary>
    public CancelAnswer StepAnswer { get; set; } = CancelAnswer.Accept;

    /// <summary>Runs after a step was carried out, before its answer arrives.</summary>
    public Func<Task>? AfterStep { get; set; }

    /// <summary>The orders cannot be read.</summary>
    public bool ReadsFail { get; set; }

    /// <summary>New packages do not show until <see cref="ShowNewPackages"/>.</summary>
    public bool HoldNewPackages { get; set; }

    public NoPauses Pauses { get; } = new();

    /// <summary>Runs while a cancel request is on its way, before it changes anything.</summary>
    public Func<Task>? DuringCancel { get; set; }

    /// <summary>Runs after a cancel request was carried out, before its answer arrives.</summary>
    public Func<Task>? AfterCancel { get; set; }

    public IReadOnlyList<(string Path, string Body)> Writes
    {
        get { lock (_gate) return [.. _writes]; }
    }

    public IReadOnlyList<string> CancelRequests => Writes.Where(w => w.Path.EndsWith("/unsupplied", StringComparison.Ordinal)).Select(w => w.Body).ToList();

    /// <summary>The "accepted" and "ready" requests, as the step and the package.</summary>
    public IReadOnlyList<string> Steps => Writes
        .Where(w => w.Path.EndsWith("/picked", StringComparison.Ordinal) || w.Path.EndsWith("/invoiced", StringComparison.Ordinal))
        .Select(w =>
        {
            using var body = JsonDocument.Parse(w.Body);
            var minutes = body.RootElement.TryGetProperty("preparationTime", out var time) ? $" {time.GetInt32()}" : "";
            return $"{w.Path[(w.Path.LastIndexOf('/') + 1)..]} {body.RootElement.GetProperty("packageId").GetString()}{minutes}";
        })
        .ToList();

    /// <summary>The ids of the packages that are still open.</summary>
    public IReadOnlyList<string> Open
    {
        get { lock (_gate) return _packages.Where(p => p["packageStatus"]!.GetValue<string>() != "UnSupplied").Select(p => p["id"]!.GetValue<string>()).ToList(); }
    }

    public void ShowNewPackages()
    {
        lock (_gate)
        {
            HoldNewPackages = false;
            _packages.AddRange(_held);
            _held.Clear();
        }
    }

    /// <summary>Changes a package as the platform would.</summary>
    public void Change(string id, Action<JsonObject> change)
    {
        lock (_gate)
        {
            var package = Package(id);
            change(package);
            package["packageModificationDate"] = _clock += 1000;
        }
    }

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
                ["orderNumber"] = $"1190000048{_orders++}",
                ["preparationTime"] = 0,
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
                        .Select(_ => (JsonNode)new JsonObject { ["packageItemId"] = $"{id}-u{++unit}", ["lineItemId"] = 7000 + ++_units, ["isCancelled"] = false })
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
        services.AddSingleton<OrderItemRemovalPauses>(Pauses);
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
            NullLogger<OrderSyncService>.Instance,
            packages: scope.ServiceProvider.GetRequiredService<IOrderPackageFollowUp>());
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
            if (ReadsFail)
                throw new HttpRequestException("The connection was lost.");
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
        var isCancel = path.EndsWith("/unsupplied", StringComparison.Ordinal);
        if (isCancel && DuringCancel is not null)
            await DuringCancel();
        var answer = isCancel ? Answer : StepAnswer;
        if (answer == CancelAnswer.LoseTheRequest)
            throw new HttpRequestException("The connection was lost.");
        if (answer == CancelAnswer.Refuse)
            return Json(HttpStatusCode.BadRequest, "");

        if (path.EndsWith("/manual-shipped", StringComparison.Ordinal))
        {
            var shipped = path.Split('/')[^2];
            lock (_gate)
            {
                if (Package(shipped)["packageStatus"]!.GetValue<string>() != "Invoiced")
                    return Json(HttpStatusCode.BadRequest, "");
                Package(shipped)["packageStatus"] = "Shipped";
                Package(shipped)["packageModificationDate"] = _clock += 1000;
            }

            return Json(HttpStatusCode.OK, "");
        }

        using var sent = JsonDocument.Parse(body);
        var id = sent.RootElement.GetProperty("packageId").GetString()!;
        lock (_gate)
        {
            // Like the platform: a closed package takes nothing more, and the steps follow each other.
            var status = Package(id)["packageStatus"]!.GetValue<string>();
            var fits = isCancel ? status is "Created" or "Picking" or "Invoiced" : status == (path.EndsWith("/picked", StringComparison.Ordinal) ? "Created" : "Picking");
            if (!fits)
                return Json(HttpStatusCode.BadRequest, "");
            if (isCancel)
                Cancel(id, sent.RootElement.GetProperty("itemIdList").EnumerateArray().Select(i => i.GetString()!).ToArray());
            else
            {
                Package(id)["packageStatus"] = status == "Created" ? "Picking" : "Invoiced";
                Package(id)["packageModificationDate"] = _clock += 1000;
            }
        }

        if ((isCancel ? AfterCancel : AfterStep) is { } after)
            await after();
        return answer == CancelAnswer.AcceptButLoseTheAnswer
            ? throw new HttpRequestException("The connection was lost.")
            : Json(HttpStatusCode.OK, "");
    }

    private void Cancel(string id, string[] units)
    {
        var package = Package(id);
        foreach (var unit in Units(id).Where(u => units.Contains(u["packageItemId"]!.GetValue<string>())))
            unit["isCancelled"] = true;
        package["packageStatus"] = "UnSupplied";
        package["packageModificationDate"] = _clock += 1000;
        if (Units(id).All(u => u["isCancelled"]!.GetValue<bool>()))
            return;

        var next = package.DeepClone().AsObject();
        var at = id.LastIndexOf("--", StringComparison.Ordinal);
        var number = at > 0 ? int.Parse(id[(at + 2)..]) + 1 : 2;
        var nextId = $"{(at > 0 ? id[..at] : id)}--{number}";
        next["id"] = nextId;
        next["packageStatus"] = "Created";
        next["preparationTime"] = 0;
        next["packageCreationDate"] = _clock += 20;
        next["packageModificationDate"] = _clock;
        var unitNumber = 0;
        foreach (var line in next["lines"]!.AsArray().ToList())
        {
            var items = line!["items"]!.AsArray();
            foreach (var gone in items.Where(u => u!["isCancelled"]!.GetValue<bool>()).ToList())
                items.Remove(gone);
            foreach (var unit in items)
                unit!["packageItemId"] = $"{nextId}-u{++unitNumber}";
            if (items.Count == 0)
                next["lines"]!.AsArray().Remove(line);
        }

        next["totalPrice"] = next["lines"]!.AsArray().Sum(l => l!["unitSellingPrice"]!.GetValue<decimal>() * l["items"]!.AsArray().Count);
        (HoldNewPackages ? _held : _packages).Add(next);
    }

    private JsonObject Package(string id) => _packages.Concat(_held).Single(p => p["id"]!.GetValue<string>() == id);

    private IEnumerable<JsonObject> Units(string id) =>
        Package(id)["lines"]!.AsArray().SelectMany(l => l!["items"]!.AsArray()).Select(u => u!.AsObject());

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
