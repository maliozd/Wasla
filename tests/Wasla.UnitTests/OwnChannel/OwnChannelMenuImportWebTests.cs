using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-425 and WAS-426 over HTTP: the restaurant fills its menu from Trendyol Go or an Excel file. The review page is sent back
/// with every field it has, as a browser does (<see cref="RenderedForm"/>). Trendyol Go is a scripted client with an invented
/// menu; no provider is called. Who reaches the pages is <see cref="OwnChannelPanelWebTests"/>.
/// </summary>
public sealed class OwnChannelMenuImportWebTests : IAsyncLifetime
{
    private const string Setup = "/own-channel";
    private const string Menu = $"{Setup}/menu";

    /// <summary>The setup page with the menu step open.</summary>
    private const string Step = $"{Setup}?step=menu";
    private const string Copy = $"{Menu}/import/trendyol-go";
    private const string Excel = $"{Menu}/import/excel";
    private const string Review = $"{Menu}/import/review";
    private const string Switch = "Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled";

    private readonly ScriptedMenuClient _provider = new();
    private TenantSessionWebHost _web = null!;
    private TenantSessionClient _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _provider.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(MenuOf(connection.StoreId)));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _owner?.Dispose();
        if (_web is not null)
            await _web.DisposeAsync();
    }

    // ---- The start ---------------------------------------------------------------------------------------------------

    /// <summary>The copy is offered with the switch and a connection only. Without either its address does not exist, and nothing is read.</summary>
    [Theory]
    [InlineData(null, true, false)]
    [InlineData("false", true, false)]
    [InlineData("true", false, false)]
    [InlineData("true", true, true)]
    public async Task TheCopy_IsThere_OnlyWithTheSwitchAndAConnection(string? enabled, bool connected, bool offered)
    {
        await StartAsync(enabled, connected);

        // With the copy it is the one large button and the other two are beside it. Without it the page starts with the first category.
        var start = await PageAsync(Step);
        Assert.Equal(offered, start.Contains("data-menu-start", StringComparison.Ordinal));
        Assert.Equal(offered, start.Contains($"href=\"{Copy}\"", StringComparison.Ordinal));
        Assert.Equal(offered, !start.Contains("data-setup-form=\"category-new\"", StringComparison.Ordinal));
        Assert.Contains($"href=\"{Excel}\"", start, StringComparison.Ordinal);
        Assert.Contains("data-setup-form=\"category-new\"", await PageAsync($"{Step}&typing=true"), StringComparison.Ordinal);
        Assert.Equal(0, _provider.Reads);

        Assert.Equal(offered ? HttpStatusCode.OK : HttpStatusCode.NotFound, (await _owner.GetAsync(Copy)).StatusCode);
        Assert.Equal(offered ? 1 : 0, _provider.Reads);

        // A menu with products keeps both imports as links under it.
        _web.Tenants.Seed(_web.AlphaId, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));
        var filled = await PageAsync(Step);
        Assert.DoesNotContain("data-menu-start", filled, StringComparison.Ordinal);
        Assert.Equal(offered, filled.Contains($"href=\"{Copy}\"", StringComparison.Ordinal));
        Assert.Contains($"href=\"{Excel}\"", filled, StringComparison.Ordinal);
    }

    /// <summary>A paused connection is no connection, and another platform's menu is never read.</summary>
    [Fact]
    public async Task OnlyAnActiveTrendyolGoConnection_Counts()
    {
        await StartAsync(connected: false);
        _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.AddRange(
            PlatformCommandTestKit.Connection(isActive: false), PlatformCommandTestKit.Connection(FoodPlatform.Yemeksepeti, storeId: "YS-1")));

        Assert.DoesNotContain(Copy, await PageAsync(Step), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync(Copy)).StatusCode);
        Assert.Equal(0, _provider.Reads);
    }

    // ---- From Trendyol Go to the menu --------------------------------------------------------------------------------

    /// <summary>The whole way: read, look, correct, approve, and then edit and remove a product like a typed one.</summary>
    [Fact]
    public async Task ACopy_IsReviewed_Corrected_Approved_AndEditedLikeATypedMenu()
    {
        await StartAsync();

        var page = await PageAsync(Copy);
        Assert.Contains("data-menu-import=\"TrendyolGo\"", page, StringComparison.Ordinal);
        Assert.Contains("Mixed &amp; spicy", WebUtility.HtmlDecode(page).Replace("&", "&amp;", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Empty(await CatalogAsync());
        var form = new RenderedForm(page, "data-import-review");
        Assert.Equal(["Karışık Pizza", "200.00", "Künefe", "120.00"], new[] { form["p0.name"], form["p0.price"], form["p2.name"], form["p2.price"] });
        // The mere option starts cleared, and so does the option that is off sale.
        Assert.Equal([true, true, true, false], Enumerable.Range(0, 4).Select(p => form.Has($"p{p}.add")));
        // Nothing is missing, so nothing is asked. The option that is off sale can be taken in, and nothing else of a group has a field.
        Assert.Empty(Questions(page));
        Assert.False(form.Has("g1.1.add"));
        Assert.DoesNotContain("name=\"g0.", page, StringComparison.Ordinal);
        Assert.Equal("Pizzalar", form["c0"]);
        Assert.Contains("Boy: the customer takes one.", PlainText(page), StringComparison.Ordinal);
        Assert.Contains("Add to the menu (3)", page, StringComparison.Ordinal);

        form["p0.name"] = "Karışık Pizza (30 cm)";
        form["p0.price"] = "219,90";
        form.Clear("p1.add");
        Assert.Equal(Setup, await PressAsync(form, "approve"));
        Assert.Contains("2 products were added to your menu. 2 products were left out of the list and not added.", await PageAsync(Setup), StringComparison.Ordinal);

        Assert.Equal(
            [
                "Pizzalar: Karışık Pizza (30 cm) 219.9 [Boy 1-1: Küçük 0, Büyük 50] [Sos 0-1: Acı 0]",
                "Tatlılar: Künefe 120 (sold out)"
            ],
            (await CatalogAsync()).Select(Describe));
        Assert.Equal("Mixed & spicy", (await CatalogAsync())[0].Products[0].Description);

        // A copied product is the restaurant's own: its form opens with its options, and its buttons work.
        var pizza = $"{Menu}/products/{(await CatalogAsync())[0].Products[0].Id}";
        var edit = new RenderedForm(await PageAsync($"{Step}&product={(await CatalogAsync())[0].Products[0].Id}"), $"action=\"{pizza}\"");
        edit["Price"] = "230";
        edit["Groups[0].Options[1].ExtraPrice"] = "60";
        Assert.StartsWith(Step, await PostAsync(pizza, edit.Press("save", "1")), StringComparison.Ordinal);
        Assert.Contains("230 [Boy 1-1: Küçük 0, Büyük 60]", Describe((await CatalogAsync())[0]), StringComparison.Ordinal);
        await PostAsync($"{pizza}/remove", [new("__RequestVerificationToken", edit["__RequestVerificationToken"])]);
        Assert.Equal(["Pizzalar: ", "Tatlılar: Künefe 120 (sold out)"], (await CatalogAsync()).Select(Describe));

        // Trendyol Go was read and never written.
        Assert.Equal((1, 0), (_provider.Reads, _provider.Writes));
    }

    /// <summary>The list belongs to the restaurant: its own connection is read, and its sealed list opens nowhere else.</summary>
    /// <summary>
    /// The list is only in the page until it is added, so nothing else that is sent stands beside it on a page that is published: no
    /// button that stops the page, and no card. They are back when the list is over.
    /// </summary>
    [Fact]
    public async Task OnAPublishedPage_TheListStandsAlone()
    {
        await StartAsync();
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            db.OwnChannelSettings.Add(OwnChannelTestKit.Settings());
            db.CatalogCategories.Add(OwnChannelTestKit.Menu());
        });

        var page = await PageAsync(Step);
        Assert.Contains("data-stop", page, StringComparison.Ordinal);
        Assert.Contains("data-share-card", page, StringComparison.Ordinal);

        page = await PageAsync(Copy);
        Assert.Contains("data-import-review", page, StringComparison.Ordinal);
        Assert.Contains("data-setup-step=\"Phone\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-stop", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-share-card", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherRestaurant_ReadsItsOwnMenu_AndCannotUseTheList()
    {
        await StartAsync();
        await OwnChannelTestKit.SetRightAsync(_web, _web.BetaId, true);
        _web.Tenants.Seed(_web.BetaId, db => db.PlatformConnections.Add(PlatformCommandTestKit.Connection(storeId: "STORE-B")));
        _web.SeedUser(_web.BetaId, "owner@beta.test", UserRole.Owner);
        using var beta = _web.Client(TenantSessionWebHost.BetaHost);
        await beta.LoginAsync("owner@beta.test");

        var mine = new RenderedForm(await PageAsync(Copy), "data-import-review");
        // No part of the request names a connection; a guess in the query changes nothing.
        var theirs = new RenderedForm(await BodyAsync(await beta.GetAsync($"{Copy}?connectionId={Guid.NewGuid()}&tenantId={_web.AlphaId}")), "data-import-review");
        Assert.Equal(("Karışık Pizza", "Beta Burger"), (mine["p0.name"], theirs["p0.name"]));
        Assert.Equal(["STORE-1", "STORE-B"], _provider.Calls.Select(c => c.StoreId));

        mine["__RequestVerificationToken"] = theirs["__RequestVerificationToken"];
        var answer = await beta.PostFormAsync(Review, mine.Press("action", "approve"));
        Assert.Equal(Step, answer.Headers.Location!.OriginalString);
        Assert.Contains("The list is no longer open", await BodyAsync(await beta.GetAsync(Step)), StringComparison.Ordinal);
        Assert.Empty(await CatalogAsync(_web.BetaId));
        Assert.Empty(await CatalogAsync());
    }

    [Theory]
    [InlineData("throttled", "too many requests")]
    [InlineData("unauthorized", "did not accept the connection")]
    [InlineData("empty", "Your Trendyol Go by Uber Eats menu has no products.")]
    [InlineData("huge", "too large to copy at once")]
    public async Task AMenuThatCannotBeCopied_LeadsBackWithItsReason(string what, string sentence)
    {
        await StartAsync();
        _provider.OnRead = _ => what switch
        {
            "throttled" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(PlatformCommandTestKit.Throttled)),
            "unauthorized" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(PlatformCommandTestKit.Unauthorized)),
            "empty" => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu([], [], [], []))),
            _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(LargeMenu(1001)))
        };

        var answer = await _owner.GetAsync(Copy);
        Assert.Equal(Step, answer.Headers.Location!.OriginalString);
        Assert.Contains(sentence, WebUtility.HtmlDecode(await PageAsync(Step)), StringComparison.Ordinal);
    }

    // ---- The review page ---------------------------------------------------------------------------------------------

    /// <summary>Everything that is missing is a question with its row, and one of them keeps everything out. Answered, all of it comes in.</summary>
    [Fact]
    public async Task AListWithMistakes_AddsNothing_UntilTheyAreCorrected()
    {
        await StartAsync();
        var page = await UploadAsync(MenuWorkbookTestFiles.Workbook(
            [
                MenuWorkbookTestFiles.ProductHeadings,
                ["Pizzalar", "Margarita", null, "1.250"],
                [null, "Ayran", null, 40],
                ["İçecekler", "Şalgam", new string('a', 1001), 30],
                ["İçecekler", "Kola", null, 50]
            ],
            [
                MenuWorkbookTestFiles.OptionHeadings,
                ["Kola", "Boy", "Küçük", "x", 2, 1],
                ["Kola", "Boy", "Büyük", 10, 2, 1],
                ["Lahmacun", "Boy", "Tek", 0]
            ]));

        Assert.Equal(["CategoryName", "ProductPrice", "ProductDescription", "GroupRule", "OptionPrices"], Questions(page));
        var text = WebUtility.HtmlDecode(page);
        foreach (var sentence in new[] { "Still missing: 5", "How much is Margarita?", "It says “1.250”", "Row 2 of the file", "Şalgam: the description is too long", "Row 4 of the file", "Must the customer choose “Boy”?", "How much does each “Boy” option add", "Row 2 of the options sheet", "Row 4 of the options sheet" })
            Assert.Contains(sentence, text, StringComparison.Ordinal);
        // What was written is still in the field of its question, and only there. A rule that cannot be followed is no answer.
        var form = new RenderedForm(page, "data-import-review");
        Assert.Equal(("1.250", "x"), (form["p0.price"], form["g0.0.extra"]));
        Assert.False(form.Has("g0.rule"));

        var refused = await ReviewAsync(form, "approve");
        Assert.Contains("Nothing was added. Fill in what is missing first.", refused, StringComparison.Ordinal);
        Assert.Contains("data-form-refused=\"true\"", refused, StringComparison.Ordinal);
        Assert.Empty(await CatalogAsync());

        form = new RenderedForm(refused, "data-import-review");
        (form["p0.price"], form["c1"], form["p2.description"], form["g0.0.extra"]) = ("125", "İçecekler", "Acılı", "0");
        form.Choose("g0.rule", "one");
        // A look again stores nothing and has nothing left to say.
        var good = await ReviewAsync(form, "check");
        Assert.Empty(Questions(good));
        Assert.Contains("Nothing is missing.", good, StringComparison.Ordinal);
        Assert.Empty(await CatalogAsync());
        Assert.Equal(Setup, await PressAsync(new RenderedForm(good, "data-import-review"), "approve"));
        // The two categories of one name are one.
        Assert.Equal(
            ["Pizzalar: Margarita 125", "İçecekler: Ayran 40; Şalgam 30; Kola 50 [Boy 1-1: Küçük 0, Büyük 10]"],
            (await CatalogAsync()).Select(Describe));
    }

    /// <summary>Each answer about the choice is a rule the customer can follow; the numbers are for who wants others.</summary>
    [Theory]
    [InlineData("one", null, null, "1-1")]
    [InlineData("optional", null, null, "0-2")]
    [InlineData("other", "1", "2", "1-2")]
    [InlineData("other", "2", "1", null)]
    [InlineData("other", "", "", null)]
    [InlineData("other", "1", "3", null)]
    public async Task TheAnswerAboutTheChoice_BecomesTheRule(string answer, string? min, string? max, string? rule)
    {
        await StartAsync();
        _provider.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(
            [new("s1", "Pizzalar", PlatformSaleStatus.Active, ["1", "2"])],
            [new("1", "Margarita", PlatformSaleStatus.Active, [], ["g1"], null, 150m), new("2", "Karışık", PlatformSaleStatus.Active, [], ["g1"], null, 200m)],
            [],
            [new("g1", "Boy", PlatformSaleStatus.Active, [new("5", "Küçük", PlatformSaleStatus.Active, 0m), new("6", "Büyük", PlatformSaleStatus.Active, 50m), new("7", "Dev", PlatformSaleStatus.Passive, 90m)])])));

        var page = await PageAsync(Copy);
        // One question for both products, in words, with the two numbers out of the way.
        Assert.Equal(["GroupRule"], Questions(page));
        Assert.Contains("Products: Margarita, Karışık", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        var form = new RenderedForm(page, "data-import-review");
        form.Choose("g0.rule", answer);
        (form["g0.min"], form["g0.max"]) = (min ?? "", max ?? "");

        var answered = await ReviewAsync(form, "check");
        Assert.Equal(rule is null ? ["GroupRule"] : [], Questions(answered));
        form = new RenderedForm(answered, "data-import-review");
        Assert.Equal(answer, form["g0.rule"]);
        if (rule is null)
        {
            Assert.Contains("These two numbers do not fit.", answered, StringComparison.Ordinal);
            return;
        }

        await PressAsync(form, "approve");
        Assert.Equal([$"Pizzalar: Margarita 150 [Boy {rule}: Küçük 0, Büyük 50]; Karışık 200 [Boy {rule}: Küçük 0, Büyük 50]"], (await CatalogAsync()).Select(Describe));
    }

    /// <summary>What is off sale is named, stays out, and comes in with one tick. What was lowered for it is raised again.</summary>
    [Fact]
    public async Task OptionsOffSale_StayOut_UntilTheRestaurantTakesThemIn()
    {
        await StartAsync();
        _provider.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(
            [new("s1", "Pizzalar", PlatformSaleStatus.Active, ["1"])],
            [new("1", "Margarita", PlatformSaleStatus.Active, [], ["g1", "g2", "g3", "g4"], null, 150m)],
            [],
            [
                new("g1", "Ek", PlatformSaleStatus.Active, [new("5", "Peynir", PlatformSaleStatus.Active, 20m), new("6", "Mısır", PlatformSaleStatus.Passive, 10m)], 0, 2),
                new("g2", "Sos", PlatformSaleStatus.Passive, [new("7", "Acı", PlatformSaleStatus.Active, 0m)], 0, 1),
                new("g3", "Kenar", PlatformSaleStatus.Active, [new("8", "İnce", PlatformSaleStatus.Passive, 0m), new("9", "Dolgulu", PlatformSaleStatus.Passive, 30m)])
            ])));

        var page = await PageAsync(Copy);
        // Said once, in words. The third group's options are not among them, because its question is about them.
        Assert.Contains("Mısır, Sos: off sale on Trendyol Go by Uber Eats, so not added to your menu.", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        // No option of the third group is on sale, and the menu does not describe the fourth one: each is asked about.
        Assert.Equal(["GroupOptions", "GroupRule", "GroupEmpty"], Questions(page));
        var form = new RenderedForm(page, "data-import-review");
        form.Clear("g3.add");
        form.Check("g0.1.add");
        form.Check("g1.add");
        form.Check("g2.1.add");
        form.Choose("g2.rule", "optional");
        await PressAsync(form, "approve");
        Assert.Equal(["Pizzalar: Margarita 150 [Ek 0-2: Peynir 20, Mısır 10] [Sos 0-1: Acı 0] [Kenar 0-1: Dolgulu 30]"], (await CatalogAsync()).Select(Describe));
    }

    /// <summary>A question of a product that is left out waits hidden with its field, and is back when the product is taken back.</summary>
    [Fact]
    public async Task AProductThatIsLeftOut_StaysInTheList_AndItsQuestionWaits()
    {
        await StartAsync();
        var form = new RenderedForm(await UploadAsync(MenuWorkbookTestFiles.Workbook([MenuWorkbookTestFiles.ProductHeadings, ["A", "Çorba", null, null], ["A", "Pilav", null, 80]])), "data-import-review");
        form.Clear("p0.add");

        var without = await ReviewAsync(form, "check");
        Assert.Empty(Questions(without));
        Assert.Matches("<details[^>]* hidden[^>]* data-questions", Regex.Replace(without, "hidden=\"hidden\"", "hidden"));
        Assert.Contains("id=\"p0\"", without, StringComparison.Ordinal);
        form = new RenderedForm(without, "data-import-review");
        form.Check("p0.add");
        var back = await ReviewAsync(form, "check");
        Assert.Equal(["ProductPrice"], Questions(back));
        form = new RenderedForm(back, "data-import-review") { ["p0.price"] = "60" };
        await PressAsync(form, "approve");
        Assert.Equal(["A: Çorba 60; Pilav 80"], (await CatalogAsync()).Select(Describe));
    }

    /// <summary>One press clears what has a mistake; it is the restaurant's press, never Wasla's.</summary>
    [Fact]
    public async Task WhatNeedsACorrection_CanBeLeftOutInOnePress()
    {
        await StartAsync();
        var page = await UploadAsync(MenuWorkbookTestFiles.Workbook(
            [MenuWorkbookTestFiles.ProductHeadings, ["A", "Çorba", null, null], ["A", "Pilav", null, 80], ["A", "Kola", null, 50]],
            [MenuWorkbookTestFiles.OptionHeadings, ["Kola", "Boy", "", 0]]));

        var form = new RenderedForm(await ReviewAsync(new RenderedForm(page, "data-import-review"), "without-problems"), "data-import-review");
        Assert.Equal([false, true, false], Enumerable.Range(0, 3).Select(p => form.Has($"p{p}.add")));

        // With nothing selected there is nothing to approve.
        form.Clear("p1.add");
        form = new RenderedForm(await NothingSelectedAsync(form), "data-import-review");
        form.Check("p1.add");
        await PressAsync(form, "approve");
        Assert.Equal(["A: Pilav 80"], (await CatalogAsync()).Select(Describe));

        async Task<string> NothingSelectedAsync(RenderedForm empty)
        {
            var answer = await ReviewAsync(empty, "approve");
            Assert.Contains("Nothing was added. There is no product left to add.", answer, StringComparison.Ordinal);
            return answer;
        }
    }

    /// <summary>A name that is taken is asked about. The product that is there never changes, whatever the answer.</summary>
    [Fact]
    public async Task ATakenName_IsAskedAbout_AndTheExistingProductStays()
    {
        await StartAsync();
        _web.Tenants.Seed(_web.AlphaId, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));
        var file = MenuWorkbookTestFiles.Workbook([MenuWorkbookTestFiles.ProductHeadings, ["MENÜ", "AYRAN", "Yeni", 55], ["Menü", "Kola", null, 50], ["Menü", "kola ", null, 60]]);

        var page = await UploadAsync(file);
        Assert.Equal(["SameName", "SameName"], Problems(page));
        Assert.Contains("This category is already in your menu", page, StringComparison.Ordinal);
        var form = new RenderedForm(page, "data-import-review");
        Assert.Equal([false, true, false], Enumerable.Range(0, 3).Select(p => form.Has($"p{p}.add")));
        await PressAsync(form, "approve");
        Assert.Equal("Menü: Karışık Pizza 200 [Boy 1-1: Küçük 0, Büyük 50] [Ek 0-1: Ek peynir 30]; Ayran 40; Kola 50", Describe(Assert.Single(await CatalogAsync())));

        // Selected again, it comes as a second product. A name that is typed anew and taken as well is a new question.
        form = new RenderedForm(await UploadAsync(file), "data-import-review");
        form.Check("p0.add");
        form.Check("p2.add");
        form["p2.name"] = "Karışık Pizza";
        var asked = await ReviewAsync(form, "approve");
        Assert.Contains("1 products have a name that is already in your menu", asked, StringComparison.Ordinal);
        form = new RenderedForm(asked, "data-import-review");
        Assert.Equal([true, false, false], Enumerable.Range(0, 3).Select(p => form.Has($"p{p}.add")));
        await PressAsync(form, "approve");
        var products = Assert.Single(await CatalogAsync()).Products;
        Assert.Equal([40m, 55m], products.Where(p => p.Name is "Ayran" or "AYRAN").Select(p => p.Price));
        Assert.Equal(OwnChannelTestKit.Ayran, products.First(p => p.Name == "Ayran").Id);
    }

    /// <summary>The page approves once: a second press, a second tab and a reload of the request bring nothing twice.</summary>
    [Fact]
    public async Task ASecondApproval_OfTheSameList_AddsNothing()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");

        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _owner.PostFormAsync(Review, form.Press("action", "approve"))));
        Assert.All(answers, a => Assert.Equal(Setup, a.Headers.Location!.OriginalString));
        Assert.Equal(3, (await CatalogAsync()).Sum(c => c.Products.Count));

        // The other tab changed its copy of the list first. It is still the same list.
        form["p0.name"] = "Başka ad";
        Assert.Equal(Setup, await PressAsync(form, "approve"));
        Assert.Contains("already added to your menu. It was not added a second time.", await PageAsync(Setup), StringComparison.Ordinal);
        Assert.Equal(3, (await CatalogAsync()).Sum(c => c.Products.Count));
        // A new copy is a new list, and every name on it is taken.
        Assert.Equal(3, Problems(await PageAsync(Copy)).Count(p => p == "SameName"));
    }

    /// <summary>The restaurant writes what the platform's menu does not have into the same list. Its price is its own: a percentage leaves it as it is.</summary>
    [Fact]
    public async Task ProductsAndCategories_CanBeWrittenIntoTheList()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");

        // A refused product keeps what was typed, and its sentence is at it.
        (form["n0.name"], form["n0.price"], form["n0.description"]) = ("Lahmacun", "bir", "İnce");
        var page = await ReviewAsync(form, "product-0");
        Assert.Contains("id=\"new-0-error\"", page, StringComparison.Ordinal);
        form = new RenderedForm(page, "data-import-review");
        Assert.Equal(("Lahmacun", "bir", "İnce"), (form["n0.name"], form["n0.price"], form["n0.description"]));

        form["n0.price"] = "90";
        form = new RenderedForm(await ReviewAsync(form, "product-0"), "data-import-review");
        Assert.Equal(("Lahmacun", "90", ""), (form["p4.name"], form["p4.price"], form["n0.name"]));

        // A category's name that is in the list already is refused; a new one asks for its first product.
        form["n.category"] = "pizzalar";
        page = await ReviewAsync(form, "category");
        Assert.Contains("There is already a “Pizzalar” category.", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        form = new RenderedForm(page, "data-import-review") { ["n.category"] = "İçecekler" };
        page = await ReviewAsync(form, "category");
        var drinks = Assert.Single(Regex.Matches(page, "open=\"open\" data-import-new=\"product-(\\d+)\"")).Groups[1].Value;
        form = new RenderedForm(page, "data-import-review");

        (form["percent"], form["direction"]) = ("10", "down");
        form = new RenderedForm(await ReviewAsync(form, "percent"), "data-import-review");
        Assert.Equal(("180.00", "90"), (form["p0.price"], form["p4.price"]));

        // What is written and not added yet stays over every press, and the approval takes it in.
        (form[$"n{drinks}.name"], form[$"n{drinks}.price"]) = ("Ayran", "40");
        form = new RenderedForm(await ReviewAsync(form, "check"), "data-import-review");
        Assert.Equal("Ayran", form[$"n{drinks}.name"]);
        Assert.Equal(Setup, await PressAsync(form, "approve"));
        // The written product stands in its category, and the categories keep the list's order.
        Assert.Equal(
            [
                "Pizzalar: Karışık Pizza 180 [Boy 1-1: Küçük 0, Büyük 45] [Sos 0-1: Acı 0]; Margarita 135 [Boy 1-1: Küçük 0, Büyük 45]; Lahmacun 90",
                "Tatlılar: Künefe 108 (sold out)",
                "İçecekler: Ayran 40"
            ],
            (await CatalogAsync()).Select(Describe));
    }

    /// <summary>A product that was written and is not complete stops the approval, so that it is not lost. An empty category is not stored.</summary>
    [Fact]
    public async Task AnUnfinishedProduct_StopsTheApproval_AndAnEmptyCategoryIsNotStored()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review") { ["n.category"] = "İçecekler" };
        form = new RenderedForm(await ReviewAsync(form, "category"), "data-import-review") { ["n1.name"] = "Sütlaç" };

        var page = await ReviewAsync(form, "approve");
        Assert.Contains("id=\"new-1-error\"", page, StringComparison.Ordinal);
        Assert.Empty(await CatalogAsync());

        form = new RenderedForm(page, "data-import-review") { ["n1.name"] = "" };
        await PressAsync(form, "approve");
        Assert.Equal(["Pizzalar", "Tatlılar"], (await CatalogAsync()).Select(c => c.Name));
    }

    /// <summary>A failure in the middle of storing leaves no half menu, and the same page can approve again.</summary>
    [Fact]
    public async Task AnInterruptedApproval_LeavesNothing()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");
        _web.Tenants.Execute(_web.AlphaId, "CREATE TRIGGER \"Interrupted\" BEFORE INSERT ON \"CatalogOptions\" WHEN NEW.\"Name\" = 'Büyük' BEGIN SELECT RAISE(ABORT, 'interrupted'); END");

        Assert.Equal(HttpStatusCode.InternalServerError, (await _owner.PostFormAsync(Review, form.Press("action", "approve"))).StatusCode);
        Assert.Equal((0, 0), await StoredAsync());

        _web.Tenants.Execute(_web.AlphaId, "DROP TRIGGER \"Interrupted\"");
        await PressAsync(form, "approve");
        Assert.Equal((2, 3), await StoredAsync());
    }

    /// <summary>Every change starts from the price that was read: pressed twice it is one change, and 0 brings the prices back.</summary>
    [Fact]
    public async Task APercentage_ChangesEveryPrice_FromTheOneThatWasRead()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");
        form["p1.price"] = "99";

        (form["percent"], form["direction"]) = ("10", "down");
        for (var press = 0; press < 2; press++)
        {
            var page = await ReviewAsync(form, "percent");
            form = new RenderedForm(page, "data-import-review");
            Assert.Equal(["180.00", "135.00", "108.00"], Enumerable.Range(0, 3).Select(p => form[$"p{p}.price"]));
            Assert.Equal(("down", "10.00", "-10"), (form["direction"], form["percent"], form["applied"]));
            Assert.Contains("Price on the platform: ₺200.00", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        }

        // The option prices follow as well, those without a field too.
        await PressAsync(form, "approve");
        Assert.Contains("Karışık Pizza 180 [Boy 1-1: Küçük 0, Büyük 45]", Describe((await CatalogAsync())[0]), StringComparison.Ordinal);

        form["percent"] = "0";
        Assert.Equal("200.00", new RenderedForm(await ReviewAsync(form, "percent"), "data-import-review")["p0.price"]);
        foreach (var wrong in new[] { "", "100", "-5", "on" })
        {
            form["percent"] = wrong;
            var page = await ReviewAsync(form, "percent");
            Assert.Contains("Write a number from 0 to 99.", page, StringComparison.Ordinal);
            Assert.Equal((wrong, "180.00"), (new RenderedForm(page, "data-import-review")["percent"], new RenderedForm(page, "data-import-review")["p0.price"]));
        }
    }

    /// <summary>A part of the page is never taken for products the restaurant left out, and a changed list is no list.</summary>
    [Fact]
    public async Task ACutOrChangedRequest_StoresNothing()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");
        var whole = form.Press("action", "approve");

        foreach (var missing in new[] { "p2.name", "p3.price" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostFormAsync(Review, whole.Where(f => f.Key != missing))).StatusCode);
        var asked = new RenderedForm(await UploadAsync(MenuWorkbookTestFiles.Workbook(
            [MenuWorkbookTestFiles.ProductHeadings, [null, "Kola", new string('a', 1001), null]],
            [MenuWorkbookTestFiles.OptionHeadings, ["Kola", "Boy", "", "x", 2, 1]])), "data-import-review").Press("action", "check");
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostFormAsync(Review, asked)).StatusCode);
        foreach (var missing in new[] { "c0", "p0.price", "p0.description", "g0.min", "g0.max", "g0.0.name", "g0.0.extra" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostFormAsync(Review, asked.Where(f => f.Key != missing))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostFormAsync(Review, form.Press("action", "something"))).StatusCode);

        var list = form["list"];
        foreach (var changed in new[] { "", "x", list[..^2] + (list[^2] == 'A' ? "B" : "A") + list[^1] })
        {
            form["list"] = changed;
            Assert.Equal(Step, await PressAsync(form, "approve"));
            Assert.Contains("The list is no longer open and nothing was added", await PageAsync(Step), StringComparison.Ordinal);
        }

        Assert.Empty(await CatalogAsync());
    }

    /// <summary>
    /// What a tab kept (menu-import-kept.js) opens the review again in the language of now: the same list with everything that
    /// was typed, chosen and answered, also a change of the prices that is not applied yet. Nothing is read a second time.
    /// </summary>
    [Fact]
    public async Task WhatTheTabKept_OpensTheSameReview_InTheNewLanguage()
    {
        await StartAsync();
        var form = new RenderedForm(await UploadAsync(MenuWorkbookTestFiles.Workbook(
            [MenuWorkbookTestFiles.ProductHeadings, ["Tatlı", "Künefe", null, 120], ["Tatlı", "Sütlaç", null, null], ["Tatlı", "Baklava", null, 200]],
            [MenuWorkbookTestFiles.OptionHeadings, ["Künefe", "Boy", "Küçük", 0, null, null], ["Künefe", "Boy", "Büyük", 50, null, null]])), "data-import-review");
        (form["percent"], form["direction"]) = ("10", "down");
        form = new RenderedForm(await ReviewAsync(form, "percent"), "data-import-review");
        (form["p0.name"], form["p1.price"], form["percent"], form["direction"]) = ("Künefe (2 kişilik)", "85,5", "15", "up");
        form.Clear("p2.add");

        await _owner.GetAsync("/culture/set?culture=ru-RU");
        var waiting = await PageAsync(Review);
        Assert.Contains($"data-lost=\"{Review}?lost=True\"", waiting, StringComparison.Ordinal);
        Assert.Contains("menu-import-kept.js", waiting, StringComparison.Ordinal);
        var restore = new RenderedForm(waiting, "data-import-restore");
        Assert.Equal("restore", restore["action"]);
        form["__RequestVerificationToken"] = restore["__RequestVerificationToken"];

        var page = await ReviewAsync(form, "restore");
        Assert.Contains("<html lang=\"ru-RU\"", page, StringComparison.Ordinal);
        Assert.Contains("menu-import-kept.js", page, StringComparison.Ordinal);
        var again = new RenderedForm(page, "data-import-review");
        Assert.Equal(Kept(form), Kept(again));
        Assert.Equal(("108.00", "85,5", "-10", "15", "up"), (again["p0.price"], again["p1.price"], again["applied"], again["percent"], again["direction"]));
        Assert.False(again.Has("p2.add"));
        Assert.Empty(await CatalogAsync());

        static List<KeyValuePair<string, string>> Kept(RenderedForm form) => form.Press("x", "x").Where(f => f.Key != "__RequestVerificationToken").OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What cannot be opened ends at the menu with its sentence, never on an error page: nothing kept, a part missing, a changed
    /// list, and the list of somebody else who used this browser before. The menu then tells the tab to forget it.
    /// </summary>
    [Fact]
    public async Task WhatCannotBeOpenedAgain_LeadsToTheMenu_AndIsForgotten()
    {
        await StartAsync();
        _web.SeedUser(_web.AlphaId, "manager@example.test", UserRole.Manager);
        using var manager = _web.Client(TenantSessionWebHost.AlphaHost);
        await manager.LoginAsync("manager@example.test");
        Assert.DoesNotContain("data-import-over", await PageAsync(Setup), StringComparison.Ordinal);

        await AssertLostAsync(_owner, await _owner.GetAsync($"{Review}?lost=True"));
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");
        var kept = form.Press("action", "restore");
        await AssertLostAsync(_owner, await _owner.PostFormAsync(Review, kept.Where(f => f.Key != "p2.name")));
        await AssertLostAsync(_owner, await _owner.PostFormAsync(Review, kept.Where(f => f.Key != "list")));

        form["__RequestVerificationToken"] = new RenderedForm(await BodyAsync(await manager.GetAsync(Review)), "data-import-restore")["__RequestVerificationToken"];
        foreach (var action in new[] { "restore", "approve" })
            await AssertLostAsync(manager, await manager.PostFormAsync(Review, form.Press("action", action)));
        Assert.Empty(await CatalogAsync());

        static async Task AssertLostAsync(TenantSessionClient client, HttpResponseMessage answer)
        {
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Equal(Step, answer.Headers.Location!.OriginalString);
            var menu = await BodyAsync(await client.GetAsync(Step));
            Assert.Contains("The list is no longer open and nothing was added", menu, StringComparison.Ordinal);
            Assert.Contains("data-import-over", menu, StringComparison.Ordinal);
            // Said once: a later visit does not touch a list that is under review by then.
            Assert.DoesNotContain("data-import-over", await BodyAsync(await client.GetAsync(Step)), StringComparison.Ordinal);
        }
    }

    /// <summary>The list that was added is forgotten. A tab that still has it can open it, and adds nothing twice.</summary>
    [Fact]
    public async Task AnAddedList_IsForgotten_AndAddsNothingTwice()
    {
        await StartAsync();
        var form = new RenderedForm(await PageAsync(Copy), "data-import-review");
        await PressAsync(form, "approve");
        Assert.Contains("data-import-over", await PageAsync(Setup), StringComparison.Ordinal);

        var again = new RenderedForm(await ReviewAsync(form, "restore"), "data-import-review");
        await PressAsync(again, "approve");
        var menu = await PageAsync(Setup);
        Assert.Contains("already added to your menu. It was not added a second time.", menu, StringComparison.Ordinal);
        Assert.Contains("data-import-over", menu, StringComparison.Ordinal);
        Assert.Equal(3, (await CatalogAsync()).Sum(c => c.Products.Count));
    }

    [Fact]
    public async Task AManager_CanCopyAndApprove()
    {
        await StartAsync();
        _web.SeedUser(_web.AlphaId, "manager@example.test", UserRole.Manager);
        using var manager = _web.Client(TenantSessionWebHost.AlphaHost);
        await manager.LoginAsync("manager@example.test");

        var form = new RenderedForm(await BodyAsync(await manager.GetAsync(Copy)), "data-import-review");
        Assert.Equal(HttpStatusCode.Redirect, (await manager.PostFormAsync(Review, form.Press("action", "approve"))).StatusCode);
        Assert.Equal(3, (await CatalogAsync()).Sum(c => c.Products.Count));
    }

    // ---- Limits and files --------------------------------------------------------------------------------------------

    /// <summary>A menu of the channel's own size, with the platform's shared option groups, in one approval.</summary>
    [Fact]
    public async Task ALargeMenu_IsReviewedAndStoredWhole()
    {
        await StartAsync();
        _provider.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(LargeMenu(500)));

        var page = await PageAsync(Copy);
        var form = new RenderedForm(page, "data-import-review");
        // Nginx takes 8 MB for a request and ASP.NET Core 4 MB for a field.
        Assert.InRange(form["list"].Length, 1, 1_000_000);
        Assert.InRange(KeptLength(form), 1, MostKept);
        await PressAsync(form, "approve");

        var catalog = await CatalogAsync();
        Assert.Equal((50, 500, 500 * 4 * 10), (catalog.Count, catalog.Sum(c => c.Products.Count), catalog.SelectMany(c => c.Products).SelectMany(p => p.OptionGroups).Sum(g => g.Options.Count)));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"Ürün {i * 50}"), catalog[0].Products.Select(p => p.Name));

        // The menu is full now: one more product, and one more category, are refused with the numbers.
        form = new RenderedForm(await UploadAsync(MenuWorkbookTestFiles.Workbook([MenuWorkbookTestFiles.ProductHeadings, ["Yeni", "Bir fazla", null, 5]])), "data-import-review");
        var refused = WebUtility.HtmlDecode(await ReviewAsync(form, "approve"));
        Assert.Contains("The menu can have at most 500 products; it has 500 now and the list has 1.", refused, StringComparison.Ordinal);
        Assert.Contains("The menu can have at most 50 categories; it has 50 now.", refused, StringComparison.Ordinal);
        Assert.Equal(500, (await CatalogAsync()).Sum(c => c.Products.Count));
    }

    /// <summary>A file with the most rows fits the form limits; the page that asks for all its fields can be sent back.</summary>
    [Fact]
    public async Task TheLargestFile_CanBeSentBack()
    {
        await StartAsync();
        var groups = Enumerable.Range(0, 100).SelectMany(g => Enumerable.Range(0, 50).Select(o => new object?[] { $"Ürün {g}", "Ek", $"Seçenek {o}", "x" }));
        var page = await UploadAsync(MenuWorkbookTestFiles.Workbook(
            [MenuWorkbookTestFiles.ProductHeadings, .. Enumerable.Range(0, 1000).Select(i => new object?[] { $"Kategori {i % 20}", $"Ürün {i}", new string('a', 300), 10 + i })],
            [MenuWorkbookTestFiles.OptionHeadings, .. groups]));

        var form = new RenderedForm(page, "data-import-review");
        Assert.InRange(form.Count, 1000 * 3 + 5000 * 2, int.MaxValue);
        Assert.InRange(KeptLength(form), 1, MostKept);
        Assert.Equal(form.Count, new RenderedForm(await ReviewAsync(form, "restore"), "data-import-review").Count);
        var answer = WebUtility.HtmlDecode(await ReviewAsync(form, "approve"));
        Assert.Contains("The menu can have at most 500 products; it has 0 now and the list has 1000.", answer, StringComparison.Ordinal);
        Assert.Equal(Enumerable.Repeat("OptionPrices", 100), Questions(answer));
        Assert.Empty(await CatalogAsync());
    }

    [Fact]
    public async Task AFileThatIsNoMenu_IsRefusedWithASentence()
    {
        await StartAsync();
        async Task RefusedAsync(byte[]? file, string sentence)
        {
            var page = WebUtility.HtmlDecode(await UploadAsync(file));
            Assert.Contains(sentence, page, StringComparison.Ordinal);
            Assert.Contains("data-import-upload", page, StringComparison.Ordinal);
        }

        await RefusedAsync(null, "Choose a file.");
        await RefusedAsync([], "Choose a file.");
        await RefusedAsync("a;b;c"u8.ToArray(), "This is not an Excel file");
        await RefusedAsync([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0], "old Excel format");
        await RefusedAsync(MenuWorkbookTestFiles.Package("<worksheet/>", more: ("xl/vbaProject.bin", [1])), "contains macros");
        await RefusedAsync(MenuWorkbookTestFiles.Template("tr-TR")[..2000], "The file is damaged");
        await RefusedAsync(MenuWorkbookTestFiles.Workbook([["x"]]), "does not have the template's headings");
        await RefusedAsync(MenuWorkbookTestFiles.Template("tr-TR"), "has no products");
        await RefusedAsync(new byte[5 * 1024 * 1024 + 1], "It can be at most 5 MB");
        Assert.Empty(await CatalogAsync());
    }

    /// <summary>The template downloads in the panel's language; filled, it goes in. A text that looks like a formula or a tag stays a text.</summary>
    [Fact]
    public async Task TheTemplate_ComesInThePanelsLanguage_AndGoesBackFilled()
    {
        await StartAsync();
        var (names, files) = (new List<string>(), new List<byte[]>());
        foreach (var culture in new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" })
        {
            _owner.Cookies[".AspNetCore.Culture"] = $"c%3D{culture}%7Cuic%3D{culture}";
            var answer = await _owner.GetAsync($"{Excel}/template");
            Assert.Equal(("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "attachment"),
                (answer.Content.Headers.ContentType!.MediaType, answer.Content.Headers.ContentDisposition!.DispositionType));
            names.Add(answer.Content.Headers.ContentDisposition.FileNameStar ?? answer.Content.Headers.ContentDisposition.FileName!);
            files.Add(await answer.Content.ReadAsByteArrayAsync(Ct));
        }

        Assert.All(names, n => Assert.EndsWith(".xlsx", n.Trim('"'), StringComparison.Ordinal));
        Assert.Equal(4, files.Select(Convert.ToBase64String).Distinct().Count());
        _owner.Cookies.Remove(".AspNetCore.Culture");

        var page = await UploadAsync(MenuWorkbookTestFiles.Fill(files[2],
            [["<b>Pizzalar</b>", "=1+1", "<script>alert(1)</script>", "129,90"]], [["=1+1", "@Boy", "-Tek", "0"]]));
        Assert.DoesNotContain("<script>alert(1)", page, StringComparison.Ordinal);
        await PressAsync(new RenderedForm(page, "data-import-review"), "approve");
        Assert.Equal(["<b>Pizzalar</b>: =1+1 129.9 [@Boy 0-1: -Tek 0]"], (await CatalogAsync()).Select(Describe));
        Assert.Equal(0, _provider.Reads);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    private async Task StartAsync(string? enabled = "true", bool connected = true)
    {
        _web = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { [Switch] = enabled },
            configureServices: services =>
            {
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(_provider);
            });
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        if (connected)
            _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Add(PlatformCommandTestKit.Connection()));
        _web.SeedUser(_web.AlphaId, "owner@example.test", UserRole.Owner);
        _owner = _web.Client(TenantSessionWebHost.AlphaHost);
        await _owner.LoginAsync("owner@example.test");
    }

    /// <summary>
    /// Two sections: a pizza with a size and a sauce, a pizza, and in the closed section a dessert. "Büyük boy" is an option
    /// only, and one sauce is off sale.
    /// </summary>
    private static PlatformMenu MenuOf(string store) => store != "STORE-1"
        ? new PlatformMenu([new("s1", "Burgerler", PlatformSaleStatus.Active, ["1"])], [new("1", "Beta Burger", PlatformSaleStatus.Active, [], [], null, 90m)], [], [])
        : new PlatformMenu(
            [new("s1", "Pizzalar", PlatformSaleStatus.Active, ["1", "2"]), new("s2", "Tatlılar", PlatformSaleStatus.Passive, ["3"])],
            [
                new("1", "Karışık Pizza", PlatformSaleStatus.Active, [], ["g1", "g2"], "Mixed & spicy", 200m),
                new("2", "Margarita", PlatformSaleStatus.Active, [], ["g1"], null, 150m),
                new("3", "Künefe", PlatformSaleStatus.Active, [], [], null, 120m),
                new("4", "Büyük", PlatformSaleStatus.Active, [], [], null, 50m)
            ],
            [],
            [
                new("g1", "Boy", PlatformSaleStatus.Active, [new("5", "Küçük", PlatformSaleStatus.Active, 0m), new("4", "Büyük", PlatformSaleStatus.Active, 50m)], 1, 1),
                new("g2", "Sos", PlatformSaleStatus.Active, [new("6", "Acı", PlatformSaleStatus.Active, 0m), new("7", "Tatlı", PlatformSaleStatus.Passive, 5m)], 0, 1)
            ]);

    /// <summary>Products in 50 sections, four shared groups of ten options with each.</summary>
    private static PlatformMenu LargeMenu(int products) => new(
        Enumerable.Range(0, 50).Select(s => new PlatformMenuSection($"s{s}", $"Bölüm {s}", PlatformSaleStatus.Active, Enumerable.Range(0, products).Where(p => p % 50 == s).Select(p => $"{p}").ToList())).ToList(),
        Enumerable.Range(0, products).Select(p => new PlatformMenuProduct($"{p}", $"Ürün {p}", PlatformSaleStatus.Active, [], Enumerable.Range(0, 4).Select(g => $"g{(p + g) % 40}").ToList(), $"Açıklama {p}", 100m + p)).ToList(),
        [],
        Enumerable.Range(0, 40).Select(g => new PlatformMenuModifierGroup($"g{g}", $"Grup {g}", PlatformSaleStatus.Active,
            Enumerable.Range(0, 10).Select(o => new PlatformMenuModifierOption($"o{g}-{o}", $"Seçenek {o}", PlatformSaleStatus.Active, o)).ToList(), 0, 3)).ToList());

    private static string Describe(CatalogCategoryView category) => $"{category.Name}: " + string.Join("; ", category.Products.Select(p =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.Name} {p.Price:0.##}{(p.IsSoldOut ? " (sold out)" : "")}") + string.Concat(p.OptionGroups.Select(g =>
            $" [{g.Name} {g.MinChoices}-{g.MaxChoices}: {string.Join(", ", g.Options.Select(o => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{o.Name} {o.ExtraPrice:0.##}")))}]"))));

    /// <summary>The questions that wait for an answer.</summary>
    private static List<string> Questions(string page) => Regex.Matches(page, "data-question=\"([A-Za-z]+)\"[^>]* data-open=\"true\"").Select(m => m.Groups[1].Value).ToList();

    private static string PlainText(string page) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(page, "<[^>]+>", "")), "\\s+", " ");

    private static List<string> Problems(string page) => Regex.Matches(page, "data-problem=\"([A-Za-z]+)\"").Select(m => m.Groups[1].Value).ToList();

    /// <summary>The smallest browser limit for a tab: Safari's 5 MB, at two bytes a character. What does not fit is not kept.</summary>
    private const int MostKept = 2_500_000;

    /// <summary>The characters a tab keeps of the page: its fields as JSON (menu-import-kept.js).</summary>
    private static int KeptLength(RenderedForm form) => JsonSerializer.Serialize(
        form.Press("top", "0").Select(f => new[] { f.Key, f.Value }), new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length;

    /// <summary>Presses a button that looks at the list again, and returns the page.</summary>
    private async Task<string> ReviewAsync(RenderedForm form, string action)
    {
        var answer = await _owner.PostFormAsync(Review, form.Press("action", action));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return await BodyAsync(answer);
    }

    private Task<string> PressAsync(RenderedForm form, string action) => PostAsync(Review, form.Press("action", action));

    private async Task<string> PostAsync(string path, IEnumerable<KeyValuePair<string, string>> form)
    {
        var answer = await _owner.PostFormAsync(path, form);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    private async Task<string> UploadAsync(byte[]? file)
    {
        using var content = new MultipartFormDataContent { { new StringContent(await _owner.AntiforgeryTokenAsync(Excel)), "__RequestVerificationToken" } };
        if (file is not null)
        {
            var part = new ByteArrayContent(file);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(part, "file", "menu.xlsx");
        }

        var answer = await _owner.SendAsync(HttpMethod.Post, Excel, content);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return await BodyAsync(answer);
    }

    private async Task<string> PageAsync(string path)
    {
        var page = await _owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return await BodyAsync(page);
    }

    private async Task<IReadOnlyList<CatalogCategoryView>> CatalogAsync(Guid? tenantId = null)
    {
        await using var scope = _web.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(tenantId ?? _web.AlphaId, Ct);
    }

    private async Task<(int Categories, int Products)> StoredAsync()
    {
        await using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_web.Tenants.ConnectionStringFor(_web.AlphaId)).Options);
        return (await db.Set<CatalogCategory>().CountAsync(Ct), await db.Set<CatalogProduct>().CountAsync(Ct));
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
