using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.DevelopmentTools;
using Wasla.Web.Legal;

namespace Wasla.UnitTests.Legal;

/// <summary>
/// When the legal texts are published (WAS-314): every fact and every confirmation is needed, whatever the environment is
/// called, and only Development shows a draft. And the texts themselves: complete in four languages, and a changed
/// Turkish text asks for a new version.
/// </summary>
public sealed partial class LegalTextsTests
{
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    public static TheoryData<string> UserTextKeys => [.. LegalTextTestSettings.UserTexts.Keys];

    public static TheoryData<string> ContactNoticeKeys => [.. LegalTextTestSettings.ContactNotice.Keys];

    public static TheoryData<string> AboutKeys => [.. LegalTextTestSettings.About.Keys];

    public static TheoryData<string> SalesTextKeys => [.. LegalTextTestSettings.SalesTexts.Keys];

    [Fact]
    public void WithEveryFact_TheTextsAreOpen_AndOptionalFactsAreNotAskedFor()
    {
        var user = Texts(LegalTextTestSettings.UserTexts);
        Assert.True(user.UserTextsAreOpen);
        Assert.True(user.ContactDetailsAreOpen);
        Assert.Empty(user.MissingForUserTexts);
        Assert.Equal(new DateOnly(2027, 2, 1), user.PublishedOn);
        // The contact form's own promise is not made by the other two texts, and theirs not by the contact form's notice.
        Assert.Equal([LegalTextTestSettings.Section + "Confirmed:ContactMessages90Days"], user.MissingForContactNotice);

        var contact = Texts(LegalTextTestSettings.ContactNotice);
        Assert.True(contact.ContactNoticeIsOpen);
        Assert.False(contact.UserTextsAreOpen);
        Assert.True(contact.ContactDetailsAreOpen);
    }

    [Theory]
    [MemberData(nameof(UserTextKeys))]
    public void WithoutOneOfThem_TheUserTextsStayClosed_AndTheKeyIsNamed(string key)
    {
        foreach (var value in new[] { null, "", "  ", "yes, later" })
        {
            // Any text is a name or an address; only a date and a confirmation can be mistyped.
            if (value == "yes, later" && !key.Contains("Confirmed", StringComparison.Ordinal) && !key.EndsWith("PublishedOn", StringComparison.Ordinal))
                continue;
            var texts = Texts(new Dictionary<string, string?>(LegalTextTestSettings.UserTexts) { [key] = value });
            Assert.False(texts.UserTextsAreOpen);
            Assert.False(texts.ContactDetailsAreOpen);
            Assert.Equal([key], texts.MissingForUserTexts);
        }
    }

    [Theory]
    [MemberData(nameof(ContactNoticeKeys))]
    public void WithoutOneOfThem_TheContactNoticeStaysClosed_AndTheKeyIsNamed(string key)
    {
        var texts = Texts(new Dictionary<string, string?>(LegalTextTestSettings.ContactNotice) { [key] = null });
        Assert.False(texts.ContactNoticeIsOpen);
        Assert.Equal([key], texts.MissingForContactNotice);
    }

    /// <summary>The about page sends its reader to the contact page, so it waits for what opens that, and for its own confirmation.</summary>
    [Theory]
    [MemberData(nameof(AboutKeys))]
    public void WithoutOneOfThem_TheAboutPageStaysClosed_AndTheKeyIsNamed(string key)
    {
        Assert.True(Texts(LegalTextTestSettings.About).IsOpen(LegalPage.About));
        Assert.False(Texts(LegalTextTestSettings.About).IsOpen(LegalPage.SalesContract));

        var texts = Texts(new Dictionary<string, string?>(LegalTextTestSettings.About) { [key] = null });
        Assert.False(texts.IsOpen(LegalPage.About));
        Assert.Equal([key], texts.MissingFor(LegalPage.About));
    }

    [Theory]
    [MemberData(nameof(SalesTextKeys))]
    public void WithoutOneOfThem_TheTextsOfAPaidSubscriptionStayClosed_AndTheKeyIsNamed(string key)
    {
        foreach (var page in new[] { LegalPage.DeliveryTerms, LegalPage.SalesContract })
        {
            Assert.True(Texts(LegalTextTestSettings.SalesTexts).IsOpen(page));
            var texts = Texts(new Dictionary<string, string?>(LegalTextTestSettings.SalesTexts) { [key] = " " });
            Assert.False(texts.IsOpen(page));
            Assert.Equal([key], texts.MissingFor(page));
        }

        Assert.False(Texts(LegalTextTestSettings.SalesTexts).IsOpen(LegalPage.About));
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Developmnt", false)]
    public void WithNothingConfigured_OnlyDevelopmentShowsADraft(string environment, bool open)
    {
        var texts = Texts(new Dictionary<string, string?>(), environment);
        Assert.Equal(open, texts.UserTextsAreOpen);
        Assert.Equal(open, texts.ContactNoticeIsOpen);
        foreach (var page in new[] { LegalPage.Terms, LegalPage.About, LegalPage.DeliveryTerms, LegalPage.SalesContract })
            Assert.Equal(open, texts.IsOpen(page));
        Assert.Equal(LegalTextTestSettings.UserTexts.Keys.Order(), texts.MissingForUserTexts.Order());
    }

    /// <summary>
    /// A stored acceptance names a version, so a published version may not change silently. When this fails because the
    /// Turkish text changed its meaning, raise the version in <see cref="LegalTexts"/> and put the new hash here; for a
    /// corrected typing mistake the hash alone.
    /// </summary>
    [Theory]
    [InlineData("terms", "1", "1D2006098D4294E0")]
    [InlineData("notice", "1", "C21061DA40B65DF9")]
    [InlineData("cookies", "1", "62191F78F0FC4D69")]
    [InlineData("delivery", "1", "EA9366A99770CA9C")]
    [InlineData("sales", "1", "F62978F8AC2FF2F0")]
    [InlineData("about", null, "DDB1A83BF54332C9")]
    public void TheTurkishText_BelongsToItsVersion(string document, string? version, string hash)
    {
        var text = Document(document);
        var turkish = Resources("tr-TR");
        var content = string.Join('\n', text.Keys().Select(key => $"{key}={turkish[key]}"));

        Assert.Equal(version, text.Version);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..16]);
    }

    [Theory]
    [InlineData("terms")]
    [InlineData("notice")]
    [InlineData("cookies")]
    [InlineData("delivery")]
    [InlineData("sales")]
    [InlineData("about")]
    public void EveryParagraph_ExistsInFourLanguages_WithItsArguments(string document)
    {
        var text = Document(document);
        var written = text.Texts().Concat(text.Annex?.Texts() ?? []).ToList();
        Assert.Equal(text.Keys().Count(), text.Keys().Distinct().Count());

        foreach (var culture in Cultures)
        {
            var values = Resources(culture);
            foreach (var key in text.Keys())
                Assert.True(values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value), $"{culture} {key}");
            foreach (var item in written)
            {
                var placeholders = Placeholder().Matches(values[item.Key]).Select(m => m.Value).Order().ToArray();
                Assert.Equal(Enumerable.Range(0, item.Arguments.Length).Select(i => $"{{{i}}}"), placeholders);
            }
        }
    }

    /// <summary>
    /// The cookie policy names everything a script keeps in the browser of a visitor or a restaurant's user. A new entry
    /// needs a row in the policy, and with it a new version.
    /// </summary>
    [Fact]
    public void TheCookiePolicy_NamesEveryEntryTheScriptsKeepInTheBrowser()
    {
        // The theme of Central Admin, which only the Wasla team uses, and a debugging switch that is read but never written.
        string[] notForVisitors = ["Wasla.theme", "Wasla.ordersDebug"];
        // Kept for the customers of a restaurant's own order page, who read another text: the customer privacy notice
        // (docs/orders/own-channel.md names these three for it).
        string[] forOrderCustomers = ["Wasla.order.cart", "Wasla.order.last", "Wasla.order.draft"];
        var scripts = TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot", "js");
        var kept = Directory.EnumerateFiles(scripts, "*.js", SearchOption.AllDirectories)
            .SelectMany(file => StorageKey().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            .Except(notForVisitors)
            .Except(forOrderCustomers)
            .Order(StringComparer.Ordinal);

        var named = Document("cookies").Sections[2].Blocks.OfType<LegalBlock.Table>().Single().Rows.SelectMany(row => row[0].Names);

        Assert.Equal(kept, named.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A text names a section of another by its number. The sentence and the link's anchor have to name the same section,
    /// and that section has to be about what the sentence says.
    /// </summary>
    [Fact]
    public void AReferenceToASection_NamesTheSectionItLinksTo()
    {
        var expected = new (string LinkKey, string Path, int Number, string Heading)[]
        {
            ("Legal.Delivery.S5.Item3.Link", "/terms", 9, "Mücbir Sebep"),
            ("Legal.Delivery.S5.Item4.Link", "/terms", 13, "Değişiklik ve Devir"),
            ("Legal.Sales.S7.Text.Link", "/delivery-and-refund-terms", 2, "Hizmetin sunulması"),
            ("Legal.Sales.S8.Item2.Link", "/delivery-and-refund-terms", 5, "İade yapılan durumlar")
        };
        var links = new[] { "delivery", "sales" }.SelectMany(name => Document(name).Texts())
            .SelectMany(text => text.Arguments).OfType<LegalArgument.Link>().Where(link => link.Href.Contains('#')).ToList();
        Assert.Equal(expected.Select(e => (e.LinkKey, $"{e.Path}#legal-{e.Number}")), links.Select(l => (l.TextKey, l.Href)));

        var turkish = Resources("tr-TR");
        foreach (var (linkKey, path, number, heading) in expected)
        {
            var target = Document(path == "/terms" ? "terms" : "delivery");
            Assert.Equal(path, target.Path);
            Assert.Equal(heading, turkish[target.Sections[number - 1].HeadingKey]);
            Assert.Contains($"{number}. maddesi", turkish[linkKey], StringComparison.Ordinal);
            foreach (var culture in Cultures.Skip(1))
                Assert.Matches($@"(?<!\d){number}(?!\d)", Resources(culture)[linkKey]);
        }
    }

    private static LegalDocument Document(string name)
    {
        var facts = Texts(LegalTextTestSettings.UserTexts).Facts;
        return name switch
        {
            "terms" => LegalDocument.Terms(facts),
            "notice" => LegalDocument.UserNotice(facts),
            "delivery" => LegalDocument.DeliveryTerms(facts),
            "sales" => LegalDocument.SalesContract(facts),
            "about" => LegalDocument.About(facts),
            _ => LegalDocument.CookiePolicy(facts)
        };
    }

    private static LegalTexts Texts(IReadOnlyDictionary<string, string?> settings, string environment = "Production")
    {
        var options = new ConfigurationBuilder().AddInMemoryCollection(settings).Build()
            .GetSection(LegalTextOptions.SectionName).Get<LegalTextOptions>() ?? new LegalTextOptions();
        return new LegalTexts(Options.Create(options), new TestHostEnvironment(environment));
    }

    private static Dictionary<string, string> Resources(string culture) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")!.Value, StringComparer.Ordinal);

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex Placeholder();

    /// <summary>A quoted name such as "Wasla.language"; the scripts use this form for storage entries only.</summary>
    [GeneratedRegex(@"""([Ww]asla(?:\.[A-Za-z-]+)+)""")]
    private static partial Regex StorageKey();
}
