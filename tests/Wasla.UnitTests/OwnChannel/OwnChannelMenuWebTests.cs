using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.Web.OwnChannel;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-415 over HTTP: the restaurant builds and changes the menu of its own order page with the forms and buttons of the panel.
/// Who reaches the pages is <see cref="OwnChannelPanelWebTests"/>.
/// </summary>
public sealed class OwnChannelMenuWebTests : IAsyncLifetime
{
    private const string Menu = "/own-channel/menu";
    private static readonly string Pizza = $"{Menu}/products/{OwnChannelTestKit.Pizza}";

    private TenantSessionWebHost _web = null!;
    private TenantSessionClient _owner = null!;
    private string _token = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync();
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        _web.SeedUser(_web.AlphaId, "owner@example.test", UserRole.Owner);
        _owner = _web.Client(TenantSessionWebHost.AlphaHost);
        await _owner.LoginAsync("owner@example.test");
        _token = await _owner.AntiforgeryTokenAsync(Menu);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _web.DisposeAsync();
    }

    [Fact]
    public async Task Categories_AreAdded_Renamed_Moved_AndRemovedWhenEmpty()
    {
        // A product needs a category: without one the menu page says so.
        Assert.Equal(Menu, await PressAsync(null, $"{Menu}/products/new"));
        Assert.Contains("Add a category before you add a product.", await PageAsync(Menu), StringComparison.Ordinal);

        foreach (var name in new[] { " Pizzalar ", "İçecekler" })
            Assert.StartsWith($"{Menu}#category-", await PressAsync([new("name", name)], $"{Menu}/categories"), StringComparison.Ordinal);
        var (pizzas, drinks) = (await CatalogAsync()) is [var first, var second] ? (first, second) : throw new InvalidOperationException();
        Assert.Equal(("Pizzalar", "İçecekler"), (pizzas.Name, drinks.Name));

        await PressAsync([new("up", "true")], $"{Menu}/categories/{drinks.Id}/move");
        await PressAsync([new("name", "Soğuk içecekler")], $"{Menu}/categories/{drinks.Id}/rename");
        Assert.Equal(["Soğuk içecekler", "Pizzalar"], (await CatalogAsync()).Select(c => c.Name));
        // The first cannot go up and the last cannot go down.
        var page = await PageAsync(Menu);
        Assert.Equal([$"category-{drinks.Id}-up", $"category-{pizzas.Id}-down"],
            Regex.Matches(page, "<button[^>]*disabled=\"disabled\"[^>]*>").Select(m => Regex.Match(m.Value, "data-menu-key=\"([^\"]+)\"").Groups[1].Value));

        // A refused name comes back in its own field.
        var refused = await BodyAsync(await PostAsync([new("name", new string('a', 101))], $"{Menu}/categories/{pizzas.Id}/rename"));
        Assert.Contains($"id=\"category-{pizzas.Id}-error\"", refused, StringComparison.Ordinal);
        Assert.Contains($"value=\"{new string('a', 101)}\"", refused, StringComparison.Ordinal);
        refused = await BodyAsync(await PostAsync([new("name", " ")], $"{Menu}/categories"));
        Assert.Contains("id=\"ownChannelAddCategoryError\"", refused, StringComparison.Ordinal);

        await PressAsync(ProductForm(pizzas.Id, new() { ["Name"] = "Margarita" }), $"{Menu}/products/new");
        await PressAsync([], $"{Menu}/categories/{pizzas.Id}/remove");
        Assert.Contains("The category has products.", await PageAsync(Menu), StringComparison.Ordinal);
        await PressAsync([], $"{Menu}/categories/{drinks.Id}/remove");
        Assert.Equal(["Pizzalar"], (await CatalogAsync()).Select(c => c.Name));
    }

    [Fact]
    public async Task AProduct_IsSoldOutAndBack_Moved_AndRemoved_InOnePressEach()
    {
        Seed();
        var page = await PageAsync(Menu);
        Assert.Matches($"formaction=\"{Pizza}/sold-out\" name=\"soldOut\" value=\"true\"", page);

        Assert.Equal($"{Menu}#product-{OwnChannelTestKit.Pizza}", await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out"));
        Assert.True((await PizzaAsync()).IsSoldOut);
        page = await PageAsync(Menu);
        Assert.Contains("Sold out now", page, StringComparison.Ordinal);
        Assert.Matches($"formaction=\"{Pizza}/sold-out\" name=\"soldOut\" value=\"false\"", page);
        // The pressed button gets the focus again, once.
        Assert.Contains($"data-menu-focus=\"product-{OwnChannelTestKit.Pizza}-sold-out\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-menu-key=\"product-{OwnChannelTestKit.Pizza}-sold-out\"", page, StringComparison.Ordinal);
        Assert.Contains("data-menu-focus=\"\"", await PageAsync(Menu), StringComparison.Ordinal);
        await PressAsync([new("soldOut", "false")], $"{Pizza}/sold-out");
        Assert.False((await PizzaAsync()).IsSoldOut);

        await PressAsync([new("up", "false")], $"{Pizza}/move");
        Assert.Contains($"data-menu-focus=\"product-{OwnChannelTestKit.Pizza}-down\"", await PageAsync(Menu), StringComparison.Ordinal);
        Assert.Equal(["Ayran", "Karışık Pizza"], Assert.Single(await CatalogAsync()).Products.Select(p => p.Name));
        // A press that does not say what it wants changes nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync([], $"{Pizza}/move")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync([], $"{Pizza}/sold-out")).StatusCode);

        await PressAsync([], $"{Pizza}/remove");
        Assert.Equal(["Ayran"], Assert.Single(await CatalogAsync()).Products.Select(p => p.Name));
        // A page that is still open elsewhere presses a button of the product that is gone.
        Assert.Equal($"{Menu}#product-{OwnChannelTestKit.Pizza}", await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out"));
        Assert.Contains("This entry no longer exists.", await PageAsync(Menu), StringComparison.Ordinal);
        Assert.Equal(Menu, await PressAsync(ProductForm(Guid.NewGuid(), []), Pizza));
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync(Pizza)).StatusCode);
    }

    /// <summary>A new product with the groups the browser added: their indexes are names, and the posted order is the order.</summary>
    [Fact]
    public async Task ANewProduct_IsStoredWithItsGroups_AndAnEditKeepsTheirIds()
    {
        Seed();
        var category = Assert.Single(await CatalogAsync()).Id;
        Assert.StartsWith($"{Menu}#product-", await PressAsync(
        [
            .. ProductForm(category, new() { ["Name"] = "Lahmacun", ["Description"] = " İnce ", ["Price"] = "129,90", ["IsHidden"] = "true" }),
            .. Group("n2", null, "Porsiyon", "1", "1", ("n3", null, "Tek", ""), ("n4", null, "Bir buçuk", "60.5")),
            .. Group("0", null, "Ek", "0", "1", ("0", null, "Limon", "5"))
        ], $"{Menu}/products/new"), StringComparison.Ordinal);

        var stored = await FindAsync("Lahmacun");
        Assert.Equal((129.90m, "İnce", true), (stored.Price, stored.Description, stored.IsHidden));
        Assert.Equal(["Porsiyon 1-1: Tek 0, Bir buçuk 60.5", "Ek 0-1: Limon 5"], stored.OptionGroups.Select(Describe));

        // The form shows what is stored. The edit removes an option, adds one and changes the group's name.
        var address = $"{Menu}/products/{stored.Id}";
        var page = await PageAsync(address);
        Assert.Contains("name=\"Price\" value=\"129.90\"", page, StringComparison.Ordinal);
        var portion = stored.OptionGroups[0];
        await PressAsync(
        [
            .. ProductForm(category, new() { ["Name"] = "Lahmacun", ["Price"] = "129.90", ["Version"] = "1" }),
            .. Group("0", portion.Id, "Boy", "1", "1", ("1", portion.Options[1].Id, "Bir buçuk", "60,50"), ("n1", null, "Duble", "90"))
        ], address);
        var edited = await FindAsync("Lahmacun");
        Assert.Equal((129.90m, false), (edited.Price, edited.IsHidden));
        var group = Assert.Single(edited.OptionGroups);
        Assert.Equal((portion.Id, portion.Options[1].Id, "Boy 1-1: Bir buçuk 60.5, Duble 90"), (group.Id, group.Options[0].Id, Describe(group)));
    }

    /// <summary>A refused product comes back with everything typed, the reason at the field, and nothing stored.</summary>
    [Fact]
    public async Task ARefusedProduct_KeepsEverythingTyped_AndSaysWhere()
    {
        Seed();
        var category = Assert.Single(await CatalogAsync()).Id;
        List<KeyValuePair<string, string>> Typed(Dictionary<string, string> changes, string max = "2", string optionName = "Küçük", string extra = "0") =>
        [
            .. ProductForm(category, new Dictionary<string, string>(changes) { ["Name"] = changes.GetValueOrDefault("Name", "Yeni <pizza>"), ["Description"] = "Açıklama" }),
            // The browser removed the first group, so the posted indexes start at 1.
            .. Group("1", null, "Boy", "1", "1", ("0", null, "Tek boy", "0")),
            .. Group("2", null, "Sos", "0", max, ("4", null, "Acı", ""), ("7", null, optionName, extra))
        ];

        async Task<string> RefusedAsync(List<KeyValuePair<string, string>> form, params string[] errorIds)
        {
            var answer = await PostAsync(form, $"{Menu}/products/new");
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            var page = await BodyAsync(answer);
            Assert.Equal(errorIds, Regex.Matches(page, "<p class=\"wasla-settings-row__error(?![^>]* hidden)[^>]* id=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
            // Every typed value is in the form again, in its order and under indexes of its own.
            Assert.Contains("value=\"Yeni &lt;pizza&gt;\"", page, StringComparison.Ordinal);
            Assert.Contains("A&#xE7;&#x131;klama</textarea>", page, StringComparison.Ordinal);
            Assert.Contains("name=\"Groups[0].Name\" value=\"Boy\"", page, StringComparison.Ordinal);
            Assert.Contains("name=\"Groups[1].Name\" value=\"Sos\"", page, StringComparison.Ordinal);
            Assert.Contains("name=\"Groups[1].Options[0].Name\" value=\"Ac&#x131;\"", page, StringComparison.Ordinal);
            return page;
        }

        var bad = await RefusedAsync(Typed(new() { ["Price"] = "129,9x" }, extra: "1.250"), "productPriceError", "group-1-option-1-error");
        Assert.Contains("name=\"Price\" value=\"129,9x\"", bad, StringComparison.Ordinal);
        Assert.Contains("name=\"Groups[1].Options[1].ExtraPrice\" value=\"1.250\"", bad, StringComparison.Ordinal);
        await RefusedAsync(Typed(new() { ["Price"] = "0" }), "productPriceError");
        await RefusedAsync(Typed([], max: "3"), "group-1-error");
        await RefusedAsync(Typed([], max: ""), "group-1-error");
        await RefusedAsync(Typed([], optionName: " "), "group-1-option-1-error");
        await RefusedAsync(Typed(new() { ["CategoryId"] = Guid.NewGuid().ToString() }), "productCategoryError");
        Assert.Equal(2, Assert.Single(await CatalogAsync()).Products.Count);
    }

    /// <summary>Two people edit one product. The second is told, keeps what was typed and can open what the first one saved.</summary>
    [Fact]
    public async Task AnEditOfAnOlderVersion_IsNotSaved_AndSaysSo()
    {
        Seed();
        var category = Assert.Single(await CatalogAsync()).Id;
        var version = Regex.Match(await PageAsync(Pizza), "name=\"Version\" value=\"(\\d+)\"").Groups[1].Value;

        await PressAsync(ProductForm(category, new() { ["Name"] = "İlk kişi", ["Price"] = "210", ["Version"] = version }), Pizza);
        // A sold-out press is no edit: it changes no version.
        await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out");

        var late = ProductForm(category, new() { ["Name"] = "Second person", ["Price"] = "220", ["Version"] = version });
        for (var press = 0; press < 2; press++)
        {
            var page = await BodyAsync(await PostAsync(late, Pizza));
            Assert.Contains("data-product-changed", page, StringComparison.Ordinal);
            Assert.Contains("value=\"Second person\"", page, StringComparison.Ordinal);
            Assert.Matches($"<a href=\"{Pizza}\" target=\"_blank\"", page);
        }

        Assert.Equal(("İlk kişi", 210m), ((await PizzaAsync()).Name, (await PizzaAsync()).Price));
        Assert.Contains($"name=\"Version\" value=\"{int.Parse(version) + 1}\"", await PageAsync(Pizza), StringComparison.Ordinal);
    }

    /// <summary>A row says what the product has and what it misses, and a hidden product is not marked as a sold-out one.</summary>
    [Fact]
    public async Task TheList_ShowsPhotos_OptionNames_AndEachState()
    {
        Seed();
        Assert.Null(await PhotoAsync(OwnChannelTestKit.Ayran));
        await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out");
        var page = await PageAsync(Menu);

        string Row(Guid id) => Regex.Match(page, $"<li id=\"product-{id}\".*?</li>", RegexOptions.Singleline).Value;
        var (pizza, ayran) = (Row(OwnChannelTestKit.Pizza), Row(OwnChannelTestKit.Ayran));
        Assert.Matches($"<img src=\"{Menu}/products/{OwnChannelTestKit.Ayran}/photo\\?v=[0-9a-f]+\" alt=\"\"", ayran);
        Assert.DoesNotContain("Options:", ayran, StringComparison.Ordinal);
        // Without a photo the place leads to choosing one.
        Assert.DoesNotContain("<img", pizza, StringComparison.Ordinal);
        Assert.Contains($"href=\"{Pizza}#photo\"", pizza, StringComparison.Ordinal);
        var names = (await PizzaAsync()).OptionGroups.Select(g => g.Name).ToList();
        Assert.Contains($"Options: {string.Join(", ", names)}", WebUtility.HtmlDecode(pizza), StringComparison.Ordinal);
        Assert.Equal((true, false), (pizza.Contains("Sold out now", StringComparison.Ordinal), pizza.Contains("Hidden from customers", StringComparison.Ordinal)));
        Assert.Contains("Products: 2", page, StringComparison.Ordinal);

        var photo = await _owner.GetAsync(Regex.Match(ayran, "<img src=\"([^\"]+)\"").Groups[1].Value);
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (photo.StatusCode, photo.Content.Headers.ContentType!.MediaType));
        Assert.Contains("immutable", photo.Headers.NonValidated["Cache-Control"].ToString(), StringComparison.Ordinal);

        async Task<ProductPhotoProblem?> PhotoAsync(Guid product)
        {
            await using var scope = _web.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IProductPhotoService>().SaveAsync(_web.AlphaId, product, ProductPhotoTestKit.Photo(), Ct);
        }
    }

    /// <summary>A product at the allowed size has more form fields than ASP.NET Core takes by itself.</summary>
    [Fact]
    public async Task TheLargestProduct_IsSaved()
    {
        Seed();
        var category = Assert.Single(await CatalogAsync()).Id;
        var options = Enumerable.Range(0, 50).Select(o => ($"{o}", (Guid?)null, $"Seçenek {o}", "1")).ToArray();
        List<KeyValuePair<string, string>> form = [.. ProductForm(category, new() { ["Name"] = "Büyük" }), .. Enumerable.Range(0, 20).SelectMany(g => Group($"{g}", null, $"Grup {g}", "0", "50", options))];

        await PressAsync(form, $"{Menu}/products/new");

        Assert.Equal(1000, (await FindAsync("Büyük")).OptionGroups.Sum(g => g.Options.Count));
        form.AddRange(Group("20", null, "Fazla", "0", "1", ("0", null, "Bir", "")));
        Assert.Contains("The limit is reached", await BodyAsync(await PostAsync(form, $"{Menu}/products/new")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("129,90", "129.90")]
    [InlineData("129.90", "129.90")]
    [InlineData(" 129,9 ₺ ", "129.9")]
    [InlineData("١٢٩٫٩٠", "129.90")]
    [InlineData("100000", "100000")]
    [InlineData("1.250", null)]
    [InlineData("1,250", null)]
    [InlineData("1.250,00", null)]
    [InlineData("100000,01", null)]
    [InlineData("-5", null)]
    [InlineData("", null)]
    public void AnAmount_IsReadTheSameWayInEveryLanguage(string typed, string? expected)
    {
        var read = OwnChannelAmount.TryParse(typed, out var amount) ? amount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        Assert.Equal(expected, read);
    }

    private void Seed() => _web.Tenants.Seed(_web.AlphaId, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));

    private static List<KeyValuePair<string, string>> ProductForm(Guid category, Dictionary<string, string> changes)
    {
        var form = new Dictionary<string, string> { ["Version"] = "0", ["CategoryId"] = category.ToString(), ["Name"] = "Ürün", ["Price"] = "100" };
        foreach (var (name, value) in changes)
            form[name] = value;
        return [.. form];
    }

    private static IEnumerable<KeyValuePair<string, string>> Group(string key, Guid? id, string name, string min, string max, params (string Key, Guid? Id, string Name, string Extra)[] options) =>
    [
        new("Groups.Index", key), new($"Groups[{key}].Id", $"{id}"), new($"Groups[{key}].Name", name), new($"Groups[{key}].Min", min), new($"Groups[{key}].Max", max),
        .. options.SelectMany(o => new KeyValuePair<string, string>[]
        {
            new($"Groups[{key}].Options.Index", o.Key), new($"Groups[{key}].Options[{o.Key}].Id", $"{o.Id}"),
            new($"Groups[{key}].Options[{o.Key}].Name", o.Name), new($"Groups[{key}].Options[{o.Key}].ExtraPrice", o.Extra)
        })
    ];

    private static string Describe(CatalogOptionGroupView group) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{group.Name} {group.MinChoices}-{group.MaxChoices}: {string.Join(", ", group.Options.Select(o => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{o.Name} {o.ExtraPrice:0.##}")))}");

    private Task<HttpResponseMessage> PostAsync(IEnumerable<KeyValuePair<string, string>> form, string path) =>
        _owner.PostFormAsync(path, [new("__RequestVerificationToken", _token), .. form]);

    /// <summary>Sends the form, or opens the page without one, and returns where the answer leads.</summary>
    private async Task<string> PressAsync(IEnumerable<KeyValuePair<string, string>>? form, string path)
    {
        var answer = form is null ? await _owner.GetAsync(path) : await PostAsync(form, path);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    private async Task<string> PageAsync(string path)
    {
        var page = await _owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return await BodyAsync(page);
    }

    private async Task<IReadOnlyList<CatalogCategoryView>> CatalogAsync()
    {
        await using var scope = _web.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(_web.AlphaId, Ct);
    }

    private async Task<CatalogProductView> FindAsync(string name) => Assert.Single((await CatalogAsync()).SelectMany(c => c.Products), p => p.Name == name);

    private async Task<CatalogProductView> PizzaAsync() => Assert.Single((await CatalogAsync()).SelectMany(c => c.Products), p => p.Id == OwnChannelTestKit.Pizza);

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
