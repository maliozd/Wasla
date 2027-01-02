using Wasla.Web.Security;

namespace Wasla.Web.Models.Help;

public sealed class HelpPageViewModel
{
    /// <summary>The user's navigation permissions: the policies of the pages and actions the topics explain.</summary>
    public required TenantNavigationPermissions Permissions { get; init; }

    /// <summary>
    /// Store status is open to this user now: the <c>CanManagePlatformStoreAndMenu</c> policy and the tenant and package
    /// check of that page (<c>IPlatformManagementGate</c>).
    /// </summary>
    public bool CanOpenStoreStatus { get; init; }

    /// <summary>
    /// The groups and topics this user sees, in page order. The page draws its table of contents and its content from this
    /// one list, so each entry leads to a topic that is there.
    /// </summary>
    public IReadOnlyList<HelpGroup> Groups => HelpTopics.For(Permissions);

    /// <summary>From <c>LiveScreenVisibility.RecentDeliveredWindow</c>; never a second hardcoded value.</summary>
    public int DeliveredWindowMinutes { get; init; }

    /// <summary>
    /// Temporary Development tool: the current tenant's slug, which the Owner must type to confirm the reset.
    /// Null (and the section is not rendered at all) unless the environment is Development, the option is
    /// enabled and the user is the tenant's Owner.
    /// </summary>
    public string? DevelopmentTenantResetSlug { get; init; }

    public bool ShowDevelopmentTools => DevelopmentTenantResetSlug is not null;
}
