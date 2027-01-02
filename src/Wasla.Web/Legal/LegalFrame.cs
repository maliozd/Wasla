using Wasla.Web.Routing;

namespace Wasla.Web.Legal;

/// <summary>A page inside the frame the contact page and the legal texts share.</summary>
public enum LegalPage
{
    Contact,
    UserNotice,
    CookiePolicy,
    Terms,
    DataProcessing,
    About,
    DeliveryTerms,
    SalesContract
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
/// <param name="FullSiteOnly">The page belongs to the full marketing site (<see cref="MarketingSiteOptions.FullSiteEnabled"/>).</param>
public sealed record LegalFramePage(LegalPage Page, string Path, string TitleKey, string? TagKey = null, bool FullSiteOnly = false);

public static class LegalFramePages
{
    /// <summary>The name of the contact page, in the footer, the menu and the texts.</summary>
    public const string ContactTitleKey = "Marketing.Footer.Contact";

    private static readonly LegalFramePage Contact = new(LegalPage.Contact, PublicSiteUrls.ContactPath, ContactTitleKey);

    private static readonly LegalFramePage[] Texts =
    [
        new(LegalPage.About, PublicSiteUrls.AboutPath, "Legal.About.Title", FullSiteOnly: true),
        new(LegalPage.UserNotice, PublicSiteUrls.UserPrivacyNoticePath, "Legal.Notice.Title"),
        new(LegalPage.CookiePolicy, PublicSiteUrls.CookiePolicyPath, "Legal.Cookies.Title"),
        new(LegalPage.Terms, PublicSiteUrls.TermsPath, "Legal.Terms.Title"),
        new(LegalPage.DataProcessing, PublicSiteUrls.DataProcessingPath, "Legal.Annex.Title", "Legal.Annex.Tag"),
        new(LegalPage.DeliveryTerms, PublicSiteUrls.DeliveryTermsPath, "Legal.Delivery.Title", FullSiteOnly: true),
        new(LegalPage.SalesContract, PublicSiteUrls.SalesContractPath, "Legal.Sales.Title", FullSiteOnly: true)
    ];

    /// <summary>The published pages in menu order; the contact page alone while the texts are not published.</summary>
    /// <param name="fullSite">The full marketing site is published (<see cref="MarketingSiteOptions.FullSiteEnabled"/>).</param>
    public static IReadOnlyList<LegalFramePage> Published(LegalTexts texts, bool fullSite)
    {
        ArgumentNullException.ThrowIfNull(texts);
        return [Contact, .. Texts.Where(page => texts.IsOpen(page.Page) && (fullSite || !page.FullSiteOnly))];
    }

    /// <summary>The published pages that belong to the full site: the about page and the texts of a paid subscription.</summary>
    public static IReadOnlyList<LegalFramePage> FullSiteOnly(LegalTexts texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        return [.. Texts.Where(page => page.FullSiteOnly && texts.IsOpen(page.Page))];
    }
}
