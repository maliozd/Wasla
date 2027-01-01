using System.Globalization;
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
using Wasla.Infrastructure.Platform.Yemeksepeti;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// One product of a synthetic Yemeksepeti order. <paramref name="Extra"/> is a paid topping beside its price, which counts for
/// each unit of the product, as in the real orders of 2026-12-31. <paramref name="HasCode"/>: with a <c>remoteCode</c>.
/// <paramref name="Comment"/>: the customer's note about the product.
/// </summary>
internal sealed record YsProduct(string Id, string Name, int Quantity, decimal UnitPrice, string? Wish = "REMOVE", decimal Extra = 0m, bool HasCode = true, string? Comment = null);

/// <summary>
/// The Delivery Hero middleware behind the real Yemeksepeti client (WAS-375). A product modification is answered with 202 and
/// an empty body, as the real one did once on 2026-12-31; its result is a notice the test sends itself, because that notice
/// goes to Wasla.Api. The updated order in it follows the contract (<c>updatedOrder</c>): no real one was seen. Every value
/// is synthetic.
/// </summary>
internal sealed class FakeYemeksepetiMiddleware : HttpMessageHandler
{
    public const string Host = "https://middleware.example";

    private readonly object _gate = new();
    private readonly List<string> _modifications = [];
    private readonly List<string> _statuses = [];

    /// <summary>The bodies of the product modifications, in the order they arrived.</summary>
    public IReadOnlyList<string> Modifications
    {
        get { lock (_gate) return [.. _modifications]; }
    }

    /// <summary>The bodies of the status updates (accept, reject, picked up).</summary>
    public IReadOnlyList<string> Statuses
    {
        get { lock (_gate) return [.. _statuses]; }
    }

    public HttpStatusCode Answer { get; set; } = HttpStatusCode.Accepted;

    /// <summary>The request arrives, its answer does not.</summary>
    public bool LosesTheAnswer { get; set; }

    /// <summary>The login is refused, so no request is sent.</summary>
    public bool RefusesTheLogin { get; set; }

    /// <summary>Runs while a modification is on its way, before it is answered.</summary>
    public Func<Task>? DuringModification { get; set; }

    public NoPauses Pauses { get; } = new();

    public IFoodPlatformClient Client() => new YemeksepetiFoodPlatformClient(
        new SingleClient(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri(Host + "/") }),
        Options.Create(new YemeksepetiOptions { BaseUrl = Host + "/", TokenPath = "/v2/login" }),
        NullLogger<YemeksepetiFoodPlatformClient>.Instance);

    public static YemeksepetiPluginCredentialSource Credentials() =>
        new(Options.Create(new YemeksepetiOptions { PluginUsername = "plugin-user", PluginPassword = "plugin-password" }));

    public void Register(IServiceCollection services)
    {
        services.RemoveAll<IFoodPlatformClient>();
        AddTo(services);
        services.RemoveAll<ISecretManager>();
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        services.AddSingleton<OrderItemRemovalPauses>(Pauses);
    }

    /// <summary>Adds the client and the plugin's credentials beside another platform's fake.</summary>
    public void AddTo(IServiceCollection services)
    {
        services.AddSingleton(Client());
        services.RemoveAll<YemeksepetiPluginCredentialSource>();
        services.AddSingleton(Credentials());
    }

    /// <summary>The real synchronization of another process (Wasla.Api or the Worker) over the host's own services.</summary>
    public OrderSyncService Sync(IServiceProvider services) => new(
        services.GetRequiredService<ITenantDbContextFactory>(),
        [Client()],
        new PassthroughSecrets(),
        new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
        services.GetRequiredService<IOrderAutoApproveService>(),
        services.GetRequiredService<IOrderReceiptCreationService>(),
        services.GetRequiredService<ITenantChangeNotifier>(),
        NullLogger<OrderSyncService>.Instance,
        packages: services.GetRequiredService<IOrderPackageFollowUp>());

    /// <summary>One pass of the Worker over the tenant, with the host's own receipts and notifications.</summary>
    public async Task WorkerPassAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenants = services.GetRequiredService<ITenantDbContextFactory>();
        await using (var db = await tenants.CreateAsync(tenantId, ct))
            await db.PlatformConnections.Where(c => c.Platform == FoodPlatform.Yemeksepeti).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSyncAttempt, (DateTime?)null), ct);
        using var scope = services.CreateScope();
        await Sync(scope.ServiceProvider).SyncTenantWithResultAsync(tenantId, ct);
    }

    /// <summary>
    /// A dispatched order of the restaurant's own courier. The paid extras stand beside the lines. Real orders had the VAT
    /// (here a tenth) in both forms: on top of the subtotal, or inside the prices, with a net subtotal.
    /// </summary>
    public static string Order(string token, params YsProduct[] products) => Order(token, discount: 0m, products);

    public static string Order(string token, decimal discount, params YsProduct[] products) => Order(token, discount, pricesHaveVat: false, products);

    public static string OrderWithVatInItsPrices(string token, params YsProduct[] products) => Order(token, discount: 0m, pricesHaveVat: true, products);

    private static string Order(string token, decimal discount, bool pricesHaveVat, YsProduct[] products)
    {
        var goods = products.Sum(p => (p.UnitPrice + p.Extra) * p.Quantity);
        var vat = Math.Round(pricesHaveVat ? goods / 11m : goods / 10m, 2);
        var subtotal = pricesHaveVat ? goods - vat : goods;
        var order = new JsonObject
        {
            ["token"] = token,
            ["code"] = "a375-" + token,
            ["shortCode"] = "37",
            ["createdAt"] = "2026-12-31T12:00:00.000Z",
            ["comments"] = new JsonObject { ["customerComment"] = "Zile basmayın" },
            ["customer"] = new JsonObject { ["firstName"] = "Deneme", ["lastName"] = "Müşteri", ["mobilePhone"] = "+905550000000" },
            ["delivery"] = new JsonObject
            {
                ["address"] = new JsonObject { ["street"] = "Örnek Cd.", ["number"] = "12", ["city"] = "Akyazı" },
                ["expectedDeliveryTime"] = "2026-12-31T12:45:00.000Z",
                ["riderPickupTime"] = null
            },
            ["discounts"] = discount == 0m ? new JsonArray() : new JsonArray(new JsonObject { ["name"] = "Kampanya", ["amount"] = Money(discount) }),
            ["expeditionType"] = "delivery",
            ["payment"] = new JsonObject { ["status"] = "paid", ["type"] = "online" },
            ["preOrder"] = false,
            ["price"] = new JsonObject
            {
                ["deliveryFees"] = new JsonArray(),
                ["grandTotal"] = Money(subtotal + vat - discount),
                ["subTotal"] = Money(subtotal),
                ["vatTotal"] = Money(vat)
            },
            ["products"] = new JsonArray(products.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id,
                ["remoteCode"] = p.HasCode ? "pos-" + p.Id : null,
                ["name"] = p.Name,
                ["quantity"] = p.Quantity.ToString(CultureInfo.InvariantCulture),
                ["unitPrice"] = Money(p.UnitPrice),
                ["paidPrice"] = Money(p.UnitPrice * p.Quantity),
                ["itemUnavailabilityHandling"] = p.Wish,
                ["selectedToppings"] = p.Extra == 0m
                    ? new JsonArray()
                    : new JsonArray(new JsonObject { ["id"] = p.Id + "-t", ["name"] = "Ekstra peynir", ["price"] = Money(p.Extra), ["quantity"] = 1, ["type"] = "EXTRA" })
            }).ToArray()),
            ["callbackUrls"] = new JsonObject
            {
                ["orderAcceptedUrl"] = $"{Host}/v2/order/status/{token}",
                ["orderRejectedUrl"] = $"{Host}/v2/order/status/{token}",
                ["orderPickedUpUrl"] = $"{Host}/v2/order/status/{token}",
                ["orderProductModificationUrl"] = $"{Host}/v2/order/{token}/modifications/product"
            }
        };
        foreach (var (product, sent) in products.Zip(order["products"]!.AsArray()))
        {
            if (product.Comment is not null)
                sent!["comment"] = product.Comment;
        }

        return order.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        if (path == "/v2/login")
        {
            return RefusesTheLogin
                ? Json(HttpStatusCode.BadRequest, """{"code":"AUTHORIZATION_ERROR"}""")
                : Json(HttpStatusCode.OK, """{"access_token":"synthetic","expires_in":1800,"token_type":"bearer"}""");
        }

        Assert.Equal("Bearer synthetic", request.Headers.Authorization?.ToString());
        if (!path.EndsWith("/modifications/product", StringComparison.Ordinal))
        {
            lock (_gate)
                _statuses.Add(body);
            return Json(HttpStatusCode.OK, "{}");
        }

        lock (_gate)
            _modifications.Add(body);
        if (DuringModification is { } during)
            await during();
        if (LosesTheAnswer)
            throw new HttpRequestException("The connection was lost.");
        return Json(Answer, Answer == HttpStatusCode.Accepted ? "" : """{"code":"INVALID_REQUEST","message":"synthetic","currentState":"MODIFIED_BY_VENDOR"}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class SingleClient(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
