using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-295, second slice, over HTTP through the real tenant pipeline (<see cref="TenantSessionWebHost"/>: tenant resolution,
/// the cookie, the policies, antiforgery, the gate filter, the real controller, view, price command service and menu query
/// over SQLite), with <see cref="QueuedPriceShop"/> as the platform's menu and price clients and the Mock branch client. The
/// roles, the gate, antiforgery and another tenant's session of both price endpoints run in the WAS-268 matrix
/// (<see cref="PlatformManagementWebAccessTests"/>). No provider is called. The page's language is English.
/// </summary>
public sealed class PlatformPriceWebTests
{
    private const string AccessDenied = "/auth/access-denied";
    private const string Product = "16990";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheDetails_OfferEditPrice_AndTheDialogNamesTheBranch_WithoutAnyProviderIdOrBranchCall()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        var html = await PageAsync(owner, fixture.MenuPath);
        await PageAsync(owner, fixture.MenuPath + "?refresh=true");

        // Opening the menu (and its dialog, which the page renders) makes no branch call: Wasla stores no branch name, so the
        // dialog says the connected branch.
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Contains("data-detail-price-edit", html);
        Assert.Contains("id=\"platformMenuPriceDialog\"", html);
        Assert.Contains("<bdi data-price-dialog-branch>Trendyol Go by Uber Eats · Connected branch</bdi>", html);
        Assert.Contains($"\"priceUrl\":\"{fixture.PricePath}\"", html);
        // The field takes the price as the page's language writes it.
        Assert.Contains("data-price-input=\"260.00\"", RowHtml(html, Product));
        Assert.Contains("Example: 154.90.", html);
        // No store or supplier id of the connection is on the page.
        Assert.DoesNotContain("STORE-1", html);
        Assert.DoesNotContain("SUPPLIER-1", html);
        Assert.Equal(0, fixture.Shop.Writes);
    }

    [Fact]
    public async Task AnAcceptedPrice_AwaitsVerification_AndThePriceStaysTheLastOneRead()
    {
        await using var fixture = await Fixture.StartAsync();
        using var manager = await fixture.SignInAsync(UserRole.Manager);
        var token = await manager.AntiforgeryTokenAsync(AccessDenied);

        var response = await manager.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", Key()));
        var answer = await Json(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(answer.GetProperty("refused").GetBoolean());
        Assert.Equal("info", answer.GetProperty("tone").GetString());
        Assert.Equal(
            "The price request was passed to the platform. Waiting for the platform to verify it; the price on screen is the last one read from the platform.",
            answer.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("price").ValueKind);
        Assert.Equal("AwaitingVerification", Assert.Single(answer.GetProperty("badges").EnumerateArray()).GetProperty("kind").GetString());
        Assert.StartsWith("Price requested: ₺261.00 (", answer.GetProperty("request").GetString());
        Assert.True(answer.GetProperty("inProgress").GetBoolean());
        Assert.False(string.IsNullOrEmpty(answer.GetProperty("nextKey").GetString()));
        Assert.Equal(["261.00"], fixture.Shop.Calls.Where(c => c.Kind == "price-write").Select(c => c.Status));
        // Sending a price still confirms the branch at the provider, once, before the write.
        Assert.Equal(1, fixture.Store.Reads);

        // Opened again: the price is still the platform's last read, with the request awaiting verification beside it.
        var row = RowHtml(await PageAsync(manager, fixture.MenuPath + "?refresh=true"), Product);
        Assert.Contains("data-price-text=\"₺260.00\"", row);
        Assert.Contains("data-price-badges=\"AwaitingVerification\"", row);
        Assert.Contains("data-price-in-progress=\"true\"", row);
        Assert.Contains("Price requested: ₺261.00 (", row);
        Assert.Equal(1, fixture.Store.Reads);

        // The screen's check reads Wasla's database only, and gives no price until the platform verified one.
        var check = await Json(await manager.GetAsync(fixture.CheckPath(Product)));
        Assert.True(check.GetProperty("inProgress").GetBoolean());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("price").ValueKind);
        Assert.Equal(1, fixture.Shop.Writes);
    }

    [Fact]
    public async Task OnceTheWorkerVerifiedIt_TheCheckGivesTheVerifiedPrice_AndStopsFollowing()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", Key()));

        fixture.VerifyAsTheWorker(261m);
        var check = await Json(await owner.GetAsync(fixture.CheckPath(Product)));

        Assert.False(check.GetProperty("inProgress").GetBoolean());
        Assert.Equal("success", check.GetProperty("tone").GetString());
        Assert.Equal("The platform verified the new price.", check.GetProperty("message").GetString());
        Assert.Equal("₺261.00", check.GetProperty("price").GetString());
        Assert.Equal("261.00", check.GetProperty("priceInput").GetString());
        Assert.EndsWith("Z", check.GetProperty("priceReadAt").GetString());
        Assert.Equal(0, check.GetProperty("badges").GetArrayLength());
    }

    [Fact]
    public async Task ADoubleSubmit_WithTheSameKey_SendsOneWrite_AndGetsTheSameRequest()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        var key = Key();

        var first = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", key)));
        var second = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", key)));

        Assert.Equal(1, fixture.Shop.Writes);
        Assert.Equal(1, fixture.Commands());
        Assert.Equal(first.GetProperty("message").GetString(), second.GetProperty("message").GetString());
        Assert.True(second.GetProperty("inProgress").GetBoolean());
    }

    [Theory]
    [InlineData("261,50")]
    [InlineData("1,261.50")]
    [InlineData("0")]
    [InlineData("261.505")]
    [InlineData("1000000")]
    [InlineData("")]
    [InlineData("abc")]
    public async Task APriceThatCannotBeAsked_IsAFieldError_AndSendsNothing(string price)
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var response = await owner.PostFormAsync(fixture.PricePath, Form(token, Product, price, Key()));
        var answer = await Json(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "Enter a valid price: above 0, at most ₺999,999.99, with at most two decimals. Example: 154.90.",
            answer.GetProperty("fieldError").GetString());
        Assert.True(answer.GetProperty("refused").GetBoolean());
        Assert.Empty(fixture.Shop.Calls);
        Assert.Equal(0, fixture.Commands());
    }

    [Fact]
    public async Task ThePriceTheLatestReadShows_SendsNothing_AndSaysSo()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var answer = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "260", Key())));

        Assert.False(answer.GetProperty("refused").GetBoolean());
        Assert.Equal("The platform already shows this price; no price was sent.", answer.GetProperty("message").GetString());
        Assert.Equal("₺260.00", answer.GetProperty("price").GetString());
        Assert.Equal(0, fixture.Shop.Writes);
    }

    [Fact]
    public async Task AnotherPrice_WhileTheFirstAwaitsVerification_IsRefused_WithItsReason()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", Key()));

        var answer = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "262.00", Key())));

        Assert.True(answer.GetProperty("refused").GetBoolean());
        Assert.Equal("warning", answer.GetProperty("tone").GetString());
        Assert.Equal(
            "Another price request for this product is still being verified. The new price was not sent; try again once it is verified.",
            answer.GetProperty("message").GetString());
        Assert.Equal(1, fixture.Shop.Writes);
    }

    [Fact]
    public async Task APreviousRequestStillInProgressAfterItsWindow_IsRefused_AndNothingIsSent()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", Key()));
        fixture.EndTheWindow();
        fixture.Shop.ReportsInProgress = int.MaxValue;

        var answer = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "262.00", Key())));

        Assert.True(answer.GetProperty("refused").GetBoolean());
        Assert.Equal(
            "The previous price request has not finished on the platform yet, or its result cannot be read now. No second price was sent; try again a little later.",
            answer.GetProperty("message").GetString());
        Assert.Equal(1, fixture.Shop.Writes);

        // The page shows the earlier request's uncertain result beside the price, still the last one read.
        var row = RowHtml(await PageAsync(owner, fixture.MenuPath), Product);
        Assert.Contains("data-price-badges=\"ResultUncertain\"", row);
        Assert.Contains("data-price-text=\"₺260.00\"", row);
    }

    [Fact]
    public async Task APreviousRequestWithoutARequestId_NeedsReview_AndNoPriceIsSent()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        fixture.Shop.OnSubmit = () => new PlatformPriceSubmission(TimedOut, null);
        var first = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "261.00", Key())));
        fixture.Shop.OnSubmit = null;

        var second = await Json(await owner.PostFormAsync(fixture.PricePath, Form(token, Product, "262.00", Key())));

        Assert.Equal("The result of the price request could not be verified. Check the product's price in the seller panel.", first.GetProperty("message").GetString());
        Assert.Equal("ResultUncertain", Assert.Single(first.GetProperty("badges").EnumerateArray()).GetProperty("kind").GetString());
        Assert.True(second.GetProperty("refused").GetBoolean());
        Assert.Equal("danger", second.GetProperty("tone").GetString());
        Assert.Equal(
            "The result of the previous price request cannot be obtained from the platform. Wasla does not send a new price for this product; check its price in the seller panel.",
            second.GetProperty("message").GetString());
        Assert.Equal(1, fixture.Shop.Writes);
    }

    [Fact]
    public async Task AnotherTenantsConnection_IsNotFound_AndNothingIsSent()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var response = await owner.PostFormAsync(fixture.BetaPricePath, Form(token, Product, "261.00", Key()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(fixture.Shop.Calls);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{fixture.BetaPricePath}?productId={Product}")).StatusCode);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static string Key() => Guid.NewGuid().ToString("N");

    private static KeyValuePair<string, string>[] Form(string token, string productId, string price, string key) =>
    [
        new("__RequestVerificationToken", token),
        new("productId", productId),
        new("price", price),
        new("idempotencyKey", key)
    ];

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    /// <summary>The page's HTML with its character references decoded (Razor writes "·" and "₺" as references).</summary>
    private static async Task<string> PageAsync(TenantSessionClient client, string path) =>
        WebUtility.HtmlDecode(await (await client.GetAsync(path)).Content.ReadAsStringAsync(Ct));

    private static string RowHtml(string html, string productId)
    {
        // To the row's message, its last element: the badges inside the row are list items too.
        var row = Regex.Match(html, $"<li[^>]*data-product-id=\"{Regex.Escape(productId)}\"[^>]*>.*?data-product-message[^>]*>.*?</p>\\s*</li>", RegexOptions.Singleline);
        Assert.True(row.Success, $"No row for product {productId}.");
        return row.Value;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TenantSessionStorage _storage;
        private readonly TenantSessionWebHost _web;

        private Fixture(TenantSessionStorage storage, TenantSessionWebHost web, QueuedPriceShop shop, ScriptedStoreClient store, Guid connectionId, Guid betaConnectionId)
        {
            _storage = storage;
            _web = web;
            Shop = shop;
            Store = store;
            ConnectionId = connectionId;
            BetaConnectionId = betaConnectionId;
        }

        public QueuedPriceShop Shop { get; }

        /// <summary>The branch client: it counts every branch read that would reach the provider.</summary>
        public ScriptedStoreClient Store { get; }

        public Guid ConnectionId { get; }

        public Guid BetaConnectionId { get; }

        public string MenuPath => $"/platform-management/connections/{ConnectionId:D}/menu";

        public string PricePath => MenuPath + "/product-price";

        public string BetaPricePath => $"/platform-management/connections/{BetaConnectionId:D}/menu/product-price";

        public string CheckPath(string productId) => $"{PricePath}?productId={Uri.EscapeDataString(productId)}";

        public static async Task<Fixture> StartAsync()
        {
            var storage = new TenantSessionStorage();
            var shop = new QueuedPriceShop();
            var store = new ScriptedStoreClient();
            shop.Add("STORE-1", Product, 260m);
            shop.Add("STORE-1", "16991", 99.9m);
            shop.Add("STORE-B", Product, 260m);

            var web = await TenantSessionWebHost.StartAsync(
                sharedDataProtectionKeys: storage.Keys,
                configuration: new Dictionary<string, string?>
                {
                    ["Wasla:PlatformManagement:Enabled"] = "true",
                    ["Wasla:PlatformManagement:TenantIds:0"] = storage.AlphaId.ToString(),
                    ["Wasla:PlatformManagement:TenantIds:1"] = storage.BetaId.ToString(),
                    ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
                },
                configureServices: services =>
                {
                    services.RemoveAll<IPlatformMenuClient>();
                    services.RemoveAll<IPlatformProductPriceClient>();
                    services.RemoveAll<IPlatformStoreClient>();
                    services.AddSingleton<IPlatformStoreClient>(store);
                    services.AddSingleton<IPlatformMenuClient>(shop);
                    services.AddSingleton<IPlatformProductPriceClient>(shop);
                },
                storage: storage);

            var alpha = Connection(storeId: "STORE-1");
            var beta = Connection(storeId: "STORE-B");
            web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(alpha));
            web.Tenants.Seed(web.BetaId, db => db.PlatformConnections.Add(beta));
            return new Fixture(storage, web, shop, store, alpha.Id, beta.Id);
        }

        /// <summary>What the Worker records when the report shows the item applied and a menu read shows the price.</summary>
        public void VerifyAsTheWorker(decimal price)
        {
            var now = DateTime.UtcNow;
            _web.Tenants.Seed(_web.AlphaId, db =>
            {
                var command = db.PlatformCommands.Single(c => c.TargetKind == PlatformTargetKind.ProductPrice);
                command.Status = PlatformCommandStatus.Verified;
                command.Outcome = PlatformCommandOutcomes.Verified;
                command.ReadBackPrice = price;
                command.ReadBackAt = now;
                command.VerificationAttempts = 1;
                command.NextReadAt = null;
                command.UpdatedAt = now;
                var row = db.PlatformTargetStates.Single(s => s.TargetKind == PlatformTargetKind.ProductPrice);
                row.ObservedPrice = price;
                row.ObservedAt = now;
                row.Reconciliation = PlatformTargetReconciliation.InSync;
                row.UpdatedAt = now;
            });
        }

        /// <summary>The window ended with the request still unconfirmed: the command stays Unknown with no read due.</summary>
        public void EndTheWindow() =>
            _web.Tenants.Seed(_web.AlphaId, db =>
            {
                var command = db.PlatformCommands.Single(c => c.TargetKind == PlatformTargetKind.ProductPrice);
                command.VerificationAttempts = 4;
                command.NextReadAt = null;
            });

        public int Commands()
        {
            using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_web.Tenants.ConnectionStringFor(_web.AlphaId)).Options);
            return db.PlatformCommands.Count(c => c.TargetKind == PlatformTargetKind.ProductPrice);
        }

        public async Task<TenantSessionClient> SignInAsync(UserRole role)
        {
            var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
            _web.SeedUser(_web.AlphaId, email, role);
            var client = _web.Client(TenantSessionWebHost.AlphaHost);
            await client.LoginAsync(email);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await _web.DisposeAsync();
            _storage.Dispose();
        }
    }
}
