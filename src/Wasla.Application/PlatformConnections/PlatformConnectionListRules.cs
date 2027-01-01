using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Admin;
using Wasla.Domain.Enums;

namespace Wasla.Application.PlatformConnections;

/// <summary>What the Platform Connections list says about one connection (WAS-321).</summary>
public enum PlatformConnectionListState
{
    /// <summary>Active, and its latest sync attempts succeeded.</summary>
    Ready = 0,

    /// <summary>Recent sync attempts failed, or the circuit breaker is open. Wasla does not store why.</summary>
    Error = 1,

    /// <summary>Turned off on the connection (<c>IsActive</c> false); the Worker does not sync it.</summary>
    Paused = 2,

    /// <summary>Active, with no failure on record and no successful sync yet: a new connection.</summary>
    AwaitingFirstSync = 3,

    /// <summary>Yemeksepeti (WAS-328): the restaurant asked; Wasla maps it with Yemeksepeti ("Onay bekliyor").</summary>
    AwaitingApproval = 4,

    /// <summary>Yemeksepeti (WAS-328): mapped; the first order completes the connection ("Sipariş bekleniyor").</summary>
    AwaitingFirstOrder = 5
}

/// <summary>Which stored time the list shows under a connection's state.</summary>
public enum PlatformConnectionListTime
{
    None = 0,

    /// <summary>The last successful sync.</summary>
    LastSuccessfulSync = 1,

    /// <summary>The last sync attempt, successful or not.</summary>
    LastAttempt = 2,

    /// <summary>When Wasla stored the connection's latest order: a platform that pushes its orders (Yemeksepeti).</summary>
    LastOrder = 3
}

/// <summary>One connected platform as the list shows it.</summary>
public sealed record PlatformConnectionListItem(
    PlatformConnectionResult Connection,
    PlatformConnectionListState State,
    PlatformConnectionListTime TimeKind,
    DateTime? TimeUtc);

/// <summary>The list: the tenant's connections, then the platforms it can still connect.</summary>
public sealed record PlatformConnectionOverview(
    IReadOnlyList<PlatformConnectionListItem> Connected,
    IReadOnlyList<FoodPlatform> Connectable);

/// <summary>
/// Derives the Platform Connections list from the connection records only (<c>IsActive</c>, the last successful sync,
/// consecutive failures and the circuit breaker), with the shared classification of
/// <see cref="ProviderConnectionHealthRules"/>. It changes nothing about sync or the circuit breaker. The list has no
/// stale state: a connection whose last sync succeeded is Ready, and the time under it says when that was.
/// </summary>
public static class PlatformConnectionListRules
{
    /// <summary>
    /// The order the list shows platforms in. Only platforms Wasla has provider code for
    /// (<see cref="FoodPlatforms.WithProvider"/>): a platform without a <see cref="FoodPlatform"/> value (Tıkla Gelsin,
    /// Migros Yemek) is never offered, and neither is the restaurant's own channel.
    /// </summary>
    public static readonly IReadOnlyList<FoodPlatform> DisplayOrder = [FoodPlatform.TrendyolYemek, FoodPlatform.Yemeksepeti];

    public static PlatformConnectionListState Classify(
        bool isActive,
        DateTime? lastSuccessfulSyncUtc,
        int consecutiveFailures,
        DateTime? circuitOpenUntilUtc,
        DateTime nowUtc) =>
        // With no stale threshold a connection is never Stale here.
        ProviderConnectionHealthRules.Classify(
                isActive,
                lastSuccessfulSyncUtc,
                consecutiveFailures,
                circuitOpenUntilUtc,
                nowUtc,
                TimeSpan.MaxValue) switch
            {
                ProviderConnectionHealthState.Disabled => PlatformConnectionListState.Paused,
                ProviderConnectionHealthState.CircuitOpen or ProviderConnectionHealthState.Failing => PlatformConnectionListState.Error,
                ProviderConnectionHealthState.NeverSynced => PlatformConnectionListState.AwaitingFirstSync,
                _ => PlatformConnectionListState.Ready
            };

    public static PlatformConnectionListItem Describe(PlatformConnectionResult connection, DateTime nowUtc)
    {
        var state = Classify(
            connection.IsActive,
            connection.LastSuccessfulSyncUtc,
            connection.ConsecutiveFailures,
            connection.CircuitOpenUntilUtc,
            nowUtc);

        var (kind, time) = state switch
        {
            PlatformConnectionListState.Error when connection.LastSyncAttemptUtc is { } attempt => (PlatformConnectionListTime.LastAttempt, (DateTime?)attempt),
            PlatformConnectionListState.Ready or PlatformConnectionListState.Paused when connection.LastSuccessfulSyncUtc is { } synced
                => (PlatformConnectionListTime.LastSuccessfulSync, (DateTime?)synced),
            _ => (PlatformConnectionListTime.None, (DateTime?)null)
        };

        return new PlatformConnectionListItem(connection, state, kind, time is { } utc ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : null);
    }

    /// <summary>
    /// A Yemeksepeti connection (WAS-328): orders are pushed, so a sync pass says nothing about it. Its state is its setup's,
    /// and its time is that of its latest order. A connection made before the setup flow has no setup: it is Ready once an
    /// order arrived and waits for the first one until then.
    /// </summary>
    public static PlatformConnectionListItem DescribeYemeksepeti(PlatformConnectionResult connection, YemeksepetiSetupView? setup)
    {
        var lastOrder = setup?.LastOrderAtUtc;
        var state = !connection.IsActive
            ? PlatformConnectionListState.Paused
            : YemeksepetiSetupState(setup?.Setup?.Status)
                ?? (lastOrder is null ? PlatformConnectionListState.AwaitingFirstOrder : PlatformConnectionListState.Ready);
        var showTime = (state is PlatformConnectionListState.Ready or PlatformConnectionListState.Paused) && lastOrder is not null;
        return new PlatformConnectionListItem(
            connection,
            state,
            showTime ? PlatformConnectionListTime.LastOrder : PlatformConnectionListTime.None,
            showTime ? DateTime.SpecifyKind(lastOrder!.Value, DateTimeKind.Utc) : null);
    }

    /// <summary>
    /// What a Yemeksepeti setup says about its connection, for this list, the Panel and the Live Screen alike; null without
    /// a setup.
    /// </summary>
    public static PlatformConnectionListState? YemeksepetiSetupState(YemeksepetiLinkStatus? status) => status switch
    {
        YemeksepetiLinkStatus.Requested or YemeksepetiLinkStatus.SentToProvider => PlatformConnectionListState.AwaitingApproval,
        YemeksepetiLinkStatus.AwaitingFirstOrder => PlatformConnectionListState.AwaitingFirstOrder,
        YemeksepetiLinkStatus.Problem => PlatformConnectionListState.Error,
        YemeksepetiLinkStatus.Connected => PlatformConnectionListState.Ready,
        _ => null
    };

    /// <param name="yemeksepeti">The tenant's Yemeksepeti setup, which decides its connection's state (WAS-328).</param>
    public static PlatformConnectionOverview Build(
        IEnumerable<PlatformConnectionResult> connections,
        DateTime nowUtc,
        YemeksepetiSetupView? yemeksepeti = null)
    {
        var list = connections.ToList();
        var connected = list
            .OrderBy(c => Rank(c.Platform))
            .Select(c => c.Platform == FoodPlatform.Yemeksepeti ? DescribeYemeksepeti(c, yemeksepeti) : Describe(c, nowUtc))
            .ToList();
        var taken = list.Select(c => c.Platform).ToHashSet();
        var connectable = DisplayOrder.Where(p => !taken.Contains(p)).ToList();
        return new PlatformConnectionOverview(connected, connectable);
    }

    private static int Rank(FoodPlatform platform)
    {
        for (var i = 0; i < DisplayOrder.Count; i++)
            if (DisplayOrder[i] == platform) return i;
        return int.MaxValue;
    }
}
