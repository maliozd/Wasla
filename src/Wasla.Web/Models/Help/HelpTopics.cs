using Wasla.Web.Security;

namespace Wasla.Web.Models.Help;

/// <summary>A topic of Help and guides. The id is its stable anchor.</summary>
public sealed record HelpTopic(string Id, string TitleKey);

public sealed record HelpGroup(string Id, string TitleKey, IReadOnlyList<HelpTopic> Topics);

/// <summary>
/// Which topics a user sees (WAS-291): each one needs the policy of the page or action it explains, so nobody reads
/// instructions for something they cannot open. A group without a topic is left out.
/// </summary>
public static class HelpTopics
{
    private sealed record Entry(string Id, string TitleKey, Func<TenantNavigationPermissions, bool> Shown);

    private static bool Connections(TenantNavigationPermissions p) => p.CanManageTenantSettings;
    private static bool Devices(TenantNavigationPermissions p) => p.CanManagePrintBridgeDevices;
    private static bool OrderActions(TenantNavigationPermissions p) => p.CanManageOrders;
    private static bool Orders(TenantNavigationPermissions p) => p.CanViewOrders;
    private static bool LiveScreen(TenantNavigationPermissions p) => p.CanViewLiveScreen;

    private static readonly (string Id, string TitleKey, Entry[] Topics)[] All =
    [
        ("help-platforms", "Help.Group.Platforms",
        [
            new("help-trendyol", "Help.Trendyol.Title", Connections),
            new("help-yemeksepeti", "Help.Yemeksepeti.Title", Connections),
            new("help-platform-manage", "Help.PlatformManage.Title", Connections),
            new("help-platform-orders", "Help.PlatformOrders.Title", Connections),
            new("help-platform-secrets", "Help.PlatformSecrets.Title", Connections),
            new("help-platform-problems", "Help.PlatformProblems.Title", Connections)
        ]),
        ("help-printing", "Help.Group.Printing",
        [
            new("help-print-bridge", "Help.PrintBridge.Title", p => p.CanManageDeviceSecurity),
            new("help-print-bridge-devices", "Help.PrintBridgeDevices.Title", Devices),
            new("help-printer", "Help.Printer.Title", Devices),
            new("help-test-print", "Help.TestPrint.Title", Devices)
        ]),
        ("help-orders", "Help.Group.Orders",
        [
            new("help-live-screen", "Help.LiveScreen.Title", LiveScreen),
            new("help-approve", "Help.Approve.Title", OrderActions),
            new("help-prepare", "Help.Prepare.Title", Orders),
            new("help-ready", "Help.Ready.Title", OrderActions),
            new("help-courier-pickup", "Help.CourierPickup.Title", Orders),
            new("help-delivered", "Help.Delivered.Title", Orders),
            new("help-delivered-window", "Help.DeliveredWindow.Title", LiveScreen),
            new("help-order-history", "Help.OrderHistory.Title", Orders)
        ]),
        ("help-support", "Help.Group.Support",
        [
            new("help-troubleshooting", "Help.Troubleshooting.Title", _ => true)
        ])
    ];

    public static IReadOnlyList<HelpGroup> For(TenantNavigationPermissions permissions) =>
        All.Select(group => new HelpGroup(group.Id, group.TitleKey,
                group.Topics.Where(topic => topic.Shown(permissions)).Select(topic => new HelpTopic(topic.Id, topic.TitleKey)).ToList()))
            .Where(group => group.Topics.Count > 0)
            .ToList();
}
