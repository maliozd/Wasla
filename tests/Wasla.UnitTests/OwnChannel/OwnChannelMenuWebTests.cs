using System.Net;
using System.Text.Json;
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

    /// <summary>The setup page with the menu step open.</summary>
    private const string Step = "/own-channel?step=menu";
    private static readonly string Pizza = $"{Menu}/products/{OwnChannelTestKit.Pizza}";
    private static readonly string PizzaForm = $"{Step}&product={OwnChannelTestKit.Pizza}";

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
        _token = await _owner.AntiforgeryTokenAsync(Step);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _web.DisposeAsync();
    }

    /// <summary>A category first, then its products: the form of the first one is open as soon as the category is there.</summary>
    [Fact]
    public async Task Categories_AreAdded_Renamed_Moved_AndRemovedWhenEmpty()
    {
        // Nothing to copy from here, so the page starts with the first category.
        Assert.Contains("data-setup-form=\"category-new\"", await PageAsync(Step), StringComparison.Ordinal);

        var added = await PressAsync([new("name", " Pizzalar ")], $"{Menu}/categories");
        var pizzas = Assert.Single(await CatalogAsync());
        Assert.Equal(("Pizzalar", $"{Step}&add={pizzas.Id}"), (pizzas.Name, added));
        var page = await PageAsync(added);
        Assert.Contains("data-setup-form=\"product-new\"", page, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"{pizzas.Id}\" selected=\"selected\">Pizzalar</option>", page, StringComparison.Ordinal);
        // A category that was left empty says so, can be filled and can go.
        page = await PageAsync(Step);
        Assert.Contains("Customers do not see an empty category.", page, StringComparison.Ordinal);
        Assert.Contains($"formaction=\"{Menu}/categories/{pizzas.Id}/remove\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-from=\"add-{pizzas.Id}\"", page, StringComparison.Ordinal);

        await PressAsync([new("name", "İçecekler")], $"{Menu}/categories");
        var drinks = (await CatalogAsync())[1];
        Assert.Equal($"{Step}&category={drinks.Id}", await PressAsync([new("up", "true")], $"{Menu}/categories/{drinks.Id}/move"));
        Assert.Equal($"{Step}&saved={drinks.Id}", await PressAsync([new("name", "Soğuk içecekler")], $"{Menu}/categories/{drinks.Id}/rename"));
        Assert.Equal(["Soğuk içecekler", "Pizzalar"], (await CatalogAsync()).Select(c => c.Name));

        // A refused name comes back in its own field. One that is there already, written in any way, is named.
        foreach (var (address, form) in new[] { ($"{Menu}/categories/{pizzas.Id}/rename", $"category-{pizzas.Id}"), ($"{Menu}/categories", "category-new") })
        {
            foreach (var (typed, reason) in new[] { (new string('a', 101), null), (" ", null), ("SOĞUK  İÇECEKLER", "There is already a “Soğuk içecekler” category.") })
            {
                var refused = WebUtility.HtmlDecode(await BodyAsync(await PostAsync([new("name", typed)], address)));
                Assert.Contains($"data-setup-form=\"{form}\"", refused, StringComparison.Ordinal);
                Assert.Contains("id=\"categoryNameError\"", refused, StringComparison.Ordinal);
                Assert.Contains($"name=\"name\" value=\"{typed.Trim()}\"", refused, StringComparison.Ordinal);
                Assert.Contains(reason ?? string.Empty, refused, StringComparison.Ordinal);
            }
        }

        // Its own name, written differently, is not taken.
        await PressAsync([new("name", "PİZZALAR")], $"{Menu}/categories/{pizzas.Id}/rename");

        await PressAsync(ProductForm(pizzas.Id, new() { ["Name"] = "Margarita" }), $"{Menu}/products/new");
        await PressAsync([], $"{Menu}/categories/{pizzas.Id}/remove");
        Assert.Contains("The category has products.", await PageAsync(Step), StringComparison.Ordinal);
        await PressAsync([], $"{Menu}/categories/{drinks.Id}/remove");
        Assert.Equal(["PİZZALAR"], (await CatalogAsync()).Select(c => c.Name));
    }

    /// <summary>While the page is public a product goes off sale with one press; before that it is taken out of the menu.</summary>
    [Fact]
    public async Task AProduct_IsSoldOutAndBack_Moved_AndRemoved_InOnePressEach()
    {
        Seed(live: true);
        Assert.Matches($"formaction=\"{Pizza}/sold-out\" name=\"soldOut\" value=\"true\"", Row(await PageAsync(Step), OwnChannelTestKit.Pizza));
        Assert.DoesNotContain($"{Pizza}/hidden", await PageAsync(Step), StringComparison.Ordinal);

        var answer = await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out");
        Assert.Equal($"{Step}&saved={OwnChannelTestKit.Pizza}", answer);
        Assert.True((await PizzaAsync()).IsSoldOut);
        var row = Row(await PageAsync(answer), OwnChannelTestKit.Pizza);
        Assert.Matches("class=\"is-out is-saved\" .* data-state=\"sold-out\"", row);
        Assert.Matches($"formaction=\"{Pizza}/sold-out\" name=\"soldOut\" value=\"false\"", row);
        await PressAsync([new("soldOut", "false")], $"{Pizza}/sold-out");
        Assert.False((await PizzaAsync()).IsSoldOut);

        // The product's form stays open, so that it can be moved on.
        Assert.Equal($"{Step}&product={OwnChannelTestKit.Pizza}", await PressAsync([new("up", "false")], $"{Pizza}/move"));
        Assert.Equal(["Ayran", "Karışık Pizza"], Assert.Single(await CatalogAsync()).Products.Select(p => p.Name));
        // A press that does not say what it wants changes nothing.
        foreach (var write in new[] { "move", "sold-out", "hidden" })
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync([], $"{Pizza}/{write}")).StatusCode);

        Assert.Equal(Step, await PressAsync([], $"{Pizza}/remove"));
        Assert.Contains("Product deleted.", await PageAsync(Step), StringComparison.Ordinal);
        Assert.Equal(["Ayran"], Assert.Single(await CatalogAsync()).Products.Select(p => p.Name));
        // A page that is still open elsewhere presses a button of the product that is gone.
        await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out");
        Assert.Contains("This entry no longer exists.", await PageAsync(Step), StringComparison.Ordinal);
        Assert.Equal(Step, await PressAsync(ProductForm(Assert.Single(await CatalogAsync()).Id, []), Pizza));
        Assert.DoesNotContain("data-setup-form=", await PageAsync($"{Step}&product={OwnChannelTestKit.Pizza}"), StringComparison.Ordinal);
    }

    /// <summary>A product that was taken out keeps its place and everything it has, and its form can still be saved.</summary>
    [Fact]
    public async Task AProduct_IsTakenOut_AndAddedAgain()
    {
        Seed();
        Assert.DoesNotContain("/sold-out", await PageAsync(Step), StringComparison.Ordinal);
        Assert.Contains($"formaction=\"{Pizza}/hidden\" name=\"hidden\" value=\"true\"", Row(await PageAsync(Step), OwnChannelTestKit.Pizza), StringComparison.Ordinal);

        var answer = await PressAsync([new("hidden", "true")], $"{Pizza}/hidden");

        var pizza = await PizzaAsync();
        Assert.Equal((true, 2), (pizza.IsHidden, pizza.OptionGroups.Count));
        var row = Row(await PageAsync(answer), OwnChannelTestKit.Pizza);
        Assert.Contains("data-state=\"hidden\"", row, StringComparison.Ordinal);
        Assert.Contains("Not on the menu", row, StringComparison.Ordinal);
        Assert.Contains($"formaction=\"{Pizza}/hidden\" name=\"hidden\" value=\"false\"", row, StringComparison.Ordinal);

        // An edit changes what the product is, not whether it is on the menu. A menu without any product on it is not finished.
        var category = Assert.Single(await CatalogAsync()).Id;
        await PressAsync(ProductForm(category, new() { ["Name"] = "Pizza", ["Version"] = $"{pizza.Version}" }), Pizza);
        Assert.True((await PizzaAsync()).IsHidden);
        await PressAsync([new("hidden", "true")], $"{Menu}/products/{OwnChannelTestKit.Ayran}/hidden");
        Assert.Contains("data-step=\"Menu\"", await PageAsync("/own-channel"), StringComparison.Ordinal);

        await PressAsync([new("hidden", "false")], $"{Pizza}/hidden");
        Assert.False((await PizzaAsync()).IsHidden);
        Assert.DoesNotContain("data-step=\"Menu\"", await PageAsync("/own-channel"), StringComparison.Ordinal);
    }

    /// <summary>A new product with the groups the browser added: their indexes are names, and the posted order is the order.</summary>
    [Fact]
    public async Task ANewProduct_IsStoredWithItsGroups_AndAnEditKeepsTheirIds()
    {
        Seed();
        var category = Assert.Single(await CatalogAsync()).Id;
        Assert.StartsWith($"{Step}&saved=", await PressAsync(
        [
            .. ProductForm(category, new() { ["Name"] = "Lahmacun", ["Description"] = " İnce ", ["Price"] = "129,90" }),
            .. Group("n2", null, "Porsiyon", "1", "1", ("n3", null, "Tek", ""), ("n4", null, "Bir buçuk", "60.5")),
            .. Group("0", null, "Ek", "0", "1", ("0", null, "Limon", "5"), ("n5", null, "", "")),
            // A group and an option that were opened and never written are no mistake.
            .. Group("n6", null, "", "0", "1", ("n7", null, "", ""))
        ], $"{Menu}/products/new"), StringComparison.Ordinal);

        var stored = await FindAsync("Lahmacun");
        Assert.Equal((129.90m, "İnce", false), (stored.Price, stored.Description, stored.IsHidden));
        Assert.Equal(["Porsiyon 1-1: Tek 0, Bir buçuk 60.5", "Ek 0-1: Limon 5"], stored.OptionGroups.Select(Describe));

        // The form shows what is stored. The edit removes an option, adds one and changes the group's name.
        var address = $"{Menu}/products/{stored.Id}";
        var page = await PageAsync($"{Step}&product={stored.Id}");
        Assert.Contains($"action=\"{address}\"", page, StringComparison.Ordinal);
        Assert.Contains("name=\"Price\" value=\"129.90\"", page, StringComparison.Ordinal);
        var portion = stored.OptionGroups[0];
        await PressAsync(
        [
            .. ProductForm(category, new() { ["Name"] = "Lahmacun", ["Price"] = "129.90", ["Version"] = "1" }),
            .. Group("0", portion.Id, "Boy", "1", "1", ("1", portion.Options[1].Id, "Bir buçuk", "60,50"), ("n1", null, "Duble", "90"))
        ], address);
        var edited = await FindAsync("Lahmacun");
        Assert.Equal(129.90m, edited.Price);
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
        var version = Regex.Match(await PageAsync(PizzaForm), "name=\"Version\" value=\"(\\d+)\"").Groups[1].Value;

        await PressAsync(ProductForm(category, new() { ["Name"] = "İlk kişi", ["Price"] = "210", ["Version"] = version }), Pizza);
        // A sold-out press is no edit: it changes no version.
        await PressAsync([new("soldOut", "true")], $"{Pizza}/sold-out");

        var late = ProductForm(category, new() { ["Name"] = "Second person", ["Price"] = "220", ["Version"] = version });
        for (var press = 0; press < 2; press++)
        {
            var page = await BodyAsync(await PostAsync(late, Pizza));
            Assert.Contains("data-product-changed", page, StringComparison.Ordinal);
            Assert.Contains("value=\"Second person\"", page, StringComparison.Ordinal);
            Assert.Contains($"<a href=\"{PizzaForm.Replace("&", "&amp;", StringComparison.Ordinal)}\" target=\"_blank\"", page, StringComparison.Ordinal);
        }

        Assert.Equal(("İlk kişi", 210m), ((await PizzaAsync()).Name, (await PizzaAsync()).Price));
        Assert.Contains($"name=\"Version\" value=\"{int.Parse(version) + 1}\"", await PageAsync(PizzaForm), StringComparison.Ordinal);
    }

    /// <summary>A row names the product's options and its price, and its form shows the stored photo.</summary>
    [Fact]
    public async Task TheList_ShowsOptionNames_AndTheForm_TheStoredPhoto()
    {
        Seed();
        await using (var scope = _web.Services.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IProductPhotoService>().SaveAsync(_web.AlphaId, OwnChannelTestKit.Ayran, ProductPhotoTestKit.Photo(), Ct));
        var page = WebUtility.HtmlDecode(await PageAsync(Step));

        var (pizza, ayran) = (Row(page, OwnChannelTestKit.Pizza), Row(page, OwnChannelTestKit.Ayran));
        Assert.Contains($"Options: {string.Join(", ", (await PizzaAsync()).OptionGroups.Select(g => g.Name))}", pizza, StringComparison.Ordinal);
        Assert.Contains("₺200.00", pizza, StringComparison.Ordinal);
        Assert.DoesNotContain("Options:", ayran, StringComparison.Ordinal);

        // Only the open form has the photo, and it is the only form.
        var form = await PageAsync($"{Step}&product={OwnChannelTestKit.Ayran}");
        Assert.Single(Regex.Matches(form, "data-setup-form=\""));
        using var field = JsonDocument.Parse(WebUtility.HtmlDecode(Regex.Match(form, "data-product-photo=\"([^\"]+)\"").Groups[1].Value));
        var photo = await _owner.GetAsync(field.RootElement.GetProperty("stored").GetString()!);
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (photo.StatusCode, photo.Content.Headers.ContentType!.MediaType));
        Assert.Contains("immutable", photo.Headers.NonValidated["Cache-Control"].ToString(), StringComparison.Ordinal);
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

    /// <param name="live">The page is public, so the menu is the one customers order from.</param>
    private void Seed(bool live = false) => _web.Tenants.Seed(_web.AlphaId, db =>
    {
        db.CatalogCategories.Add(OwnChannelTestKit.Menu());
        if (live)
            db.OwnChannelSettings.Add(OwnChannelTestKit.Settings());
    });

    private static string Row(string page, Guid product) => Regex.Match(page, $"<li [^>]*data-product=\"{product}\".*?</li>", RegexOptions.Singleline).Value;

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
