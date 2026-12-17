namespace Wasla.Web.Models.Marketing;

/// <summary>
/// An integration or feature page of the full marketing site, rendered by <c>_MarketingTopicPage</c>: the hero (eyebrow,
/// the one H1, lead and calls to action), how it works, what it does, setup, frequently asked questions, related pages
/// and the closing panel. Its text comes from <c>SharedResource</c> under <see cref="KeyPrefix"/>:
/// <c>Title</c>, <c>Lead</c>, <c>Step{n}Title</c>, <c>Step{n}Text</c>, <c>Feature{n}</c>, <c>Setup</c>,
/// <c>Faq{n}Question</c> and <c>Faq{n}Answer</c>, counted from 1.
/// </summary>
/// <param name="Id">The page's id, the prefix of its heading ids (for example <c>trendyol-go</c>).</param>
/// <param name="KeyPrefix">The resource key prefix (for example <c>Marketing.TrendyolGoPage</c>).</param>
/// <param name="Eyebrow">The localized label above the H1.</param>
/// <param name="Related">Links to the related integration and feature pages.</param>
public sealed record MarketingTopicPageModel(
    string Id,
    string KeyPrefix,
    string Eyebrow,
    int StepCount,
    int FeatureCount,
    int FaqCount,
    IReadOnlyList<MarketingLink> Related);
