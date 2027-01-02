using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Branding;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-427 over HTTP, through the real tenant pipeline: the photo in the product form, and who gets to see it on the
/// restaurant's order page. Which roles reach the form is <see cref="OwnChannelPanelWebTests"/>.
/// </summary>
public sealed class ProductPhotoWebTests : IAsyncLifetime
{
    private static readonly Guid Ayran = OwnChannelTestKit.Ayran;
    private const string Step = "/own-channel?step=menu";
    private static readonly string Form = $"/own-channel/menu/products/{Ayran}";
    private static readonly string FormPage = $"{Step}&product={Ayran}";
    private static readonly string Public = $"/order/photos/{Ayran}";

    private TenantSessionWebHost _web = null!;
    private TenantSessionClient _owner = null!;
    private TenantSessionClient _customer = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync(configuration: OwnChannelTestKit.Released);
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        _owner = await SignInAsync(_web.AlphaId);
        _customer = _web.Client(TenantSessionWebHost.AlphaHost);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        _customer.Dispose();
        await _web.DisposeAsync();
    }

    [Fact]
    public async Task APhoto_IsUploaded_Replaced_AndRemoved_WithTheProductForm()
    {
        Assert.DoesNotContain("/order/photos/", await PageAsync(_customer, "/order"), StringComparison.Ordinal);
        Assert.Contains("\"stored\":null", FieldData(await PageAsync(_owner, FormPage)), StringComparison.Ordinal);

        var first = ProductPhotoTestKit.Photo();
        Assert.Equal($"{Step}&saved={Ayran}", await SavedAsync(ProductPhotoTestKit.Fields(first)));

        // The menu row, and the data the product window is drawn from.
        var menu = await PageAsync(_customer, "/order");
        var small = Assert.Single(Regex.Matches(menu, "<img class=\"sf-product__photo\" src=\"([^\"]+)\"[^>]*width=\"512\" height=\"512\" loading=\"lazy\"")).Groups[1].Value;
        Assert.Matches($"^{Public}\\?v=[0-9a-f]{{32}}$", small);
        Assert.Contains($"{Public}?large=true&v=", menu, StringComparison.Ordinal);
        // What the customer gets is the picture without the place, and the whole photo only the panel gives.
        var without = ProductPhotoTestKit.Photo(withPlace: false);
        Assert.Equal(without.Small, await PhotoAsync(_customer, small));
        Assert.Equal(without.Large, await PhotoAsync(_customer, small.Replace("?", "?large=true&", StringComparison.Ordinal)));
        Assert.Equal(without.Small, await PhotoAsync(_customer, $"{Public}?whole=true"));
        Assert.Equal(without.Source, await PhotoAsync(_owner, $"{Form}/photo?picture=Source"));
        Assert.Equal(without.Small, await PhotoAsync(_owner, $"{Form}/photo"));
        // The form knows where the square was, for another look at it.
        Assert.Contains("\"crop\":{\"x\":4674,\"y\":5000,\"zoom\":120}", FieldData(await PageAsync(_owner, FormPage)), StringComparison.Ordinal);

        // An edit without a photo leaves it; another photo takes its place under a new address.
        await SavedAsync([]);
        Assert.Contains(small, await PageAsync(_customer, "/order"), StringComparison.Ordinal);
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo(mark: 2)));
        menu = await PageAsync(_customer, "/order");
        Assert.DoesNotContain(small, menu, StringComparison.Ordinal);
        Assert.Contains($"{Public}?v=", menu, StringComparison.Ordinal);
        Assert.Equal(ProductPhotoTestKit.Photo(mark: 2, withPlace: false).Small, await PhotoAsync(_customer, small));

        await SavedAsync([new("Photo.Remove", "true")]);
        Assert.DoesNotContain("/order/photos/", await PageAsync(_customer, "/order"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _customer.GetAsync(Public)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"{Form}/photo")).StatusCode);
    }

    [Fact]
    public async Task ANewProduct_IsStoredWithItsPhoto_AndARemovedOneTakesItAlong()
    {
        var category = (await AyranAsync()).CategoryId;
        var answer = await PostAsync("/own-channel/menu/products/new",
            [new("Version", "0"), new("CategoryId", $"{category}"), new("Name", "Humus"), new("Price", "85"), .. ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo())]);

        var id = Guid.Parse(answer.Headers.Location!.OriginalString.Split("&saved=")[1]);
        Assert.Equal(HttpStatusCode.OK, (await _customer.GetAsync($"/order/photos/{id}")).StatusCode);

        await PostAsync($"/own-channel/menu/products/{id}/remove", []);
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        Assert.False(await db.CatalogProductPhotos.AnyAsync(Ct));
    }

    /// <summary>
    /// The product is stored before its photo. When the photo then fails, the owner hears both and lands on the stored product's
    /// form, so that pressing Save again does not store a new product twice.
    /// </summary>
    [Theory]
    [InlineData(ProductPhotoProblem.NotStored, true)]
    [InlineData(ProductPhotoProblem.ProductGone, false)]
    public async Task APhotoThatFailsAfterItsNewProduct_SaysSo_AndDoesNotOfferTheEmptyFormAgain(ProductPhotoProblem failure, bool toItsForm)
    {
        await using var web = await TenantSessionWebHost.StartAsync(
            configuration: OwnChannelTestKit.Released,
            configureServices: services => services.AddScoped<IProductPhotoService>(p => new FailingPhotos(ActivatorUtilities.CreateInstance<ProductPhotoService>(p), failure)));
        await OwnChannelTestKit.OpenAsync(web, web.AlphaId);
        web.SeedUser(web.AlphaId, "owner@example.test", UserRole.Owner);
        using var owner = web.Client(TenantSessionWebHost.AlphaHost);
        await owner.LoginAsync("owner@example.test");
        await using var db = await web.Tenants.CreateAsync(web.AlphaId, Ct);
        var category = await db.CatalogProducts.Where(p => p.Id == Ayran).Select(p => p.CategoryId).SingleAsync(Ct);

        var answer = await PostAsync("/own-channel/menu/products/new",
            [new("Version", "0"), new("CategoryId", $"{category}"), new("Name", "Humus"), new("Price", "85"), .. ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo())], owner);

        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        var stored = await db.CatalogProducts.AsNoTracking().SingleAsync(p => p.Name == "Humus", Ct);
        var next = answer.Headers.Location!.OriginalString;
        Assert.Equal(toItsForm ? $"{Step}&product={stored.Id}" : Step, next);
        Assert.Contains(
            toItsForm ? "The product was saved, but the change to its photo was not." : "This entry no longer exists.",
            await PageAsync(owner, next), StringComparison.Ordinal);
    }

    /// <summary>The server looks for itself. The owner is told why, and neither the photo nor the typed name is stored.</summary>
    [Theory]
    [InlineData("png", "could not be opened as a photo")]
    [InlineData("text", "could not be opened as a photo")]
    [InlineData("cut off", "could not be opened as a photo")]
    [InlineData("one picture only", "could not be opened as a photo")]
    [InlineData("wrong dimensions", "does not have a size that can be saved")]
    [InlineData("too many bytes", "does not have a size that can be saved")]
    [InlineData("square outside", "does not have a size that can be saved")]
    [InlineData("no room", "Your photos fill the 400 MB")]
    public async Task ARefusedPhoto_SaysWhy_AndNothingIsStored(string what, string sentence)
    {
        var photo = ProductPhotoTestKit.Photo();
        var fields = ProductPhotoTestKit.Fields(what switch
        {
            "png" => photo with { Small = TestImages.Png(512, 512) },
            "cut off" => photo with { Source = photo.Source[..200] },
            "one picture only" => photo with { Large = [], Source = [] },
            "wrong dimensions" => photo with { Large = photo.Small },
            "too many bytes" => photo with { Source = [.. photo.Source, .. new byte[ProductPhotoRules.SourceBytes]] },
            "square outside" => photo with { Crop = photo.Crop with { Zoom = 50 } },
            _ => photo
        }).ToDictionary();
        if (what == "text")
            fields["Photo.Small"] = "<not a picture>";
        if (what == "no room")
            await FillAsync(OwnChannelTestKit.Pizza);

        var answer = await PostAsync(Form, [.. await ProductAsync("Yeni ad"), .. fields]);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var page = WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct));
        Assert.Contains(sentence, Regex.Match(page, "id=\"productPhotoError\".*?</p>", RegexOptions.Singleline).Value, StringComparison.Ordinal);
        Assert.Contains("value=\"Yeni ad\"", page, StringComparison.Ordinal);
        Assert.Equal("Ayran", (await AyranAsync()).Name);
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        Assert.False(await db.CatalogProductPhotos.AnyAsync(p => p.Id == Ayran, Ct));
    }

    /// <summary>A photo that takes the place of one of the same size needs no room of its own.</summary>
    [Fact]
    public async Task AFullRestaurant_CanStillReplaceAPhoto()
    {
        await FillAsync(Ayran);
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo()));
        Assert.Equal(ProductPhotoTestKit.Photo(withPlace: false).Small, await PhotoAsync(_customer, Public));
    }

    /// <summary>A mistake elsewhere in the form does not cost the photo that was just chosen and placed.</summary>
    [Fact]
    public async Task ARefusedForm_KeepsTheChosenPhoto()
    {
        var photo = ProductPhotoTestKit.Photo();
        var answer = await PostAsync(Form, [.. await ProductAsync("Ayran", price: "on lira"), .. ProductPhotoTestKit.Fields(photo)]);

        var page = WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct));
        Assert.Contains("id=\"productPriceError\"", page, StringComparison.Ordinal);
        foreach (var (name, value) in ProductPhotoTestKit.Fields(photo).ToDictionary())
            Assert.Matches($"name=\"{Regex.Escape(name)}\"[^>]* value=\"{Regex.Escape(value)}\"", page);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"{Form}/photo")).StatusCode);
    }

    [Fact]
    public async Task AnotherRestaurant_NeitherReadsNorChangesAPhoto()
    {
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo()));
        // The restaurant next door has the channel and a published page as well.
        await OwnChannelTestKit.SetRightAsync(_web, _web.BetaId, true);
        _web.Tenants.Seed(_web.BetaId, db => db.OwnChannelSettings.Add(OwnChannelTestKit.Settings()));
        using var neighbour = await SignInAsync(_web.BetaId);
        using var visitor = _web.Client(TenantSessionWebHost.BetaHost);

        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/order")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(Public)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await neighbour.GetAsync($"{Form}/photo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await neighbour.GetAsync($"{Form}/photo?picture=Source")).StatusCode);
        foreach (var change in new[] { ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo(mark: 2)), [new("Photo.Remove", "true")] })
            await PostAsync(Form, [.. await ProductAsync("Komşu"), .. change], neighbour);

        Assert.Equal(ProductPhotoTestKit.Photo(withPlace: false).Small, await PhotoAsync(_customer, Public));
        await using var beta = await _web.Tenants.CreateAsync(_web.BetaId, Ct);
        Assert.False(await beta.CatalogProductPhotos.AnyAsync(Ct));
    }

    /// <summary>The photo is where its product is: on a published page of a restaurant with the right, and nowhere else.</summary>
    [Fact]
    public async Task ThePhotosAddress_AnswersOnlyWhileThePageShowsTheProduct()
    {
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo()));
        var version = Regex.Match(await PageAsync(_customer, "/order"), "v=([0-9a-f]{32})").Groups[1].Value;
        var current = $"{Public}?v={version}";

        await SetAsync(p => p.IsSoldOut = true);
        Assert.Contains($"src=\"{current}\"", await PageAsync(_customer, "/order"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _customer.GetAsync(current)).StatusCode);

        await SetAsync(p => p.IsHidden = true);
        Assert.DoesNotContain("/order/photos/", await PageAsync(_customer, "/order"), StringComparison.Ordinal);
        await AssertNotServedAsync();
        // The panel still shows it in the product's form.
        Assert.Equal(HttpStatusCode.OK, (await _owner.GetAsync($"{Form}/photo")).StatusCode);
        await SetAsync(p => p.IsHidden = false);
        Assert.Equal(HttpStatusCode.OK, (await _customer.GetAsync(current)).StatusCode);

        await using (var scope = _web.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOwnChannelPublishingService>().StopAsync(_web.AlphaId, Ct);
        await AssertNotServedAsync();
        await using (var scope = _web.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOwnChannelPublishingService>().PublishAsync(_web.AlphaId, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _customer.GetAsync(current)).StatusCode);

        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        await AssertNotServedAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _customer.GetAsync($"/order/photos/{Guid.NewGuid()}")).StatusCode);

        async Task AssertNotServedAsync()
        {
            foreach (var address in new[] { current, $"{current}&large=true", Public })
            {
                var answer = await _customer.GetAsync(address);
                Assert.Equal((HttpStatusCode.NotFound, "no-store"), (answer.StatusCode, $"{answer.Headers.CacheControl}"));
            }
        }
    }

    /// <summary>The address of the current version is kept by the browser for good; any other is asked for again.</summary>
    [Fact]
    public async Task ThePhoto_IsCachedByItsVersion()
    {
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo()));
        var version = Regex.Match(await PageAsync(_customer, "/order"), "v=([0-9a-f]{32})").Groups[1].Value;

        foreach (var address in new[] { $"{Public}?v={version}", $"{Public}?large=true&v={version}" })
        {
            var current = await _customer.GetAsync(address);
            Assert.Equal("private, max-age=31536000, immutable", current.Headers.NonValidated["Cache-Control"].ToString());
            // Beside it Chrome would keep nothing.
            Assert.False(current.Headers.Contains("Pragma"));
            Assert.Equal(("image/jpeg", "nosniff"), (current.Content.Headers.ContentType!.MediaType, current.Headers.GetValues("X-Content-Type-Options").Single()));
            Assert.Empty(_customer.LastSetCookies);
        }

        Assert.Equal("private, no-cache", (await _customer.GetAsync($"{Public}?v=old")).Headers.NonValidated["Cache-Control"].ToString());
        var unchanged = await _customer.SendAsync(HttpMethod.Get, Public, null, [new("If-None-Match", $"\"{version}\"")]);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
    }

    /// <summary>The customer follows the order with the photos of what was ordered, as the menu shows them at that moment.</summary>
    [Fact]
    public async Task TheStatusPage_ShowsTheOrderedProductsPhotos()
    {
        await SavedAsync(ProductPhotoTestKit.Fields(ProductPhotoTestKit.Photo()));
        string key;
        await using (var scope = _web.Services.CreateAsyncScope())
        {
            var order = OwnChannelTestKit.Pickup();
            // One product on two lines is one photo.
            order = order with { ShownTotal = 400m, Lines = [.. order.Lines!, new OwnChannelCartLine(Ayran, 1, null, "Soğuk")] };
            key = (await scope.ServiceProvider.GetRequiredService<IOwnChannelStorefront>().PlaceOrderAsync(_web.AlphaId, order, Ct)).StatusKey!;
        }

        var photo = Assert.Single(Regex.Matches(await StatusAsync(), "<img[^>]* src=\"([^\"]+)\"")).Groups[1].Value;
        Assert.Matches($"^{Public}\\?v=[0-9a-f]{{32}}$", photo);
        Assert.Equal(HttpStatusCode.OK, (await _customer.GetAsync(photo)).StatusCode);

        await SetAsync(p => p.IsHidden = true);
        Assert.DoesNotContain("<img", await StatusAsync(), StringComparison.Ordinal);
        await SetAsync(p => p.IsHidden = false);
        Assert.Contains(photo, await StatusAsync(), StringComparison.Ordinal);

        // An order of the time before the photos does not name its products.
        await using (var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct))
        {
            Assert.Equal([OwnChannelTestKit.Pizza, Ayran, Ayran], await db.OrderItems.OrderBy(i => i.Sequence).Select(i => i.CatalogProductId!.Value).ToListAsync(Ct));
            await db.OrderItems.Where(i => i.Notes == null).ExecuteUpdateAsync(s => s.SetProperty(i => i.CatalogProductId, (Guid?)null), Ct);
            Assert.Contains(photo, await StatusAsync(), StringComparison.Ordinal);
            await db.OrderItems.ExecuteUpdateAsync(s => s.SetProperty(i => i.CatalogProductId, (Guid?)null), Ct);
            Assert.DoesNotContain("<img", await StatusAsync(), StringComparison.Ordinal);
            await db.OrderItems.ExecuteUpdateAsync(s => s.SetProperty(i => i.CatalogProductId, Ayran), Ct);
        }

        Assert.Contains(photo, await StatusAsync(), StringComparison.Ordinal);
        // The product is gone from the menu: the order keeps its words and has no photo.
        await PostAsync($"{Form}/remove", []);
        var without = await StatusAsync();
        Assert.Contains("Ayran", without, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", without, StringComparison.Ordinal);

        async Task<string> StatusAsync()
        {
            var answer = await _customer.SendAsync(HttpMethod.Get, "/order/status/data", null, [new("X-Order-Key", key)]);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct));
        }
    }

    /// <summary>The real service, except that the database does not take a photo.</summary>
    private sealed class FailingPhotos(IProductPhotoService real, ProductPhotoProblem failure) : IProductPhotoService
    {
        public Task<ProductPhotoView?> GetAsync(Guid tenantId, Guid productId, CancellationToken ct) => real.GetAsync(tenantId, productId, ct);
        public Task<IReadOnlyDictionary<Guid, string>> ListVersionsAsync(Guid tenantId, CancellationToken ct) => real.ListVersionsAsync(tenantId, ct);
        public Task<ProductPhotoContent?> ReadAsync(Guid tenantId, Guid productId, ProductPhotoPicture picture, CancellationToken ct) => real.ReadAsync(tenantId, productId, picture, ct);
        public Task<ProductPhotoProblem?> CheckAsync(Guid tenantId, Guid? productId, ProductPhotoInput photo, CancellationToken ct) => real.CheckAsync(tenantId, productId, photo, ct);
        public Task<ProductPhotoProblem?> SaveAsync(Guid tenantId, Guid productId, ProductPhotoInput photo, CancellationToken ct) => Task.FromResult<ProductPhotoProblem?>(failure);
        public Task<ProductPhotoProblem?> RemoveAsync(Guid tenantId, Guid productId, CancellationToken ct) => Task.FromResult<ProductPhotoProblem?>(failure);
    }

    /// <summary>A photo of the product that takes all the room, except for a few bytes.</summary>
    private async Task FillAsync(Guid product)
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        db.CatalogProductPhotos.Add(new CatalogProductPhoto
        {
            Id = product, Small = [1], Large = [1], Source = [1], CenterX = 5000, CenterY = 5000, Zoom = 100,
            Bytes = ProductPhotoRules.RestaurantMegabytes * 1024 * 1024 - 100, Version = "full"
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<CatalogProduct> AyranAsync()
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        return await db.CatalogProducts.AsNoTracking().SingleAsync(p => p.Id == Ayran, Ct);
    }

    private async Task SetAsync(Action<CatalogProduct> change)
    {
        await using var db = await _web.Tenants.CreateAsync(_web.AlphaId, Ct);
        change(await db.CatalogProducts.SingleAsync(p => p.Id == Ayran, Ct));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<KeyValuePair<string, string>>> ProductAsync(string name, string price = "40")
    {
        var ayran = await AyranAsync();
        return [new("Version", $"{ayran.Version}"), new("CategoryId", $"{ayran.CategoryId}"), new("Name", name), new("Price", price)];
    }

    /// <summary>Saves Ayran with these fields and returns where the answer leads.</summary>
    private async Task<string> SavedAsync(IEnumerable<KeyValuePair<string, string>> photo)
    {
        var answer = await PostAsync(Form, [.. await ProductAsync("Ayran"), .. photo]);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    private async Task<HttpResponseMessage> PostAsync(string path, IEnumerable<KeyValuePair<string, string>> form, TenantSessionClient? client = null)
    {
        var sender = client ?? _owner;
        return await sender.PostFormAsync(path, [new("__RequestVerificationToken", await sender.AntiforgeryTokenAsync("/own-channel")), .. form]);
    }

    private async Task<TenantSessionClient> SignInAsync(Guid tenant)
    {
        _web.SeedUser(tenant, "owner@example.test", UserRole.Owner);
        var client = _web.Client(tenant == _web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync("owner@example.test");
        return client;
    }

    private static async Task<string> PageAsync(TenantSessionClient client, string path)
    {
        var answer = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct)).Replace("\\u0026", "&", StringComparison.Ordinal);
    }

    private static string FieldData(string page) => Regex.Match(page, "data-product-photo=\"(\\{.*?\\})\"", RegexOptions.Singleline).Groups[1].Value;

    private static async Task<byte[]> PhotoAsync(TenantSessionClient client, string address)
    {
        var answer = await client.GetAsync(address);
        Assert.Equal((HttpStatusCode.OK, ProductPhotoImage.ContentType), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType));
        return await answer.Content.ReadAsByteArrayAsync(Ct);
    }
}
