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
    AwaitingFirstSync = 3
}

/// <summary>Which stored time the list shows under a connection's state.</summary>
public enum PlatformConnectionListTime
{
    None = 0,

    /// <summary>The last successful sync.</summary>
    LastSuccessfulSync = 1,

    /// <summary>The last sync attempt, successful or not.</summary>
    LastAttempt = 2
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
    /// The order the list shows platforms in. Only platforms Wasla has code for: a platform without a
    /// <see cref="FoodPlatform"/> value (Tıkla Gelsin, Migros Yemek) is never offered.
    /// </summary>
    public static readonly IReadOnlyList<FoodPlatform> DisplayOrder = [FoodPlatform.TrendyolYemek, FoodPlatform.Yemeksepeti];

    public static PlatformConnectionListState Classify(
        bool isActive,
        DateTime? lastSuccessfulSyncUtc,
        int consecutiveFailures,
        DateTime? circuitOpenUntilUtc,
        DateTime nowUtc) =>
        // The tenant's Order Sync setting is its own screen; the list speaks for the connection, so it passes "on". With no
        // stale threshold a connection is never Stale here.
        ProviderConnectionHealthRules.Classify(
                isActive,
                tenantOrderSyncEnabled: true,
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

    public static PlatformConnectionOverview Build(IEnumerable<PlatformConnectionResult> connections, DateTime nowUtc)
    {
        var list = connections.ToList();
        var connected = list
            .OrderBy(c => Rank(c.Platform))
            .Select(c => Describe(c, nowUtc))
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
