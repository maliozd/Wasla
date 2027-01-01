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

    [Fact]
    public void WithEveryFact_TheTextsAreOpen_AndOptionalFactsAreNotAskedFor()
    {
        var user = Texts(LegalTextTestSettings.UserTexts);
        Assert.True(user.UserTextsAreOpen);
        Assert.Empty(user.MissingForUserTexts);
        Assert.Equal(new DateOnly(2027, 2, 1), user.PublishedOn);
        // The contact form's own promise is not made by the other two texts, and theirs not by the contact form's notice.
        Assert.Equal([LegalTextTestSettings.Section + "Confirmed:ContactMessages90Days"], user.MissingForContactNotice);

        var contact = Texts(LegalTextTestSettings.ContactNotice);
        Assert.True(contact.ContactNoticeIsOpen);
        Assert.False(contact.UserTextsAreOpen);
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
        Assert.Equal(LegalTextTestSettings.UserTexts.Keys.Order(), texts.MissingForUserTexts.Order());
    }

    /// <summary>
    /// A stored acceptance names a version, so a published version may not change silently. When this fails because the
    /// Turkish text changed its meaning, raise the version in <see cref="LegalTexts"/> and put the new hash here; for a
    /// corrected typing mistake the hash alone.
    /// </summary>
    [Theory]
    [InlineData("terms", "1", "D68D61CD00EA4872")]
    [InlineData("notice", "1", "A1BFAEA4E192BBD0")]
    public void TheTurkishText_BelongsToItsVersion(string document, string version, string hash)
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
    public void EveryParagraph_ExistsInFourLanguages_WithItsArguments(string document)
    {
        var text = Document(document);
        var written = text.Sections.Concat(text.Annex?.Sections ?? [])
            .SelectMany(section => section.Blocks)
            .SelectMany(block => block switch
            {
                LegalBlock.Paragraph paragraph => [paragraph.Text],
                LegalBlock.Bullets bullets => bullets.Items,
                LegalBlock.Table table => table.Rows.SelectMany(row => row),
                _ => Array.Empty<LegalText>()
            })
            .ToList();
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

    private static LegalDocument Document(string name)
    {
        var facts = Texts(LegalTextTestSettings.UserTexts).Facts;
        return name == "terms" ? LegalDocument.Terms(facts) : LegalDocument.UserNotice(facts);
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
}
