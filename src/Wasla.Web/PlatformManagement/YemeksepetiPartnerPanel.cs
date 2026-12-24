using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// Where a restaurant edits its Yemeksepeti menu (WAS-349). Yemeksepeti does not offer its catalog or item availability to
/// Wasla in Türkiye, and restaurants change their menu in the Yemeksepeti Partner panel (Yemeksepeti's answers of
/// 2026-12-24 in <c>docs/integrations/yemeksepeti-store-menu.md</c>). The menu screen and the branch page say so for an
/// active Yemeksepeti connection whose menu Wasla does not open. A tenant without one sees neither text.
/// </summary>
/// <remarks>
/// The rule reads only the tenant's connection list (<see cref="IPlatformBranchQuery.ListConnectionsAsync"/>): no provider
/// call and no query of its own. A Yemeksepeti connection that offers menu management in Wasla gets no text, so a menu
/// Wasla shows is never also sent to the Partner panel.
/// </remarks>
public static class YemeksepetiPartnerPanel
{
    /// <summary>The menu screen's state in place of the generic empty state, when the tenant has no menu to show.</summary>
    public const string TitleKey = "PlatformMenu.YemeksepetiPartnerPanel.Title";

    public const string BodyKey = "PlatformMenu.YemeksepetiPartnerPanel.Body";

    /// <summary>The short note above a menu, and the branch page's "Menu and products" text of a Yemeksepeti connection.</summary>
    public const string NoteKey = "PlatformMenu.YemeksepetiPartnerPanel.Note";

    /// <summary>True for an active Yemeksepeti connection whose menu Wasla does not open.</summary>
    public static bool AppliesTo(FoodPlatform platform, bool isActive, bool supportsMenu) =>
        platform == FoodPlatform.Yemeksepeti && isActive && !supportsMenu;

    public static bool AppliesTo(PlatformManagedConnection connection) =>
        AppliesTo(connection.Platform, connection.IsActive, connection.SupportsMenu);

    /// <summary>True when one of the tenant's connections is such a Yemeksepeti connection.</summary>
    public static bool AppliesToAny(PlatformManagedConnectionList list) =>
        list.Available && list.Connections.Any(AppliesTo);
}
