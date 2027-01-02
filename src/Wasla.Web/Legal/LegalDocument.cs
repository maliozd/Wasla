using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Wasla.Application.Security;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Legal;

/// <summary>A value put into a text in place of <c>{0}</c>, <c>{1}</c> and so on.</summary>
public abstract record LegalArgument
{
    /// <summary>A configured fact; while it is missing its label is shown as a marked blank.</summary>
    /// <param name="IsEmail">The value is an e-mail address, shown as a link that writes to it.</param>
    public sealed record Fact(string? Value, string LabelKey, bool IsEmail = false) : LegalArgument;

    /// <summary>A link whose text is a resource.</summary>
    public sealed record Link(string Href, string TextKey) : LegalArgument;

    /// <summary>Words of the sentence that stand out.</summary>
    public sealed record Strong(string TextKey) : LegalArgument;

    /// <summary>A mark behind a statement that is not confirmed yet; nothing once it is.</summary>
    public sealed record Unverified(bool Done, string LabelKey) : LegalArgument;
}

/// <summary>One sentence or paragraph: its resource key, an optional bold lead-in and its arguments.</summary>
public sealed record LegalText(string Key, params LegalArgument[] Arguments)
{
    public string? LeadKey { get; init; }

    /// <summary>Technical names shown under the text, such as a cookie's.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>A cell of a table without a text.</summary>
    public static LegalText Empty { get; } = new(string.Empty);
}

public abstract record LegalBlock
{
    public sealed record Paragraph(LegalText Text) : LegalBlock;

    public sealed record Bullets(params LegalText[] Items) : LegalBlock;

    /// <summary>Rows of cells, in the order of the headings.</summary>
    /// <param name="Compact">On a phone a row is one short card: the first two cells stand without their heading.</param>
    /// <param name="HasTotal">The last row adds the others up.</param>
    public sealed record Table(string[] HeadingKeys, LegalText[][] Rows, bool Compact = false, bool HasTotal = false) : LegalBlock;
}

/// <summary>A section of a text; in a legal text it is numbered by its place.</summary>
public sealed record LegalSection(string HeadingKey, params LegalBlock[] Blocks)
{
    /// <summary>A line under the heading that says what the section is about.</summary>
    public string? TaglineKey { get; init; }
}

/// <summary>A published text as a list of resource keys; <c>Views/Legal/Document.cshtml</c> renders it.</summary>
/// <param name="Version">Null for a page that is no legal text: it has no version, no section numbers and no print button.</param>
/// <param name="Annex">The text that belongs to this one: a page of its own, printed together with it.</param>
public sealed record LegalDocument(
    LegalPage Page,
    string Path,
    string TitleKey,
    string? SubtitleKey,
    string DescriptionKey,
    string? Version,
    IReadOnlyList<LegalSection> Sections,
    string? IntroKey = null,
    LegalDocument? Annex = null)
{
    private const string N = "Legal.Notice.";
    private const string T = "Legal.Terms.";
    private const string A = "Legal.Annex.";
    private const string C = "Legal.Cookies.";
    private const string U = "Legal.About.";
    private const string D = "Legal.Delivery.";
    private const string S = "Legal.Sales.";

    private static readonly LegalArgument.Link ContactLink = new(PublicSiteUrls.ContactPath, LegalFramePages.ContactTitleKey);
    private static readonly LegalArgument.Link NoticeLink = new(PublicSiteUrls.UserPrivacyNoticePath, N + "Title");
    private static readonly LegalArgument.Link CookiesLink = new(PublicSiteUrls.CookiePolicyPath, C + "Title");
    private static readonly LegalArgument.Link AnnexLink = new(PublicSiteUrls.DataProcessingPath, A + "Title");
    private static readonly LegalArgument.Link AnnexReference = new(PublicSiteUrls.DataProcessingPath, A + "Reference");
    private static readonly LegalArgument.Link TermsLink = new(PublicSiteUrls.TermsPath, T + "Title");
    private static readonly LegalArgument.Link DeliveryLink = new(PublicSiteUrls.DeliveryTermsPath, D + "Title");

    /// <summary>The privacy notice (Aydınlatma Metni) for business owners and staff.</summary>
    public static LegalDocument UserNotice(LegalTextOptions facts)
    {
        var (name, email, hosting) = FactsOf(facts);
        return new LegalDocument(
            LegalPage.UserNotice, PublicSiteUrls.UserPrivacyNoticePath,
            N + "Title", N + "Subtitle", N + "MetaDescription", LegalTexts.UserNoticeVersion,
            [
                new(N + "S1.Heading", Paragraph(N + "S1.Text", name, email, ContactLink)),
                new(N + "S2.Heading", Table(N + "S2.", columns: 3, rows: 6), Paragraph(N + "S2.Text")),
                new(N + "S3.Heading",
                    Paragraph(N + "S3.Text"),
                    new LegalBlock.Bullets(new(N + "S3.Item1", hosting), new(N + "S3.Item2"), new(N + "S3.Item3"))),
                new(N + "S4.Heading", Paragraph(N + "S4.Text1"), Paragraph(N + "S4.Text2", CookiesLink)),
                new(N + "S5.Heading", Table(N + "S5.", columns: 2, rows: 7), Paragraph(N + "S5.Text")),
                new(N + "S6.Heading", Paragraph(N + "S6.Text1", email, ContactLink), Paragraph(N + "S6.Text2", AnnexLink))
            ],
            IntroKey: N + "Intro");
    }

    /// <summary>The terms of use (Kullanım Koşulları); the data processing terms are their annex.</summary>
    public static LegalDocument Terms(LegalTextOptions facts)
    {
        var (name, email, _) = FactsOf(facts);
        return new LegalDocument(
            LegalPage.Terms, PublicSiteUrls.TermsPath,
            T + "Title", T + "Subtitle", T + "MetaDescription", LegalTexts.TermsVersion,
            [
                new(T + "S1.Heading",
                    Paragraph(T + "S1.Text1", name, email, ContactLink), Paragraph(T + "S1.Text2"), Paragraph(T + "S1.Text3", AnnexReference)),
                new(T + "S2.Heading",
                    Paragraph(T + "S2.Text"),
                    new LegalBlock.Bullets(
                        [.. Enumerable.Range(1, 3).Select(i => Led($"{T}S2.Item{i}"))])),
                new(T + "S3.Heading", Paragraph(T + "S3.Text")),
                new(T + "S4.Heading", Bullets(T + "S4.Item", 3)),
                new(T + "S5.Heading", Bullets(T + "S5.Item", 2)),
                new(T + "S6.Heading", Bullets(T + "S6.Item", 5), Paragraph(T + "S6.Text")),
                new(T + "S7.Heading", Bullets(T + "S7.Item", 4)),
                new(T + "S8.Heading", Bullets(T + "S8.Item", 5)),
                new(T + "S9.Heading", Paragraph(T + "S9.Text1"), Paragraph(T + "S9.Text2")),
                new(T + "S10.Heading", Paragraph(T + "S10.Text1"), Paragraph(T + "S10.Text2", NoticeLink, AnnexReference)),
                new(T + "S11.Heading", Paragraph(T + "S11.Text")),
                new(T + "S12.Heading", Bullets(T + "S12.Item", 5)),
                new(T + "S13.Heading", Bullets(T + "S13.Item", 4)),
                new(T + "S14.Heading", Paragraph(T + "S14.Text", email)),
                new(T + "S15.Heading", Paragraph(T + "S15.Text"))
            ],
            Annex: DataProcessing(facts));
    }

    /// <summary>The data processing terms (Ek-1) for the restaurant's customers and couriers; part of the terms, with their version.</summary>
    public static LegalDocument DataProcessing(LegalTextOptions facts)
    {
        var (_, _, hosting) = FactsOf(facts);
        return new LegalDocument(
            LegalPage.DataProcessing, PublicSiteUrls.DataProcessingPath,
            A + "Title", A + "Subtitle", A + "MetaDescription", LegalTexts.TermsVersion,
            [
                new(A + "S1.Heading", Paragraph(A + "S1.Text1"), Paragraph(A + "S1.Text2")),
                new(A + "S2.Heading", Table(A + "S2.", columns: 2, rows: 2), Paragraph(A + "S2.Text")),
                new(A + "S3.Heading", Paragraph(A + "S3.Text")),
                new(A + "S4.Heading", new LegalBlock.Bullets(
                    new(A + "S4.Item1"), new(A + "S4.Item2"), new(A + "S4.Item3", hosting), new(A + "S4.Item4"))),
                new(A + "S5.Heading", Table(A + "S5.", columns: 2, rows: 5), Paragraph(A + "S5.Text")),
                new(A + "S6.Heading", Paragraph(A + "S6.Text")),
                new(A + "S7.Heading", Paragraph(A + "S7.Text1"), Paragraph(A + "S7.Text2")),
                new(A + "S8.Heading", Paragraph(A + "S8.Text")),
                new(A + "S9.Heading", Bullets(A + "S9.Item", 3))
            ]);
    }

    /// <summary>
    /// The cookie policy (Çerez Politikası): every cookie and browser storage entry a visitor or a user of a restaurant can
    /// get. <c>LegalTextsTests</c> fails when a script stores something the policy does not name.
    /// </summary>
    public static LegalDocument CookiePolicy(LegalTextOptions facts)
    {
        var (name, email, hosting) = FactsOf(facts);
        return new LegalDocument(
            LegalPage.CookiePolicy, PublicSiteUrls.CookiePolicyPath,
            C + "Title", C + "Subtitle", C + "MetaDescription", LegalTexts.CookiePolicyVersion,
            [
                new(C + "S1.Heading", Paragraph(C + "S1.Text1"), Paragraph(C + "S1.Text2"), Paragraph(C + "S1.Text3", name, ContactLink)),
                new(C + "S2.Heading", NameTable(C + "S2.",
                    [WaslaAuthContracts.TenantCookieName],
                    [".AspNetCore.Antiforgery.*"],
                    [CookieRequestCultureProvider.DefaultCookieName],
                    [SignupDraftCookie.SecureCookieName],
                    [SignupRegistrationOwnership.CookieName],
                    [CookieTempDataProvider.CookieName])),
                new(C + "S3.Heading",
                    Paragraph(C + "S3.Text"),
                    NameTable(C + "S3.",
                        ["Wasla.tenant.theme", "Wasla.sidebarCollapsed"],
                        ["Wasla.liveScreen.viewMode", "Wasla.liveScreen.boardSummaries"],
                        ["Wasla.language"],
                        ["Wasla.liveScreen.acceptBells", "Wasla.liveScreen.refundsClosed"],
                        ["Wasla.liveScreen.handover", "Wasla.reports.query", "Wasla.menuImport", "Wasla.setup.typed", "Wasla.preview.cart", "Wasla.preview.example"],
                        ["wasla.print-bridge.setup-attempt"])),
                new(C + "S4.Heading", Paragraph(C + "S4.Text", hosting)),
                new(C + "S5.Heading", Paragraph(C + "S5.Text1"), Paragraph(C + "S5.Text2", ContactLink, email, NoticeLink)),
                new(C + "S6.Heading", Paragraph(C + "S6.Text"))
            ]);
    }

    /// <summary>The about page (Hakkımızda): what Wasla makes, what is not on sale yet, and who runs it.</summary>
    public static LegalDocument About(LegalTextOptions facts)
    {
        var (name, _, _) = FactsOf(facts);
        var realOrders = new LegalArgument.Unverified(LegalTexts.IsDone(facts.Confirmed.RealPlatformOrders), "Legal.Unverified.PlatformOrders");
        return new LegalDocument(
            LegalPage.About, PublicSiteUrls.AboutPath,
            U + "Title", U + "Subtitle", U + "MetaDescription", Version: null,
            [
                new(U + "S1.Heading",
                    Paragraph(U + "S1.Text"),
                    new LegalBlock.Bullets(Led(U + "S1.Item1", realOrders), Led(U + "S1.Item2"), Led(U + "S1.Item3"), Led(U + "S1.Item4")))
                    { TaglineKey = U + "S1.Tagline" },
                new(U + "S2.Heading",
                    Paragraph(U + "S2.Text"),
                    new LegalBlock.Bullets(Led(U + "S2.Item1"), Led(U + "S2.Item2"), Led(U + "S2.Item3")),
                    Paragraph(U + "S2.Status"))
                    { TaglineKey = U + "S2.Tagline" },
                new(U + "S3.Heading", new LegalBlock.Bullets(Led(U + "S3.Item1"), Led(U + "S3.Item2")), Paragraph(U + "S3.Status")),
                new(U + "S4.Heading", Paragraph(U + "S4.Text", name, ContactLink))
            ],
            IntroKey: U + "Intro");
    }

    /// <summary>
    /// The delivery and refund terms (Teslimat ve İade Şartları) of paid subscriptions; part of the distance sales contract,
    /// with its version.
    /// </summary>
    public static LegalDocument DeliveryTerms(LegalTextOptions facts)
    {
        var (_, email, _) = FactsOf(facts);
        var cancellation = new LegalArgument.Fact(facts.CancellationEmail, "Legal.Fact.CancellationEmail", IsEmail: true);
        return new LegalDocument(
            LegalPage.DeliveryTerms, PublicSiteUrls.DeliveryTermsPath,
            D + "Title", SubtitleKey: null, D + "MetaDescription", LegalTexts.SalesContractVersion,
            [
                new(D + "S1.Heading", new LegalBlock.Bullets(new(D + "S1.Item1"), Led(D + "S1.Item2"), Led(D + "S1.Item3"), new(D + "S1.Item4"))),
                new(D + "S2.Heading", Bullets(D + "S2.Item", 5)),
                new(D + "S3.Heading", new LegalBlock.Bullets(new(D + "S3.Item1", cancellation), new(D + "S3.Item2"))),
                new(D + "S4.Heading", Paragraph(D + "S4.Text")),
                new(D + "S5.Heading",
                    new LegalBlock.Bullets(
                        Led(D + "S5.Item1"),
                        Led(D + "S5.Item2"),
                        Led(D + "S5.Item3", SectionLink(PublicSiteUrls.TermsPath, 9, D + "S5.Item3.Link")),
                        Led(D + "S5.Item4", SectionLink(PublicSiteUrls.TermsPath, 13, D + "S5.Item4.Link"))),
                    Paragraph(D + "S5.Text")),
                new(D + "S6.Heading", Paragraph(D + "S6.Text", email))
            ]);
    }

    /// <summary>
    /// The distance sales contract (Mesafeli Satış Sözleşmesi). There is no purchase yet, so neutral words stand where a
    /// contract names the buyer and the chosen items.
    /// </summary>
    public static LegalDocument SalesContract(LegalTextOptions facts)
    {
        var (name, email, _) = FactsOf(facts);
        var paymentFlow = new LegalArgument.Unverified(LegalTexts.IsDone(facts.Confirmed.PaymentFlow), "Legal.Unverified.PaymentFlow");
        LegalText[] Row(int row) => [.. Enumerable.Range(1, 6).Select(cell => Cell(S + "S3.", row, cell))];
        return new LegalDocument(
            LegalPage.SalesContract, PublicSiteUrls.SalesContractPath,
            S + "Title", SubtitleKey: null, S + "MetaDescription", LegalTexts.SalesContractVersion,
            [
                new(S + "S1.Heading", new LegalBlock.Bullets(Led(S + "S1.Item1", name, ContactLink, email), Led(S + "S1.Item2"))),
                new(S + "S2.Heading", new LegalBlock.Bullets(
                    new(S + "S2.Item1"), new(S + "S2.Item2"), new(S + "S2.Item3"), new(S + "S2.Item4"), new(S + "S2.Item5", TermsLink, DeliveryLink))),
                new(S + "S3.Heading",
                    Paragraph(S + "S3.Text"),
                    new LegalBlock.Table(
                        Headings(S + "S3.", 6),
                        [
                            Row(1),
                            Row(2),
                            [Cell(S + "S3.", 3, 1), LegalText.Empty, LegalText.Empty, LegalText.Empty, Cell(S + "S3.", 3, 5), LegalText.Empty]
                        ],
                        HasTotal: true),
                    Bullets(S + "S3.Item", 2)),
                new(S + "S4.Heading", new LegalBlock.Bullets(
                    new(S + "S4.Item1", new LegalArgument.Strong(S + "S4.Item1.Strong")), new(S + "S4.Item2"), new(S + "S4.Item3", paymentFlow), new(S + "S4.Item4"))),
                new(S + "S5.Heading", Bullets(S + "S5.Item", 5)),
                new(S + "S6.Heading", Paragraph(S + "S6.Text")),
                new(S + "S7.Heading", Paragraph(S + "S7.Text", SectionLink(PublicSiteUrls.DeliveryTermsPath, 2, S + "S7.Text.Link"))),
                new(S + "S8.Heading", new LegalBlock.Bullets(
                    new(S + "S8.Item1"), new(S + "S8.Item2", SectionLink(PublicSiteUrls.DeliveryTermsPath, 5, S + "S8.Item2.Link")), new(S + "S8.Item3"))),
                new(S + "S9.Heading", Paragraph(S + "S9.Text")),
                new(S + "S10.Heading", Paragraph(S + "S10.Text", new LegalArgument.Link(PublicSiteUrls.UserPrivacyNoticePath, S + "S10.Text.Link"))),
                new(S + "S11.Heading", Paragraph(S + "S11.Text")),
                new(S + "S12.Heading", Bullets(S + "S12.Item", 4))
            ]);
    }

    /// <summary>The anchor of a numbered section on its text's page.</summary>
    public static string SectionId(int number) => $"legal-{number}";

    /// <summary>Every resource key of the text and its annex, in reading order.</summary>
    public IEnumerable<string> Keys()
    {
        yield return TitleKey;
        if (SubtitleKey is not null)
            yield return SubtitleKey;
        if (IntroKey is not null)
            yield return IntroKey;
        foreach (var key in Sections.SelectMany(KeysOf))
            yield return key;
        foreach (var key in Annex?.Keys() ?? [])
            yield return key;
    }

    /// <summary>Every sentence, paragraph and cell of the text itself, in reading order.</summary>
    public IEnumerable<LegalText> Texts() => Sections.SelectMany(section => section.Blocks).SelectMany(TextsOf);

    private static IEnumerable<string> KeysOf(LegalSection section) =>
        section.Blocks
            .SelectMany(block => (block is LegalBlock.Table table ? table.HeadingKeys : [])
                .Concat(TextsOf(block).SelectMany(KeysOf)))
            .Prepend(section.TaglineKey)
            .Prepend(section.HeadingKey)
            .OfType<string>();

    /// <summary>The sentence with its lead-in and the words written for it alone, such as a link's.</summary>
    private static IEnumerable<string> KeysOf(LegalText text) =>
    [
        .. text.LeadKey is { } lead ? new[] { lead } : [],
        text.Key,
        .. text.Arguments
            .Select(argument => argument switch
            {
                LegalArgument.Link link => link.TextKey,
                LegalArgument.Strong strong => strong.TextKey,
                _ => null
            })
            .OfType<string>()
            .Where(key => key.StartsWith(text.Key + ".", StringComparison.Ordinal))
    ];

    private static IEnumerable<LegalText> TextsOf(LegalBlock block) => block switch
    {
        LegalBlock.Paragraph paragraph => [paragraph.Text],
        LegalBlock.Bullets bullets => bullets.Items,
        LegalBlock.Table table => table.Rows.SelectMany(row => row).Where(cell => cell.Key.Length > 0),
        _ => throw new ArgumentOutOfRangeException(nameof(block))
    };

    private static LegalBlock.Paragraph Paragraph(string key, params LegalArgument[] arguments) => new(new LegalText(key, arguments));

    private static LegalBlock.Bullets Bullets(string prefix, int count) =>
        new([.. Enumerable.Range(1, count).Select(i => new LegalText(prefix + i))]);

    /// <summary>A text with a bold lead-in of its own.</summary>
    private static LegalText Led(string key, params LegalArgument[] arguments) => new(key, arguments) { LeadKey = key + ".Lead" };

    private static LegalArgument.Link SectionLink(string path, int number, string textKey) => new($"{path}#{SectionId(number)}", textKey);

    private static LegalBlock.Table Table(string prefix, int columns, int rows) =>
        new(Headings(prefix, columns),
            [.. Enumerable.Range(1, rows).Select(row => Enumerable.Range(1, columns).Select(cell => Cell(prefix, row, cell)).ToArray())]);

    /// <summary>A table of cookies or storage entries: what it is with its technical names, why, and for how long.</summary>
    private static LegalBlock.Table NameTable(string prefix, params string[][] names) =>
        new(Headings(prefix, 3),
            [.. names.Select((name, i) => new[] { Cell(prefix, i + 1, 1) with { Names = name }, Cell(prefix, i + 1, 2), Cell(prefix, i + 1, 3) })],
            Compact: true);

    private static string[] Headings(string prefix, int columns) =>
        [.. Enumerable.Range(1, columns).Select(i => $"{prefix}Column{i}")];

    private static LegalText Cell(string prefix, int row, int cell) => new($"{prefix}Row{row}.Cell{cell}");

    private static (LegalArgument.Fact Name, LegalArgument.Fact Email, LegalArgument.Fact Hosting) FactsOf(LegalTextOptions facts) => (
        new(facts.ControllerName, "Legal.Contact.Provider"),
        new(facts.ContactEmail, "Legal.Fact.Email", IsEmail: true),
        new(facts.HostingProvider, "Legal.Contact.Hosting"));
}
