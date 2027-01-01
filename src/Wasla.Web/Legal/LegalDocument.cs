using Wasla.Web.Routing;

namespace Wasla.Web.Legal;

/// <summary>A value put into a text in place of <c>{0}</c>, <c>{1}</c> and so on.</summary>
public abstract record LegalArgument
{
    /// <summary>A configured fact; while it is missing its label is shown as a marked blank.</summary>
    /// <param name="IsEmail">The value is an e-mail address, shown as a link that writes to it.</param>
    public sealed record Fact(string? Value, string LabelKey, bool IsEmail = false) : LegalArgument;

    /// <summary>A link whose text is a resource.</summary>
    public sealed record Link(string Href, string TextKey) : LegalArgument;
}

/// <summary>One sentence or paragraph: its resource key, an optional bold lead-in and its arguments.</summary>
public sealed record LegalText(string Key, params LegalArgument[] Arguments)
{
    public string? LeadKey { get; init; }
}

public abstract record LegalBlock
{
    public sealed record Paragraph(LegalText Text) : LegalBlock;

    public sealed record Bullets(params LegalText[] Items) : LegalBlock;

    /// <summary>Rows of cells, in the order of the headings.</summary>
    public sealed record Table(string[] HeadingKeys, params LegalText[][] Rows) : LegalBlock;

    /// <summary>Labelled facts, such as the data controller's name and address.</summary>
    public sealed record FactList(params LegalArgument.Fact[] Facts) : LegalBlock;
}

public sealed record LegalSection(string HeadingKey, params LegalBlock[] Blocks);

/// <summary>An annex on the same page, with its own anchor.</summary>
public sealed record LegalAnnex(string Id, string TitleKey, IReadOnlyList<LegalSection> Sections);

/// <summary>A published text as a list of resource keys; <c>Views/Legal/Document.cshtml</c> renders it.</summary>
public sealed record LegalDocument(
    string Path,
    string TitleKey,
    string SubtitleKey,
    string DescriptionKey,
    string Version,
    IReadOnlyList<LegalSection> Sections,
    string? IntroKey = null,
    LegalAnnex? Annex = null)
{
    private const string N = "Legal.Notice.";
    private const string T = "Legal.Terms.";
    private const string A = "Legal.Annex.";

    /// <summary>The privacy notice (Aydınlatma Metni) for business owners and staff.</summary>
    public static LegalDocument UserNotice(LegalTextOptions facts)
    {
        var (name, address, email, phone, hosting) = FactsOf(facts);
        return new LegalDocument(
            PublicSiteUrls.UserPrivacyNoticePath, N + "Title", N + "Subtitle", N + "MetaDescription", LegalTexts.UserNoticeVersion,
            [
                new(N + "S1.Heading", new LegalBlock.FactList([name, address, email, phone])),
                new(N + "S2.Heading",
                    new LegalBlock.Table(
                        [N + "S2.Data", N + "S2.Why", N + "S2.Basis"],
                        [.. Enumerable.Range(1, 6).Select(row => new LegalText[]
                        {
                            new($"{N}S2.Row{row}.Data"), new($"{N}S2.Row{row}.Why"), new($"{N}S2.Row{row}.Basis")
                        })]),
                    Paragraph(N + "S2.After")),
                new(N + "S3.Heading", new LegalBlock.Bullets(
                    new LegalText(N + "S3.Hosting", hosting) { LeadKey = N + "S3.Hosting.Lead" },
                    new LegalText(N + "S3.Google") { LeadKey = N + "S3.Google.Lead" },
                    new LegalText(N + "S3.Authorities") { LeadKey = N + "S3.Authorities.Lead" })),
                new(N + "S4.Heading", Paragraph(N + "S4.Text1"), Paragraph(N + "S4.Text2")),
                new(N + "S5.Heading", Bullets(N + "S5.Item", 7)),
                new(N + "S6.Heading",
                    Paragraph(N + "S6.Text1", email),
                    Paragraph(N + "S6.Text2", new LegalArgument.Link(
                        $"{PublicSiteUrls.TermsPath}#{PublicSiteUrls.DataProcessingFragment}", A + "Name")))
            ],
            IntroKey: N + "Intro");
    }

    /// <summary>The terms of use (Kullanım Koşulları) with the data processing terms as their annex.</summary>
    public static LegalDocument Terms(LegalTextOptions facts)
    {
        var (name, address, email, _, hosting) = FactsOf(facts);
        return new LegalDocument(
            PublicSiteUrls.TermsPath, T + "Title", T + "Subtitle", T + "MetaDescription", LegalTexts.TermsVersion,
            [
                new(T + "S1.Heading", Paragraph(T + "S1.Text", name, address)),
                new(T + "S2.Heading", Paragraph(T + "S2.Text")),
                new(T + "S3.Heading", Bullets(T + "S3.Item", 3)),
                new(T + "S4.Heading", Bullets(T + "S4.Item", 3)),
                new(T + "S5.Heading", Bullets(T + "S5.Item", 6)),
                new(T + "S6.Heading", new LegalBlock.Bullets(
                    [.. Enumerable.Range(1, 4).Select(i => new LegalText($"{T}S6.Item{i}") { LeadKey = $"{T}S6.Item{i}.Lead" })])),
                new(T + "S7.Heading", Bullets(T + "S7.Item", 4)),
                new(T + "S8.Heading", Paragraph(
                    T + "S8.Text",
                    new LegalArgument.Link(PublicSiteUrls.UserPrivacyNoticePath, N + "Title"),
                    new LegalArgument.Link($"#{PublicSiteUrls.DataProcessingFragment}", A + "Name"))),
                new(T + "S9.Heading", Bullets(T + "S9.Item", 3)),
                new(T + "S10.Heading", Paragraph(T + "S10.Text")),
                new(T + "S11.Heading", Paragraph(T + "S11.Text")),
                new(T + "S12.Heading", Paragraph(T + "S12.Text", email))
            ],
            Annex: new LegalAnnex(PublicSiteUrls.DataProcessingFragment, A + "Title",
            [
                new(A + "S1.Heading", Paragraph(A + "S1.Text")),
                new(A + "S2.Heading",
                    new LegalBlock.Table(
                        [A + "S2.Who", A + "S2.Data"],
                        [new(A + "S2.Row1.Who"), new(A + "S2.Row1.Data")],
                        [new(A + "S2.Row2.Who"), new(A + "S2.Row2.Data")]),
                    Paragraph(A + "S2.After")),
                new(A + "S3.Heading", Paragraph(A + "S3.Text")),
                new(A + "S4.Heading", new LegalBlock.Bullets(
                    new(A + "S4.Item1"), new(A + "S4.Item2"), new(A + "S4.Item3", hosting), new(A + "S4.Item4"))),
                new(A + "S5.Heading", Bullets(A + "S5.Item", 6)),
                new(A + "S6.Heading", Paragraph(A + "S6.Text")),
                new(A + "S7.Heading", Paragraph(A + "S7.Text")),
                new(A + "S8.Heading", Paragraph(A + "S8.Text")),
                new(A + "S9.Heading", Bullets(A + "S9.Item", 3))
            ]));
    }

    /// <summary>Every resource key of the text, in reading order.</summary>
    public IEnumerable<string> Keys()
    {
        yield return TitleKey;
        yield return SubtitleKey;
        if (IntroKey is not null)
            yield return IntroKey;
        foreach (var key in Sections.SelectMany(KeysOf))
            yield return key;
        if (Annex is null)
            yield break;
        yield return Annex.TitleKey;
        foreach (var key in Annex.Sections.SelectMany(KeysOf))
            yield return key;
    }

    private static IEnumerable<string> KeysOf(LegalSection section) =>
        section.Blocks.SelectMany(block => block switch
        {
            LegalBlock.Paragraph paragraph => KeysOf(paragraph.Text),
            LegalBlock.Bullets bullets => bullets.Items.SelectMany(KeysOf),
            LegalBlock.Table table => table.HeadingKeys.Concat(table.Rows.SelectMany(row => row.SelectMany(KeysOf))),
            _ => []
        }).Prepend(section.HeadingKey);

    private static IEnumerable<string> KeysOf(LegalText text) =>
        text.LeadKey is { } lead ? [lead, text.Key] : [text.Key];

    private static LegalBlock.Paragraph Paragraph(string key, params LegalArgument[] arguments) => new(new LegalText(key, arguments));

    private static LegalBlock.Bullets Bullets(string prefix, int count) =>
        new([.. Enumerable.Range(1, count).Select(i => new LegalText(prefix + i))]);

    private static (LegalArgument.Fact Name, LegalArgument.Fact Address, LegalArgument.Fact Email, LegalArgument.Fact Phone, LegalArgument.Fact Hosting)
        FactsOf(LegalTextOptions facts) => (
            new(facts.ControllerName, "PilotPrivacy.ControllerName"),
            new(facts.ControllerAddress, "PilotPrivacy.ControllerAddress"),
            new(facts.ContactEmail, "Legal.Fact.Email", IsEmail: true),
            new(facts.ContactPhone, "Legal.Fact.Phone"),
            new(facts.HostingProvider, "Legal.Fact.Hosting"));
}
