using Wasla.Web.Routing;

namespace Wasla.Web.Legal;

/// <summary>A page inside the frame the contact page and the legal texts share.</summary>
public enum LegalPage
{
    Contact,
    UserNotice,
    CookiePolicy,
    Terms,
    DataProcessing
}

/// <summary>A heading of the shown text, for the menu; its title is already in the language the text is shown in.</summary>
public sealed record LegalFrameSection(string Id, string Title);

/// <summary>What a page hands to <c>Views/Shared/_LegalFrame.cshtml</c>, in <c>ViewData</c>.</summary>
/// <param name="SectionsLanguage">The language of the sections when it is not the page's: the Turkish text on another language's page.</param>
public sealed record LegalFrame(LegalPage Current, IReadOnlyList<LegalFrameSection> Sections, string? SectionsLanguage = null)
{
    public const string ViewDataKey = "LegalFrame";
}

/// <summary>An entry of the frame's menu.</summary>
/// <param name="TagKey">A short mark beside the name, such as "Annex 1".</param>
public sealed record LegalFramePage(LegalPage Page, string Path, string TitleKey, string? TagKey = null);

public static class LegalFramePages
{
    /// <summary>The name of the contact page, in the footer, the menu and the texts.</summary>
    public const string ContactTitleKey = "Marketing.Footer.Contact";

    private static readonly LegalFramePage Contact = new(LegalPage.Contact, PublicSiteUrls.ContactPath, ContactTitleKey);

    private static readonly LegalFramePage[] Texts =
    [
        new(LegalPage.UserNotice, PublicSiteUrls.UserPrivacyNoticePath, "Legal.Notice.Title"),
        new(LegalPage.CookiePolicy, PublicSiteUrls.CookiePolicyPath, "Legal.Cookies.Title"),
        new(LegalPage.Terms, PublicSiteUrls.TermsPath, "Legal.Terms.Title"),
        new(LegalPage.DataProcessing, PublicSiteUrls.DataProcessingPath, "Legal.Annex.Title", "Legal.Annex.Tag")
    ];

    /// <summary>The published pages in menu order; the contact page alone while the texts are not published.</summary>
    public static IReadOnlyList<LegalFramePage> Published(LegalTexts texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        return texts.UserTextsAreOpen ? [Contact, .. Texts] : [Contact];
    }
}
