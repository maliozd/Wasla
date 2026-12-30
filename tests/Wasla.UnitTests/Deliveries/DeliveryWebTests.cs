using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Admin;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;
using static Wasla.UnitTests.Deliveries.DeliveryPageSeed;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// The assignment page (WAS-384) over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>): who reaches it,
/// that a business without the package has nothing of it and its screens stay as they were, that nothing of another
/// business can be touched, and what each step answers.
/// </summary>
public sealed class DeliveryWebTests
{
    private const string Page = "/deliveries";
    private const string AccessDenied = "/auth/access-denied";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every address of the page, as "METHOD path". <see cref="TheList_NamesEveryAddress"/> keeps it complete.</summary>
    private static readonly string[] Addresses =
    [
        $"GET {Page}",
        $"GET {Page}/board",
        $"POST {Page}/assign",
        $"POST {Page}/withdraw",
        $"POST {Page}/{WithKaanDelivery}/withdraw",
        $"POST {Page}/{WithKaanDelivery}/leave",
        $"POST {Page}/{OnTheWayDelivery}/undelivered"
    ];

    [Fact]
    public void TheList_NamesEveryAddress_AndEveryWriteAsksForTheToken()
    {
        var policy = Assert.Single(typeof(DeliveriesController).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal((AuthSchemes.Tenant, TenantPolicies.CanManageOrders), (policy.AuthenticationSchemes, policy.Policy));
        Assert.NotNull(typeof(DeliveriesController).GetCustomAttribute<CourierModuleRequiredAttribute>());

        var actions = typeof(DeliveriesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<HttpMethodAttribute>() is not null).ToList();
        Assert.Equal(Addresses.Length, actions.Count);
        Assert.All(actions.Where(m => m.GetCustomAttribute<HttpPostAttribute>() is not null),
            m => Assert.NotNull(m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()));
    }

    /// <summary>Everyone who may manage orders gives them; the Couriers tab is the Owner's. A Viewer gets neither.</summary>
    [Fact]
    public async Task WhoeverManagesOrders_ReachesTheAssignment_AndOnlyTheOwnerSeesCouriers()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        foreach (var role in new[] { UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier })
        {
            using var client = await SignInAsync(web, role);
            var page = await client.GetAsync(Page);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("no-store", page.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            var body = await BodyAsync(page);
            Assert.Contains("href=\"/deliveries\"", body, StringComparison.Ordinal);
            Assert.Equal(role == UserRole.Owner, body.Contains("href=\"/deliveries/couriers\"", StringComparison.Ordinal));

            var token = await client.AntiforgeryTokenAsync(Page);
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(client, token, Emre, role == UserRole.Owner ? Cash : Refused)).StatusCode);
            await SetAsync(web, db => db.Deliveries.Where(d => d.CourierId == Emre && d.Status == DeliveryStatus.Assigned).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeliveryStatus.Withdrawn), Ct));
        }

        using var viewer = await SignInAsync(web, UserRole.Viewer);
        var viewerToken = await viewer.AntiforgeryTokenAsync(AccessDenied);
        foreach (var address in Addresses.Append($"POST /orders/{CameBack}/close-undelivered"))
        {
            var answer = await SendAsync(viewer, address, viewerToken);
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Contains(AccessDenied, answer.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("/deliveries", await BodyAsync(await viewer.GetAsync("/orders")), StringComparison.Ordinal);
        // A Viewer reads what happened to an order, without the steps.
        var details = await BodyAsync(await viewer.GetAsync($"/orders/details/{WithKaan}"));
        Assert.Contains("data-delivery-status=\"Assigned\"", details, StringComparison.Ordinal);
        Assert.DoesNotContain("data-delivery-step", details, StringComparison.Ordinal);
    }

    /// <summary>
    /// Closed: every address is 404 for every role, no page names deliveries, and an order that a courier once had looks as
    /// one that never had any. The one exception is an order whose package came back: its details only offer to close it.
    /// </summary>
    [Fact]
    public async Task AClosedBusiness_SeesNothing_ExceptAnUndeliveredOrder()
    {
        await using var web = await StartAsync(CourierPackage.Closed);
        foreach (var role in new[] { UserRole.Owner, UserRole.Kitchen })
        {
            using var client = await SignInAsync(web, role);
            var token = await client.AntiforgeryTokenAsync(AccessDenied);
            foreach (var address in Addresses)
            {
                var answer = await SendAsync(client, address, token);
                Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
                Assert.DoesNotContain("ourier", await BodyAsync(answer), StringComparison.Ordinal);
            }

            foreach (var page in new[] { "/orders", $"/orders/details/{WithKaan}", $"/orders/{WithKaan}/detail-panel?view=window", $"/orders/details/{Cash}", $"/orders/details/{Unanswered}" })
            {
                var body = await BodyAsync(await client.GetAsync(page));
                Assert.DoesNotContain("/deliveries", body, StringComparison.Ordinal);
                Assert.DoesNotContain("data-order-delivery", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Kaan Demir", body, StringComparison.Ordinal);
            }

            var cameBack = await BodyAsync(await client.GetAsync($"/orders/{CameBack}/detail-panel?view=window"));
            Assert.Contains($"data-delivery-step=\"/orders/{CameBack}/close-undelivered\"", cameBack, StringComparison.Ordinal);
            Assert.DoesNotContain("/deliveries", cameBack, StringComparison.Ordinal);
        }

        // Nothing was written by the refused requests.
        Assert.Equal((DeliveryStatus.Assigned, DeliveryStatus.OnTheWay), (await StatusAsync(web, WithKaanDelivery), await StatusAsync(web, OnTheWayDelivery)));
        Assert.Equal(0, await ReadAsync(web, db => db.Deliveries.CountAsync(d => d.OrderId == Cash, Ct)));

        // A business that never had an undelivered order sees no notice at all.
        using var beta = await SignInAsync(web, UserRole.Owner, web.BetaId);
        Assert.DoesNotContain("data-undelivered-strip", await BodyAsync(await beta.GetAsync("/orders")), StringComparison.Ordinal);
    }

    /// <summary>The notice stands on the Orders list until the order is closed; a second press finds nothing to close.</summary>
    [Theory]
    [InlineData(CourierPackage.Closed)]
    [InlineData(CourierPackage.Basic)]
    public async Task AnUndeliveredOrder_IsClosed_WithAndWithoutThePackage(CourierPackage package)
    {
        await using var web = await StartAsync(package);
        using var cashier = await SignInAsync(web, UserRole.Cashier);
        var token = await cashier.AntiforgeryTokenAsync(AccessDenied);
        var notice = await BodyAsync(await cashier.GetAsync("/orders"));
        Assert.Contains("data-undelivered-strip", notice, StringComparison.Ordinal);
        Assert.Contains($"href=\"/orders/details/{CameBack}\"", notice, StringComparison.Ordinal);

        var close = $"POST /orders/{CameBack}/close-undelivered";
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(cashier, close, token: null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(cashier, close, token)).StatusCode);
        Assert.Equal(OrderStatus.Failed, await ReadAsync(web, db => db.Orders.Where(o => o.Id == CameBack).Select(o => o.InternalStatus).SingleAsync(Ct)));
        Assert.DoesNotContain("data-undelivered-strip", await BodyAsync(await cashier.GetAsync("/orders")), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(cashier, close, token)).StatusCode);

        // An order that did not come back is never closed this way.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(cashier, $"POST /orders/{OnTheWay}/close-undelivered", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(cashier, $"POST /orders/{Cash}/close-undelivered", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(cashier, $"POST /orders/{Guid.NewGuid()}/close-undelivered", token)).StatusCode);
    }

    /// <summary>
    /// "Delivered" stays possible after the package came back, but does not look like the next step: with and without the
    /// courier package. It is the next step again as soon as a courier has the package, and on every other order.
    /// </summary>
    [Fact]
    public async Task Delivered_IsQuiet_OnlyWhileAnUndeliveredOrderWaits()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        using var owner = await SignInAsync(web, UserRole.Owner);
        async Task<IReadOnlyList<string>> LooksAsync(Guid orderId, string address) =>
            Regex.Matches(await BodyAsync(await owner.GetAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, address, orderId))),
                    "class=\"btn (btn-[a-z-]+) [^\"]*\"\\s+data-order-action=\"mark-delivered\"")
                .Select(m => m.Groups[1].Value).Distinct().ToList();

        foreach (var package in new[] { CourierPackage.Basic, CourierPackage.Closed })
        {
            SetPackage(web, web.AlphaId, package);
            foreach (var address in new[] { "/orders/details/{0}", "/orders/{0}/detail-panel?view=window" })
            {
                Assert.Equal(["btn-outline-secondary"], await LooksAsync(CameBack, address));
                Assert.Equal(["btn-primary"], await LooksAsync(OnTheWay, address));
            }
        }

        SetPackage(web, web.AlphaId, CourierPackage.Basic);
        var token = await owner.AntiforgeryTokenAsync(Page);
        Assert.Equal(HttpStatusCode.OK, (await AssignAsync(owner, token, Emre, CameBack)).StatusCode);
        Assert.Equal(["btn-primary"], await LooksAsync(CameBack, "/orders/details/{0}"));
    }

    /// <summary>Another business's Owner, with the package, knows every id and changes nothing.</summary>
    [Fact]
    public async Task AnotherBusiness_TouchesNothing()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        SetPackage(web, web.BetaId, CourierPackage.Basic);
        using var beta = await SignInAsync(web, UserRole.Owner, web.BetaId);
        var token = await beta.AntiforgeryTokenAsync(Page);

        Assert.DoesNotContain("Kaan Demir", await BodyAsync(await beta.GetAsync(Page)), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(beta, token, Emre, Cash)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(beta, $"POST {Page}/{WithKaanDelivery}/withdraw", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(beta, $"POST {Page}/{OnTheWayDelivery}/undelivered", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(beta, $"POST /orders/{CameBack}/close-undelivered", token)).StatusCode);

        Assert.Equal((DeliveryStatus.Assigned, DeliveryStatus.OnTheWay), (await StatusAsync(web, WithKaanDelivery), await StatusAsync(web, OnTheWayDelivery)));
        Assert.Equal(OrderStatus.OnTheWay, await ReadAsync(web, db => db.Orders.Where(o => o.Id == CameBack).Select(o => o.InternalStatus).SingleAsync(Ct)));
    }

    /// <summary>What was done is said first, then every order it was not done for. Somebody else was faster: the first one wins.</summary>
    [Fact]
    public async Task EachOrder_IsAnsweredOnItsOwn()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        using var first = await SignInAsync(web, UserRole.Manager);
        using var second = await SignInAsync(web, UserRole.Cashier);
        var (firstToken, secondToken) = (await first.AntiforgeryTokenAsync(Page), await second.AntiforgeryTokenAsync(Page));

        Assert.Equal("success", (await JsonAsync(await AssignAsync(first, firstToken, Emre, Cash))).GetProperty("tone").GetString());

        var partly = await AssignAsync(second, secondToken, Kaan, Cash, Online, Preparing);
        Assert.Equal(HttpStatusCode.OK, partly.StatusCode);
        var answer = await JsonAsync(partly);
        Assert.Equal("warning", answer.GetProperty("tone").GetString());
        var message = Regex.Replace(answer.GetProperty("message").GetString()!, "[\u2068\u2069]", "");
        Assert.Matches("^151 .*149: .*152: ", message);

        var none = await AssignAsync(second, secondToken, Kaan, Cash);
        Assert.Equal((HttpStatusCode.Conflict, "error"), (none.StatusCode, (await JsonAsync(none)).GetProperty("tone").GetString()));
        Assert.Equal(Emre, await ReadAsync(web, db => db.Deliveries.Where(d => d.OrderId == Cash).Select(d => d.CourierId).SingleAsync(Ct)));

        // No order, too many orders, and no such courier.
        Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(first, firstToken, Emre)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(first, firstToken, Emre, Enumerable.Range(0, 31).Select(_ => Guid.NewGuid()).ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(first, firstToken, Guid.NewGuid(), Refused)).StatusCode);

        // A package that left stays with its courier, and the one beside it comes back.
        var late = await first.PostFormAsync($"{Page}/withdraw",
            [new("__RequestVerificationToken", firstToken), new("deliveryIds", $"{OnTheWayDelivery}"), new("deliveryIds", $"{WithKaanDelivery}"), new("orderIds", $"{OnTheWay}"), new("orderIds", $"{WithKaan}")]);
        Assert.Equal("warning", (await JsonAsync(late)).GetProperty("tone").GetString());
        Assert.Equal((DeliveryStatus.OnTheWay, DeliveryStatus.Withdrawn), (await StatusAsync(web, OnTheWayDelivery), await StatusAsync(web, WithKaanDelivery)));
    }

    /// <summary>The reason comes from the form: a missing, unknown or reserved one is refused.</summary>
    [Fact]
    public async Task NotDelivered_NeedsOneOfTheReasons()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);
        Task<HttpResponseMessage> ReportAsync(string reason) =>
            owner.PostFormAsync($"{Page}/{OnTheWayDelivery}/undelivered", [new("__RequestVerificationToken", token), new("reason", reason)]);

        foreach (var reason in new[] { "", "99", "Nonsense", nameof(UndeliveredReason.CourierRemoved) })
            Assert.Equal(HttpStatusCode.Conflict, (await ReportAsync(reason)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(nameof(UndeliveredReason.AddressNotFound))).StatusCode);
        Assert.Equal(DeliveryStatus.Undelivered, await StatusAsync(web, OnTheWayDelivery));
    }

    /// <summary>The page's side window says what the order page says: the same texts under the same names.</summary>
    [Fact]
    public void TheWindowsMessages_AreTheOrderPages()
    {
        var details = File.ReadAllText(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "Details.cshtml"));
        var helper = File.ReadAllText(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Models", "Orders", "OrderWindowMessages.cs"));
        var expected = Regex.Matches(details, "\\[\"([a-z]\\w+)\"\\] = L\\[\"([^\"]+)\"\\]").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
        Assert.True(expected.Count > 50);
        Assert.Equal(expected, Regex.Matches(helper, "\\(\"(\\w+)\", \"([^\"]+)\"\\)").Select(m => (m.Groups[1].Value, m.Groups[2].Value)));
    }

    private static async Task<TenantSessionWebHost> StartAsync(CourierPackage package)
    {
        var web = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
        });
        SetPackage(web, web.AlphaId, package);
        web.Tenants.Seed(web.AlphaId, db => Fill(db, DateTime.UtcNow));
        return web;
    }

    private static void SetPackage(TenantSessionWebHost web, Guid tenantId, CourierPackage package)
    {
        using var db = web.Central.CreateContext();
        db.Tenants.Single(t => t.Id == tenantId).CourierPackage = package;
        db.SaveChanges();
    }

    private static async Task<T> ReadAsync<T>(TenantSessionWebHost web, Func<TenantDbContext, Task<T>> read)
    {
        await using var db = await web.Tenants.CreateAsync(web.AlphaId, Ct);
        return await read(db);
    }

    private static Task SetAsync(TenantSessionWebHost web, Func<TenantDbContext, Task<int>> write) => ReadAsync(web, write);

    private static Task<DeliveryStatus> StatusAsync(TenantSessionWebHost web, Guid deliveryId) =>
        ReadAsync(web, db => db.Deliveries.Where(d => d.Id == deliveryId).Select(d => d.Status).SingleAsync(Ct));

    private static async Task<TenantSessionClient> SignInAsync(TenantSessionWebHost web, UserRole role, Guid? tenantId = null)
    {
        var id = tenantId ?? web.AlphaId;
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        web.SeedUser(id, email, role);
        var client = web.Client(id == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> AssignAsync(TenantSessionClient client, string token, Guid courierId, params Guid[] orderIds) =>
        client.PostFormAsync($"{Page}/assign", [new("__RequestVerificationToken", token), new("courierId", $"{courierId}"), .. orderIds.Select(id => new KeyValuePair<string, string>("orderIds", $"{id}"))]);

    /// <summary>One form that fits every address of the list.</summary>
    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, string address, string? token)
    {
        var parts = address.Split(' ');
        KeyValuePair<string, string>[] form =
        [
            new("courierId", $"{Kaan}"), new("orderIds", $"{Cash}"), new("deliveryIds", $"{WithKaanDelivery}"), new("reason", nameof(UndeliveredReason.CustomerUnreachable)),
            .. token is null ? Array.Empty<KeyValuePair<string, string>>() : [new("__RequestVerificationToken", token)]
        ];
        return parts[0] == "GET" ? client.GetAsync(parts[1]) : client.PostFormAsync(parts[1], form);
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await BodyAsync(response)).RootElement.Clone();
}
