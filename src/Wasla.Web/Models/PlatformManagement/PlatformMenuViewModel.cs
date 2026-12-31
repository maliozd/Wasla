using Wasla.Web.PlatformManagement;

namespace Wasla.Web.Models.PlatformManagement;

/// <summary>
/// The menu screen of one platform connection (WAS-274). Every sale status in it was read from the provider; a command
/// badge and a request text describe what a user asked for, never the provider's state. The sidebar's entry
/// (<c>/platform-management/menu</c>) shows the same screen, or <see cref="NoMenuConnection"/> when the tenant has no
/// active connection whose platform offers menu management.
/// </summary>
public sealed class PlatformMenuViewModel
{
    public Guid ConnectionId { get; init; }

    public string PlatformName { get; init; } = string.Empty;

    /// <summary>
    /// True on the entry when the tenant has no active connection whose platform offers menu management: the page shows
    /// only an empty state, and no menu was read.
    /// </summary>
    public bool NoMenuConnection { get; init; }

    /// <summary>With <see cref="NoMenuConnection"/>: the tenant has no platform connection at all (WAS-291).</summary>
    public bool NoPlatform { get; init; }

    /// <summary>The empty state links to the Platform Connections page only for whom that page admits (Owner).</summary>
    public bool CanManagePlatformConnections { get; init; }

    /// <summary>
    /// The tenant has an active Yemeksepeti connection whose menu Wasla does not open (WAS-349,
    /// <see cref="YemeksepetiPartnerPanel"/>): with <see cref="NoMenuConnection"/> the page says where that menu is edited in
    /// place of the generic empty state; with a menu shown, a short note above it says the same.
    /// </summary>
    public bool YemeksepetiMenuInPartnerPanel { get; init; }

    /// <summary>
    /// The tenant's active connections whose platform offers menu management, when there are several: each opens its own
    /// menu. Empty with one, so a single menu shows no choice.
    /// </summary>
    public IReadOnlyList<PlatformChoice> Platforms { get; init; } = [];

    /// <summary>One connection of <see cref="Platforms"/>; <see cref="IsCurrent"/> marks the menu shown.</summary>
    public sealed record PlatformChoice(string Name, string Url, bool IsCurrent);

    /// <summary>Where a product's sale status is posted.</summary>
    public string ProductStatusUrl { get; init; } = string.Empty;

    /// <summary>Opens the menu with a fresh provider read, on the page's own address (the entry or the connection's).</summary>
    public string RefreshUrl { get; init; } = string.Empty;

    /// <summary>
    /// Where a price request of the connection's own address goes, and where the screen asks again while one is under way
    /// (WAS-295). Empty when the platform offers no price change.
    /// </summary>
    public string ProductPriceUrl { get; init; } = string.Empty;

    /// <summary>Whether the platform offers one product's price change: the details then offer "Edit price".</summary>
    public bool SupportsPrice { get; init; }

    /// <summary>The branch a price request changes, as the price dialog names it: the platform and the connection's store id.</summary>
    public string BranchText { get; init; } = string.Empty;

    /// <summary>An example price in the page's language, as the dialog's field takes it.</summary>
    public string PriceExample { get; init; } = string.Empty;

    /// <summary>Why no menu is shown (inactive connection, unsupported platform, failed read); null when it is.</summary>
    public string? Notice { get; init; }

    public bool HasMenu { get; init; }

    public string? ReadAtIso { get; init; }

    /// <summary>"Read from the platform: …", with the note when it was served again from the short cache.</summary>
    public string? ReadAtText { get; init; }

    /// <summary>
    /// When the platform is read again, when this page did not read it because of the refresh interval (WAS-297); null
    /// otherwise. Shown on its own line beside the read time.
    /// </summary>
    public string? RefreshNote { get; init; }

    public int ProductCount { get; init; }

    public IReadOnlyList<MenuSection> Sections { get; init; } = [];

    /// <summary>The products the platform shows off sale, for the "Show" choice; a product listed twice counts once.</summary>
    public int PassiveCount => CountProducts(p => p.StatusToken == "passive");

    /// <summary>The products with a command under way (WAS-280), for the "Show" choice.</summary>
    public int InProgressCount => CountProducts(p => p.InProgress || p.PriceInProgress);

    /// <summary>The products whose latest command's result stayed uncertain ("Sonuç belirsiz"), for the "Show" choice.</summary>
    public int UncertainCount => CountProducts(p => p.HasBadge(PlatformCommandBadgeKind.ResultUncertain)
                                                    || p.PriceBadges.Any(b => b.Kind == PlatformCommandBadgeKind.ResultUncertain));

    /// <summary>The products the platform showed in a state other than the last request, for the "Show" choice.</summary>
    public int DriftedCount => CountProducts(p => p.HasBadge(PlatformCommandBadgeKind.Drifted));

    /// <summary>
    /// The requests being followed (Figma Ö1, "Takipteki istekler"): one per product whose latest command is still being
    /// sent, awaits verification or ended with an uncertain result, in the menu's order. A product listed twice counts once.
    /// Every entry comes from the stored commands, never from sample values.
    /// </summary>
    public IReadOnlyList<MenuProduct> FollowedRequests => Sections
        .SelectMany(s => s.Products)
        .Where(p => p.IsFollowed)
        .DistinctBy(p => p.ProductId, StringComparer.Ordinal)
        .ToList();

    private int CountProducts(Func<MenuProduct, bool> match) =>
        Sections.SelectMany(s => s.Products).Where(match).Select(p => p.ProductId).Distinct(StringComparer.Ordinal).Count();

    public sealed class MenuSection
    {
        public string DomId { get; init; } = string.Empty;

        public string Title { get; init; } = string.Empty;

        public IReadOnlyList<MenuProduct> Products { get; init; } = [];
    }

    public sealed class MenuProduct
    {
        public string DomId { get; init; } = string.Empty;

        /// <summary>The provider's product id, posted back unchanged.</summary>
        public string ProductId { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public string? Description { get; init; }

        /// <summary>The selling price, formatted; null when the platform reports none (never 0 in its place).</summary>
        public string? Price { get; init; }

        /// <summary>True when the platform reports a price of exactly 0: a price, shown as one, never as "no price".</summary>
        public bool PriceIsZero { get; init; }

        /// <summary><c>active</c>, <c>passive</c> or <c>unknown</c>: the provider read's status.</summary>
        public string StatusToken { get; init; } = "unknown";

        public string StatusLabel { get; init; } = string.Empty;

        /// <summary>When the shown status was read from the provider.</summary>
        public string ReadAtIso { get; init; } = string.Empty;

        /// <summary>"read: …", when a later read than the menu's gave the status; null when it is the menu read's.</summary>
        public string? ReadAtText { get; init; }

        public bool OffersPutOnSale { get; init; }

        public bool OffersTakeOffSale { get; init; }

        /// <summary>The warning shown before taking the product off sale; null when no required choice depends on it.</summary>
        public string? FreeOptionWarning { get; init; }

        /// <summary>The command badges of the product's stored request (<see cref="PlatformCommandBadges"/>).</summary>
        public IReadOnlyList<PlatformCommandBadge> Badges { get; init; } = [];

        /// <summary>The kinds of <see cref="Badges"/>, space separated, for the "Show" choice of the page's script.</summary>
        public string BadgeKinds => string.Join(' ', Badges.Select(b => b.Kind.ToString()));

        public bool HasBadge(PlatformCommandBadgeKind kind) => Badges.Any(b => b.Kind == kind);

        /// <summary>
        /// True while the request is followed: its command is being sent, awaits verification or ended uncertain. A verified,
        /// failed or cancelled command is no longer followed.
        /// </summary>
        public bool IsFollowed => Badges.Any(b => PlatformCommandBadges.IsFollowed(b.Kind));

        /// <summary>"Requested: …" beside an open command's badge.</summary>
        public string? RequestText { get; init; }

        /// <summary>The key of the next press of this row's button (<see cref="PlatformCommandIdempotencyKey"/>).</summary>
        public string IdempotencyKey { get; init; } = string.Empty;

        /// <summary>
        /// True while the product's latest command is under way (WAS-280): its actions stay disabled and the screen asks
        /// again, from Wasla's database only.
        /// </summary>
        public bool InProgress { get; init; }

        /// <summary>The localized message of the command under way, shown in the row while it is; null otherwise.</summary>
        public string? ProgressMessage { get; init; }

        /// <summary>The tone of <see cref="ProgressMessage"/> (info, warning…).</summary>
        public string? ProgressTone { get; init; }

        /// <summary>The platform's price as the dialog's field takes it (two decimals, the page's language); null when none.</summary>
        public string? PriceInput { get; init; }

        /// <summary>The badges of the product's latest price request (WAS-295): the shared kinds, shown beside the price.</summary>
        public IReadOnlyList<PlatformCommandBadge> PriceBadges { get; init; } = [];

        public string PriceBadgeKinds => string.Join(' ', PriceBadges.Select(b => b.Kind.ToString()));

        /// <summary>What was asked and when ("Price requested: ₺262,00 (14:12)"), while the request has a badge.</summary>
        public string? PriceRequestText { get; init; }

        /// <summary>True while the price request is being sent or awaits verification: the screen follows it.</summary>
        public bool PriceInProgress { get; init; }

        /// <summary>The price request's message for the details, while it has a badge; null otherwise.</summary>
        public string? PriceMessage { get; init; }

        public string? PriceMessageTone { get; init; }

        /// <summary>The key of the next price press (one per press; a repeat with the same key gets the same command).</summary>
        public string PriceKey { get; init; } = string.Empty;
    }
}

/// <summary>The posted fields of a product sale status press. The connection comes from the route; the tenant never from the request.</summary>
/// <summary>One press of the price dialog (WAS-295): the product, the price as typed in the page's language, and the press's key.</summary>
public sealed class PlatformProductPriceForm
{
    public string? ProductId { get; set; }
    public string? Price { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>
/// The answer to a press of the price dialog, and to the screen's check while a price request is under way (WAS-295). The
/// price is a provider read only: the read that verified the request or a fresh read that already showed it, never the
/// price asked for.
/// </summary>
public sealed class PlatformProductPriceResponse
{
    public string Tone { get; init; } = "info";

    public string Message { get; init; } = string.Empty;

    /// <summary>True when nothing was recorded or sent: the dialog stays open and says why.</summary>
    public bool Refused { get; init; }

    /// <summary>The field's own error (the price cannot be read or is outside the limits); the dialog stays open.</summary>
    public string? FieldError { get; init; }

    public string? Price { get; init; }

    public string? PriceInput { get; init; }

    public string? PriceReadAt { get; init; }

    /// <summary>The badges of the price request now; empty clears them, null leaves them as they are.</summary>
    public IReadOnlyList<PlatformProductStatusResponse.Badge>? Badges { get; init; }

    public string? Request { get; init; }

    public string? NextKey { get; init; }

    /// <summary>True while the price request is under way: the screen asks again, from Wasla's database only.</summary>
    public bool InProgress { get; init; }
}

public sealed class PlatformProductStatusForm
{
    public string? ProductId { get; set; }

    /// <summary><c>active</c> or <c>passive</c>.</summary>
    public string? Status { get; set; }

    /// <summary>The press's key, posted as <see cref="PlatformCommandIdempotencyKey.FieldName"/>.</summary>
    public string? IdempotencyKey { get; set; }
}

/// <summary>
/// The JSON answer to a press. <see cref="Status"/> is set only from a provider read (a read-back or the check read), with
/// its time; the screen applies it only when that read is newer than the one it shows.
/// </summary>
public sealed class PlatformProductStatusResponse
{
    public string Tone { get; init; } = "info";

    public string Message { get; init; } = string.Empty;

    public string? Status { get; init; }

    public string? StatusLabel { get; init; }

    public string? StatusReadAt { get; init; }

    public string? StatusReadAtText { get; init; }

    /// <summary>The badges the product shows now; empty clears them, null leaves them as they are.</summary>
    public IReadOnlyList<Badge>? Badges { get; init; }

    public string? Request { get; init; }

    /// <summary>The key of the next press; null when the press got no answer the screen can rely on, and on a check.</summary>
    public string? NextKey { get; init; }

    /// <summary>
    /// True while the product's latest command is under way (WAS-280): the screen keeps the product's actions disabled and
    /// asks again, from Wasla's database only. False once the result is final or no longer awaited.
    /// </summary>
    public bool InProgress { get; init; }

    /// <summary>One badge as the shared partial renders it: its kind, its localized text and its colour class.</summary>
    public sealed record Badge(string Kind, string Label, string CssClass);
}
