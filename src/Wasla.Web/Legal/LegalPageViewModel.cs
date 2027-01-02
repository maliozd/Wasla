namespace Wasla.Web.Legal;

/// <param name="ShowTurkishText">Show the binding Turkish text on a page in another language.</param>
public sealed record LegalPageViewModel(LegalDocument Document, LegalTexts Texts, bool ShowTurkishText)
{
    /// <summary>The value of the query parameter <c>text</c> that asks for the Turkish text.</summary>
    public const string TurkishTextValue = "tr";

    /// <summary>The configuration keys the text waits for; only a Development draft has any.</summary>
    public IReadOnlyList<string> Missing => Texts.MissingFor(Document.Page);

    public string TurkishTextUrl => $"{Document.Path}?text={TurkishTextValue}";
}

/// <summary>The links to the privacy notice and the terms (<c>Views/Shared/_LegalLinks.cshtml</c>).</summary>
public sealed class LegalLinksModel
{
    public string? CssClass { get; init; }

    /// <summary>The page is on the marketing host, as the texts are; elsewhere the links carry the page's language over.</summary>
    public bool OnMarketingHost { get; init; }
}
