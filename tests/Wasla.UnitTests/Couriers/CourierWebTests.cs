using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Couriers;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-381 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>): who reaches the courier
/// addresses, that a business without the package gets a 404 from every one of them and sees no link, and what the page
/// receives.
/// </summary>
public sealed class CourierWebTests
{
    private const string Page = "/deliveries/couriers";
    private const string AccessDenied = "/auth/access-denied";
    private static readonly Guid CourierId = Guid.Parse("38100000-0000-4000-8000-000000000381");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every courier address, as "METHOD path". <see cref="TheList_NamesEveryAddress"/> keeps it complete.</summary>
    private static readonly string[] Addresses =
    [
        $"GET {Page}",
        $"GET {Page}/list",
        $"POST {Page}",
        $"POST {Page}/{CourierId}/code",
        $"GET {Page}/{CourierId}/code/{CourierId}",
        $"POST {Page}/{CourierId}/disconnect",
        $"POST {Page}/{CourierId}/remove"
    ];

    [Fact]
    public void TheList_NamesEveryAddress_AndEveryWriteAsksForTheToken()
    {
        var controllers = typeof(CouriersController).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<CourierModuleRequiredAttribute>() is not null
                        || (typeof(Controller).IsAssignableFrom(t) && t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p =>
                            p.ParameterType == typeof(ICourierManagementService) || p.ParameterType == typeof(ICourierPhoneAccess) || p.ParameterType == typeof(IDeliveryService))));
        // The assignment page has its own list (DeliveryWebTests).
        Assert.Equal([typeof(CouriersController), typeof(DeliveriesController)], controllers.OrderBy(t => t.Name));

        var policy = Assert.Single(typeof(CouriersController).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal((AuthSchemes.Tenant, TenantPolicies.TenantOwner), (policy.AuthenticationSchemes, policy.Policy));

        var actions = typeof(CouriersController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<HttpMethodAttribute>() is not null).ToList();
        Assert.Equal(Addresses.Length, actions.Count);
        Assert.All(actions.Where(m => m.GetCustomAttribute<HttpPostAttribute>() is not null),
            m => Assert.NotNull(m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()));
    }

    /// <summary>The Owner is served; every other role, a visitor and another business's Owner reach nothing.</summary>
    [Fact]
    public async Task OnlyTheOwner_OfTheBusiness_ReachesTheCouriers()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        foreach (var role in new[] { UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
        {
            using var client = await SignInAsync(web, role);
            var token = await client.AntiforgeryTokenAsync(AccessDenied);
            foreach (var address in Addresses)
                AssertRedirect(AccessDenied, await SendAsync(client, address, token));
            Assert.DoesNotContain(Page, await BodyAsync(await client.GetAsync("/settings/account")), StringComparison.Ordinal);
        }

        using var visitor = web.Client(TenantSessionWebHost.AlphaHost);
        AssertRedirect("/auth/login", await visitor.GetAsync(Page));

        using var owner = await SignInAsync(web, UserRole.Owner);
        using var elsewhere = owner.ReplayTo(web.BaseAddress, TenantSessionWebHost.BetaHost);
        AssertRedirect("/auth/login", await elsewhere.GetAsync(Page));

        // Beta has the package as well. Its Owner knows the id and still gets nothing.
        SetPackage(web, web.BetaId, CourierPackage.Basic);
        using var beta = await SignInAsync(web, UserRole.Owner, web.BetaId);
        var betaToken = await beta.AntiforgeryTokenAsync(AccessDenied);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(beta, $"POST {Page}/{CourierId}/remove", betaToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(beta, $"POST {Page}/{CourierId}/code", betaToken)).StatusCode);
        Assert.Null(ReadCourier(web).RemovedAt);
    }

    /// <summary>
    /// Closed is 404 at every address, with no body of the module, and no page names it. A change of the package counts from
    /// the next request, while tenant resolution still has the tenant in its cache.
    /// </summary>
    [Fact]
    public async Task AClosedBusiness_GetsNotFoundEverywhere_FromTheNextRequest()
    {
        await using var web = await StartAsync(CourierPackage.Closed);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        async Task AssertClosedAsync()
        {
            foreach (var address in Addresses)
            {
                var answer = await SendAsync(owner, address, token);
                Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
                Assert.DoesNotContain("ourier", await BodyAsync(answer), StringComparison.Ordinal);
            }

            foreach (var page in new[] { "/dashboard", "/orders", "/settings/account" })
            {
                var body = await BodyAsync(await owner.GetAsync(page));
                Assert.DoesNotContain("/deliveries", body, StringComparison.Ordinal);
                Assert.DoesNotContain("ouriers", body, StringComparison.Ordinal);
            }
        }

        await AssertClosedAsync();
        Assert.Null(ReadCourier(web).RemovedAt);

        SetPackage(web, web.AlphaId, CourierPackage.WithLocation);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(Page)).StatusCode);
        Assert.Contains("href=\"/deliveries\"", await BodyAsync(await owner.GetAsync("/settings/account")), StringComparison.Ordinal);

        SetPackage(web, web.AlphaId, CourierPackage.Closed);
        await AssertClosedAsync();
    }

    /// <summary>The menu asks CentralDb. When that fails, the Owner loses the link, not the page.</summary>
    [Fact]
    public async Task WhenThePackageCannotBeRead_ThePagesStillOpen()
    {
        await using var web = await TenantSessionWebHost.StartAsync(configureServices: services =>
            services.AddScoped<ICourierModuleGate>(_ => new UnreadableGate()));
        using var owner = await SignInAsync(web, UserRole.Owner);

        var page = await owner.GetAsync("/settings/account");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain("/deliveries", await BodyAsync(page), StringComparison.Ordinal);
        Assert.Contains(web.Logs.Entries, e => e.Contains("The courier package could not be read", StringComparison.Ordinal));
    }

    private sealed class UnreadableGate : ICourierModuleGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => throw new TimeoutException("CentralDb does not answer.");
    }

    [Fact]
    public async Task AWriteWithoutTheToken_IsRefused()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        using var owner = await SignInAsync(web, UserRole.Owner);
        foreach (var address in Addresses.Where(a => a.StartsWith("POST", StringComparison.Ordinal)))
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(owner, address, token: null)).StatusCode);
        Assert.Null(ReadCourier(web).RemovedAt);
    }

    /// <summary>Add, connect with the typed code, disconnect and remove, as the page does it. The code is in one answer only.</summary>
    [Fact]
    public async Task TheOwner_Adds_Connects_AndRemovesACourier()
    {
        await using var web = await StartAsync(CourierPackage.Basic);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        var refused = await owner.PostFormAsync(Page, [new("__RequestVerificationToken", token), new("Name", "Okan"), new("PhoneNumber", "123")]);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("phoneNumber", (await JsonAsync(refused)).GetProperty("field").GetString());

        var added = await owner.PostFormAsync(Page, [new("__RequestVerificationToken", token), new("Name", "Okan <b>Örnek</b>"), new("PhoneNumber", "0532 123 45 67")]);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Contains("no-store", added.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        var code = await JsonAsync(added);
        var digits = code.GetProperty("digits").GetString()!;
        Assert.StartsWith("data:image/svg+xml;base64,", code.GetProperty("qrImage").GetString(), StringComparison.Ordinal);
        var courier = $"{Page}/{code.GetProperty("courierId").GetGuid()}";
        var state = $"{courier}/code/{code.GetProperty("codeId").GetGuid()}";
        Assert.Equal("Waiting", (await JsonAsync(await owner.GetAsync(state))).GetProperty("state").GetString());

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("Okan &lt;b&gt;", page, StringComparison.Ordinal);
        Assert.Contains("0532 123 45 67", page, StringComparison.Ordinal);
        Assert.DoesNotContain(digits, page, StringComparison.Ordinal);

        var phones = (ICourierPhoneAccess)web.Services.CreateScope().ServiceProvider.GetService(typeof(ICourierPhoneAccess))!;
        var connection = await phones.ConnectAsync(digits, "203.0.113.9", Ct);
        Assert.Equal(CourierConnectOutcome.Connected, connection.Outcome);
        Assert.Equal("Used", (await JsonAsync(await owner.GetAsync(state))).GetProperty("state").GetString());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, $"POST {courier}/disconnect", token)).StatusCode);
        Assert.Null(await phones.FindCourierAsync(connection.Token, Ct));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, $"POST {courier}/remove", token)).StatusCode);
        Assert.DoesNotContain("0532 123 45 67", await BodyAsync(await owner.GetAsync($"{Page}/list")), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(owner, $"POST {courier}/remove", token)).StatusCode);

        Assert.DoesNotContain(web.Logs.Entries, e => e.Contains(digits, StringComparison.Ordinal) || e.Contains(connection.Token!, StringComparison.Ordinal));
    }

    /// <summary>The picture is square, dark on white, and has the quiet zone a camera needs.</summary>
    [Fact]
    public void TheQrCode_HasItsQuietZone()
    {
        var svg = System.Xml.Linq.XElement.Parse(CourierQrCode.ToSvg("WASLA-KURYE:" + new string('a', 43)));
        var size = int.Parse(svg.Attribute("viewBox")!.Value.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture);
        var dark = svg.Elements().Last().Attribute("d")!.Value;
        var starts = System.Text.RegularExpressions.Regex.Matches(dark, @"M(\d+) (\d+)h(\d+)")
            .Select(m => m.Groups.Values.Skip(1).Select(g => int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToList();
        Assert.Equal(4, starts.Min(s => s[0]));
        Assert.Equal(4, starts.Min(s => s[1]));
        Assert.Equal(size - 4, starts.Max(s => s[0] + s[2]));
    }

    private static async Task<TenantSessionWebHost> StartAsync(CourierPackage package)
    {
        var web = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
        });
        SetPackage(web, web.AlphaId, package);
        web.Tenants.Seed(web.AlphaId, db => db.Couriers.Add(new Courier { Id = CourierId, Name = "Emre Örnek" }));
        return web;
    }

    private static void SetPackage(TenantSessionWebHost web, Guid tenantId, CourierPackage package)
    {
        using var db = web.Central.CreateContext();
        db.Tenants.Single(t => t.Id == tenantId).CourierPackage = package;
        db.SaveChanges();
    }

    private static Courier ReadCourier(TenantSessionWebHost web)
    {
        using var db = web.Tenants.CreateAsync(web.AlphaId, Ct).GetAwaiter().GetResult();
        return db.Couriers.AsNoTracking().Single(c => c.Id == CourierId);
    }

    private static async Task<TenantSessionClient> SignInAsync(TenantSessionWebHost web, UserRole role, Guid? tenantId = null)
    {
        var id = tenantId ?? web.AlphaId;
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        web.SeedUser(id, email, role);
        var client = web.Client(id == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, string address, string? token)
    {
        var parts = address.Split(' ');
        KeyValuePair<string, string>[] form = [new("Name", "Yeni Örnek"), .. token is null ? Array.Empty<KeyValuePair<string, string>>() : [new("__RequestVerificationToken", token)]];
        return parts[0] == "GET" ? client.GetAsync(parts[1]) : client.PostFormAsync(parts[1], form);
    }

    private static void AssertRedirect(string path, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(path, location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString, StringComparison.Ordinal);
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await BodyAsync(response)).RootElement.Clone();
}
