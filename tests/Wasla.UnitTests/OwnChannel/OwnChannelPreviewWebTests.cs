using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// The page beside the setup (WAS-410), over HTTP: the restaurant's real order page with what is typed in the open form. It is
/// the restaurant's alone, and nothing that is sent to it is stored.
/// </summary>
public sealed class OwnChannelPreviewWebTests : IAsyncLifetime
{
    private const string Page = "/own-channel";
    private const string Preview = Page + "/preview";

    private TenantSessionWebHost _web = null!;
    private TenantSessionClient _owner = null!;
    private string _token = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released) { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000" });
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        _owner = await SignInAsync(UserRole.Owner, _web.AlphaId);
        _token = await _owner.AntiforgeryTokenAsync(Page);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _web.DisposeAsync();
    }

    /// <summary>The real page with its menu and photos, before it is published, and only for the restaurant.</summary>
    [Fact]
    public async Task ThePreview_IsTheRealPage_ForTheRestaurantAlone()
    {
        Seed();
        await using (var scope = _web.Services.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IProductPhotoService>().SaveAsync(_web.AlphaId, OwnChannelTestKit.Ayran, ProductPhotoTestKit.Photo(), Ct));
        Assert.Contains($"<iframe src=\"{Preview}\"", await BodyAsync(await _owner.GetAsync(Page)), StringComparison.Ordinal);

        var answer = await _owner.GetAsync(Preview);
        Assert.Contains("no-store", answer.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(await BodyAsync(answer));
        Assert.Contains("Karışık Pizza", page, StringComparison.Ordinal);
        Assert.Contains("data-preview", page, StringComparison.Ordinal);
        Assert.Contains($"action=\"{Preview}/order\"", page, StringComparison.Ordinal);
        Assert.Empty(Pale(page));
        // Nothing of the customers' addresses, which answer nobody yet.
        Assert.DoesNotContain("\"/order", page, StringComparison.Ordinal);
        var photo = Regex.Match(page, $"src=\"({Page}/menu/products/[^\"]+)\"").Groups[1].Value;
        Assert.Equal(HttpStatusCode.OK, (await _owner.GetAsync(photo)).StatusCode);

        // A visitor, and the restaurant next door, which has the channel as well, see none of it.
        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        foreach (var address in new[] { Preview, photo })
            Assert.Equal(HttpStatusCode.Redirect, (await visitor.GetAsync(address)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/order")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/order/photos/{OwnChannelTestKit.Ayran}")).StatusCode);
        await OwnChannelTestKit.SetRightAsync(_web, _web.BetaId, true);
        using var beta = await SignInAsync(UserRole.Owner, _web.BetaId);
        Assert.DoesNotContain("Karışık Pizza", WebUtility.HtmlDecode(await BodyAsync(await beta.GetAsync(Preview))), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await beta.GetAsync(photo)).StatusCode);
    }

    /// <summary>Nothing is filled in yet, in every language: the page shows where the first products will stand, and none can be ordered.</summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task WithNothingFilledIn_ThePlacesOfTheFirstProductsAreShown(string culture)
    {
        var answer = await _owner.GetAsync($"{Preview}?culture={culture}&ui-culture={culture}");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var page = await BodyAsync(answer);
        Assert.Equal(3, Pale(page).Count);
        Assert.DoesNotContain("data-product=", page, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"tel:\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("OwnChannel.", page, StringComparison.Ordinal);
    }

    /// <summary>A product is on the page while it is typed: pale until it is saved, in the category that is chosen, and nowhere else.</summary>
    [Fact]
    public async Task ATypedProduct_StandsInItsPlace_AndIsNotStored()
    {
        // The very first one takes the first of the three places.
        await using (var scope = _web.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ICatalogService>().AddCategoryAsync(_web.AlphaId, "Izgaralar", Ct);
        var grills = Assert.Single(await CatalogAsync()).Id;
        var page = await TypedAsync("Product", new() { ["CategoryId"] = $"{grills}", ["Name"] = "Adana", ["Price"] = "" });
        Assert.Contains("Izgaralar", page, StringComparison.Ordinal);
        Assert.Equal(["Adana", "Your second product", "Your third product"], Pale(page));
        Assert.DoesNotContain("data-product=", page, StringComparison.Ordinal);
        // With its price it can already be put into the preview's basket.
        page = await TypedAsync("Product", new() { ["CategoryId"] = $"{grills}", ["Name"] = "Adana", ["Price"] = "320" });
        Assert.Single(Regex.Matches(page, "data-product="));

        Seed();
        var menu = (await CatalogAsync()).Single(c => c.Name == "Menü").Id;
        page = await TypedAsync("Product", new()
        {
            ["CategoryId"] = $"{menu}", ["Name"] = "Künefe <b>", ["Price"] = "180", ["Description"] = "Antep fıstıklı",
            ["Groups.Index"] = "n1", ["Groups[n1].Name"] = "Porsiyon", ["Groups[n1].Min"] = "1", ["Groups[n1].Max"] = "9",
            ["Groups[n1].Options.Index"] = "n2", ["Groups[n1].Options[n2].Name"] = "Tek", ["Groups[n1].Options[n2].ExtraPrice"] = "x"
        });
        Assert.Equal(["Karışık Pizza", "Ayran", "Künefe <b>"], Names(page));
        Assert.Equal(["Künefe <b>"], Pale(page));
        Assert.Contains("₺180.00", page, StringComparison.Ordinal);
        // Its options are there as far as they are finished: no more choices than there are, and no price that cannot be read.
        var group = Assert.Single(Menu(page).Single(p => p.GetProperty("name").GetString() == "Künefe <b>").GetProperty("groups").EnumerateArray());
        Assert.Equal((1, 1, 0m), (group.GetProperty("min").GetInt32(), group.GetProperty("max").GetInt32(), group.GetProperty("options")[0].GetProperty("price").GetDecimal()));

        // An edited product keeps its place; customers see it already, so it is not pale.
        page = await TypedAsync("Product", new() { ["product"] = $"{OwnChannelTestKit.Pizza}", ["CategoryId"] = $"{menu}", ["Name"] = "Pizza", ["Price"] = "210", ["photo"] = "true" });
        Assert.Equal(["Pizza", "Ayran"], Names(page));
        Assert.Empty(Pale(page));
        Assert.Contains($"data-target=\"{OwnChannelTestKit.Pizza}\"", page, StringComparison.Ordinal);
        Assert.Contains("about:blank#draft-small", page, StringComparison.Ordinal);

        // One that was taken off the menu stays off it when it is saved.
        _web.Tenants.Seed(_web.AlphaId, db => db.CatalogProducts.Single(p => p.Id == OwnChannelTestKit.Ayran).IsHidden = true);
        page = await TypedAsync("Product", new() { ["product"] = $"{OwnChannelTestKit.Ayran}", ["CategoryId"] = $"{menu}", ["Name"] = "Yayık Ayranı", ["Price"] = "40" });
        Assert.Equal(["Karışık Pizza", "Yayık Ayranı"], Names(page));
        Assert.Equal(["Yayık Ayranı"], Pale(page));

        Assert.Equal(["Karışık Pizza", "Ayran"], (await CatalogAsync()).SelectMany(c => c.Products).Select(p => p.Name));
    }

    /// <summary>A category's name and a step's settings are on the page while they are typed.</summary>
    [Fact]
    public async Task ATypedNameOrSetting_IsShown_AndNotStored()
    {
        Assert.Contains("Çorbalar", await TypedAsync("Category", new() { ["name"] = "Çorbalar" }), StringComparison.Ordinal);
        Seed();
        var menu = Assert.Single(await CatalogAsync()).Id;
        Assert.Contains("<bdi>Pizzalar</bdi>", await TypedAsync("Category", new() { ["category"] = $"{menu}", ["name"] = " Pizzalar " }), StringComparison.Ordinal);
        Assert.Contains("<bdi>Menü</bdi>", await TypedAsync("Category", new() { ["category"] = $"{menu}", ["name"] = " " }), StringComparison.Ordinal);

        var page = await TypedAsync("Phone", new() { ["ContactPhone"] = "0216 111 11 11" });
        Assert.Contains("href=\"tel:02161111111\"", page, StringComparison.Ordinal);
        page = await TypedAsync("Delivery", new() { ["OffersPickup"] = "true", ["PickupAddress"] = "Yeni Cadde 9", ["AcceptsCard"] = "true" });
        Assert.Contains("Yeni Cadde 9", page, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"delivery\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"cash\"", page, StringComparison.Ordinal);
        page = await TypedAsync("Hours", new() { ["SameEveryDay"] = "true", ["Opens"] = "18:00", ["Closes"] = "18:00" });
        Assert.Contains("Open 24 hours today", page, StringComparison.Ordinal);
        // A time that is half typed is no error.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("Hours", new() { ["SameEveryDay"] = "true", ["Opens"] = "1", ["Closes"] = "" })).StatusCode);

        await using (var scope = _web.Services.CreateAsyncScope())
            Assert.Equal("0212 000 00 00", (await scope.ServiceProvider.GetRequiredService<IOwnChannelSettingsService>().GetAsync(_web.AlphaId, Ct)).Settings.ContactPhone);
        Assert.Equal("Menü", Assert.Single(await CatalogAsync()).Name);
        foreach (var unknown in new[] { "Import", "nothing", "7" })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(unknown, [])).StatusCode);
    }

    /// <summary>The preview goes to the end: what was put in the basket comes back as the status page, and no order exists.</summary>
    [Fact]
    public async Task AnOrderFromThePreview_ShowsItsStatus_AndIsNotStored()
    {
        Seed();
        var order = new
        {
            mode = "delivery", payment = "cash", cashGiven = "500", deliveryFee = 25m,
            lines = new[] { new { name = "Karışık <b>Pizza</b>", quantity = 2, total = 460m, options = new[] { "Büyük" } } }
        };

        var answer = await OrderAsync(_owner, order, _token);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var page = WebUtility.HtmlDecode(await BodyAsync(answer));
        Assert.Contains("This is a preview, no order was sent.", page, StringComparison.Ordinal);
        Assert.Contains("₺485.00", page, StringComparison.Ordinal);
        Assert.Contains("Büyük", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<html", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>Pizza", await BodyAsync(await OrderAsync(_owner, order, _token)), StringComparison.Ordinal);
        _web.Tenants.Seed(_web.AlphaId, db => Assert.False(db.Orders.Any()));

        Assert.Equal(HttpStatusCode.BadRequest, (await OrderAsync(_owner, order, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await OrderAsync(_owner, new { mode = "pickup", lines = Enumerable.Repeat(new { name = "A", quantity = 1, total = 1m }, 51) }, _token)).StatusCode);
    }

    /// <summary>A page the restaurant stopped is shown closed, as its customers see it, and a form that is open is still laid over the menu.</summary>
    [Fact]
    public async Task AStoppedPage_IsShownClosed()
    {
        Seed();
        await using (var central = _web.Central.CreateContext())
        {
            central.OwnChannelRequests.Add(OwnChannelTestKit.Request(_web.AlphaId, OwnChannelRequestStatus.Approved));
            await central.SaveChangesAsync(Ct);
        }

        var page = await BodyAsync(await _owner.GetAsync(Preview));
        Assert.Contains("href=\"tel:02120000000\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-storefront", page, StringComparison.Ordinal);
        Assert.Equal(["Karışık Pizza", "Ayran"], Names(await TypedAsync("Phone", new() { ["ContactPhone"] = "0216 111 11 11" })));
    }

    private void Seed() => _web.Tenants.Seed(_web.AlphaId, db =>
    {
        db.OwnChannelSettings.Add(OwnChannelTestKit.Settings(published: false));
        db.CatalogCategories.Add(OwnChannelTestKit.Menu());
    });

    private async Task<HttpResponseMessage> SendAsync(string draft, Dictionary<string, string> typed) =>
        await _owner.PostFormAsync(Preview, [new("__RequestVerificationToken", _token), new("for", draft), .. typed]);

    private async Task<string> TypedAsync(string draft, Dictionary<string, string> typed)
    {
        var answer = await SendAsync(draft, typed);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return WebUtility.HtmlDecode(await BodyAsync(answer));
    }

    private static Task<HttpResponseMessage> OrderAsync(TenantSessionClient client, object order, string? token) =>
        client.SendAsync(HttpMethod.Post, $"{Preview}/order", JsonContent.Create(order), token is null ? null : [new("RequestVerificationToken", token)]);

    /// <summary>The names of the products on the page, and of those that customers do not see yet.</summary>
    private static List<string> Names(string page) => Rows(page).Select(r => r.Name).ToList();
    private static List<string> Pale(string page) => Rows(page).Where(r => r.IsPale).Select(r => r.Name).ToList();

    private static IEnumerable<(string Name, bool IsPale)> Rows(string page) =>
        Regex.Matches(page, "<li class=\"sf-product([^\"]*)\">.*?<h3[^>]*><bdi>(.*?)</bdi></h3>", RegexOptions.Singleline)
            .Select(m => (WebUtility.HtmlDecode(m.Groups[2].Value), m.Groups[1].Value.Contains("sf-product--pale", StringComparison.Ordinal)));

    /// <summary>What the page's own script gets.</summary>
    private static List<JsonElement> Menu(string page) =>
        JsonDocument.Parse(Regex.Match(page, "id=\"storefrontMenu\">(.*?)</script>").Groups[1].Value).RootElement.GetProperty("products").EnumerateArray().ToList();

    private async Task<IReadOnlyList<CatalogCategoryView>> CatalogAsync()
    {
        await using var scope = _web.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(_web.AlphaId, Ct);
    }

    private async Task<TenantSessionClient> SignInAsync(UserRole role, Guid tenantId)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        _web.SeedUser(tenantId, email, role);
        var client = _web.Client(tenantId == _web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
