using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Admin;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The Live Screen's connection indicator, from the tenant's platform connection records only: each connection's
/// <c>IsActive</c>, last successful sync (the Worker's checkpoint, moved only after a fetch window
/// was fetched and stored completely), consecutive failures and circuit breaker. A sync attempt
/// (<c>LastSyncAttempt</c>) is not evidence of success, and neither is the absence of a recorded failure.
/// <para>
/// Yemeksepeti is the exception (WAS-344): its orders are pushed to Wasla, so the Worker's pass over its connection is
/// empty and proves nothing. Its state comes from its setup, as on the connections page, and from
/// <see cref="YemeksepetiOrderIntakeRules"/>.
/// </para>
/// </summary>
public static class LiveScreenSyncRules
{
    /// <summary>
    /// How many expected syncs in a row a connection may go without a successful one before the Live Screen stops
    /// calling it live. The first absorbs a slow pass (a long fetch, the provider request limiter, history recovery
    /// delaying the next Worker cycle); more than that means orders may be missing from the screen.
    /// </summary>
    public const int ExpectedSyncsBeforeStale = 3;

    /// <summary>
    /// The longest a connection may go without a successful sync and still count as live: <see cref="ExpectedSyncsBeforeStale"/>
    /// times the gap between two expected syncs, which is the connection's own interval plus one Worker cycle (a due
    /// connection waits for the next cycle). The default 30-second interval gives 3 × (30 + 15) s = 135 seconds. The
    /// Central Admin view keeps its longer threshold (<see cref="ProviderConnectionHealthRules.StaleAfter"/>).
    /// </summary>
    public static TimeSpan StaleAfter(int syncIntervalSeconds) =>
        TimeSpan.FromSeconds(ExpectedSyncsBeforeStale * ((long)Math.Max(syncIntervalSeconds, 0) + OrderSyncSchedule.WorkerCycleSeconds));

    /// <summary>
    /// The indicator for one tenant. No connection: NotConnected. Otherwise Issue when any connection is not healthy (one
    /// healthy platform never hides another's problem), and Live when a platform is. A Yemeksepeti setup still under way is
    /// no issue and takes nothing from another platform's Live; alone it is SettingUp. No restaurant switch stops order
    /// intake (WAS-343), so an inactive connection is not "off" but a problem: it is reported as Issue.
    /// </summary>
    /// <param name="yemeksepeti">
    /// Whether Yemeksepeti's orders reach Wasla; needed when the tenant has a Yemeksepeti connection. Without it that
    /// connection is an Issue: nothing shows that its orders arrive.
    /// </param>
    public static LiveScreenSyncStatus Evaluate(
        IReadOnlyCollection<PlatformConnectionResult> connections,
        YemeksepetiOrderIntake? yemeksepeti,
        DateTime nowUtc)
    {
        var platforms = connections
            .Select(connection => new LiveScreenPlatformSync(connection.Platform, PlatformState(connection, yemeksepeti, nowUtc)))
            .ToList();

        var state = connections.Count == 0
            ? LiveScreenSyncState.NotConnected
            : platforms.Any(platform => platform.State == LiveScreenSyncState.Issue)
                ? LiveScreenSyncState.Issue
                : platforms.Any(platform => platform.State == LiveScreenSyncState.Live)
                    ? LiveScreenSyncState.Live
                    : LiveScreenSyncState.SettingUp;

        // Everything up to this instant has been synchronized from every active platform Wasla fetches orders from.
        // Unknown when one has never completed a sync, or when there is none: Yemeksepeti's orders are never fetched.
        var fetched = connections.Where(connection => connection.IsActive && connection.Platform != FoodPlatform.Yemeksepeti).ToList();
        DateTime? lastSuccessfulSync = fetched.Count == 0 || fetched.Any(connection => connection.LastSuccessfulSyncUtc is null)
            ? null
            : DateTime.SpecifyKind(fetched.Min(connection => connection.LastSuccessfulSyncUtc!.Value), DateTimeKind.Utc);

        // Shown beside Live for a tenant with Yemeksepeti: its orders arrive on their own, so the last one says more
        // than a check does. The latest order of any platform, so that it never contradicts the orders on the screen.
        DateTime? lastOrder = state == LiveScreenSyncState.Live
            && connections.Any(connection => connection.Platform == FoodPlatform.Yemeksepeti)
            && yemeksepeti?.LastOrderUtc is { } ordered
                ? DateTime.SpecifyKind(ordered, DateTimeKind.Utc)
                : null;

        return new LiveScreenSyncStatus(state, lastSuccessfulSync, platforms) { LastOrderUtc = lastOrder };
    }

    private static LiveScreenSyncState PlatformState(
        PlatformConnectionResult connection,
        YemeksepetiOrderIntake? yemeksepeti,
        DateTime nowUtc)
    {
        // In Mock mode nothing is pushed: the Worker's pass makes the mock orders, so it is judged like a fetched platform.
        if (connection.Platform == FoodPlatform.Yemeksepeti && yemeksepeti is not { OrdersArePushed: false })
        {
            if (yemeksepeti is null || !connection.IsActive)
                return LiveScreenSyncState.Issue;

            return PlatformConnectionListRules.YemeksepetiSetupState(yemeksepeti.SetupStatus) switch
            {
                PlatformConnectionListState.Error => LiveScreenSyncState.Issue,
                // An order Wasla could not take is a problem at any stage: Yemeksepeti already sends them.
                PlatformConnectionListState.AwaitingApproval when yemeksepeti.LastOrderFailureUtc is null => LiveScreenSyncState.SettingUp,
                _ => YemeksepetiOrderIntakeRules.OrdersArrive(connection, yemeksepeti, nowUtc) ? LiveScreenSyncState.Live : LiveScreenSyncState.Issue
            };
        }

        return ProviderConnectionHealthRules.Classify(
                connection.IsActive,
                connection.LastSuccessfulSyncUtc,
                connection.ConsecutiveFailures,
                connection.CircuitOpenUntilUtc,
                nowUtc,
                StaleAfter(connection.SyncIntervalSeconds)) switch
            {
                ProviderConnectionHealthState.Healthy => LiveScreenSyncState.Live,
                _ => LiveScreenSyncState.Issue
            };
    }
}
