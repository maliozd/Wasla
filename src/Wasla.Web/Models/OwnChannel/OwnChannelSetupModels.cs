using Wasla.Application.Abstractions.OwnChannel;
using Microsoft.Extensions.Localization;
using Wasla.Application.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

public enum OwnChannelSetupState
{
    /// <summary>A step misses something, and the page was never published.</summary>
    Setup = 1,

    /// <summary>The four steps are done; the page waits for its first publishing.</summary>
    Ready = 2,

    /// <summary>The Wasla team has the request.</summary>
    Waiting = 3,

    Published = 4,

    /// <summary>Published, but something was taken away later, so customers cannot order.</summary>
    PublishedIncomplete = 5,

    /// <summary>The restaurant stopped an approved page.</summary>
    Stopped = 6
}

/// <summary>/own-channel: the setup of the restaurant's own order page, and the same page once it is published (WAS-410).</summary>
/// <param name="Missing">What the stored page still needs.</param>
/// <param name="MayRequest">The user is an Owner, who asks for the first publishing.</param>
/// <param name="Open">The step that is open; its content is one of <see cref="Menu"/>, <see cref="Review"/> and <see cref="Form"/>.</param>
/// <param name="Summaries">What each finished step holds, in one line.</param>
/// <param name="CardPhotoUrl">The first product photo, for the sharing card; null without one.</param>
public sealed record OwnChannelSetupViewModel(
    OwnChannelSetupState State,
    IReadOnlyList<OwnChannelProblem> Missing,
    OwnChannelPublishing Publishing,
    bool MayRequest,
    OwnChannelSetupStep? Open,
    IReadOnlyDictionary<OwnChannelSetupStep, string> Summaries,
    OwnChannelOrderPage Page,
    string PageUrl,
    string RestaurantName,
    string? LogoUrl,
    string? CardPhotoUrl)
{
    public OwnChannelMenuStep? Menu { get; init; }
    public MenuImportReviewViewModel? Review { get; init; }
    public OwnChannelSettingsForm? Form { get; init; }

    /// <summary>The row for the restaurant's own domain; null while there is nothing to show in it.</summary>
    public OwnChannelDomainViewModel? Domain { get; init; }

    /// <summary>Customers were served by the page before, so a saved change reaches them without an approval.</summary>
    public bool IsLive => State is OwnChannelSetupState.Published or OwnChannelSetupState.PublishedIncomplete or OwnChannelSetupState.Stopped;

    public bool IsDone(OwnChannelSetupStep step) => !Missing.Any(problem => OwnChannelSetup.StepOf(problem) == step);

    /// <summary>The first step that still misses something.</summary>
    public static OwnChannelSetupStep? NextOf(IReadOnlyList<OwnChannelProblem> missing, OwnChannelSetupStep? except = null) =>
        OwnChannelSetup.Steps.Where(step => step != except && missing.Any(problem => OwnChannelSetup.StepOf(problem) == step))
            .Select(step => (OwnChannelSetupStep?)step).FirstOrDefault();

    /// <summary>Whether a form is open whose values are not on the page yet.</summary>
    public bool IsEditing => Form is not null || Review is not null || Menu is { Product: not null } or { Category: not null };

    /// <summary>Who sees what the preview shows, with its icon.</summary>
    public (string Icon, string Text) Eye(IStringLocalizer localizer) => this switch
    {
        { State: OwnChannelSetupState.Stopped, IsEditing: false } => ("bi-eye", localizer["OwnChannel.Setup.Seen.Now"].Value),
        { State: OwnChannelSetupState.Published, IsEditing: false } => ("bi-eye", localizer["OwnChannel.Setup.Seen.Public"].Value),
        { State: OwnChannelSetupState.Published, Menu: not { IsProductHidden: true } } => ("bi-eye-slash", localizer["OwnChannel.Setup.Seen.AfterSave"].Value),
        _ => ("bi-eye-slash", localizer["OwnChannel.Setup.Seen.OnlyYou"].Value)
    };

    /// <summary>What the preview shows instead of the stored page: the open form (<see cref="OwnChannelPreviewDraft"/>).</summary>
    public string Draft => this switch
    {
        { Review: not null } => OwnChannelPreviewDraft.Import,
        { Menu.Product: not null } => OwnChannelPreviewDraft.Product,
        { Menu.Category: not null } => OwnChannelPreviewDraft.Category,
        { Form: not null, Open: { } step } => step.ToString(),
        _ => string.Empty
    };
}

/// <summary>The names the page and the preview use for what is open. A settings step goes by its own name.</summary>
public static class OwnChannelPreviewDraft
{
    public const string Import = "Import";
    public const string Product = "Product";
    public const string Category = "Category";
}

/// <summary>The menu step on the stored menu: its list, with at most one open form.</summary>
/// <param name="CanCopy">Whether the copy from Trendyol Go is offered (WAS-425).</param>
/// <param name="IsLive"><see cref="OwnChannelSetupViewModel.IsLive"/>.</param>
public sealed record OwnChannelMenuStep(IReadOnlyList<CatalogCategoryView> Categories, bool CanCopy, bool IsLive)
{
    public CategoryFormModel? Category { get; init; }
    public OwnChannelProductViewModel? Product { get; init; }

    /// <summary>The entry that was just saved, so the page can show it.</summary>
    public Guid? Saved { get; init; }

    public bool HasProducts => Categories.Any(c => c.Products.Count > 0);

    /// <summary>The open product was taken off the menu: customers do not see it after it is saved either.</summary>
    public bool IsProductHidden => Product?.ProductId is { } id && Categories.Any(c => c.Products.Any(p => p.Id == id && p.IsHidden));
}

/// <summary>A category's name while it is typed.</summary>
/// <param name="Id">The category to rename; null for a new one.</param>
public sealed record CategoryFormModel(Guid? Id, string? Name, string? Error = null);
