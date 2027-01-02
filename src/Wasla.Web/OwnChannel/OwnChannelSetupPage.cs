using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.OwnChannel;

/// <summary>What is open on the setup page. Everything else on it is read from what is stored.</summary>
public sealed record OwnChannelSetupRequest(OwnChannelSetupStep? Step = null)
{
    /// <summary>A settings step as it was typed; without it the step shows what is stored.</summary>
    public OwnChannelSettingsForm? Form { get; init; }

    public CategoryFormModel? Category { get; init; }

    /// <summary>The product to edit, or with <see cref="NewProductIn"/> the category of a new one.</summary>
    public Guid? ProductId { get; init; }
    public Guid? NewProductIn { get; init; }

    /// <summary>The product as it was typed; without it the form shows what is stored.</summary>
    public CatalogProductForm? ProductForm { get; init; }
    public IReadOnlyDictionary<string, string> ProductErrors { get; init; } = new Dictionary<string, string>();
    public bool ProductChangedMeanwhile { get; init; }

    public MenuImportReviewViewModel? Review { get; init; }
    /// <summary>The restaurant writes its first products itself.</summary>
    public bool IsTyping { get; init; }
    public Guid? Saved { get; init; }

    /// <summary>The row for the restaurant's own domain is open.</summary>
    public OwnChannelDomainForm? Domain { get; init; }
}

/// <summary>Puts the setup page together (<see cref="OwnChannelSetupViewModel"/>) for the controllers that answer with it.</summary>
public sealed class OwnChannelSetupPage(
    ICurrentTenantService currentTenant,
    IOwnChannelSettingsService settings,
    IOwnChannelPublishingService publishing,
    IOwnChannelDomainService domains,
    ICatalogService catalog,
    IProductPhotoService photos,
    IMenuImportService imports,
    IRestaurantLogoService logos,
    IAuthorizationService authorization,
    IWebHostEnvironment environment,
    IOptions<TenantOnboardingOptions> onboarding,
    IStringLocalizer<SharedResource> localizer)
{
    /// <summary>Stands in the address for a category that does not exist yet.</summary>
    public const string NewCategory = "new";

    public async Task<OwnChannelSetupViewModel> BuildAsync(HttpRequest request, ClaimsPrincipal user, IUrlHelper url, OwnChannelSetupRequest asked, CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant!;
        var stored = await settings.GetAsync(tenant.Id, ct);
        var published = await publishing.GetAsync(tenant.Id, ct);
        var categories = await catalog.ListAsync(tenant.Id, ct);
        var versions = await photos.ListVersionsAsync(tenant.Id, ct);
        var logo = await logos.GetCurrentAsync(tenant.Id, ct);

        var state = StateOf(stored, published);
        // While it is being set up something is always open; afterwards only what was asked for.
        var open = asked.Step ?? (state == OwnChannelSetupState.Setup ? OwnChannelSetupViewModel.NextOf(stored.Missing) : null);
        var page = onboarding.Value.OrderPageOf(tenant.PrimaryDomain);
        var photo = categories.SelectMany(c => c.Products).FirstOrDefault(p => !p.IsHidden && versions.ContainsKey(p.Id));

        var mayRequest = (await authorization.AuthorizeAsync(user, TenantPolicies.CanManageTenantSettings)).Succeeded;

        var model = new OwnChannelSetupViewModel(
            state,
            stored.Missing,
            published,
            mayRequest,
            open,
            OwnChannelSetup.Steps.ToDictionary(step => step, step => Summary(step, stored.Settings, categories)),
            page,
            TenantWelcomeUrlBuilder.BuildOrderPageUrl(request, environment, page),
            tenant.Name,
            url.RestaurantLogo(logo?.Version),
            photo is null ? null : url.Action("ProductPhoto", "OwnChannelMenu", new { area = AreaNames.Tenant, id = photo.Id, picture = ProductPhotoPicture.Large, v = versions[photo.Id] }))
        {
            Domain = state == OwnChannelSetupState.Setup ? null : await DomainAsync(tenant.Id, mayRequest, asked.Domain, ct)
        };

        return open switch
        {
            null => model,
            OwnChannelSetupStep.Menu when asked.Review is not null => model with { Review = asked.Review },
            OwnChannelSetupStep.Menu => model with { Menu = await MenuAsync(tenant.Id, model, asked, categories, ct) },
            _ => model with { Form = asked.Form ?? OwnChannelSettingsForm.From(stored.Settings) }
        };
    }

    private async Task<OwnChannelMenuStep> MenuAsync(
        Guid tenantId, OwnChannelSetupViewModel model, OwnChannelSetupRequest asked, IReadOnlyList<CatalogCategoryView> categories, CancellationToken ct)
    {
        var step = new OwnChannelMenuStep(categories, await imports.CanCopyFromTrendyolGoAsync(tenantId, ct), model.IsLive) { Saved = asked.Saved };
        // Typing starts with the first category, and so does a menu that cannot be copied.
        var typesFirst = categories.Count == 0 && (asked.IsTyping || !step.CanCopy);
        if ((asked.Category ?? (typesFirst ? new CategoryFormModel(null, null) : null)) is { } category)
        {
            // A name that was not typed yet starts as the one it has.
            var current = categories.FirstOrDefault(c => c.Id == category.Id);
            return category.Id is not null && current is null ? step : step with { Category = category with { Name = category.Name ?? current?.Name } };
        }

        var form = asked.ProductForm;
        var product = asked.ProductId is { } id ? categories.SelectMany(c => c.Products).FirstOrDefault(p => p.Id == id) : null;
        if (form is null && product is not null)
            form = CatalogProductForm.From(product);
        else if (form is null && asked.NewProductIn is { } place && categories.Count > 0)
            form = new CatalogProductForm { CategoryId = (categories.FirstOrDefault(c => c.Id == place) ?? categories[0]).Id };
        if (form is null)
            return step;
        // The chosen category was removed since. The form then stands in another one, so that what was typed is not lost.
        if (product is null && categories.Count > 0 && categories.All(c => c.Id != form.CategoryId))
            form.CategoryId = categories[^1].Id;

        return step with
        {
            Product = new OwnChannelProductViewModel(
                asked.ProductId, form, categories.Select(c => new CategoryChoice(c.Id, c.Name)).ToList(), asked.ProductErrors, asked.ProductChangedMeanwhile,
                product is null ? null : await photos.GetAsync(tenantId, product.Id, ct))
        };
    }

    /// <summary>A Manager reads that it was asked for; asking is the Owner's, as it is for the publishing.</summary>
    private async Task<OwnChannelDomainViewModel?> DomainAsync(Guid tenantId, bool mayRequest, OwnChannelDomainForm? form, CancellationToken ct)
    {
        var row = new OwnChannelDomainViewModel(await domains.GetAsync(tenantId, ct), form);
        return row.IsSent || mayRequest ? row : null;
    }

    private static OwnChannelSetupState StateOf(OwnChannelSettingsView stored, OwnChannelPublishing publishing)
    {
        if (stored.IsPublished)
            return stored.Missing.Count == 0 ? OwnChannelSetupState.Published : OwnChannelSetupState.PublishedIncomplete;
        if (publishing.IsApproved)
            return OwnChannelSetupState.Stopped;
        if (publishing.WaitingSinceUtc is not null)
            return OwnChannelSetupState.Waiting;
        return OwnChannelSetupViewModel.NextOf(stored.Missing) is null ? OwnChannelSetupState.Ready : OwnChannelSetupState.Setup;
    }

    private string Summary(OwnChannelSetupStep step, OwnChannelSettingsInput s, IReadOnlyList<CatalogCategoryView> categories) => step switch
    {
        OwnChannelSetupStep.Menu => Menu(categories),
        OwnChannelSetupStep.Delivery => $"{Listed(true, (s.OffersPickup, "Pickup"), (s.OffersDelivery, "Delivery"))}; "
                                        + Listed(false, (s.AcceptsCash, "Cash"), (s.AcceptsCard, "Card"), (s.MealCards.Count > 0, "MealCard")),
        OwnChannelSetupStep.Phone => s.ContactPhone ?? string.Empty,
        _ => Hours(s.OpeningHours)
    };

    private string Menu(IReadOnlyList<CatalogCategoryView> categories)
    {
        var shown = categories.Select(c => c.Products.Where(p => !p.IsHidden).ToList()).Where(products => products.Count > 0).ToList();
        var count = localizer["OwnChannel.Setup.Sum.Menu", shown.Sum(products => products.Count), shown.Count].Value;
        return shown.Sum(products => products.Count(p => p.IsSoldOut)) is var soldOut and > 0
            ? $"{count}{localizer["OwnChannel.Setup.Sum.Comma"].Value}{localizer["OwnChannel.Setup.Sum.SoldOut", soldOut].Value}"
            : count;
    }

    private string Hours(OwnChannelOpeningHours hours)
    {
        var week = OwnChannelOpeningHours.Week.Select(day => (Day: day, Hours: hours.On(day))).ToList();
        if (week.Select(d => d.Hours).Distinct().Count() == 1 && week[0].Hours is { } every)
        {
            return every.Opens == every.Closes
                ? localizer["OwnChannel.Setup.Sum.AllDay"].Value
                : localizer["OwnChannel.Setup.Sum.EveryDay", $"{every.Opens:t} – {every.Closes:t}"].Value;
        }

        var closed = week.Where(d => d.Hours is null).Select(d => CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(d.Day)).ToList();
        return closed.Count == 0
            ? localizer["OwnChannel.Setup.Sum.ByDay"].Value
            : localizer["OwnChannel.Setup.Sum.ByDayClosed", Join(closed)].Value;
    }

    private string Listed(bool capitalize, params (bool IsOn, string Name)[] words)
    {
        var text = Join(words.Where(w => w.IsOn).Select(w => localizer[$"OwnChannel.Setup.Sum.{w.Name}"].Value).ToList());
        return capitalize && text.Length > 0 ? char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..] : text;
    }

    private string Join(IReadOnlyList<string> words) => words.Count < 2
        ? string.Concat(words)
        : localizer["OwnChannel.Setup.Sum.And", string.Join(localizer["OwnChannel.Setup.Sum.Comma"].Value, words.SkipLast(1)), words[^1]].Value;
}
