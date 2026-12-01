using System.Collections.Concurrent;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock branch calls for Trendyol GO (WAS-266). It keeps each branch's state in memory per connection and store, so a
/// read after a write returns the written state; a branch starts open. It sends nothing, resolves no credentials and
/// every call succeeds.
/// </summary>
/// <remarks>
/// The state lives in this process only: Web and Worker each keep their own, and a restart opens every branch again.
/// Mock tests do not prove the provider contract.
/// </remarks>
public sealed class MockTrendyolYemekStoreClient : IPlatformStoreClient
{
    /// <summary>The fictional demo restaurant of the mock menu.</summary>
    internal const string BranchName = "Mengen Lokantası";

    private static readonly PlatformWeeklyHours WorkingHours = new(
    [
        new(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Wednesday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Thursday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Friday, new TimeOnly(10, 0), new TimeOnly(23, 30)),
        new(DayOfWeek.Saturday, new TimeOnly(10, 0), new TimeOnly(23, 30)),
        new(DayOfWeek.Sunday, new TimeOnly(11, 0), new TimeOnly(21, 0))
    ]);

    private readonly ConcurrentDictionary<MockStoreKey, PlatformBranchStatus> _statuses = new();

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var status = _statuses.GetOrAdd(key, PlatformBranchStatus.Open);
        return Task.FromResult(PlatformCallResult<PlatformBranch>.Success(
            new PlatformBranch(connection.StoreId, BranchName, status, WorkingHours)));
    }

    public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        if (status is not (PlatformBranchStatus.Open or PlatformBranchStatus.Closed))
            throw new ArgumentOutOfRangeException(nameof(status), status, "A branch can only be set to Open or Closed.");
        ct.ThrowIfCancellationRequested();

        _statuses[key] = status;
        return Task.FromResult(PlatformCallResult.Success());
    }
}

/// <summary>
/// Where a mock keeps one branch's state: the connection and the store it names at the call, so a connection that
/// changes its store sees the new store's state, never the old one's.
/// </summary>
internal readonly record struct MockStoreKey(Guid ConnectionId, string StoreId)
{
    /// <summary>Throws for a connection of another platform, before anything is read or written.</summary>
    public static MockStoreKey For(ProviderConnectionContext connection, ProviderPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Platform != platform)
            throw new ArgumentException($"The connection is not a {platform} connection.", nameof(connection));

        return new MockStoreKey(connection.ConnectionId, connection.StoreId);
    }
}
